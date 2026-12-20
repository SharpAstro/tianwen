"""R2q's --extra-cache in n2n_smoke.py (docs/plans/star-remover-training.md, "Synthetic crowded clusters"): the target per
tile, the extra cache's all-ones loss mask, the split by whole scene, and the three-part held-out objective.

    cd training/denoise && python -m unittest test_n2n_extra_cache -v

numpy only: the batch and objective helpers are plain functions, so no torch or GPU is needed.
"""
import json
import os
import tempfile
import unittest

import numpy as np

import n2n_smoke as S
from script_run import run_script


def fake_cache(cells, slots, draws, channels=3, side=4, seed=0):
    """A tile array [cells, slots, C, side, side] whose every value says where it came from (cell, slot, channel)."""
    rng = np.random.default_rng(seed)
    mm = rng.random((cells, slots, channels, side, side)).astype(np.float16)
    return mm


class TargetPerTile(unittest.TestCase):
    """A synth4 row reads what it always read (its draw, and the teacher's output on that draw); a cluster row reads its own
    draw and its own truth, slot 0."""

    def setUp(self):
        self.main = fake_cache(20, 11, 4, seed=1)
        self.teacher = fake_cache(20, 4, 4, seed=2)          # [cells, draws, C, H, W]
        self.extra = S.ExtraCache("clusters", fake_cache(9, 11, 1, seed=3), {"train_cells": 8, "draws": 1, "cells": 9})

    def target_of(self, i, slot):
        return self.teacher[i, slot - 1]

    def test_without_an_extra_cache_a_batch_is_the_one_the_trainer_always_drew(self):
        rng = np.random.default_rng(7)
        idx, a = rng.integers(0, 16, 8), rng.integers(1, 5, 8)
        x, y = S.synth_batch(self.main, idx, a, self.target_of)
        np.testing.assert_array_equal(x, np.ascontiguousarray(self.main[idx, a]))
        np.testing.assert_array_equal(y, np.ascontiguousarray(self.teacher[idx, a - 1]))

    def test_a_main_row_keeps_the_teachers_target_and_an_extra_row_its_own_truth(self):
        rng = np.random.default_rng(11)
        idx, a = rng.integers(0, 16, 64), rng.integers(1, 5, 64)
        pick = S.pick_extra(rng, 64, 0.4, self.extra.n_train, self.extra.draws)
        fe, ie, ae = pick
        self.assertTrue(fe.any() and (~fe).any())
        x, y = S.synth_batch(self.main, idx, a, self.target_of, self.extra, pick)
        for r in range(64):
            if fe[r]:
                np.testing.assert_array_equal(x[r], self.extra.mm[ie[r], ae[r]])
                np.testing.assert_array_equal(y[r], self.extra.mm[ie[r], 0], "a cluster tile regresses onto its truth")
                self.assertLess(ie[r], self.extra.n_train, "only a training cell of the extra cache is drawn")
            else:
                np.testing.assert_array_equal(x[r], self.main[idx[r], a[r]])
                np.testing.assert_array_equal(y[r], self.teacher[idx[r], a[r] - 1], "a synth4 tile keeps the teacher's target")

    def test_the_main_rows_are_drawn_as_without_the_extra_cache(self):
        # The extra pick is drawn after the main draws, so the main rows' cells and draws do not move.
        r1, r2 = np.random.default_rng(5), np.random.default_rng(5)
        idx1, a1 = r1.integers(0, 16, 32), r1.integers(1, 5, 32)
        idx2, a2 = r2.integers(0, 16, 32), r2.integers(1, 5, 32)
        S.pick_extra(r2, 32, 0.3, self.extra.n_train, self.extra.draws)
        np.testing.assert_array_equal(idx1, idx2)
        np.testing.assert_array_equal(a1, a2)

    def test_the_clean_target_without_a_teacher(self):
        rng = np.random.default_rng(3)
        idx, a = rng.integers(0, 16, 16), rng.integers(1, 5, 16)
        pick = S.pick_extra(rng, 16, 0.5, self.extra.n_train, self.extra.draws)
        fe = pick[0]
        _, y = S.synth_batch(self.main, idx, a, lambda i, s: self.main[i, S.SLOT_MASTER], self.extra, pick)
        np.testing.assert_array_equal(y[~fe], self.main[idx[~fe], S.SLOT_MASTER])


class AllOnesMask(unittest.TestCase):
    """The cluster export writes an all-ones .keep.f16 beside each draw; packed by --prepare-keep it stays all ones, and a
    batch's extra rows read it."""

    def test_prepare_keep_packs_the_cluster_masks_as_ones(self):
        with tempfile.TemporaryDirectory() as root, tempfile.TemporaryDirectory() as cache:
            tiles = os.path.join(root, "tiles", "s")
            os.makedirs(tiles)
            rows = []
            for frame in ("master", "deg000"):
                rel = f"tiles/s/x0_y0_{frame}.f16"
                rows.append({"Tile": rel, "SessionId": "synthetic-cluster|m|s0001|measured", "Frame": frame, "CellX": 0, "CellY": 0})
            ones = np.ones((S.TILE, S.TILE), dtype="<f2")
            ones.tofile(os.path.join(root, S.keep_path_for("tiles/s/x0_y0_deg000.f16")))
            with open(os.path.join(root, "tiles-manifest.jsonl"), "w", encoding="utf-8") as fh:
                fh.write("".join(json.dumps(r) + "\n" for r in rows))
            with open(os.path.join(cache, "meta.json"), "w", encoding="utf-8") as fh:
                json.dump({"cells": 1, "draws": 1, "keys": [["synthetic-cluster|m|s0001|measured", 0, 0]]}, fh)

            class Args:
                pass
            args = Args()
            args.root, args.manifest, args.cache = root, "tiles-manifest.jsonl", cache
            S.prepare_keep(args)
            meta = json.load(open(os.path.join(cache, "meta.json"), encoding="utf-8"))
            keep = S.open_keep(cache, meta)
            shape, packed = keep.shape, np.array(keep)
            del keep   # a memmap holds its file open, and Windows will not delete an open file
            self.assertEqual(shape, (1, 1, S.TILE, S.TILE))
            self.assertTrue((packed == 1).all(), "every pixel counts, the knots included")

    def test_an_extra_rows_mask_is_its_own(self):
        main_keep = np.zeros((10, 4, 4, 4), dtype=np.uint8)
        extra_keep = np.ones((5, 1, 4, 4), dtype=np.uint8)
        fe = np.array([True, False, True, False])
        out = S.mixed_rows(main_keep, np.array([0, 1, 2, 3]), np.array([0, 1, 2, 3]), extra_keep,
                           np.array([4, 0, 2, 1]), np.array([0, 0, 0, 0]), fe)
        self.assertTrue((out[fe] == 1).all())
        self.assertTrue((out[~fe] == 0).all())


class ExtraRowsMaskAlone(unittest.TestCase):
    """R4g's --extra-loss-mask: the extra cache's truths are stored plates and carry D4's mask, the main cache's are
    synthetic and carry none. A main row then weighs every pixel and an extra row reads its own draw's mask."""

    def test_a_main_row_keeps_every_pixel_and_an_extra_row_its_own_mask(self):
        rng = np.random.default_rng(2)
        extra_keep = (rng.random((5, 3, 4, 4)) < 0.5).astype(np.uint8)
        fe = np.array([True, False, True, False])
        ie, slot = np.array([4, 0, 2, 1]), np.array([2, 0, 1, 0])
        out = S.extra_only_keep(extra_keep, ie, slot, fe)
        self.assertEqual(out.shape, (4, 4, 4))
        self.assertTrue((out[~fe] == 1).all(), "a main row weighs every pixel")
        np.testing.assert_array_equal(out[0], extra_keep[4, 2])
        np.testing.assert_array_equal(out[2], extra_keep[2, 1])

    def test_a_batch_without_an_extra_row_takes_no_mask(self):
        extra_keep = np.zeros((5, 3, 4, 4), dtype=np.uint8)
        fe = np.zeros(4, dtype=bool)
        self.assertIsNone(S.extra_only_keep(extra_keep, np.zeros(4, dtype=np.int64), np.zeros(4, dtype=np.int64), fe),
                          "its loss is then the plain mean a run without the mask takes")

    def test_the_switch_is_in_the_fingerprint_only_when_set(self):
        import argparse
        meta = {"cells": 4, "train_cells": 3}
        base = dict(schedule="plateau", steps=10, extra_cache="x/bright")
        off = S.resume_fingerprint(argparse.Namespace(**base), meta)
        on = S.resume_fingerprint(argparse.Namespace(**base, extra_loss_mask=True), meta)
        self.assertNotIn("extra_loss_mask", off, "a checkpoint written before the switch still resumes")
        self.assertTrue(on["extra_loss_mask"])

    def fake_extra(self, cache, draws, keep_draws=None):
        """An extra cache of two cells on disk, with masks for `keep_draws` draws when given."""
        meta = {"cells": 2, "injected": True, "train_cells": 1, "draws": draws, "slots": 1 + draws, "channels": 3}
        np.zeros((2, 1 + draws, 3, S.TILE, S.TILE), dtype=np.float16).tofile(os.path.join(cache, "tiles.f16"))
        if keep_draws is not None:
            meta.update(keep_planes=2 * keep_draws, keep_draws=keep_draws)
            np.ones((2, keep_draws, S.TILE, S.TILE), dtype=np.uint8).tofile(os.path.join(cache, S.KEEP_FILE))
        with open(os.path.join(cache, "meta.json"), "w", encoding="utf-8") as fh:
            json.dump(meta, fh)

    def test_an_extra_cache_without_its_masks_is_refused_and_the_refusal_names_both_switches(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as cache:
            self.fake_extra(cache, draws=1)
            with self.assertRaises(SystemExit) as refused:
                S.ExtraCache.open(cache, 3, need_sigma=False, need_keep=True)
            self.assertIn("--extra-loss-mask", str(refused.exception))
            self.assertIn("--loss-mask", str(refused.exception))

    def test_masks_covering_fewer_draws_than_the_cache_trains_are_refused(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as cache:
            self.fake_extra(cache, draws=2, keep_draws=1)
            with self.assertRaises(SystemExit) as refused:
                S.ExtraCache.open(cache, 3, need_sigma=False, need_keep=True)
            self.assertIn("cover 1 draws", str(refused.exception))

    def test_masks_covering_every_draw_open(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as cache:
            self.fake_extra(cache, draws=2, keep_draws=2)
            extra = S.ExtraCache.open(cache, 3, need_sigma=False, need_keep=True)
            self.assertEqual(extra.keep.shape, (2, 2, S.TILE, S.TILE))
            del extra   # its memmaps hold the files open, and Windows will not delete an open file

    def test_the_switch_is_refused_without_an_extra_cache_and_beside_a_main_mask(self):
        self.assertIsNone(S.extra_loss_mask_refusal(False, None, False), "not asked, nothing to refuse")
        self.assertIsNone(S.extra_loss_mask_refusal(True, "x/bright", False))
        self.assertIn("needs --extra-cache", S.extra_loss_mask_refusal(True, None, False))
        self.assertIn("without masks", S.extra_loss_mask_refusal(True, "x/bright", True))


class SplitByScene(unittest.TestCase):
    """A held-out scene (every optics of a held-out seed) gives no cell to training, as the export's lists name it."""

    def test_named_val_scenes_never_train(self):
        sessions = [f"synthetic-cluster|m|s{seed:04d}|{optics}" for seed in (9, 10, 11) for optics in ("lateral", "measured")]
        cells = {(s, x, y): {"subs": ["t"], "master": "m", "half_a": None, "half_b": None} for s in sessions
                 for x in (0, 256) for y in (0, 256)}
        val = [s for s in sessions if "|s0010|" in s]
        train = [s for s in sessions if s not in val]
        train_keys, val_keys, train_s, val_s = S.choose(cells, 0, 0, 16, val_names=val, val_cells_per_session=16, train_names=train)
        self.assertEqual(sorted(val_s), sorted(val))
        self.assertFalse(any("|s0010|" in k[0] for k in train_keys), "no tile of a held-out scene trains")
        self.assertEqual(len(val_keys), 2 * 4, "the held-out scene whole, in both optics")
        self.assertEqual(len(train_keys), 4 * 4)


class OnlyConfirmedCells(unittest.TestCase):
    """The training board's review (2026-12-20): with --only-cells no cell off the confirmed list is picked, an empty list
    picks nothing, and without the option the pick is what it always was."""

    def setUp(self):
        self.sessions = ["A|night", "B|night"]
        self.cells = {(s, x, y): {"subs": ["t"], "master": "m", "half_a": None, "half_b": None} for s in self.sessions
                      for x in (0, 256, 512) for y in (0, 256)}

    def test_only_confirmed_cells_are_picked(self):
        only = frozenset({("A|night", 0, 0), ("A|night", 512, 256), ("B|night", 256, 0)})
        train_keys, val_keys, _, _ = S.choose(self.cells, 0, 0, 16, train_names=self.sessions, only=only)
        self.assertEqual(sorted(train_keys), sorted(only))
        self.assertEqual(val_keys, [])

    def test_an_empty_list_trains_on_nothing(self):
        train_keys, _, _, _ = S.choose(self.cells, 0, 0, 16, train_names=self.sessions, only=frozenset())
        self.assertEqual(train_keys, [])

    def test_a_split_the_list_leaves_empty_stops_the_run_and_says_which(self):
        with self.assertRaises(SystemExit) as stopped:
            S.report_only_cells("clean.tsv", [("A|night", 0, 0)], ["A|night"], [], ["B|night"])
        self.assertIn("val split with no cell", str(stopped.exception))
        with self.assertRaises(SystemExit) as stopped:
            S.report_only_cells("clean.tsv", [], ["A|night"], [("B|night", 0, 0)], ["B|night"])
        self.assertIn("train split with no cell", str(stopped.exception))

    def test_a_val_split_that_chose_no_sessions_may_be_empty(self):
        S.report_only_cells("clean.tsv", [("A|night", 0, 0)], ["A|night"], [], [])
        with self.assertRaises(SystemExit):
            S.report_only_cells("clean.tsv", [], ["A|night"], [], [])

    def test_without_the_option_an_empty_split_is_not_this_checks_to_stop(self):
        S.report_only_cells(None, [], ["A|night"], [], [])
        S.report_only_cells("clean.tsv", [("A|night", 0, 0)], ["A|night"], [("B|night", 0, 0)], ["B|night"])

    def test_without_the_option_the_pick_is_unchanged(self):
        plain, _, _, _ = S.choose(self.cells, 0, 0, 4, train_names=self.sessions)
        unlisted, _, _, _ = S.choose(self.cells, 0, 0, 4, train_names=self.sessions, only=None)
        self.assertEqual(plain, unlisted)
        self.assertEqual(len(plain), 8)


class ThreePartObjective(unittest.TestCase):
    """The schedule stops on synth4's and the clusters' held-out objectives weighed by their share of the training draw."""

    def test_the_share_counts_a_tile_once_per_draw(self):
        share = S.extra_share(4520, 4, 2592, 1)
        self.assertAlmostEqual(share, 2592 / (4520 * 4 + 2592))

    def test_the_combined_objective_weighs_each_part_by_its_share(self):
        self.assertAlmostEqual(S.combined_objective(2.0e-4, 6.0e-4, 0.125), 0.875 * 2.0e-4 + 0.125 * 6.0e-4)
        self.assertEqual(S.combined_objective(3.0e-4, 9.0e-4, 0.0), 3.0e-4, "no extra share, the main objective alone")

    def test_the_schedule_reads_the_main_part_alone_when_asked(self):
        scheduled, parts = S.scheduled_objective(2.0e-4, 6.0e-4, 0.125, "main")
        self.assertEqual(scheduled, 2.0e-4)
        self.assertEqual(parts, {"main": 2.0e-4, "extra": 6.0e-4, "combined": S.combined_objective(2.0e-4, 6.0e-4, 0.125)})
        self.assertEqual(S.scheduled_objective(2.0e-4, 6.0e-4, 0.125, "combined")[0], parts["combined"], "R2q's schedule")

    def test_the_schedule_switch_is_in_the_fingerprint_only_when_set(self):
        import argparse
        meta = {"cells": 4, "train_cells": 3}
        base = dict(schedule="plateau", steps=10, extra_cache="x/clusters")
        combined = S.resume_fingerprint(argparse.Namespace(**base, schedule_on="combined"), meta)
        main = S.resume_fingerprint(argparse.Namespace(**base, schedule_on="main"), meta)
        self.assertNotIn("schedule_on", combined, "an R2q checkpoint still resumes")
        self.assertEqual(main["schedule_on"], "main")

    def test_a_drawn_batch_holds_about_its_share(self):
        rng = np.random.default_rng(1)
        fe = np.concatenate([S.pick_extra(rng, 64, 0.125, 100, 1)[0] for _ in range(400)])
        self.assertAlmostEqual(fe.mean(), 0.125, delta=0.01)


class CompactCache(unittest.TestCase):
    """--prepare --compact writes only the slots the cells fill: a one-draw cluster export packs into two slots a cell, the
    tiles and planes as the export wrote them."""

    def test_a_one_draw_export_packs_into_two_slots(self):
        import sys
        rng = np.random.default_rng(4)
        with tempfile.TemporaryDirectory() as root, tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as cache:
            rows, written = [], {}
            for session in ("synthetic-cluster|m|s0001|measured", "synthetic-cluster|m|s0010|measured"):
                slug = session.replace("|", "_")
                os.makedirs(os.path.join(root, "tiles", slug))
                for frame in ("master", "deg000"):
                    rel = f"tiles/{slug}/x0_y0_{frame}.f16"
                    tile = rng.random((S.CH, S.TILE, S.TILE)).astype("<f2")
                    tile.tofile(os.path.join(root, rel))
                    rng.random((S.TILE, S.TILE)).astype("<f2").tofile(os.path.join(root, S.sigma_path_for(rel)))
                    written[(session, frame)] = tile
                    rows.append({"Tile": rel, "SessionId": session, "Frame": frame, "CellX": 0, "CellY": 0})
            with open(os.path.join(root, "tiles-manifest.jsonl"), "w", encoding="utf-8") as fh:
                fh.write("".join(json.dumps(r) + "\n" for r in rows))
            for name, session in (("train.txt", "synthetic-cluster|m|s0001|measured"), ("val.txt", "synthetic-cluster|m|s0010|measured")):
                with open(os.path.join(root, name), "w", encoding="utf-8") as fh:
                    fh.write(session + "\n")
            here = os.path.dirname(os.path.abspath(__file__))
            done = run_script([sys.executable, os.path.join(here, "n2n_smoke.py"), "--prepare", "--compact", "--root", root, "--cache", cache,
                               "--train-from-list", os.path.join(root, "train.txt"), "--val-from-list", os.path.join(root, "val.txt"),
                               "--cells-per-session", "16", "--val-cells-per-session", "16"], cwd=here)
            self.assertEqual(done.returncode, 0, done.stdout + done.stderr)
            meta = json.load(open(os.path.join(cache, "meta.json"), encoding="utf-8"))
            self.assertEqual((meta["slots"], meta["draws"], meta["train_cells"], meta["val_cells"]), (2, 1, 1, 1))
            self.assertEqual(os.path.getsize(os.path.join(cache, "tiles.f16")), 2 * 2 * S.CH * S.TILE * S.TILE * 2)
            mm = S.open_tiles(cache, meta)
            np.testing.assert_array_equal(mm[0, 0], written[("synthetic-cluster|m|s0001|measured", "master")])
            np.testing.assert_array_equal(mm[0, 1], written[("synthetic-cluster|m|s0001|measured", "deg000")])
            np.testing.assert_array_equal(mm[1, 1], written[("synthetic-cluster|m|s0010|measured", "deg000")])
            del mm


class Refusals(unittest.TestCase):
    def test_an_extra_cache_of_real_subs_is_refused(self):
        with tempfile.TemporaryDirectory() as cache:
            with open(os.path.join(cache, "meta.json"), "w", encoding="utf-8") as fh:
                json.dump({"cells": 1, "injected": False, "train_cells": 1, "draws": 1}, fh)
            with self.assertRaises(SystemExit):
                S.ExtraCache.open(cache, 3, need_sigma=False, need_keep=False)


if __name__ == "__main__":
    unittest.main()
