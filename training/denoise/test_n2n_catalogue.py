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


if __name__ == "__main__":
    unittest.main()
