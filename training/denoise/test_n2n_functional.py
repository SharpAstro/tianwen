"""The trainer from end to end, as a round of the star remover runs it: an export on disk, --prepare, a few steps on the CPU
through a round's own command line, a stop and a resume, the ONNX export, and one tile through it. What went in has to come
out, and each check here is also given the fault it is there for and has to see it.

    cd training/denoise && python -m unittest test_n2n_functional -v

The export is made up: every tile, noise plane and catalogue plane is its own random numbers, so no two can be mistaken for
each other. The checks name the export's files themselves and read nothing through the trainer's own helpers.
"""
import hashlib
import json
import os
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

import numpy as np
import torch

import n2n_smoke as S
from script_run import run_script
from test_pilot_progress import COUNT

HERE = os.path.dirname(os.path.abspath(__file__))
SMOKE, EXPORT = os.path.join(HERE, "n2n_smoke.py"), os.path.join(HERE, "n2n_export.py")
PX, DRAWS, SLOTS = 256, 2, 11
COLOUR, MONO = ["camera|rgb|s0001|none", "camera|rgb|s0002|none"], ["mono-camera|L|m0001|Luminance"]
TAUGHT = ["camera|rgb|t0001|none"]
LEFT_OUT = (COLOUR[1], 256, 0)
CELLS = {(s, x, 0) for s in COLOUR for x in (0, 256)} | {(MONO[0], 0, 0)}

# A round's training line (docs/plans/star-remover-training.md), its switches in its order with the ones it repeats; then
# what makes it a test: a small net and a few steps.
ROUND = ("--synthetic --loss l2 --upsample --cond-map --band-loss 3 --band-scales 2,4_4,8 --base 32 --schedule plateau "
         "--steps 480000 --val-every 500 --patience 24 --max-decays 4 --min-improve 0.001 --gate-every 0 --seed 0 "
         "--checkpoint-every 2000 --resume --levels 4 --max-ch 384 --base 48 --clip-grad 8 --schedule-on main "
         "--grey-share 0.33 --schedule cosine --steps 30000 --lr 5e-5 --ground-weight 3 --ground-sigma 5 "
         "--undershoot-weight 3e-5 --coarse-loss 3 --steps 6000")
CATALOGUE = "--catalogue --catalogue-blank 0.2 --catalogue-lr 1e-3"
SMALL = "--base 8 --max-ch 32 --batch 4 --log-every 1 --checkpoint-every 2"

# The teacher's mask leaves this out of cell 1 (rows, columns), and nothing out of cell 0. Not square and off the diagonal,
# so a mask read with its axes swapped, or against the other cell, leaves out other pixels. SPOT is in its middle, further
# from its edge than the loss's widest blur reaches (24 px).
HOLE, SPOT = (slice(24, 112), slice(96, 232)), (slice(60, 76), slice(156, 172))


def split(line):
    return [a.replace("2,4_4,8", "2,4 4,8") for a in line.split()]


def stem(cell, frame):
    return f"tiles/{cell[0].replace('|', '_')}/x{cell[1]}_y{cell[2]}_{frame}"


def read(root, name, *shape):
    return np.fromfile(os.path.join(root, name), "<f2").reshape(*shape, PX, PX)


def build_export(root, cells, draws, seed):
    """An export as `tianwen dataset degrade` writes one: a truth a cell, its draws with their noise planes and catalogue
    planes, and the manifest, which lists the draws backwards so that its order is not the order they are packed in."""
    rng, rows = np.random.default_rng(seed), []
    for cell in sorted(cells):
        channels = 1 if cell[0] in MONO else 3
        os.makedirs(os.path.join(root, os.path.dirname(stem(cell, ""))), exist_ok=True)
        scene = 0.05 + 0.2 * rng.random((channels, PX, PX))
        for frame in ["master"] + [f"deg{d:03d}" for d in reversed(range(draws))]:
            drawn, name = frame != "master", os.path.join(root, stem(cell, frame))
            tile = scene + rng.normal(0, 0.02, scene.shape) if drawn else scene.copy()
            if drawn:      # forty bright dots, for the terms that look for removed stars
                for y, x in rng.integers(20, PX - 20, (40, 2)):
                    tile[:, y - 1:y + 2, x - 1:x + 2] += 0.5
            tile.astype("<f2").tofile(name + ".f16")
            (0.5 + rng.random((PX, PX))).astype("<f2").tofile(name + ".sigma.f16")
            if drawn:
                rng.random((4, PX, PX)).astype("<f2").tofile(name + ".cat.f16")
            rows.append({"Tile": stem(cell, frame) + ".f16", "SessionId": cell[0], "Frame": frame, "CellX": cell[1],
                         "CellY": cell[2], "ContextPx": None, "ContextDown": None,
                         "CatalogueVersion": 1 if drawn else None, "CatalogueSolved": True if drawn else None})
    with open(os.path.join(root, "tiles-manifest.jsonl"), "w", encoding="utf-8") as fh:
        fh.writelines(json.dumps(r) + "\n" for r in rows)
    with open(os.path.join(root, "train.txt"), "w", encoding="utf-8") as fh:
        fh.writelines(s + "\n" for s in sorted({c[0] for c in cells}))
    with open(os.path.join(root, "left-out.tsv"), "w", encoding="utf-8") as fh:
        fh.write(f"{LEFT_OUT[1]}\t{LEFT_OUT[2]}\t{LEFT_OUT[0]}\n")


def cache_faults(root, cache, cells):
    """What is wrong with a cache against the export it was made from, a line for each: every cell and no other, and of each
    its truth, its draws in order, every noise plane and every draw's catalogue planes, to the bit."""
    with open(os.path.join(cache, "meta.json"), encoding="utf-8") as fh:
        meta = json.load(fh)
    keys, out = [tuple(k) for k in meta["keys"]], []
    if sorted(keys) != sorted(cells):
        return [f"cells {sorted(keys)}, not {sorted(cells)}"]
    draws = sorted({f[:-4].rsplit("_", 1)[1] for c in cells for f in os.listdir(os.path.join(root, os.path.dirname(stem(c, ""))))
                    if f.count(".") == 1 and "_deg" in f})
    tiles = np.fromfile(os.path.join(cache, "tiles.f16"), "<f2").reshape(len(keys), SLOTS, 3, PX, PX)
    planes = np.fromfile(os.path.join(cache, "sigma.f16"), "<f2").reshape(len(keys), SLOTS, PX, PX)
    catalogue = np.fromfile(os.path.join(cache, "catalogue.f16"), "<f2").reshape(len(keys), len(draws), 4, PX, PX)
    for i, cell in enumerate(keys):
        mono = cell[0] in MONO
        for slot in range(SLOTS):
            frame = (["master"] + draws)[slot] if slot <= len(draws) else None
            if frame is None:
                if tiles[i, slot].any() or planes[i, slot].any():
                    out.append(f"cell {i} slot {slot}: not empty")
                continue
            # A mono cell's one channel stands in all three, and its noise plane a root of three lower.
            want = read(root, stem(cell, frame) + ".f16", 1 if mono else 3)
            if not (tiles[i, slot] == want).all():
                out.append(f"cell {i} slot {slot}: not {frame}'s tile")
            plane = read(root, stem(cell, frame) + ".sigma.f16")
            if not (np.abs(planes[i, slot] - plane / np.sqrt(3)).max() < 1e-3 if mono else (planes[i, slot] == plane).all()):
                out.append(f"cell {i} slot {slot}: not {frame}'s noise plane")
            if slot and not (catalogue[i, slot - 1] == read(root, stem(cell, frame) + ".cat.f16", 4)).all():
                out.append(f"cell {i} slot {slot}: not {frame}'s catalogue planes")
    return out


def same(a, b):
    return a.keys() == b.keys() and all(torch.equal(a[k], b[k]) for k in a)


class Functional(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        cls.addClassCleanup(cls.tmp.cleanup)
        cls.root, cls.cache = cls.at("main"), cls.at("cache")
        build_export(cls.root, CELLS, DRAWS, seed=1)
        cls.script(SMOKE, "--prepare", "--mono-as-rgb", "--root", cls.root, "--cache", cls.cache, "--train-from-list",
                   os.path.join(cls.root, "train.txt"), "--val-sessions", "0", "--cells-per-session", "40", "--exclude-cells",
                   os.path.join(cls.root, "left-out.tsv"))
        cls.teach = cls.teacher("teach")
        cls.mask = cls.write_mask("hole", HOLE)
        # The net a round begins from: the same line with no catalogue and no teacher.
        cls.script(SMOKE, "--train", *split(ROUND), "--cache", cls.cache, *split(SMALL), "--steps", "2", "--out", "plain.pt")
        cls.plain = os.path.join(cls.cache, "plain.pt")
        # The run every other is held against, in a process of its own as a round's is.
        done = subprocess.run([sys.executable, *cls.line("whole.pt", 4)], cwd=HERE, capture_output=True, text=True,
                              env=dict(os.environ, CUDA_VISIBLE_DEVICES="-1"))
        if done.returncode:
            raise AssertionError(done.stdout[-3000:] + done.stderr[-3000:])
        cls.whole = cls.weights("whole.pt")

    @classmethod
    def at(cls, *name):
        return os.path.join(cls.tmp.name, *name)

    @classmethod
    def script(cls, *line):
        done = run_script([sys.executable, *line], cwd=HERE)
        if done.returncode:
            raise AssertionError(done.stdout[-3000:] + done.stderr[-3000:])
        return done.stdout

    @classmethod
    def teacher(cls, name, cell=None, spot=None):
        """A teacher's cache of two cells, one draw each; with `cell`, its truth there changed at `spot` before it is packed."""
        root, cache = cls.at(name), cls.at(name + "-cache")
        build_export(root, {(TAUGHT[0], 0, 0), (TAUGHT[0], 256, 0)}, 1, seed=2)
        if spot:
            path = os.path.join(root, stem((TAUGHT[0], 256 * cell, 0), "master") + ".f16")
            truth = np.fromfile(path, "<f2").reshape(3, PX, PX)
            truth[(slice(None), *spot)] += 0.25
            truth.tofile(path)
        cls.script(SMOKE, "--prepare", "--root", root, "--cache", cache, "--train-from-list", os.path.join(root, "train.txt"),
                   "--val-sessions", "0", "--cells-per-session", "40")
        return cache

    @classmethod
    def write_mask(cls, name, hole):
        """The teacher's mask file and its sidecar, as `tianwen dataset teacher-mask` writes them: 1 counts, 0 does not."""
        with open(os.path.join(cls.teach, "meta.json"), encoding="utf-8") as fh:
            keys = json.load(fh)["keys"]
        mask, path = np.ones((2, 1, PX, PX), np.uint8), cls.at(name + ".keep.u8")
        if hole:
            mask[(keys.index([TAUGHT[0], 256, 0]), 0, *hole)] = 0
        mask.tofile(path)
        digest = hashlib.sha256(json.dumps(keys, separators=(",", ":")).encode()).hexdigest()
        with open(path + ".json", "w", encoding="utf-8") as fh:
            json.dump({"cells": 2, "draws": 1, "keys_sha256": digest}, fh)
        return path

    @classmethod
    def line(cls, out, steps, *more, teach=None, mask=None, cache=None):
        return [SMOKE, "--train", *split(ROUND), "--extra-loss-mask", "--extra-keep", mask or cls.mask, "--cache",
                cache or cls.cache, "--extra-cache", teach or cls.teach, "--seed", "0", "--init-from", cls.plain,
                *split(CATALOGUE), *split(SMALL), "--steps", str(steps), *more, "--out", out]

    @classmethod
    def weights(cls, name):
        return torch.load(os.path.join(cls.cache, name), map_location="cpu", weights_only=False)["model"]

    def trained(self, out, steps, *more, **kw):
        self.script(*self.line(out, steps, *more, **kw))
        return self.weights(out)

    @staticmethod
    def changed(path):
        """The file's numbers, to write back altered; the file is as it was after the block."""
        class Block:
            def __enter__(self):
                self.data = np.fromfile(path, "<f2")
                return self.data.copy()

            def __exit__(self, *_):
                self.data.tofile(path)
        return Block()

    # ---- what --prepare packs

    def test_the_cache_holds_the_exports_tiles_and_planes(self):
        self.assertEqual([], cache_faults(self.root, self.cache, CELLS - {LEFT_OUT}))

    def test_that_check_sees_a_changed_pixel_a_moved_draw_and_a_lost_cell(self):
        rows = len(CELLS) - 1
        for name, per in (("tiles.f16", (SLOTS, 3)), ("sigma.f16", (SLOTS,)), ("catalogue.f16", (DRAWS, 4))):
            path = os.path.join(self.cache, name)
            for fault in ("pixel", "draws"):
                with self.subTest(file=name, fault=fault), self.changed(path) as data:
                    a = data.reshape(rows, *per, PX, PX)
                    first = 0 if name == "catalogue.f16" else 1
                    if fault == "pixel":
                        a[(2, first, *(0,) * (len(per) - 1), 100, 37)] += 0.01
                    else:
                        a[1, [first, first + 1]] = a[1, [first + 1, first]]
                    data.tofile(path)
                    found = cache_faults(self.root, self.cache, CELLS - {LEFT_OUT})
                    self.assertEqual(1 if fault == "pixel" else 2, len(found), found)
        self.assertEqual(1, len(cache_faults(self.root, self.cache, CELLS)))

    def test_prepare_keep_packs_each_draws_own_mask(self):
        rng, masks = np.random.default_rng(3), {}
        for cell in CELLS:
            for d in range(DRAWS):
                masks[cell, d] = rng.random((PX, PX)) < 0.7
                masks[cell, d].astype("<f2").tofile(os.path.join(self.root, stem(cell, f"deg{d:03d}") + ".keep.f16"))
        meta = os.path.join(self.cache, "meta.json")
        with open(meta, encoding="utf-8") as fh:
            before = fh.read()
        try:
            self.script(SMOKE, "--prepare-keep", "--root", self.root, "--cache", self.cache)
            keys = [tuple(k) for k in json.loads(before)["keys"]]
            packed = np.fromfile(os.path.join(self.cache, "keep.u8"), np.uint8).reshape(len(keys), DRAWS, PX, PX)
            for i, cell in enumerate(keys):
                for d in range(DRAWS):
                    self.assertTrue((packed[i, d] == masks[cell, d]).all(), f"cell {i} draw {d}")
        finally:
            with open(meta, "w", encoding="utf-8", newline="") as fh:
                fh.write(before)

    # ---- what the mask leaves out of the loss

    def test_a_masked_pixel_moves_nothing_and_its_neighbours_do(self):
        masked = self.trained("mask.pt", 3)
        self.assertTrue(same(masked, self.trained("mask-in.pt", 3, teach=self.teacher("in", 1, SPOT))),
                        "the truth under the mask changed the run")
        for name, cell, spot in (("the same pixels of the other cell", 0, SPOT), ("those pixels, axes swapped", 1, SPOT[::-1])):
            with self.subTest(name):
                self.assertFalse(same(masked, self.trained("mask-out.pt", 3, teach=self.teacher("out", cell, spot))))

    def test_that_check_sees_a_mask_that_is_not_applied(self):
        whole = self.write_mask("whole", None)
        self.assertFalse(same(self.trained("bare.pt", 3, mask=whole),
                              self.trained("bare-in.pt", 3, mask=whole, teach=self.teacher("bare", 1, SPOT))))

    # ---- pilot's progress lines (#2875). Needs torch, so it runs on CI only (test-training), not on SE1.

    @staticmethod
    def pilot_steps(text):
        """(done, total, unit) of every line of `text` that pilot reads as a progress count."""
        got = (COUNT.match(line) for line in text.splitlines())
        return [(float(m["d"]), float(m["t"]), m["u"]) for m in got if m and m["t"]]

    def check_pilot_steps(self, text, steps):
        """Every count line states the steps' total, the done rises and ends on the last step."""
        counts = self.pilot_steps(text)
        self.assertTrue(counts, "the run printed no pilot progress line")
        self.assertTrue(all(t == steps and u == "steps" for _, t, u in counts), counts)
        done = [d for d, _, _ in counts]
        self.assertEqual(sorted(done), done)
        self.assertEqual(steps, done[-1])
        self.assertTrue(all(d <= t for d, t, _ in counts), "a done above its total")

    def test_a_run_reports_its_steps_to_pilot(self):
        text = self.script(*self.line("reported.pt", 3, "--log-every", "1"))
        self.check_pilot_steps(text, 3)

    def test_that_check_sees_lines_dropped_or_a_done_above_its_total(self):
        text = self.script(*self.line("reported2.pt", 3, "--log-every", "1"))
        dropped = "\n".join(x for x in text.splitlines() if "pilot:" not in x)
        with self.assertRaises(AssertionError):
            self.check_pilot_steps(dropped, 3)
        above = text + "\npilot: progress 9/3 steps: training x\n"
        with self.assertRaises(AssertionError):
            self.check_pilot_steps(above, 3)

    # ---- where a run begins, and a run that was stopped

    def test_a_run_begins_at_the_weights_it_is_given(self):
        still, plain = self.trained("still.pt", 1, "--lr", "0"), self.weights("plain.pt")
        self.assertTrue(same(plain, {k: still[k] for k in plain}))
        self.assertFalse(same(plain, {k: self.whole[k] for k in plain}), "and at a rate above zero the run moves them")

    def stopped(self, out):
        """A run of four steps ended right after its checkpoint at step 2 was in place, as a killed one is."""
        real = os.replace

        def replace(a, b):
            real(a, b)
            if str(b).endswith(".resume.pt"):
                raise SystemExit(9)
        with mock.patch("os.replace", replace):
            self.assertEqual(9, run_script([sys.executable, *self.line(out, 4)], cwd=HERE).returncode)
        path = os.path.join(self.cache, out.replace(".pt", ".resume.pt"))
        self.assertTrue(os.path.exists(path) and not os.path.exists(os.path.join(self.cache, out)))
        return path

    def test_a_resumed_run_is_the_run_not_stopped(self):
        self.stopped("again.pt")
        self.assertIn("after step 2", self.script(*self.line("again.pt", 4)))
        self.assertTrue(same(self.whole, self.weights("again.pt")))

    def test_that_check_sees_each_part_of_the_state_lost(self):
        path = self.stopped("lost.pt")
        kept = torch.load(path, map_location="cpu", weights_only=False)
        fresh = np.random.default_rng(99).bit_generator.state
        for part, value in (("opt", {**kept["opt"], "state": {}}), ("sched", {**kept["sched"], "last_epoch": 0}),
                            ("rng", fresh), ("blank_rng", fresh), ("model", self.weights("plain.pt"))):
            with self.subTest(part):
                if part == "model":
                    value = {**kept["model"], **value}
                torch.save({**kept, part: value}, path)
                self.assertIn("after step 2", self.script(*self.line("lost.pt", 4)))
                self.assertFalse(same(self.whole, self.weights("lost.pt")))

    # ---- the exported model

    def test_the_exported_model_is_the_checkpoint_on_a_tile_of_the_export(self):
        import onnxruntime
        self.script(EXPORT, "--cache", self.cache, "--ckpt", "whole.pt", "--eval", self.cache, "--out", self.tmp.name,
                    "--tiles", "2")
        tile = stem((COLOUR[0], 0, 0), "deg001")
        feeds = {"image": read(self.root, tile + ".f16", 1, 3), "plane": read(self.root, tile + ".sigma.f16", 1, 1),
                 "catalogue": read(self.root, tile + ".cat.f16", 1, 4)}
        feeds = {k: v.astype(np.float32) for k, v in feeds.items()}
        session = onnxruntime.InferenceSession(self.at("whole.onnx"), providers=["CPUExecutionProvider"])
        out = session.run(None, feeds)[0]
        self.assertEqual((1, 3, PX, PX), out.shape)

        def gap(name):
            model, _ = S.load_model(self.cache, name, "cpu")
            with torch.no_grad():
                return float(np.abs(S.net_forward(model, torch.from_numpy(feeds["image"]), feeds["plane"][:, 0],
                                                  catalogue=feeds["catalogue"]).numpy() - out).max())
        self.assertLess(gap("whole.pt"), 1e-4)
        # The fault: a model exported from other weights, here the ones the run began from, four small steps away.
        saved = torch.load(os.path.join(self.cache, "whole.pt"), map_location="cpu", weights_only=False)
        saved["model"].update(self.weights("plain.pt"))
        torch.save(saved, os.path.join(self.cache, "other.pt"))
        self.assertGreater(gap("other.pt"), 1e-4)

    # ---- a cache that is not whole

    def test_a_cache_with_a_row_missing_left_over_or_moved_is_refused(self):
        for cache in (self.cache, self.teach):
            for name in ("tiles.f16", "sigma.f16", "catalogue.f16"):
                path = os.path.join(cache, name)
                with open(os.path.join(cache, "meta.json"), encoding="utf-8") as fh:
                    cells = json.load(fh)["cells"]
                for fault in ("missing", "left over", "moved"):
                    with self.subTest(cache=os.path.basename(cache), file=name, fault=fault), self.changed(path) as data:
                        rows = data.reshape(cells, -1)
                        order = {"missing": [*range(1, cells)], "left over": [0, *range(cells)], "moved": [1, 0, *range(2, cells)]}
                        rows[order[fault]].tofile(path)
                        done = run_script([sys.executable, *self.line("refused.pt", 1)], cwd=HERE)
                        self.assertEqual(1, done.returncode, "it trained on it")
                        self.assertIn(name, done.stderr)
                        self.assertIn("rows are", done.stderr)


if __name__ == "__main__":
    unittest.main()
