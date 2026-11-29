"""--grey-share in n2n_smoke.py (docs/plans/star-remover-training.md, "R6, pre-registered"): a share of a batch's rows
shown as a mono frame is run, the tile and its target as their channels' mean in every channel and the plane the runner
gives such a frame; and the trainer itself with the switch on (the hook in the training step, the held-out cells scored
as mono, what train() refuses, and which plane the star-layer options read for a marked row).

    cd training/denoise && python -m unittest test_n2n_grey_share -v

Needs torch (CPU is enough), skipped without it.
"""
import argparse
import os
import subprocess
import tempfile
import unittest
import warnings

import numpy as np

import n2n_smoke as S

try:
    import torch
except ImportError:  # pragma: no cover - a machine with no torch wheel
    torch = None

if torch is not None:
    # Outside the try above: with torch present, a missing or broken helper module is a failure, never a skip.
    from test_n2n_save_best import ENV, HERE, build_cache, command, same, weights

SIZE = 24


def batch(rows, seed=0):
    """(x, y, plane) for `rows` three-channel tiles whose channels differ, and a plane that differs by row and pixel."""
    rng = np.random.default_rng(seed)
    x = torch.from_numpy(rng.random((rows, 3, SIZE, SIZE)).astype(np.float32))
    y = torch.from_numpy(rng.random((rows, 3, SIZE, SIZE)).astype(np.float32))
    plane = (0.2 + rng.random((rows, SIZE, SIZE))).astype(np.float16)
    return x, y, plane


@unittest.skipIf(torch is None, "needs torch")
class GreyRowsTests(unittest.TestCase):
    def test_a_marked_row_is_its_channels_mean_in_every_channel_and_the_others_are_untouched(self):
        x, y, plane = batch(4)
        mark = np.array([True, False, True, False])
        gx, gy, _ = S.grey_rows(x, y, plane, mark)
        for r in (0, 2):
            for t, g in ((x, gx), (y, gy)):
                mean = t[r].mean(dim=0)
                for c in range(3):
                    self.assertTrue(torch.allclose(g[r, c], mean, atol=1e-7), "each channel is the tile's channel mean")
        for r in (1, 3):
            self.assertTrue(torch.equal(gx[r], x[r]) and torch.equal(gy[r], y[r]), "an unmarked row comes back as it was")

    def test_the_frames_mean_does_not_move(self):
        # What the runner hands a net for a mono frame is the one plane in all three channels; a marked row's mean
        # over its channels is still the tile's own.
        x, y, plane = batch(3, seed=1)
        gx, gy, _ = S.grey_rows(x, y, plane, np.ones(3, dtype=bool))
        self.assertTrue(torch.allclose(gx.mean(dim=1), x.mean(dim=1), atol=1e-7))
        self.assertTrue(torch.allclose(gy.mean(dim=1), y.mean(dim=1), atol=1e-7))

    def test_a_marked_rows_plane_is_a_root_of_three_lower_and_the_others_keep_theirs(self):
        x, y, plane = batch(4, seed=2)
        mark = np.array([False, True, True, False])
        _, _, gp = S.grey_rows(x, y, plane, mark)
        stored = plane.astype(np.float32)
        np.testing.assert_allclose(gp[1], stored[1] / np.sqrt(3.0), rtol=1e-6)
        np.testing.assert_allclose(gp[2], stored[2] / np.sqrt(3.0), rtol=1e-6)
        np.testing.assert_array_equal(gp[0], stored[0])
        np.testing.assert_array_equal(gp[3], stored[3])

    def test_that_plane_is_the_one_the_runners_formula_gives_a_mono_frame(self):
        # A stored plane is the noise of the channels' mean: PLANE_SCALE * sqrt(sum of the channels' squared sigmas) / 3.
        # A mono frame put in all three channels carries the mean's noise in each, and the same formula reads
        # PLANE_SCALE * sqrt(3 * that squared) / 3.
        sig = np.array([0.0011, 0.0007, 0.0016])
        stored = S.PLANE_SCALE * np.sqrt((sig ** 2).sum()) / 3.0
        of_the_mean = np.sqrt((sig ** 2).sum()) / 3.0
        runner = S.PLANE_SCALE * np.sqrt(3.0 * of_the_mean ** 2) / 3.0
        x, y, _ = batch(1, seed=3)
        _, _, gp = S.grey_rows(x, y, np.full((1, SIZE, SIZE), stored, dtype=np.float32), np.array([True]))
        np.testing.assert_allclose(gp, runner, rtol=1e-6)
        # and the mean of three channels drawn with those sigmas does scatter by that much
        rng = np.random.default_rng(4)
        draws = rng.standard_normal((3, 400_000)) * sig[:, None]
        self.assertAlmostEqual(float(draws.mean(axis=0).std()) / of_the_mean, 1.0, places=2)

    def test_no_marked_row_hands_back_what_it_was_given(self):
        x, y, plane = batch(2, seed=5)
        gx, gy, gp = S.grey_rows(x, y, plane, np.zeros(2, dtype=bool))
        self.assertIs(gx, x)
        self.assertIs(gy, y)
        self.assertIs(gp, plane)

    def test_a_batch_without_planes_goes_through(self):
        x, y, _ = batch(2, seed=6)
        gx, gy, gp = S.grey_rows(x, y, None, np.array([True, False]))
        self.assertIsNone(gp)
        self.assertTrue(torch.allclose(gx[0, 0], x[0].mean(dim=0), atol=1e-7))

    def test_a_marked_tile_reads_the_same_whatever_its_channels_order(self):
        x, y, plane = batch(1, seed=7)
        mark = np.array([True])
        gx, _, _ = S.grey_rows(x, y, plane, mark)
        swapped, _, _ = S.grey_rows(x[:, [2, 0, 1]], y, plane, mark)
        self.assertTrue(torch.allclose(gx, swapped, atol=1e-7))

    def test_a_marked_rows_star_layer_is_read_against_the_stored_plane(self):
        # The plane grey_rows hands back is the one the net is conditioned on. A marked row's star layer is the colour
        # row's channels' mean and each of its channels carries the stored noise, so read against the STORED plane it
        # stands as many sigma high as the colour row's, and --bright-weight weighs the same pixels for both. Against
        # the conditioning plane it would stand a root of three too high.
        x, y, plane = batch(3, seed=8)
        gx, gy, cond = S.grey_rows(x, y, plane, np.ones(3, dtype=bool))
        stored = torch.from_numpy(plane.astype(np.float32))
        colour = S.star_layer_sigmas(x, y, stored)
        self.assertTrue(torch.allclose(S.star_layer_sigmas(gx, gy, stored), colour, rtol=1e-5, atol=1e-5))
        self.assertTrue(torch.allclose(S.star_layer_sigmas(gx, gy, torch.from_numpy(cond)), colour * np.sqrt(3.0),
                                       rtol=1e-4, atol=1e-4))
        # a floor in the widest gap about the middle of the star layer's values, so no pixel sits on it
        z = np.sort(colour.numpy().ravel())
        mid = z[len(z) // 4: 3 * len(z) // 4]
        at = int(np.argmax(np.diff(mid)))
        floor = float(mid[at] + mid[at + 1]) / 2
        marked, as_colour = S.bright_weights(gx, gy, stored, floor, 4.0), S.bright_weights(x, y, stored, floor, 4.0)
        self.assertTrue(torch.equal(marked, as_colour), "the marked row weighs the pixels its colour row weighs")
        self.assertTrue(1.0 < float(as_colour.mean()) < 4.0, "the floor parts the tile's pixels")
        self.assertGreater(float(S.bright_weights(gx, gy, torch.from_numpy(cond), floor, 4.0).mean()), float(as_colour.mean()))


@unittest.skipIf(torch is None, "needs torch")
class EndToEnd(unittest.TestCase):
    """The trainer itself with the switch, on test_n2n_save_best's six one-tile sessions (four to train on, two held out),
    on the CPU, one cache for the class."""

    @classmethod
    def setUpClass(cls):
        cls.root = tempfile.TemporaryDirectory()
        cls.cache_dir = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        cls.cache = cls.cache_dir.name
        done = build_cache(cls.root.name, cls.cache)
        if done.returncode != 0:
            raise AssertionError(done.stdout + done.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.cache_dir.cleanup()
        cls.root.cleanup()

    def train(self, out, steps, *extra, ok=True):
        done = subprocess.run(command(self.cache, out, steps, 0, *extra), capture_output=True, text=True, cwd=HERE, env=ENV)
        if ok:
            self.assertEqual(done.returncode, 0, done.stdout + done.stderr)
        return done

    def saved(self, name):
        return weights(os.path.join(self.cache, name))[1]

    @staticmethod
    def mono_lines(done):
        return [line for line in done.stdout.splitlines() if "held-out as mono" in line]

    def test_on_it_trains_to_other_weights_and_logs_the_held_out_cells_as_mono(self):
        plain = self.train("plain.pt", 10)
        on = self.train("on.pt", 10, "--grey-share", "0.5")
        self.assertIn("50.0 % of each batch's rows shown as a mono frame is run", on.stdout)
        self.assertEqual(len(self.mono_lines(on)), 2, "one line a check: steps 5 and 10")
        self.assertIn("the schedule does not read it", self.mono_lines(on)[0])
        self.assertEqual(self.mono_lines(plain), [])
        self.assertNotIn("--grey-share", plain.stdout)
        self.assertFalse(same(self.saved("on.pt"), self.saved("plain.pt")), "the marked rows are trained on")

    def test_a_share_outside_its_range_is_refused(self):
        for share in ("1.5", "-0.1"):
            done = self.train("refused.pt", 5, "--grey-share", share, ok=False)
            self.assertNotEqual(done.returncode, 0)
            self.assertIn("--grey-share takes a share over 0 and at most 1", done.stdout + done.stderr)

    def test_the_star_layer_options_read_a_marked_rows_stored_plane(self):
        # Every row marked. The floor stands over every pixel's star layer read against the stored plane, and under some
        # of the training tiles' read against the plane the net is conditioned on (both counted here, from the cache). So
        # with the stored plane --bright-weight weighs no pixel and its weight cannot matter: two weights train to the
        # same weights to the bit and log the same held-out lines. A trainer that hands the helper the conditioning
        # plane weighs pixels in the training step and in the held-out cells scored as mono, and the two runs part.
        with warnings.catch_warnings():
            warnings.simplefilter("ignore", ResourceWarning)   # open_cache leaves its meta.json to the collector
            mm, meta = S.open_cache(self.cache)
            sigma, _ = S.open_sigma(self.cache, meta)
        cells = np.arange(meta["cells"])
        y = torch.from_numpy(np.ascontiguousarray(mm[cells, 0])).float()
        x = torch.from_numpy(np.ascontiguousarray(mm[cells, 1])).float()
        z = S.star_layer_sigmas(x, y, torch.from_numpy(np.ascontiguousarray(sigma[cells, 1])))
        inner = z[:meta["train_cells"], :, S.BORDER:-S.BORDER, S.BORDER:-S.BORDER]
        over_stored, under_lowered = float(z.max()), float(inner.max()) * np.sqrt(3.0)
        self.assertLess(over_stored * 1.2, under_lowered, "the cache leaves room for a floor between the two readings")
        floor = f"{(over_stored + under_lowered) / 2:.4f}"

        runs = {}
        for weight in ("2", "50"):
            runs[weight] = self.train(f"bright{weight}.pt", 10, "--grey-share", "1", "--bright-weight", weight,
                                      "--bright-sigma", floor)
        self.assertTrue(same(self.saved("bright2.pt"), self.saved("bright50.pt")),
                        "no pixel of a marked row reaches the floor against its stored plane, so the weight is idle")
        self.assertEqual(len(self.mono_lines(runs["2"])), 2)
        self.assertEqual(self.mono_lines(runs["2"]), self.mono_lines(runs["50"]))


class GreyShareFingerprintTests(unittest.TestCase):
    def test_off_leaves_the_fingerprint_as_it_was_and_on_records_the_share(self):
        meta = {"cells": 4, "train_cells": 3}
        base = dict(schedule="plateau", steps=10)
        off = S.resume_fingerprint(argparse.Namespace(**base, grey_share=0.0), meta)
        on = S.resume_fingerprint(argparse.Namespace(**base, grey_share=0.25), meta)
        self.assertNotIn("grey_share", off, "a checkpoint written before the switch still resumes")
        self.assertEqual(on["grey_share"], 0.25)
        self.assertEqual(off, S.resume_fingerprint(argparse.Namespace(**base), meta))


if __name__ == "__main__":
    unittest.main()
