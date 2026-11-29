"""--grey-share in n2n_smoke.py (docs/plans/star-remover-training.md, "R6, pre-registered"): a share of a batch's rows
shown as a mono frame is run, the tile and its target as their channels' mean in every channel and the plane the runner
gives such a frame.

    cd training/denoise && python -m unittest test_n2n_grey_share -v

Needs torch (CPU is enough), skipped without it.
"""
import argparse
import unittest

import numpy as np

import n2n_smoke as S

try:
    import torch
except ImportError:  # pragma: no cover - a machine with no torch wheel
    torch = None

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
