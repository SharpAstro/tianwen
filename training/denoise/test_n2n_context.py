"""R15's context branch in n2n_smoke.py and n2n_export.py (docs/plans/star-remover-training.md, "R15: a wider view
(2026-12-10)", #2702): the format's geometry, --prepare packing each draw's context and its plane, the net (a second
encoder joined at the bottleneck by a 1 x 1 conv at zero, so at step 0 it is the plain net to the bit), --init-from a plain
net's file, the loader and the views and grey share taken by the tile and its context alike, the trainer itself on the
CPU, and the ONNX export with its contract.

    cd training/denoise && python test_n2n_context.py

Needs torch (CPU is enough); the export tests need onnx and onnxruntime too.
"""
import argparse
import json
import math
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
SIDE = 1024 // 4
# R14's shape, narrowed: four levels down to a 16 x 16 bottleneck, as the context branch joins it.
NET = ("--base", "8", "--levels", "4", "--max-ch", "32")


def build_export(root, sessions=COLOUR, mono=(), draws=2, context=True, drop=None, stated=True, ctx_planes=True, seed=11):
    """One cell a session: a master and `draws` draws, every tile with its plane. With `context` each draw has its context
    and the context's plane beside it and its manifest row states the window (not with `stated` False); `drop` names one
    draw left without its context. The draws are listed in reverse, so the manifest's order is not the sorted order the
    cache packs them in. Four colour sessions (and the first mono one) train, the rest are held out."""
    rng = np.random.default_rng(seed)
    rows = []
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
                   "ContextPx": None, "ContextDown": None}
            if frame != "master" and context:
                if rel != drop:
                    (rng.random((channels, SIDE, SIDE)) * 0.3).astype("<f2").tofile(os.path.join(root, S.context_path_for(rel)))
                    if ctx_planes:
                        (0.5 + rng.random((SIDE, SIDE))).astype("<f2").tofile(
                            os.path.join(root, S.context_sigma_path_for(rel)))
                if stated:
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


def namespace(**over):
    base = dict(init_from="r14_s0.pt", base=8, upsample=True)
    base.update(over)
    return argparse.Namespace(**base)


def plain_net(seed=0):
    torch.manual_seed(seed)
    return S.build_model(8, True, 1, 4, 32)


def context_net(seed=0, window=(1024, 4)):
    torch.manual_seed(seed)
    return S.build_model(8, True, 1, 4, 32, context=window)


def inputs(rows=2, seed=1):
    rng = np.random.default_rng(seed)
    x = torch.from_numpy(rng.random((rows, 3, S.TILE, S.TILE)).astype(np.float32))
    plane = (0.5 + rng.random((rows, S.TILE, S.TILE))).astype(np.float32)
    ctx = torch.from_numpy(rng.random((rows, 3, SIDE, SIDE)).astype(np.float32))
    ctx_plane = (0.5 + rng.random((rows, SIDE, SIDE))).astype(np.float32)
    return x, plane, ctx, ctx_plane


def same(a, b):
    return a.keys() == b.keys() and all(torch.equal(a[k], b[k]) for k in a)


class Geometry(unittest.TestCase):
    """The format's rule (context_cut, context_offsets) against the rule written out pixel by pixel."""

    @staticmethod
    def by_the_rule(frame, x0, y0, tile, px, down):
        c, h, w = frame.shape
        side = px // down
        by0 = math.floor((y0 + tile / 2 - px / 2) / down)
        bx0 = math.floor((x0 + tile / 2 - px / 2) / down)
        out = np.zeros((c, side, side), dtype=np.float64)
        for i in range(side):
            for j in range(side):
                acc = np.zeros(c)
                for a in range(down):
                    for b in range(down):
                        y = min(max(down * (by0 + i) + a, 0), h - 1)
                        x = min(max(down * (bx0 + j) + b, 0), w - 1)
                        acc += frame[:, y, x]
                out[:, i, j] = acc / down ** 2
        return out

    def test_the_cut_is_the_rule_written_out_on_and_off_the_frame(self):
        rng = np.random.default_rng(2)
        frame = rng.random((3, 40, 52)).astype(np.float32)
        # An interior tile, tiles off every edge, and x0 / y0 that are not multiples of the block (the floor then reaches
        # toward minus infinity on the left and top).
        for x0, y0 in ((20, 12), (0, 0), (2, 6), (-5, 30), (45, -3), (37, 31)):
            got = S.context_cut(frame, x0, y0, tile=8, px=32, down=4)
            np.testing.assert_allclose(got, self.by_the_rule(frame, x0, y0, 8, 32, 4), rtol=1e-6, atol=1e-7,
                                       err_msg=f"tile at ({x0}, {y0})")

    def test_the_tile_sits_in_context_pixels_96_to_159(self):
        rng = np.random.default_rng(3)
        frame = rng.random((3, 1400, 1500)).astype(np.float32)
        x0, y0 = 600, 512
        ctx = S.context_cut(frame, x0, y0)
        tile = frame[:, y0:y0 + S.TILE, x0:x0 + S.TILE]
        blocks = tile.reshape(3, 64, 4, 64, 4).mean(axis=(2, 4))
        np.testing.assert_allclose(ctx[:, 96:160, 96:160], blocks, rtol=1e-6)
        offsets = S.context_offsets(y0)
        np.testing.assert_array_equal(offsets[96:160], np.arange(64) * 4 - 126.5)
        self.assertEqual(offsets[0], -510.5)
        self.assertEqual(offsets[-1], 509.5)

    def test_beyond_the_frame_a_pixel_takes_the_nearest_ones(self):
        frame = np.arange(2 * 300 * 300, dtype=np.float32).reshape(2, 300, 300)
        ctx = S.context_cut(frame, 0, 0)
        np.testing.assert_array_equal(ctx[:, 0, 0], frame[:, 0, 0], "the window's corner is the frame's corner pixel")
        np.testing.assert_array_equal(ctx[:, -1, -1], frame[:, -1, -1])

    def test_an_offset_is_a_context_rows_centre_from_the_tiles_centre_pixel(self):
        for y0 in (0, 6, 255, -9):
            by0 = math.floor((y0 + 128 - 512) / 4)
            want = [4 * (by0 + i) + 1.5 - (y0 + 128) for i in range(256)]
            np.testing.assert_array_equal(S.context_offsets(y0), want)
            # the context row holding the tile's centre pixel is within 2 px of it
            self.assertLessEqual(float(np.min(np.abs(S.context_offsets(y0)))), 2.0)


class FileRules(unittest.TestCase):
    def test_a_draws_context_and_its_plane_are_named_from_the_draw(self):
        self.assertEqual(S.context_path_for("tiles/s/x0_y0_deg000.f16"), "tiles/s/x0_y0_deg000.ctx.f16")
        self.assertEqual(S.context_sigma_path_for("tiles/s/x0_y0_deg000.f16"), "tiles/s/x0_y0_deg000.ctx.sigma.f16")
        with self.assertRaises(ValueError):
            S.context_path_for("tiles/s/x0_y0_deg000.png")


class Prepare(unittest.TestCase):
    """--prepare on an export with contexts (four colour sessions, one mono session held as three channels), on one without
    (the cache it always was), and on three exports a cache must refuse."""

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        made = {}
        for name, kw in (("ctx", dict(mono=MONO)), ("plain", dict(context=False)),
                         ("half", dict(drop=f"tiles/{COLOUR[2].replace('|', '_')}/x0_y0_deg001.f16")),
                         ("unstated", dict(stated=False)), ("noplanes", dict(ctx_planes=False))):
            root = os.path.join(cls.tmp.name, name, "export")
            os.makedirs(root)
            build_export(root, **kw)
            made[name] = (root, os.path.join(cls.tmp.name, name, "cache"))
        cls.made = made
        cls.runs = {name: prepare(root, cache, *(["--mono-as-rgb"] if name == "ctx" else []))
                    for name, (root, cache) in made.items()}

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def test_contexts_pack_in_the_caches_cell_and_draw_order(self):
        run = self.runs["ctx"]
        self.assertEqual(run.returncode, 0, run.stdout[-2000:] + run.stderr[-2000:])
        root, cache = self.made["ctx"]
        meta = read_meta(cache)
        self.assertEqual((meta["context_px"], meta["context_down"], meta["context_draws"]), (1024, 4, 2))
        self.assertIn("contexts: 14 draws' 1024 px windows 4 times down (256 px)", run.stdout)
        with warnings.catch_warnings():
            warnings.simplefilter("ignore", ResourceWarning)
            contexts, planes = S.open_context(cache, meta)
            tiles = S.open_tiles(cache, meta)
        self.assertEqual(contexts.shape, (7, 2, 3, SIDE, SIDE))
        self.assertEqual(planes.shape, (7, 2, SIDE, SIDE))
        for i, (session, _, _) in enumerate(meta["keys"]):
            slug = session.replace("|", "_")
            mono = session in MONO
            for d in range(2):
                rel = f"tiles/{slug}/x0_y0_deg{d:03d}.f16"
                ctx = np.fromfile(os.path.join(root, S.context_path_for(rel)), dtype="<f2").reshape(-1, SIDE, SIDE)
                plane = np.fromfile(os.path.join(root, S.context_sigma_path_for(rel)), dtype="<f2").reshape(SIDE, SIDE)
                tile = np.fromfile(os.path.join(root, rel), dtype="<f2").reshape(-1, S.TILE, S.TILE)
                np.testing.assert_array_equal(contexts[i, d], np.repeat(ctx, 3, axis=0) if mono else ctx,
                                              f"{session} draw {d}: its own context, in all three channels if mono")
                np.testing.assert_array_equal(planes[i, d], S.mono_plane_as_rgb(plane) if mono else plane,
                                              f"{session} draw {d}: its plane, a root of three lower if mono")
                np.testing.assert_array_equal(tiles[i, d + 1, :1], tile[:1], "context index d is sub slot d + 1")
        del contexts, planes, tiles

    def test_an_export_without_contexts_makes_the_cache_it_always_made(self):
        run = self.runs["plain"]
        self.assertEqual(run.returncode, 0, run.stdout[-2000:] + run.stderr[-2000:])
        _, cache = self.made["plain"]
        meta = read_meta(cache)
        self.assertFalse({"context_px", "context_down", "context_draws"} & set(meta))
        self.assertFalse(os.path.exists(os.path.join(cache, S.CONTEXT_FILE)))
        self.assertFalse(os.path.exists(os.path.join(cache, S.CONTEXT_SIGMA_FILE)))
        self.assertEqual(S.open_context(cache, meta), (None, None))
        self.assertIn("contexts: NONE", run.stdout)

    def test_a_draw_without_its_context_stops_the_prepare_before_a_byte_is_written(self):
        run = self.runs["half"]
        self.assertNotEqual(run.returncode, 0)
        self.assertIn("x0_y0_deg001.ctx.f16 is missing while other draws carry their context", run.stderr)
        self.assertIn(S.CONTEXT_EXPORT, run.stderr)
        self.assertFalse(os.path.exists(os.path.join(self.made["half"][1], "tiles.f16")))

    def test_a_context_its_manifest_row_does_not_state_is_refused(self):
        run = self.runs["unstated"]
        self.assertNotEqual(run.returncode, 0)
        self.assertIn("states no ContextPx and ContextDown", run.stderr)

    def test_a_context_without_its_plane_beside_a_draw_with_one_is_refused(self):
        run = self.runs["noplanes"]
        self.assertNotEqual(run.returncode, 0)
        self.assertIn("ctx.sigma.f16 is missing beside a draw that has its plane", run.stderr)


class Net(unittest.TestCase):
    def test_at_step_0_the_context_net_is_the_plain_net_to_the_bit(self):
        plain = plain_net(seed=0)
        net = context_net(seed=7)           # another seed: every plain weight then comes from the file
        self.assertTrue(S.init_weights(net, {"model": plain.state_dict(), "base": 8, "upsample": True}, namespace()))
        x, plane, ctx, ctx_plane = inputs()
        with torch.no_grad():
            want = plain(S.with_plane(x, plane))
            got = S.net_forward(net, x, plane, ctx, ctx_plane)
            other = S.net_forward(net, x, plane, ctx.flip(-1) * 3.0, ctx_plane[:, ::-1] * 0.1)
        self.assertTrue(torch.equal(got, want), f"max |diff| {float((got - want).abs().max())}")
        self.assertTrue(torch.equal(other, want), "whatever the context, the join at zero adds nothing")

    def test_a_seed_draws_the_plain_weights_as_a_plain_build_does(self):
        plain, net = plain_net(seed=4), context_net(seed=4)
        branch = {k for k in net.state_dict() if k.startswith(S.CONTEXT_PREFIX)}
        self.assertTrue(branch)
        self.assertEqual(set(net.state_dict()) - branch, set(plain.state_dict()))
        self.assertTrue(all(torch.equal(v, net.state_dict()[k]) for k, v in plain.state_dict().items()))

    def test_init_from_a_plain_file_loads_every_plain_weight_and_leaves_the_branch_fresh(self):
        plain = plain_net(seed=1)
        net = context_net(seed=2)
        before = {k: v.clone() for k, v in net.state_dict().items() if k.startswith(S.CONTEXT_PREFIX)}
        S.init_weights(net, {"model": plain.state_dict(), "base": 8, "upsample": True}, namespace())
        after = net.state_dict()
        for k, v in plain.state_dict().items():
            self.assertTrue(torch.equal(after[k], v), k)
        for k, v in before.items():
            self.assertTrue(torch.equal(after[k], v), f"{k}: the branch keeps the weights it was built with")
        self.assertTrue(torch.count_nonzero(net.ctx.proj.weight) == 0 and torch.count_nonzero(net.ctx.proj.bias) == 0)
        self.assertGreater(float(net.ctx.enc[0][0].weight.detach().abs().sum()), 0.0, "the encoder is drawn, not zero")

    def test_a_context_file_initialises_a_context_net_whole(self):
        source, net = context_net(seed=1), context_net(seed=2)
        with torch.no_grad():
            source.ctx.proj.weight.add_(0.5)
        saved = {"model": source.state_dict(), "base": 8, "upsample": True, "context": True, "context_px": 1024,
                 "context_down": 4}
        self.assertFalse(S.init_weights(net, saved, namespace()))
        self.assertTrue(same(net.state_dict(), source.state_dict()))

    def test_files_that_do_not_fit_are_refused(self):
        plain, net = plain_net(), context_net()
        saved = {"model": net.state_dict(), "base": 8, "upsample": True, "context": True, "context_px": 1024,
                 "context_down": 4}
        with self.assertRaises(SystemExit) as refused:
            S.init_weights(plain, saved, namespace())
        self.assertIn("does not fit", str(refused.exception), "a plain net takes no branch")
        with self.assertRaises(SystemExit) as window:
            S.init_weights(context_net(), dict(saved, context_px=768, context_down=3), namespace())
        self.assertIn("768 px window", str(window.exception))
        short = {k: v for k, v in plain.state_dict().items() if not k.startswith("e1.")}
        with self.assertRaises(SystemExit) as missing:
            S.init_weights(context_net(), {"model": short, "base": 8, "upsample": True}, namespace())
        self.assertIn("e1.", str(missing.exception), "a plain weight the file lacks is named")

    def test_the_join_feeds_each_bottleneck_cell_the_context_cell_it_lies_in(self):
        net = context_net()
        branch = net.ctx
        self.assertEqual((branch.k, branch.c0, branch.grid), (4, 6, 16))
        branch.enc = torch.nn.Identity()       # the encoder's own 16 x 16 features stand in for its input here
        with torch.no_grad():
            branch.proj.weight.zero_()
            branch.proj.weight[0, 0, 0, 0] = 1.0
            f = torch.arange(16 * 16, dtype=torch.float32).reshape(1, 1, 16, 16).expand(1, branch.proj.in_channels, 16, 16)
            out = branch(f.contiguous())[0, 0]
        for r in range(16):
            for c in range(16):
                self.assertEqual(float(out[r, c]), float(f[0, 0, 6 + r // 4, 6 + c // 4]), (r, c))

    def test_a_fresh_branch_sees_its_input(self):
        # At PyTorch's default initialisation the encoder's dozen convolutions in a row leave two contexts' features 5e-5
        # apart, all bias; the branch is drawn at He's so a short run does not spend its steps finding the input.
        enc = context_net().ctx.enc
        rng = np.random.default_rng(8)
        a, b = (torch.from_numpy((0.25 + 0.05 * rng.standard_normal((1, 4, SIDE, SIDE))).astype(np.float32)) for _ in "ab")
        with torch.no_grad():
            fa, fb = enc(a), enc(b)
        self.assertGreater(float((fa - fb).pow(2).mean().sqrt() / fa.pow(2).mean().sqrt()), 1e-2)
        biases = [m.bias for m in enc.modules() if isinstance(m, torch.nn.Conv2d)]
        self.assertTrue(all(int(torch.count_nonzero(b)) == 0 for b in biases), "the encoder's biases start at zero")

    def test_the_branch_is_live_after_one_step(self):
        net = context_net()
        x, plane, ctx, ctx_plane = inputs()
        opt = torch.optim.Adam(net.parameters(), 1e-3)
        loss = (S.net_forward(net, x, plane, ctx, ctx_plane) - x * 0.5).square().mean()
        loss.backward()
        opt.step()
        with torch.no_grad():
            a = S.net_forward(net, x, plane, ctx, ctx_plane)
            b = S.net_forward(net, x, plane, ctx * 0.5, ctx_plane)
        self.assertGreater(float((a - b).abs().max()), 0.0, "once the join has moved, the context changes the output")

    def test_a_net_the_branch_cannot_join_is_refused(self):
        with self.assertRaises(ValueError):
            S.build_model(8, True, 0, 4, 32, context=(1024, 4))
        with self.assertRaises(ValueError):
            S.build_model(8, True, 1, 4, 32, context=(768, 3))


class Batches(unittest.TestCase):
    def test_a_rows_context_is_its_draws_and_an_extra_rows_its_own(self):
        rng = np.random.default_rng(5)
        contexts = rng.random((6, 2, 3, 4, 4)).astype(np.float16)
        planes = rng.random((6, 2, 4, 4)).astype(np.float16)
        idx, a = np.array([0, 5, 2, 3]), np.array([1, 2, 2, 1])
        rows, rplanes = S.context_rows(contexts, planes, idx, a)
        np.testing.assert_array_equal(rows, contexts[idx, a - 1])
        np.testing.assert_array_equal(rplanes, planes[idx, a - 1])
        extra = S.ExtraCache("x", None, {"train_cells": 3, "draws": 1, "cells": 4},
                             context=rng.random((4, 1, 3, 4, 4)).astype(np.float16),
                             context_sigma=rng.random((4, 1, 4, 4)).astype(np.float16))
        fe, ie, ae = np.array([True, False, True, False]), np.array([3, 0, 1, 0]), np.array([1, 1, 1, 1])
        rows, rplanes = S.context_rows(contexts, planes, idx, a, extra, (fe, ie, ae))
        np.testing.assert_array_equal(rows[fe], extra.context[ie[fe], 0])
        np.testing.assert_array_equal(rows[~fe], contexts[idx[~fe], a[~fe] - 1])
        np.testing.assert_array_equal(rplanes[fe], extra.context_sigma[ie[fe], 0])

    def test_views_and_the_grey_share_take_the_context_with_its_tile(self):
        # A context that IS its tile comes out as its tile does, view for view and grey row for grey row.
        rng = np.random.default_rng(6)
        x = torch.from_numpy(rng.random((6, 3, 8, 8)).astype(np.float32))
        y = torch.from_numpy(rng.random((6, 3, 8, 8)).astype(np.float32))
        plane = (0.5 + rng.random((6, 8, 8))).astype(np.float16)
        views = (np.array([0, 1, 0, 1, 1, 0]), np.array([0, 1, 2, 3, 0, 3]))
        grey = np.array([True, False, True, False, False, True])
        gx, gy, gplane, cond, keep, gctx, gctx_cond = S.augment_rows(x, y, plane, None, x.clone(), plane.copy(), views, grey)
        self.assertIsNone(keep)
        self.assertTrue(torch.equal(gctx, gx))
        np.testing.assert_array_equal(gctx_cond, cond)
        np.testing.assert_array_equal(gplane, S.apply_views(plane, views), "the stored plane is turned and never lowered")
        self.assertTrue(torch.allclose(gx[0, 1], S.apply_views(x, views)[0].mean(dim=0)), "a marked row is grey")
        np.testing.assert_allclose(cond[0], gplane[0].astype(np.float32) / np.sqrt(3.0), rtol=1e-6)
        self.assertFalse(torch.equal(gx[1], x[1]), "row 1 is mirrored and turned")

    def test_the_views_alone_turn_the_context_as_the_tile(self):
        rng = np.random.default_rng(7)
        x = torch.from_numpy(rng.random((4, 3, 8, 8)).astype(np.float32))
        views = (np.array([1, 0, 1, 0]), np.array([1, 2, 3, 0]))
        _, _, _, _, _, ctx, ctx_cond = S.augment_rows(x, x, None, None, x.clone(), x[:, 0].numpy().copy(), views)
        self.assertTrue(torch.equal(ctx, S.apply_views(x, views)))
        np.testing.assert_array_equal(ctx_cond, S.apply_views(x[:, 0].numpy(), views))

    def test_nothing_asked_hands_every_array_back(self):
        x, plane, ctx, ctx_plane = inputs(rows=1)
        out = S.augment_rows(x, x, plane, None, ctx, ctx_plane)
        self.assertIs(out[0], x)
        self.assertIs(out[3], plane)
        self.assertIs(out[5], ctx)
        self.assertIs(out[6], ctx_plane)


class Fingerprint(unittest.TestCase):
    def test_off_leaves_it_as_it_was_and_on_records_the_window(self):
        meta = {"cells": 4, "train_cells": 3, "context_px": 1024, "context_down": 4}
        base = dict(schedule="plateau", steps=10)
        off = S.resume_fingerprint(argparse.Namespace(**base, context=False), meta)
        self.assertEqual(off, S.resume_fingerprint(argparse.Namespace(**base), meta), "an earlier checkpoint still resumes")
        self.assertNotIn("context", off)
        on = S.resume_fingerprint(argparse.Namespace(**base, context=True), meta)
        self.assertEqual((on["context"], on["context_px"], on["context_down"]), (True, 1024, 4))

    def test_context_lr_joins_the_fingerprint_only_when_set(self):
        meta = {"cells": 4, "train_cells": 3}
        base = dict(schedule="plateau", steps=10)
        unset = S.resume_fingerprint(argparse.Namespace(**base, context_lr=None), meta)
        self.assertEqual(unset, S.resume_fingerprint(argparse.Namespace(**base), meta), "an earlier checkpoint still resumes")
        self.assertNotIn("context_lr", unset)
        on = S.resume_fingerprint(argparse.Namespace(**base, context_lr=1e-3), meta)
        self.assertEqual(on["context_lr"], 1e-3)
        self.assertNotEqual(on, unset)


class Trainer(unittest.TestCase):
    """The trainer itself on the CPU: a cache with contexts, one without, and two extra caches (with and without)."""

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        cls.caches = {}
        extra = [f"synthetic-cluster|x|e{n:04d}|measured" for n in range(1, 6)]
        for name, kw in (("ctx", {}), ("plain", dict(context=False)), ("extra", dict(sessions=extra, draws=1, seed=3)),
                         ("extra_plain", dict(sessions=extra, draws=1, context=False, seed=3))):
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

    def test_a_cache_without_contexts_is_refused_naming_the_export_option(self):
        done = train(self.caches["plain"], "refused.pt", 2, "--context")
        self.assertNotEqual(done.returncode, 0)
        self.assertIn("dataset degrade --context-px", done.stderr)
        self.assertIn("holds none", done.stderr)

    def test_without_cond_map_or_with_the_gate_it_is_refused(self):
        done = subprocess.run([sys.executable, os.path.join(HERE, "n2n_smoke.py"), "--train", "--cache", self.caches["ctx"],
                               "--synthetic", "--context", "--steps", "1"], capture_output=True, text=True, cwd=HERE, env=ENV)
        self.assertNotEqual(done.returncode, 0)
        self.assertIn("it needs --cond-map", done.stderr)
        done = train(self.caches["ctx"], "gated.pt", 1, "--context", "--gate-every", "5")
        self.assertIn("--gate-every 0", done.stderr)

    def test_it_trains_and_saves_a_context_net_the_loader_builds(self):
        done = train(self.caches["ctx"], "ctx.pt", 4, "--context", "--dihedral", "--grey-share", "0.5")
        self.assertEqual(done.returncode, 0, done.stdout[-3000:] + done.stderr[-3000:])
        self.assertIn("context ON (--context, R15)", done.stdout)
        self.assertEqual(len([line for line in done.stdout.splitlines() if "held-out as mono" in line]), 2,
                         "the held-out cells are scored with their contexts, as colour and as mono")
        saved = self.saved(self.caches["ctx"], "ctx.pt")
        self.assertEqual((saved["context"], saved["context_px"], saved["context_down"]), (True, 1024, 4))
        self.assertTrue(any(k.startswith(S.CONTEXT_PREFIX) for k in saved["model"]))
        self.assertGreater(int(torch.count_nonzero(saved["model"]["ctx.proj.weight"])), 0, "the join has trained")
        model, planes = S.load_model(self.caches["ctx"], "ctx.pt", "cpu")
        self.assertTrue(model.has_context)
        self.assertEqual((planes, model.context_px, model.context_down), (1, 1024, 4))

    def test_from_a_plain_file_the_context_run_takes_the_plain_runs_first_step(self):
        # Both from one plain file, one step on the same batch with views and the grey share: the context run's plain
        # weights come out of that step equal to the plain run's to the bit, so the batch, its augmentation and the net's
        # answer were the plain run's.
        cache = self.caches["ctx"]
        start = train(cache, "start.pt", 2)
        self.assertEqual(start.returncode, 0, start.stderr[-3000:])
        self.assertNotIn("context", self.saved(cache, "start.pt"), "a plain net's file is the one it always was")
        aug = ("--dihedral", "--grey-share", "0.5", "--init-from", os.path.join(cache, "start.pt"))
        plain = train(cache, "next_plain.pt", 1, *aug)
        ctx = train(cache, "next_ctx.pt", 1, "--context", *aug)
        self.assertEqual(plain.returncode, 0, plain.stderr[-3000:])
        self.assertEqual(ctx.returncode, 0, ctx.stderr[-3000:])
        self.assertIn("the context branch begins fresh", ctx.stdout)
        p, c = self.saved(cache, "next_plain.pt")["model"], self.saved(cache, "next_ctx.pt")["model"]
        self.assertTrue(same(p, {k: v for k, v in c.items() if not k.startswith(S.CONTEXT_PREFIX)}))
        losses = [re.findall(r"step +1/1 +loss ([0-9.]+)", run.stdout) for run in (plain, ctx)]
        self.assertEqual(len(losses[0]), 1)
        self.assertEqual(losses[0], losses[1], "the first step's loss is the plain run's")

    def test_an_extra_cache_joins_only_with_its_own_contexts(self):
        refused = train(self.caches["ctx"], "x_refused.pt", 1, "--context", "--extra-cache", self.caches["extra_plain"])
        self.assertNotEqual(refused.returncode, 0)
        self.assertIn("--context needs its draws' contexts", refused.stderr)
        done = train(self.caches["ctx"], "x_ctx.pt", 4, "--context", "--extra-cache", self.caches["extra"])
        self.assertEqual(done.returncode, 0, done.stdout[-3000:] + done.stderr[-3000:])
        self.assertIn("held-out main", done.stdout, "both caches' held-out cells are scored with their contexts")

    def test_the_context_branch_trains_at_its_own_rate_with_context_lr(self):
        # The cheap test of 2026-12-11 (#2702): a branch joined at zero barely grew at a fine-tune's 5e-5. With --context-lr
        # the branch (ctx.) sits in a group of its own; every parameter is in exactly one group.
        net = context_net()
        groups = S.optimizer_groups(net, 5e-5, 1e-3)
        self.assertEqual(len(groups), 2)
        ctx_ids = {id(p) for p in net.ctx.parameters()}
        self.assertEqual({id(p) for p in groups[1]["params"]}, ctx_ids)
        self.assertEqual(groups[1]["lr"], 1e-3)
        self.assertNotIn("lr", groups[0], "the trunk takes the optimiser's own rate")
        trunk_ids = {id(p) for p in groups[0]["params"]}
        self.assertFalse(trunk_ids & ctx_ids)
        self.assertEqual(trunk_ids | ctx_ids, {id(p) for p in net.parameters()})
        self.assertEqual(len(S.optimizer_groups(net, 5e-5)), 1, "without --context-lr: one group, as before")
        with self.assertRaises(SystemExit):
            S.optimizer_groups(plain_net(), 5e-5, 1e-3)
        done = train(self.caches["ctx"], "x_ctx_lr.pt", 4, "--context", "--context-lr", "1e-3")
        self.assertEqual(done.returncode, 0, done.stdout[-3000:] + done.stderr[-3000:])
        self.assertIn("context branch at its own rate: 1.00e-03", done.stdout)
        refused = train(self.caches["ctx"], "x_plain_lr.pt", 1, "--context-lr", "1e-3")
        self.assertNotEqual(refused.returncode, 0)
        self.assertIn("--context-lr is the context branch's rate", refused.stderr + refused.stdout)


class ContextLrGroups(unittest.TestCase):
    """The two-group optimiser: a zero is refused, the plateau halving and the cosine schedule act on each group."""

    def test_a_zero_or_negative_rate_is_refused_not_ignored(self):
        for bad in (0.0, -1e-3):
            with self.assertRaises(SystemExit) as cm:
                S.optimizer_groups(context_net(), 5e-5, bad)
            self.assertIn("is not a rate", str(cm.exception))

    def test_the_plateau_halving_halves_each_groups_own_rate(self):
        net = context_net()
        opt = torch.optim.Adam(S.optimizer_groups(net, 5e-5, 1e-3), 5e-5)
        S.halve_group_rates(opt)
        self.assertEqual([g["lr"] for g in opt.param_groups], [2.5e-5, 5e-4])
        self.assertIn("context 5.00e-04", S.rates_text(opt))
        self.assertNotIn("context", S.rates_text(torch.optim.Adam(S.optimizer_groups(net, 5e-5), 5e-5)))

    def test_cosine_scales_each_group_from_its_own_rate(self):
        net = context_net()
        opt = torch.optim.Adam(S.optimizer_groups(net, 5e-5, 1e-3), 5e-5)
        sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=10)
        for _ in range(7):
            opt.step()
            sched.step()
            trunk, branch = (g["lr"] for g in opt.param_groups)
            self.assertAlmostEqual(branch / trunk, 20.0, places=6, msg="the 20x ratio holds through the schedule")
        self.assertLess(branch, 1e-3)


class Export(unittest.TestCase):
    """n2n_export.py on a context net and on a plain net trained on the same cache: the four inputs and their contract,
    parity against torch with contexts, and the plain net's contract as it always was."""

    JOIN_GAIN = 30000.0

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        root = os.path.join(cls.tmp.name, "export")
        os.makedirs(root)
        build_export(root)
        cls.cache = os.path.join(cls.tmp.name, "cache")
        cls.out = os.path.join(cls.tmp.name, "onnx")
        os.makedirs(cls.out)
        runs = [prepare(root, cls.cache)]
        runs += [train(cls.cache, "plain.pt", 2), train(cls.cache, "ctx.pt", 2, "--context")]
        # A net trained two steps has a join so weak that its context moves the output by ~1e-7, which no parity can see.
        # strong.pt is the same net with the join scaled up (as erf_probe.scale_join does), so the context matters.
        weak = torch.load(os.path.join(cls.cache, "ctx.pt"), map_location="cpu", weights_only=False)
        weak["model"]["ctx.proj.weight"] = weak["model"]["ctx.proj.weight"] * cls.JOIN_GAIN
        torch.save(weak, os.path.join(cls.cache, "strong.pt"))
        for name in ("plain.pt", "ctx.pt", "strong.pt"):
            runs.append(subprocess.run([sys.executable, os.path.join(HERE, "n2n_export.py"), "--cache", cls.cache, "--ckpt",
                                        name, "--eval", cls.cache, "--out", cls.out, "--tiles", "3"],
                                       capture_output=True, text=True, cwd=HERE, env=ENV))
        cls.runs = runs

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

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

    def test_every_step_ran(self):
        for run in self.runs:
            self.assertEqual(run.returncode, 0, run.stdout[-3000:] + run.stderr[-3000:])

    def info(self, stem):
        with open(os.path.join(self.out, stem + "_export.json"), encoding="utf-8") as fh:
            return json.load(fh)

    def test_a_context_net_exports_four_inputs(self):
        import onnxruntime as ort
        sess = ort.InferenceSession(os.path.join(self.out, "ctx.onnx"), providers=["CPUExecutionProvider"])
        self.assertEqual([i.name for i in sess.get_inputs()], ["image", "plane", "context", "context_plane"])
        self.assertTrue(self.info("ctx")["context"])

    def test_a_weak_join_is_reported_as_unverified(self):
        info = self.info("ctx")
        self.assertLess(info["context_effect_max_abs"], info["context_effect_min"])
        self.assertFalse(info["context_verified"], "a join whose context changes nothing proves nothing about the graph")
        self.assertIn("NOT VERIFIED", self.runs[-2].stderr)

    def test_a_strong_join_exports_a_graph_that_reads_its_context(self):
        import onnxruntime as ort
        info = self.info("strong")
        self.assertLess(info["parity_max_abs"], 1e-4)
        self.assertGreater(info["context_effect_max_abs"], info["context_effect_min"])
        self.assertGreater(info["context_zero_gap_max_abs"], info["context_effect_min"])
        self.assertTrue(info["context_verified"])
        self.assertNotIn("NOT VERIFIED", self.runs[-1].stderr)
        # Independently of the exporter's own report: the graph fed a zero context differs from torch with the context.
        model, _ = S.load_model(self.cache, "strong.pt", "cpu")
        mm, meta = S.open_cache(self.cache)
        sig, has = S.open_sigma(self.cache, meta)
        contexts, context_planes = S.open_context(self.cache, meta)
        i = next(c for c in range(meta["cells"]) if has[c, 1])
        feeds = (np.asarray(mm[[i], 1], dtype=np.float32), np.asarray(sig[[i], 1], dtype=np.float32)[:, None],
                 np.asarray(contexts[[i], 0], dtype=np.float32), np.asarray(context_planes[[i], 0], dtype=np.float32)[:, None])
        with torch.no_grad():
            ref = model(*(torch.from_numpy(f) for f in feeds)).numpy()
        sess = ort.InferenceSession(os.path.join(self.out, "strong.onnx"), providers=["CPUExecutionProvider"])
        names = ["image", "plane", "context", "context_plane"]
        with_ctx = sess.run(None, dict(zip(names, feeds)))[0]
        zeros = sess.run(None, dict(zip(names, (feeds[0], feeds[1], np.zeros_like(feeds[2]), np.zeros_like(feeds[3])))))[0]
        self.assertLess(float(np.abs(with_ctx - ref).max()), 1e-4)
        self.assertGreater(float(np.abs(zeros - ref).max()), 1e-4)

    BLIND_EXPORT = (
        "import sys, torch.nn as nn\n"
        "import n2n_export as E\n"
        "real = E.export\n"
        "class Blind(nn.Module):\n"
        "    def __init__(self, mod):\n"
        "        super().__init__()\n"
        "        self.mod = mod\n"
        "    def forward(self, image, plane, context, context_plane):\n"
        "        return self.mod(image, plane, context * 0, context_plane * 0)\n"
        "E.export = lambda mod, *rest: real(Blind(mod).eval(), *rest)\n"
        "sys.argv = ['n2n_export.py'] + sys.argv[1:]\n"
        "raise SystemExit(E.main())\n")

    def test_a_blind_graph_from_a_strong_join_is_not_verified(self):
        # The strong join makes torch's context effect large, so the flag must come from the exported graph itself and
        # its parity: a graph that feeds its net zeros fails parity AND does not move when its context is zeroed.
        out = os.path.join(self.tmp.name, "blind")
        os.makedirs(out)
        run = subprocess.run([sys.executable, "-c", self.BLIND_EXPORT, "--cache", self.cache, "--ckpt", "strong.pt",
                              "--eval", self.cache, "--out", out, "--name", "blind.onnx", "--tiles", "3"],
                             capture_output=True, text=True, cwd=HERE, env=ENV)
        self.assertEqual(run.returncode, 0, run.stdout[-3000:] + run.stderr[-3000:])
        with open(os.path.join(out, "blind_export.json"), encoding="utf-8") as fh:
            info = json.load(fh)
        self.assertGreater(info["context_effect_max_abs"], info["context_effect_min"])
        self.assertGreater(info["parity_max_abs"], info["parity_bar"])
        self.assertLess(info["context_zero_gap_max_abs"], info["context_effect_min"])
        self.assertFalse(info["context_verified"])
        self.assertIn("NOT VERIFIED", run.stderr)

    def test_load_plain_model_refuses_a_context_checkpoint_by_name(self):
        with self.assertRaises(SystemExit) as raised:
            S.load_plain_model(self.cache, "ctx.pt", "cpu")
        self.assertIn("ctx.pt is a --context checkpoint", str(raised.exception))
        S.load_plain_model(self.cache, "plain.pt", "cpu")

    def test_only_the_scripts_that_handle_context_call_load_model_directly(self):
        # Every other script feeds (x, plane) by hand and must go through load_plain_model.
        allowed = {"n2n_smoke.py", "n2n_export.py", "n2n_operator_export.py", "test_n2n_context.py", "test_n2n_catalogue.py"}
        training = os.path.dirname(HERE)
        offenders = []
        for root, dirs, files in os.walk(training):
            dirs[:] = [d for d in dirs if d != "frozen"]
            for f in files:
                if f.endswith(".py") and f not in allowed:
                    with open(os.path.join(root, f), encoding="utf-8") as fh:
                        if "S.load_model(" in fh.read():
                            offenders.append(f)
        self.assertEqual(offenders, [])

    def test_denoise_net_refuses_a_context_checkpoint_by_name(self):
        with self.assertRaises(SystemExit) as raised:
            S.denoise_net(self.cache, "ctx.pt", np.zeros((1, 3, 256, 256), np.float32), "cpu",
                          planes=np.zeros((1, 256, 256), np.float32))
        self.assertIn("ctx.pt is a --context checkpoint", str(raised.exception))

    def test_a_context_nets_contract_is_the_formats(self):
        inputs = self.PLAIN_INPUTS + [
            {"name": "context", "role": "context", "channels": 3, "height": 256, "width": 256},
            {"name": "context_plane", "role": "contextPlane", "channels": 1, "height": 256, "width": 256, "scale": 67.45}]
        self.assertEqual(self.contract("ctx"), self.expected("ctx", inputs, contextPx=1024, contextDown=4))

    def test_a_plain_nets_contract_is_the_one_it_always_was(self):
        self.assertEqual(self.contract("plain"), self.expected("plain", self.PLAIN_INPUTS))
        self.assertIn(b'"scale": 67.45', self.contract("plain"))


if __name__ == "__main__":
    unittest.main()
