"""R16's catalogue planes in n2n_smoke.py and n2n_export.py (#2713; the format: CATALOGUE-SPEC.md, the plan's "R16: the
catalogue as input"): --prepare packing each draw's planes, the net (a stem whose 3 x 3 conv starts at zero, added after
the first conv, so at step 0 it is the plain net to the bit), --init-from a plain net's file, the loader, the views taking
the planes with their tile, --catalogue-blank, --catalogue-lr, the trainer itself on the CPU, and the ONNX export with its
contract. The planes here are made up: the C# exporter is the only renderer, and these tests read whatever it writes.

    cd training/denoise && python test_n2n_catalogue.py

Needs torch (CPU is enough); the export tests need onnx and onnxruntime too.
"""
import argparse
import json
import os
import re
import subprocess
import sys
import tempfile
import unittest
import warnings

import numpy as np
import torch

import n2n_smoke as S

HERE = os.path.dirname(os.path.abspath(__file__))
# The CPU, so two runs of one seed agree to the bit ("-1", not "": Windows drops a variable set to the empty string).
ENV = dict(os.environ, CUDA_VISIBLE_DEVICES="-1")
COLOUR = [f"synthetic-cluster|m|c{n:04d}|measured" for n in range(1, 6)]
MONO = ["mono-camera|L|m0001|Luminance", "mono-camera|L|m0002|Luminance"]
K = S.CATALOGUE_CHANNELS
# R14's shape, narrowed: four levels down to a 16 x 16 bottleneck (the context branch, stacked, joins it there).
NET = ("--base", "8", "--levels", "4", "--max-ch", "32")
SIDE = 1024 // 4


def planes_for(rng, solved=True):
    """Made-up planes: `solved` 1 everywhere, a cone, an ellipse taper and a nebula patch; all zero when not solved."""
    out = np.zeros((K, S.TILE, S.TILE), dtype=np.float32)
    if not solved:
        return out
    yy, xx = np.mgrid[0:S.TILE, 0:S.TILE].astype(np.float32)
    cx, cy, r = rng.uniform(40, 216, 2).tolist() + [float(rng.uniform(10, 60))]
    out[0] = 1.0
    out[1] = 0.5 * np.clip(1 - np.hypot(xx - cx, yy - cy) / r, 0, 1)
    out[2] = 0.4 * np.clip(1 - np.hypot((xx - 128) / 80, (yy - 100) / 40), 0, 1)
    out[3] = (np.hypot(xx - 60, yy - 200) < 30) * 0.5
    return out


def build_export(root, sessions=COLOUR, mono=(), draws=2, catalogue=True, drop=None, stated=True, versions=None,
                 context=False, seed=11):
    """One cell a session: a master and `draws` draws, every tile with its plane. With `catalogue` each draw has its planes
    beside it and its manifest row states CatalogueVersion 1 (not with `stated` False; `versions` maps a tile to another
    version); `drop` names one draw left without its planes. With `context` each draw also carries R15's context and its
    plane. The draws are listed in reverse, so the manifest's order is not the sorted order the cache packs them in. Four
    colour sessions (and the first mono one) train, the rest are held out. Every third draw is an unsolved frame's."""
    rng = np.random.default_rng(seed)
    rows = []
    n = 0
    for session in list(sessions) + list(mono):
        channels = 1 if session in mono else 3
        slug = session.replace("|", "_")
        os.makedirs(os.path.join(root, "tiles", slug))
        scene = rng.random((channels, S.TILE, S.TILE)) * 0.2
        for frame in ["master"] + [f"deg{d:03d}" for d in reversed(range(draws))]:
            rel = f"tiles/{slug}/x0_y0_{frame}.f16"
            tile = scene if frame == "master" else scene + rng.normal(0, 0.02, scene.shape)
            tile.astype("<f2").tofile(os.path.join(root, rel))
            (0.5 + rng.random((S.TILE, S.TILE))).astype("<f2").tofile(os.path.join(root, S.sigma_path_for(rel)))
            row = {"Tile": rel, "SessionId": session, "Frame": frame, "CellX": 0, "CellY": 0,
                   "ContextPx": None, "ContextDown": None, "CatalogueVersion": None, "CatalogueSolved": None}
            if frame != "master" and catalogue:
                solved = n % 3 != 2
                n += 1
                if rel != drop:
                    planes_for(rng, solved).astype("<f2").tofile(os.path.join(root, S.catalogue_path_for(rel)))
                if stated:
                    row.update(CatalogueVersion=(versions or {}).get(rel, 1), CatalogueSolved=solved)
            if frame != "master" and context:
                (rng.random((channels, SIDE, SIDE)) * 0.3).astype("<f2").tofile(os.path.join(root, S.context_path_for(rel)))
                (0.5 + rng.random((SIDE, SIDE))).astype("<f2").tofile(os.path.join(root, S.context_sigma_path_for(rel)))
                row.update(ContextPx=1024, ContextDown=4)
            rows.append(row)
    with open(os.path.join(root, "tiles-manifest.jsonl"), "w", encoding="utf-8") as fh:
        fh.write("".join(json.dumps(r) + "\n" for r in rows))
    for name, part in (("train.txt", list(sessions)[:4] + list(mono)[:1]), ("val.txt", list(sessions)[4:] + list(mono)[1:])):
        with open(os.path.join(root, name), "w", encoding="utf-8") as fh:
            fh.write("".join(s + "\n" for s in part))


def prepare(root, cache, *extra):
    return subprocess.run([sys.executable, os.path.join(HERE, "n2n_smoke.py"), "--prepare", "--compact", "--root", root,
                           "--cache", cache, "--train-from-list", os.path.join(root, "train.txt"),
                           "--val-from-list", os.path.join(root, "val.txt"), "--cells-per-session", "4",
                           "--val-cells-per-session", "4", *extra], capture_output=True, text=True, cwd=HERE)


def train(cache, out, steps, *extra):
    return subprocess.run([sys.executable, os.path.join(HERE, "n2n_smoke.py"), "--train", "--cache", cache, "--synthetic",
                           "--loss", "l2", "--upsample", "--cond-map", *NET, "--batch", "2", "--schedule", "plateau",
                           "--val-every", "2", "--patience", "100000", "--max-decays", "1", "--gate-every", "0", "--seed", "0",
                           "--steps", str(steps), "--log-every", "1", "--out", out, *extra],
                          capture_output=True, text=True, cwd=HERE, env=ENV)


def read_meta(cache):
    with open(os.path.join(cache, "meta.json"), encoding="utf-8") as fh:
        return json.load(fh)


def ok(run):
    return run.stdout[-3000:] + run.stderr[-3000:]


class FileRules(unittest.TestCase):
    def test_a_draws_planes_are_named_from_the_draw(self):
        self.assertEqual(S.catalogue_path_for("tiles/s/x0_y0_deg001.f16"), "tiles/s/x0_y0_deg001.cat.f16")
        with self.assertRaises(ValueError):
            S.catalogue_path_for("tiles/s/x0_y0_deg001.png")


class Prepare(unittest.TestCase):
    """--prepare on an export with planes (four colour sessions, one mono session held as three channels), on one without
    (the cache it always was), and on four exports a cache must refuse."""

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        made = {}
        two = f"tiles/{COLOUR[1].replace('|', '_')}/x0_y0_deg000.f16"
        for name, kw in (("cat", dict(mono=MONO)), ("plain", dict(catalogue=False)),
                         ("half", dict(drop=f"tiles/{COLOUR[2].replace('|', '_')}/x0_y0_deg001.f16")),
                         ("unstated", dict(stated=False)), ("mixed", dict(versions={two: 2}))):
            root = os.path.join(cls.tmp.name, name, "export")
            os.makedirs(root)
            build_export(root, **kw)
            made[name] = (root, os.path.join(cls.tmp.name, name, "cache"))
        cls.made = made
        cls.runs = {name: prepare(root, cache, *(["--mono-as-rgb"] if name == "cat" else []))
                    for name, (root, cache) in made.items()}

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def test_planes_pack_in_the_caches_cell_and_draw_order(self):
        run = self.runs["cat"]
        self.assertEqual(run.returncode, 0, ok(run))
        root, cache = self.made["cat"]
        meta = read_meta(cache)
        self.assertEqual((meta["catalogue_version"], meta["catalogue_draws"]), (1, 2))
        self.assertIn("catalogue planes: 14 draws' 4 planes (version 1)", run.stdout)
        with warnings.catch_warnings():
            warnings.simplefilter("ignore", ResourceWarning)
            planes = S.open_catalogue(cache, meta)
            tiles = S.open_tiles(cache, meta)
        self.assertEqual(planes.shape, (7, 2, K, S.TILE, S.TILE))
        for i, (session, _, _) in enumerate(meta["keys"]):
            slug = session.replace("|", "_")
            for d in range(2):
                rel = f"tiles/{slug}/x0_y0_deg{d:03d}.f16"
                want = np.fromfile(os.path.join(root, S.catalogue_path_for(rel)), dtype="<f2").reshape(K, S.TILE, S.TILE)
                np.testing.assert_array_equal(planes[i, d], want, f"{session} draw {d}: its own planes, as written, mono too")
                tile = np.fromfile(os.path.join(root, rel), dtype="<f2").reshape(-1, S.TILE, S.TILE)
                np.testing.assert_array_equal(tiles[i, d + 1, :1], tile[:1], "catalogue index d is sub slot d + 1")
        del planes, tiles

    def test_an_export_without_planes_makes_the_cache_it_always_made(self):
        run = self.runs["plain"]
        self.assertEqual(run.returncode, 0, ok(run))
        _, cache = self.made["plain"]
        meta = read_meta(cache)
        self.assertFalse({"catalogue_version", "catalogue_draws"} & set(meta))
        self.assertFalse(os.path.exists(os.path.join(cache, S.CATALOGUE_FILE)))
        self.assertIsNone(S.open_catalogue(cache, meta))
        self.assertIn("catalogue planes: NONE", run.stdout)

    def test_a_draw_without_its_planes_stops_the_prepare_before_a_byte_is_written(self):
        run = self.runs["half"]
        self.assertNotEqual(run.returncode, 0)
        self.assertIn("x0_y0_deg001.cat.f16 is missing while other draws carry their catalogue planes", run.stderr)
        self.assertIn(S.CATALOGUE_EXPORT, run.stderr)
        self.assertFalse(os.path.exists(os.path.join(self.made["half"][1], "tiles.f16")))

    def test_planes_their_manifest_row_does_not_state_are_refused(self):
        run = self.runs["unstated"]
        self.assertNotEqual(run.returncode, 0)
        self.assertIn("states no CatalogueVersion", run.stderr)

    def test_two_versions_in_one_cache_are_refused(self):
        run = self.runs["mixed"]
        self.assertNotEqual(run.returncode, 0)
        self.assertIn("state 2 versions", run.stderr)


def namespace(**over):
    base = dict(init_from="r14_s0.pt", base=8, upsample=True)
    base.update(over)
    return argparse.Namespace(**base)


def plain_net(seed=0):
    torch.manual_seed(seed)
    return S.build_model(8, True, 1, 4, 32)


def catalogue_net(seed=0, context=None):
    torch.manual_seed(seed)
    return S.build_model(8, True, 1, 4, 32, context=context, catalogue=True)


def context_net(seed=0):
    torch.manual_seed(seed)
    return S.build_model(8, True, 1, 4, 32, context=(1024, 4))


def inputs(rows=2, seed=1):
    rng = np.random.default_rng(seed)
    x = torch.from_numpy(rng.random((rows, 3, S.TILE, S.TILE)).astype(np.float32))
    plane = (0.5 + rng.random((rows, S.TILE, S.TILE))).astype(np.float32)
    cat = np.stack([planes_for(rng) for _ in range(rows)])
    return x, plane, cat


def same(a, b):
    return a.keys() == b.keys() and all(torch.equal(a[k], b[k]) for k in a)


class Net(unittest.TestCase):
    def test_from_a_plain_file_at_step_0_the_catalogue_net_is_the_plain_net_to_the_bit(self):
        plain = plain_net(seed=0)
        net = catalogue_net(seed=7)          # another seed: every plain weight then comes from the file
        fresh = S.init_weights(net, {"model": plain.state_dict(), "base": 8, "upsample": True}, namespace())
        self.assertEqual(fresh, ["catalogue"])
        x, plane, cat = inputs()
        with torch.no_grad():
            want = plain(S.with_plane(x, plane))
            got = S.net_forward(net, x, plane, catalogue=cat)
            other = S.net_forward(net, x, plane, catalogue=np.flip(cat, -1) * 0.5)
        self.assertTrue(torch.equal(got, want), f"max |diff| {float((got - want).abs().max())}")
        self.assertTrue(torch.equal(other, want), "whatever the planes, the stem at zero adds nothing")

    def test_a_seed_draws_the_plain_weights_as_a_plain_build_does(self):
        plain, net = plain_net(seed=4), catalogue_net(seed=4)
        stem = {k for k in net.state_dict() if k.startswith(S.CATALOGUE_PREFIX)}
        self.assertEqual(stem, {"cat.weight", "cat.bias"})
        self.assertEqual(set(net.state_dict()) - stem, set(plain.state_dict()))
        self.assertTrue(all(torch.equal(v, net.state_dict()[k]) for k, v in plain.state_dict().items()))
        self.assertEqual(tuple(net.cat.weight.shape), (8, S.CATALOGUE_CHANNELS, 3, 3), "4 planes onto the first conv's 8")
        self.assertEqual(int(torch.count_nonzero(net.cat.weight)) + int(torch.count_nonzero(net.cat.bias)), 0)

    def test_with_the_context_branch_too_a_context_file_leaves_only_the_stem_fresh(self):
        source = context_net(seed=1)
        net = catalogue_net(seed=2, context=(1024, 4))
        both = {k for k in net.state_dict() if k.startswith((S.CATALOGUE_PREFIX, S.CONTEXT_PREFIX))}
        self.assertEqual(set(net.state_dict()) - both, set(plain_net().state_dict()), "the context net's seed draws as before")
        saved = {"model": source.state_dict(), "base": 8, "upsample": True, "context": True, "context_px": 1024,
                 "context_down": 4}
        self.assertEqual(S.init_weights(net, saved, namespace()), ["catalogue"])
        self.assertEqual(S.init_weights(catalogue_net(context=(1024, 4)),
                                        {"model": plain_net().state_dict(), "base": 8, "upsample": True}, namespace()),
                         ["catalogue", "context"], "from a plain file both begin fresh")
        rng = np.random.default_rng(3)
        x, plane, cat = inputs()
        ctx = torch.from_numpy(rng.random((2, 3, SIDE, SIDE)).astype(np.float32))
        ctx_plane = (0.5 + rng.random((2, SIDE, SIDE))).astype(np.float32)
        with torch.no_grad():
            want = S.net_forward(source, x, plane, ctx, ctx_plane)
            got = S.net_forward(net, x, plane, ctx, ctx_plane, catalogue=cat)
        self.assertTrue(torch.equal(got, want), "the stem at zero adds nothing to the context net either")

    def test_a_catalogue_file_initialises_a_catalogue_net_whole(self):
        source, net = catalogue_net(seed=1), catalogue_net(seed=2)
        with torch.no_grad():
            source.cat.weight.add_(0.25)
        saved = {"model": source.state_dict(), "base": 8, "upsample": True, "catalogue": True, "catalogue_version": 1}
        self.assertEqual(S.init_weights(net, saved, namespace(catalogue_version=1)), [])
        self.assertTrue(same(net.state_dict(), source.state_dict()))

    def test_files_that_do_not_fit_are_refused(self):
        net = catalogue_net()
        saved = {"model": net.state_dict(), "base": 8, "upsample": True, "catalogue": True, "catalogue_version": 1}
        with self.assertRaises(SystemExit) as refused:
            S.init_weights(plain_net(), saved, namespace())
        self.assertIn("does not fit", str(refused.exception), "a plain net takes no stem")
        with self.assertRaises(SystemExit) as version:
            S.init_weights(catalogue_net(), saved, namespace(catalogue_version=2))
        self.assertIn("version 1, this run's cache version 2", str(version.exception))
        half = {k: v for k, v in net.state_dict().items() if k != "cat.bias"}
        with self.assertRaises(SystemExit) as part:
            S.init_weights(catalogue_net(), {"model": half, "base": 8, "upsample": True}, namespace())
        self.assertIn("loaded whole or not at all", str(part.exception), "half a stem is never loaded")

    def test_the_stem_is_live_after_one_step_and_takes_a_gradient_at_once(self):
        net = catalogue_net()
        x, plane, cat = inputs()
        loss = (S.net_forward(net, x, plane, catalogue=cat) - x * 0.5).square().mean()
        loss.backward()
        self.assertGreater(float(net.cat.weight.grad.abs().sum()), 0.0, "a stem at zero on non-zero planes has a gradient")
        torch.optim.Adam(net.parameters(), 1e-3).step()
        with torch.no_grad():
            a = S.net_forward(net, x, plane, catalogue=cat)
            b = S.net_forward(net, x, plane, catalogue=np.zeros_like(cat))
        self.assertGreater(float((a - b).abs().max()), 0.0, "once the stem has moved, the planes change the output")

    def test_a_net_and_inputs_that_do_not_match_are_refused(self):
        x, plane, cat = inputs()
        with self.assertRaises(ValueError):
            S.net_forward(catalogue_net(), x, plane)
        with self.assertRaises(ValueError):
            S.net_forward(plain_net(), x, plane, catalogue=cat)
        with self.assertRaises(ValueError):
            S.build_model(8, True, 0, 4, 32, catalogue=True)


class Batches(unittest.TestCase):
    def test_a_rows_planes_are_its_draws_and_an_extra_rows_its_own(self):
        rng = np.random.default_rng(5)
        planes = rng.random((6, 2, K, 4, 4)).astype(np.float16)
        idx, a = np.array([0, 5, 2, 3]), np.array([1, 2, 2, 1])
        np.testing.assert_array_equal(S.catalogue_rows(planes, idx, a), planes[idx, a - 1])
        extra = S.ExtraCache("x", None, {"train_cells": 3, "draws": 1, "cells": 4},
                             catalogue=rng.random((4, 1, K, 4, 4)).astype(np.float16))
        fe, ie, ae = np.array([True, False, True, False]), np.array([3, 0, 1, 0]), np.array([1, 1, 1, 1])
        rows = S.catalogue_rows(planes, idx, a, extra, (fe, ie, ae))
        np.testing.assert_array_equal(rows[fe], extra.catalogue[ie[fe], 0])
        np.testing.assert_array_equal(rows[~fe], planes[idx[~fe], a[~fe] - 1])

    def test_blanking_zeroes_whole_rows_at_its_share_and_nothing_else(self):
        rows = torch.ones((4000, K, 2, 2))
        out = S.blank_catalogue_rows(rows, 0.2, np.random.default_rng(1))
        blank = (out.flatten(1) == 0).all(dim=1)
        whole = (out.flatten(1) == 1).all(dim=1)
        self.assertTrue(bool((blank | whole).all()), "a row is blanked whole, `solved` too, or left as it was")
        self.assertAlmostEqual(float(blank.float().mean()), 0.2, delta=0.02)
        self.assertIs(S.blank_catalogue_rows(rows, 0.0, np.random.default_rng(1)), rows, "a share of 0 hands the rows back")
        again = S.blank_catalogue_rows(rows, 0.2, np.random.default_rng(1))
        self.assertTrue(torch.equal(out, again), "the blanking generator's seed fixes the rows")


class Fingerprint(unittest.TestCase):
    def test_off_leaves_it_as_it_was_and_on_records_the_version_and_share(self):
        meta = {"cells": 4, "train_cells": 3, "catalogue_version": 1}
        base = dict(schedule="plateau", steps=10)
        off = S.resume_fingerprint(argparse.Namespace(**base, catalogue=False), meta)
        self.assertEqual(off, S.resume_fingerprint(argparse.Namespace(**base), meta), "an earlier checkpoint still resumes")
        self.assertNotIn("catalogue", off)
        on = S.resume_fingerprint(argparse.Namespace(**base, catalogue=True, catalogue_blank=0.2), meta)
        self.assertEqual((on["catalogue"], on["catalogue_version"], on["catalogue_blank"]), (True, 1, 0.2))
        lr = S.resume_fingerprint(argparse.Namespace(**base, catalogue=True, catalogue_blank=0.2, catalogue_lr=1e-3), meta)
        self.assertEqual(lr["catalogue_lr"], 1e-3)
        self.assertNotIn("catalogue_lr", on)


class Groups(unittest.TestCase):
    def test_the_stem_trains_at_its_own_rate_with_catalogue_lr(self):
        net = catalogue_net(context=(1024, 4))
        groups = S.optimizer_groups(net, 5e-5, None, 1e-3)
        self.assertEqual(len(groups), 2)
        self.assertEqual({id(p) for p in groups[1]["params"]}, {id(p) for p in net.cat.parameters()})
        self.assertEqual((groups[1]["lr"], groups[1]["name"]), (1e-3, "catalogue"))
        self.assertIn({id(p) for p in net.ctx.parameters()} <= {id(p) for p in groups[0]["params"]}, (True,),
                      "a part without its own rate stays in the trunk's group")
        both = S.optimizer_groups(net, 5e-5, 2e-4, 1e-3)
        self.assertEqual([g.get("name") for g in both], [None, "context", "catalogue"])
        ids = [{id(p) for p in g["params"]} for g in both]
        self.assertEqual(sum(len(s) for s in ids), len({id(p) for p in net.parameters()}), "each parameter in one group")
        opt = torch.optim.Adam(both, 5e-5)
        S.halve_group_rates(opt)
        self.assertEqual(S.rates_text(opt), "2.50e-05 (context 1.00e-04, catalogue 5.00e-04)")
        for bad in (0.0, -1.0):
            with self.assertRaises(SystemExit) as cm:
                S.optimizer_groups(net, 5e-5, None, bad)
            self.assertIn("--catalogue-lr", str(cm.exception))
        with self.assertRaises(SystemExit) as cm:
            S.optimizer_groups(plain_net(), 5e-5, None, 1e-3)
        self.assertIn("give --catalogue with it", str(cm.exception))


class Trainer(unittest.TestCase):
    """The trainer itself on the CPU: a cache with planes, one without, and two extra caches (with and without)."""

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        cls.caches = {}
        extra = [f"synthetic-cluster|x|e{n:04d}|measured" for n in range(1, 6)]
        for name, kw in (("cat", {}), ("plain", dict(catalogue=False)), ("extra", dict(sessions=extra, draws=1, seed=3)),
                         ("extra_plain", dict(sessions=extra, draws=1, catalogue=False, seed=3)),
                         ("both", dict(context=True))):
            root = os.path.join(cls.tmp.name, name, "export")
            os.makedirs(root)
            build_export(root, **kw)
            cache = os.path.join(cls.tmp.name, name, "cache")
            done = prepare(root, cache)
            if done.returncode != 0:
                raise AssertionError(done.stdout + done.stderr)
            cls.caches[name] = cache

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def saved(self, cache, name):
        return torch.load(os.path.join(cache, name), map_location="cpu", weights_only=False)

    def test_a_cache_without_planes_is_refused_naming_the_export_option(self):
        done = train(self.caches["plain"], "refused.pt", 2, "--catalogue")
        self.assertNotEqual(done.returncode, 0)
        self.assertIn(S.CATALOGUE_EXPORT, done.stderr)
        self.assertIn("holds none", done.stderr)

    def test_without_cond_map_or_with_the_gate_or_a_stray_share_it_is_refused(self):
        done = subprocess.run([sys.executable, os.path.join(HERE, "n2n_smoke.py"), "--train", "--cache", self.caches["cat"],
                               "--synthetic", "--catalogue", "--steps", "1"], capture_output=True, text=True, cwd=HERE, env=ENV)
        self.assertNotEqual(done.returncode, 0)
        self.assertIn("it needs --cond-map", done.stderr)
        self.assertIn("--gate-every 0", train(self.caches["cat"], "gated.pt", 1, "--catalogue", "--gate-every", "5").stderr)
        self.assertIn("give --catalogue with it", train(self.caches["cat"], "stray.pt", 1, "--catalogue-blank", "0.3").stderr)
        self.assertIn("is not a share", train(self.caches["cat"], "whole.pt", 1, "--catalogue", "--catalogue-blank", "1").stderr)

    def test_it_trains_and_saves_a_catalogue_net_the_loader_builds(self):
        done = train(self.caches["cat"], "cat.pt", 4, "--catalogue", "--dihedral", "--grey-share", "0.5")
        self.assertEqual(done.returncode, 0, ok(done))
        self.assertIn("catalogue ON (--catalogue, R16)", done.stdout)
        self.assertIn("20% of the rows fed blank planes", done.stdout)
        self.assertEqual(len([line for line in done.stdout.splitlines() if "held-out as mono" in line]), 2,
                         "the held-out cells are scored with their planes, as colour and as mono")
        self.assertIn("held-out with blank planes", done.stdout, "the blank read is logged beside the planes-present one")
        # The stem has trained (nonzero after 4 steps), so the same held-out cells read differently with their planes than
        # with blank ones: a blank_cat that did nothing would log the planes-present value twice.
        number = r"([0-9.]+e[-+][0-9]+)"
        with_planes = re.findall(r"val +4 +held-out " + number + r" +window", done.stdout)
        blank = re.findall(r"val +4 +held-out with blank planes " + number, done.stdout)
        self.assertEqual((len(with_planes), len(blank)), (1, 1), ok(done))
        self.assertNotEqual(with_planes[0], blank[0], "blank planes change the held-out read once the stem has trained")
        saved = self.saved(self.caches["cat"], "cat.pt")
        self.assertEqual((saved["catalogue"], saved["catalogue_version"], saved["catalogue_blank"]), (True, 1, 0.2))
        self.assertGreater(int(torch.count_nonzero(saved["model"]["cat.weight"])), 0, "the stem has trained")
        model, planes = S.load_model(self.caches["cat"], "cat.pt", "cpu")
        self.assertTrue(model.has_catalogue)
        self.assertFalse(model.has_context)
        self.assertEqual((planes, model.catalogue_version, model.catalogue_blank), (1, 1, 0.2))
        with self.assertRaises(SystemExit) as raised:
            S.load_plain_model(self.caches["cat"], "cat.pt", "cpu")
        self.assertIn("cat.pt is a --catalogue checkpoint", str(raised.exception))

    def test_from_a_plain_file_the_catalogue_run_takes_the_plain_runs_first_step(self):
        # Both from one plain file, one step on the same batch with views and the grey share, the planes blanked on none of
        # the rows: the catalogue run's plain weights come out of that step equal to the plain run's to the bit (the stem
        # adds zero, so the step's loss and every plain gradient are the plain run's), and the batch drawn was the same.
        cache = self.caches["cat"]
        start = train(cache, "start.pt", 2)
        self.assertEqual(start.returncode, 0, ok(start))
        self.assertNotIn("catalogue", self.saved(cache, "start.pt"), "a plain net's file is the one it always was")
        aug = ("--dihedral", "--grey-share", "0.5", "--init-from", os.path.join(cache, "start.pt"))
        plain = train(cache, "next_plain.pt", 1, *aug)
        cat = train(cache, "next_cat.pt", 1, "--catalogue", "--catalogue-blank", "0", *aug)
        self.assertEqual(plain.returncode, 0, ok(plain))
        self.assertEqual(cat.returncode, 0, ok(cat))
        self.assertIn("the stem begins fresh at zero", cat.stdout)
        p, c = self.saved(cache, "next_plain.pt")["model"], self.saved(cache, "next_cat.pt")["model"]
        self.assertTrue(same(p, {k: v for k, v in c.items() if not k.startswith(S.CATALOGUE_PREFIX)}))
        losses = [re.findall(r"step +1/1 +loss ([0-9.]+)", run.stdout) for run in (plain, cat)]
        self.assertEqual(len(losses[0]), 1)
        self.assertEqual(losses[0], losses[1], "the first step's loss is the plain run's")

    def train_keeping(self, cache, out, steps, *extra):
        """train(), but the run's resume checkpoint is renamed to <out stem>.resume.pt.kept instead of removed at the end, so
        a test can read the state a checkpoint holds, or put it back and resume from it."""
        script = os.path.join(HERE, "n2n_smoke.py")
        code = ("import os, sys, runpy\n"
                "real = os.remove\n"
                "def rm(p, *a, **k):\n"
                "    real(p, *a, **k) if not str(p).endswith('.resume.pt') else os.replace(p, str(p) + '.kept')\n"
                "os.remove = rm\n"
                "sys.argv = sys.argv[1:]\n"
                "runpy.run_path(sys.argv[0], run_name='__main__')\n")
        base = [script, "--train", "--cache", cache, "--synthetic", "--loss", "l2", "--upsample", "--cond-map", *NET,
                "--batch", "2", "--schedule", "plateau", "--val-every", "2", "--patience", "100000", "--max-decays", "1",
                "--gate-every", "0", "--seed", "0", "--steps", str(steps), "--log-every", "1", "--out", out, *extra]
        return subprocess.run([sys.executable, "-c", code, *base], capture_output=True, text=True, cwd=HERE, env=ENV)

    def kept(self, cache, out):
        return torch.load(os.path.join(cache, out.replace(".pt", ".resume.pt.kept")), map_location="cpu", weights_only=False)

    def test_blanking_draws_nothing_from_the_batches_generator(self):
        # The batches' generator (and so the rows every step draws) is the same whatever the blanking share; only the
        # blanking generator moves: untouched at a share of 0, advanced at 0.5. Read off the checkpoint after step 2.
        cache = self.caches["cat"]
        none = self.train_keeping(cache, "g0.pt", 3, "--catalogue", "--catalogue-blank", "0", "--dihedral",
                                  "--checkpoint-every", "2")
        half = self.train_keeping(cache, "g5.pt", 3, "--catalogue", "--catalogue-blank", "0.5", "--dihedral",
                                  "--checkpoint-every", "2")
        self.assertEqual(none.returncode, 0, ok(none))
        self.assertEqual(half.returncode, 0, ok(half))
        a, b = self.kept(cache, "g0.pt"), self.kept(cache, "g5.pt")
        self.assertEqual(a["rng"], b["rng"], "the batches' generator is the plain run's whatever the blanking share")
        fresh = np.random.default_rng([0, S.CATALOGUE_BLANK_STREAM]).bit_generator.state
        self.assertEqual(a["blank_rng"], fresh, "a share of 0 draws nothing from the blanking generator")
        self.assertNotEqual(b["blank_rng"], fresh, "a share of 0.5 advances it")

    def test_a_resumed_run_blanks_the_rows_an_uninterrupted_one_does(self):
        # Stopped after step 2 and resumed to 3, against 3 straight: the blanking generator continues its stream, so the
        # run is the same one (the stem, trained on step 2's blanked batch, then step 3's, comes out to the bit).
        cache = self.caches["cat"]
        args = ("--catalogue", "--catalogue-blank", "0.5", "--dihedral")
        straight = self.train_keeping(cache, "r_a.pt", 3, *args)
        part = self.train_keeping(cache, "r_b.pt", 3, *args, "--checkpoint-every", "2")
        self.assertEqual(straight.returncode, 0, ok(straight))
        self.assertEqual(part.returncode, 0, ok(part))
        ck = self.kept(cache, "r_b.pt")
        self.assertEqual(ck["step"], 2)
        fresh = np.random.default_rng([0, S.CATALOGUE_BLANK_STREAM]).bit_generator.state
        self.assertNotEqual(ck["blank_rng"], fresh, "the checkpoint carries the blanking generator's state")
        os.replace(os.path.join(cache, "r_b.resume.pt.kept"), os.path.join(cache, "r_b.resume.pt"))
        resumed = train(cache, "r_b.pt", 3, *args, "--resume")
        self.assertEqual(resumed.returncode, 0, ok(resumed))
        self.assertIn("resumed from", resumed.stdout)
        self.assertTrue(same(self.saved(cache, "r_a.pt")["model"], self.saved(cache, "r_b.pt")["model"]),
                        "a resumed run is the uninterrupted one")

    def capture_planes(self, cache, out, *extra):
        """train() for one step with Module.__call__ wrapped that saves the `catalogue` argument the net is called with
        on its first call (the first training step's batch) to <cache>/<out>.planes.npy."""
        script = os.path.join(HERE, "n2n_smoke.py")
        dump = os.path.join(cache, out + ".planes.npy")
        code = ("import sys, runpy, numpy as np, torch\n"
                "seen = []\n"
                "real = torch.nn.Module._call_impl\n"
                "def call(self, *a, **k):\n"
                "    c = a[2] if len(a) > 2 and torch.is_tensor(a[2]) and a[2].dim() == 4 and a[2].shape[1] == 4 else None\n"
                "    if c is not None and hasattr(self, 'has_catalogue') and not seen:\n"
                "        seen.append(1)\n"
                "        np.save(dump, c.detach().cpu().numpy())\n"
                "    return real(self, *a, **k)\n"
                "torch.nn.Module._call_impl = call\n"
                "dump = sys.argv[-1]\n"
                "sys.argv = sys.argv[1:-1]\n"
                "runpy.run_path(sys.argv[0], run_name='__main__')\n")
        base = [script, "--train", "--cache", cache, "--synthetic", "--loss", "l2", "--upsample", "--cond-map", *NET,
                "--batch", "8", "--schedule", "plateau", "--val-every", "2", "--patience", "100000", "--max-decays", "1",
                "--gate-every", "0", "--seed", "0", "--steps", "1", "--log-every", "1", "--out", out, *extra, dump]
        done = subprocess.run([sys.executable, "-c", code, *base], capture_output=True, text=True, cwd=HERE, env=ENV)
        self.assertEqual(done.returncode, 0, ok(done))
        return np.load(dump)

    def test_a_dihedral_run_feeds_the_net_the_planes_in_their_tiles_views(self):
        # The same first batch (same seed) with and without --dihedral: every row the net saw in the dihedral run is one of
        # the eight turns and mirrors of the plain run's row, and some row is not the plain one (so the views are applied at
        # the call site, not only inside the helper).
        cache = self.caches["cat"]
        plain = self.capture_planes(cache, "v_plain.pt", "--catalogue", "--catalogue-blank", "0")
        turned = self.capture_planes(cache, "v_dih.pt", "--catalogue", "--catalogue-blank", "0", "--dihedral")
        self.assertEqual(plain.shape, turned.shape)
        self.assertGreater(float(np.abs(plain).max()), 0.0, "the batch carries planes")
        moved = 0
        for p, t in zip(plain, turned):
            variants = [np.rot90(q, r, axes=(-2, -1)) for q in (p, p[..., ::-1]) for r in range(4)]
            self.assertTrue(any(np.array_equal(v, t) for v in variants), "a row is one of its own eight views")
            moved += not np.array_equal(p, t)
        self.assertGreater(moved, 0, "some row has been turned or mirrored")

    def test_the_views_take_the_planes_with_their_tile(self):
        # A plane that is not symmetric: each row comes out as apply_views of its own planes, in the view the tile has (the
        # helper alone; test_a_dihedral_run... reads the call site).
        gen = np.random.default_rng(4)
        views = S.dihedral_views(gen, 16)
        rows = torch.from_numpy(gen.random((16, K, 8, 8), dtype=np.float32))
        out = S.catalogue_batch(rows, views, 0.0, None)
        self.assertTrue(torch.equal(out, S.apply_views(rows, views)))
        self.assertFalse(torch.equal(out, rows), "some row has moved")
        for i in range(16):
            want = rows[i].flip(-1) if views[0][i] else rows[i]
            self.assertTrue(torch.equal(out[i], torch.rot90(want, int(views[1][i]), dims=(-2, -1))))
        self.assertIs(S.catalogue_batch(rows, None, 0.0, None), rows, "no views, no blanks: the rows as they were")
        blanked = S.catalogue_batch(rows, views, 0.5, np.random.default_rng(1))
        drop = (blanked.flatten(1) == 0).all(dim=1)
        self.assertTrue(bool(drop.any()) and not bool(drop.all()))
        self.assertTrue(torch.equal(blanked[~drop], out[~drop]), "the rows left are in their views")

    def test_an_extra_cache_joins_only_with_its_own_planes(self):
        refused = train(self.caches["cat"], "x_refused.pt", 1, "--catalogue", "--extra-cache", self.caches["extra_plain"])
        self.assertNotEqual(refused.returncode, 0)
        self.assertIn("--catalogue needs its draws' catalogue planes", refused.stderr)
        done = train(self.caches["cat"], "x_cat.pt", 4, "--catalogue", "--extra-cache", self.caches["extra"])
        self.assertEqual(done.returncode, 0, ok(done))
        self.assertIn("held-out main", done.stdout, "both caches' held-out cells are scored with their planes")

    def test_the_stem_and_the_context_branch_train_together_each_at_its_rate(self):
        done = train(self.caches["both"], "both.pt", 4, "--catalogue", "--context", "--context-lr", "2e-4",
                     "--catalogue-lr", "1e-3")
        self.assertEqual(done.returncode, 0, ok(done))
        self.assertIn("catalogue stem at its own rate: 1.00e-03", done.stdout)
        saved = self.saved(self.caches["both"], "both.pt")
        self.assertTrue(saved["catalogue"] and saved["context"])
        model, _ = S.load_model(self.caches["both"], "both.pt", "cpu")
        self.assertTrue(model.has_catalogue and model.has_context)


class Export(unittest.TestCase):
    """n2n_export.py on catalogue nets (alone and with the context branch) and on a plain net trained on the same cache: the
    inputs and their contract, parity against torch with the planes, the verified flag both ways, and the plain net's
    contract as it always was."""

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        cls.out = os.path.join(cls.tmp.name, "onnx")
        os.makedirs(cls.out)
        runs = []
        cls.cache, cls.both = os.path.join(cls.tmp.name, "cache"), os.path.join(cls.tmp.name, "both_cache")
        for name, cache, kw in (("export", cls.cache, {}), ("both_export", cls.both, dict(context=True))):
            root = os.path.join(cls.tmp.name, name)
            os.makedirs(root)
            build_export(root, **kw)
            runs.append(prepare(root, cache))
        runs += [train(cls.cache, "plain.pt", 2), train(cls.cache, "cat.pt", 2, "--catalogue"),
                 train(cls.both, "both.pt", 2, "--catalogue", "--context")]
        # A stem at zero reads nothing (zero.pt), whatever parity says; strong.pt holds a drawn stem the planes move; the
        # stacked net gets a drawn join too, so its context counts as read as well.
        gen = torch.Generator().manual_seed(9)
        cat = torch.load(os.path.join(cls.cache, "cat.pt"), map_location="cpu", weights_only=False)
        cat["model"]["cat.weight"] = torch.zeros_like(cat["model"]["cat.weight"])
        cat["model"]["cat.bias"] = torch.zeros_like(cat["model"]["cat.bias"])
        torch.save(cat, os.path.join(cls.cache, "zero.pt"))
        cat["model"]["cat.weight"] = torch.randn(cat["model"]["cat.weight"].shape, generator=gen) * 0.1
        torch.save(cat, os.path.join(cls.cache, "strong.pt"))
        both = torch.load(os.path.join(cls.both, "both.pt"), map_location="cpu", weights_only=False)
        both["model"]["cat.weight"] = torch.randn(both["model"]["cat.weight"].shape, generator=gen) * 0.1
        # The branch's deep features are small (a 0.05 join moved the output by 2e-6), so its join is drawn large.
        both["model"]["ctx.proj.weight"] = torch.randn(both["model"]["ctx.proj.weight"].shape, generator=gen) * 500.0
        torch.save(both, os.path.join(cls.both, "both_strong.pt"))
        for cache, name in ((cls.cache, "plain.pt"), (cls.cache, "zero.pt"), (cls.cache, "strong.pt"),
                            (cls.both, "both_strong.pt")):
            runs.append(subprocess.run([sys.executable, os.path.join(HERE, "n2n_export.py"), "--cache", cache, "--ckpt",
                                        name, "--eval", cache, "--out", cls.out, "--tiles", "4"],
                                       capture_output=True, text=True, cwd=HERE, env=ENV))
        cls.runs = runs

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def info(self, stem):
        with open(os.path.join(self.out, stem + "_export.json"), encoding="utf-8") as fh:
            return json.load(fh)

    def contract(self, stem):
        with open(os.path.join(self.out, stem + ".contract.json"), "rb") as fh:
            return fh.read()

    def expected(self, stem, inputs, **top):
        import hashlib
        import n2n_operator as OP
        with open(os.path.join(self.out, stem + ".onnx"), "rb") as fh:
            sha = hashlib.sha256(fh.read()).hexdigest()
        body = {"contractVersion": 1, "model": stem + ".onnx", "onnxSha256": sha, "domain": "mtfStretched",
                "stretchMedianTarget": OP.TARGET_MEDIAN, "inputs": inputs, "output": "output", **top}
        return (json.dumps(body, indent=2) + "\n").encode("utf-8")

    PLAIN_INPUTS = [{"name": "image", "role": "image", "channels": 3, "height": 256, "width": 256},
                    {"name": "plane", "role": "plane", "channels": 1, "height": 256, "width": 256, "scale": 67.45}]
    CATALOGUE_INPUT = {"name": "catalogue", "role": "catalogue", "channels": 4, "height": 256, "width": 256}
    CATALOGUE_FIELDS = dict(catalogueVersion=1, catalogueMaxMagnitude=11.0, catalogueSource="embedded",
                            catalogueBlankShare=0.2)

    def test_every_step_ran(self):
        for run in self.runs:
            self.assertEqual(run.returncode, 0, ok(run))

    def test_a_catalogue_net_exports_three_inputs_and_the_stacked_net_five(self):
        import onnxruntime as ort
        names = lambda stem: [i.name for i in ort.InferenceSession(os.path.join(self.out, stem + ".onnx"),
                                                                   providers=["CPUExecutionProvider"]).get_inputs()]
        self.assertEqual(names("strong"), ["image", "plane", "catalogue"])
        self.assertEqual(names("both_strong"), ["image", "plane", "catalogue", "context", "context_plane"])
        self.assertTrue(self.info("strong")["catalogue"])

    def test_a_stem_at_zero_is_reported_as_unverified(self):
        info = self.info("zero")
        self.assertEqual(info["catalogue_effect_max_abs"], 0.0)
        self.assertFalse(info["catalogue_verified"], "planes that change nothing prove nothing about the graph")
        self.assertIn("THE CATALOGUE PATH IS NOT VERIFIED", self.runs[-3].stderr)

    def test_a_drawn_stem_exports_a_graph_that_reads_its_planes(self):
        import onnxruntime as ort
        info = self.info("strong")
        self.assertLess(info["parity_max_abs"], 1e-4)
        self.assertGreater(info["catalogue_effect_max_abs"], info["catalogue_effect_min"])
        self.assertGreater(info["catalogue_zero_gap_max_abs"], info["catalogue_effect_min"])
        self.assertTrue(info["catalogue_verified"])
        self.assertNotIn("NOT VERIFIED", self.runs[-2].stderr)
        # Independently of the exporter's own report: the graph fed zero planes differs from torch with the planes.
        model, _ = S.load_model(self.cache, "strong.pt", "cpu")
        mm, meta = S.open_cache(self.cache)
        sig, has = S.open_sigma(self.cache, meta)
        cats = S.open_catalogue(self.cache, meta)
        i = next(c for c in range(meta["cells"]) if has[c, 1] and float(np.asarray(cats[c, 0, 0]).max()) > 0)
        feeds = (np.asarray(mm[[i], 1], dtype=np.float32), np.asarray(sig[[i], 1], dtype=np.float32)[:, None],
                 np.asarray(cats[[i], 0], dtype=np.float32))
        with torch.no_grad():
            ref = model(*(torch.from_numpy(f) for f in feeds)).numpy()
        sess = ort.InferenceSession(os.path.join(self.out, "strong.onnx"), providers=["CPUExecutionProvider"])
        names = ["image", "plane", "catalogue"]
        got = sess.run(None, dict(zip(names, feeds)))[0]
        zeros = sess.run(None, dict(zip(names, (feeds[0], feeds[1], np.zeros_like(feeds[2])))))[0]
        self.assertLess(float(np.abs(got - ref).max()), 1e-4)
        self.assertGreater(float(np.abs(zeros - ref).max()), 1e-4)

    def test_the_stacked_net_verifies_both_its_planes_and_its_context(self):
        info = self.info("both_strong")
        self.assertTrue(info["catalogue_verified"] and info["context_verified"], info)
        self.assertEqual((info["context_px"], info["context_down"]), (1024, 4))

    def test_a_catalogue_nets_contract_is_the_formats(self):
        self.assertEqual(self.contract("strong"),
                         self.expected("strong", self.PLAIN_INPUTS + [self.CATALOGUE_INPUT], **self.CATALOGUE_FIELDS))
        context = [{"name": "context", "role": "context", "channels": 3, "height": 256, "width": 256},
                   {"name": "context_plane", "role": "contextPlane", "channels": 1, "height": 256, "width": 256,
                    "scale": 67.45}]
        self.assertEqual(self.contract("both_strong"),
                         self.expected("both_strong", self.PLAIN_INPUTS + [self.CATALOGUE_INPUT] + context,
                                       contextPx=1024, contextDown=4, **self.CATALOGUE_FIELDS))

    def test_a_plain_nets_contract_is_the_one_it_always_was(self):
        self.assertEqual(self.contract("plain"), self.expected("plain", self.PLAIN_INPUTS))


if __name__ == "__main__":
    unittest.main()
