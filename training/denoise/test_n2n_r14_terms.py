"""R14's trainer terms in n2n_smoke.py (docs/plans/star-remover-training.md, "R14: the teacher's galaxies masked, and losses
that see digs and large structure"): --undershoot-weight (undershoot_term), --coarse-loss (coarse_term) and --extra-keep
(open_keep_file).

    cd training/denoise && python -m unittest test_n2n_r14_terms -v

Needs torch (CPU is enough), skipped without it. The tiles are built so every term is known.
"""
import json
import os
import tempfile
import unittest

import numpy as np

import n2n_smoke as S

try:
    import torch
except ImportError:  # pragma: no cover - a machine with no torch wheel
    torch = None

SIZE = 128
SIGMA = 0.001
B = 16


def gauss(cy, cx, peak, width):
    yy, xx = np.mgrid[0:SIZE, 0:SIZE]
    return peak * np.exp(-((yy - cy) ** 2 + (xx - cx) ** 2) / (2 * width * width))


def tile(layer, level=0.1):
    """(x, y, plane): a flat truth, three equal channels, a star layer `layer` on it, noise SIGMA."""
    truth = torch.full((1, 3, SIZE, SIZE), level)
    x = truth + torch.from_numpy(np.stack([layer] * 3)).float().unsqueeze(0)
    return x, truth, torch.full((1, SIZE, SIZE), SIGMA * S.PLANE_SCALE)


@unittest.skipIf(torch is None, "needs torch")
class UndershootTermTests(unittest.TestCase):
    def test_a_clean_take_costs_nothing(self):
        x, y, plane = tile(gauss(64, 64, 200 * SIGMA, 1.5))
        term, share = S.undershoot_term(y.clone(), x, y, plane, 5.0, 12, 1.5, border=B)
        self.assertEqual(float(term), 0.0)
        self.assertGreater(share, 0.0, "the star's reach is read")

    def test_a_dig_costs_and_light_left_does_not(self):
        x, y, plane = tile(gauss(64, 64, 200 * SIGMA, 1.5))
        hole = torch.from_numpy(np.stack([gauss(64, 64, 2 * SIGMA, 3.0)] * 3)).float().unsqueeze(0)
        dug, _ = S.undershoot_term(y - hole, x, y, plane, 5.0, 12, 1.5, border=B)
        left, _ = S.undershoot_term(y + hole, x, y, plane, 5.0, 12, 1.5, border=B)
        # The mean over the star's 25 px reach of the hole's square in sigmas (2 sigma deep at its centre, 3 px wide).
        self.assertGreater(float(dug), 0.05, "a 2 sigma hole, a dig's scale, is charged")
        self.assertEqual(float(left), 0.0, "one-sided: light left is the pixel term's")

    def test_a_dig_far_from_every_star_is_not_this_terms(self):
        x, y, plane = tile(gauss(32, 32, 200 * SIGMA, 1.5))
        hole = torch.from_numpy(np.stack([gauss(96, 96, 2 * SIGMA, 3.0)] * 3)).float().unsqueeze(0)
        term, _ = S.undershoot_term(y - hole, x, y, plane, 5.0, 12, 1.5, border=B)
        self.assertAlmostEqual(float(term), 0.0, places=6, msg="the hole lies 90 px from the star, past its 12 px reach")

    def test_pixel_noise_alone_costs_little(self):
        x, y, plane = tile(gauss(64, 64, 200 * SIGMA, 1.5))
        g = torch.Generator().manual_seed(7)
        noisy = y + torch.randn(y.shape, generator=g) * SIGMA
        noise_term, _ = S.undershoot_term(noisy, x, y, plane, 5.0, 12, 1.5, border=B)
        hole = torch.from_numpy(np.stack([gauss(64, 64, 2 * SIGMA, 3.0)] * 3)).float().unsqueeze(0)
        dug_term, _ = S.undershoot_term(noisy - hole, x, y, plane, 5.0, 12, 1.5, border=B)
        self.assertGreater(float(dug_term), 5.0 * float(noise_term), "low-passed at 1.5 px the noise averages out, the hole does not")

    def test_a_masked_pixel_is_left_out(self):
        x, y, plane = tile(gauss(64, 64, 200 * SIGMA, 1.5))
        hole = torch.from_numpy(np.stack([gauss(64, 64, 2 * SIGMA, 3.0)] * 3)).float().unsqueeze(0)
        keep = torch.zeros((1, 1, SIZE - 2 * B, SIZE - 2 * B))
        term, _ = S.undershoot_term(y - hole, x, y, plane, 5.0, 12, 1.5, keep=keep, border=B)
        self.assertEqual(float(term), 0.0)


@unittest.skipIf(torch is None, "needs torch")
class CoarseTermTests(unittest.TestCase):
    def test_a_flat_offset_is_its_square_at_every_scale(self):
        y = torch.full((1, 3, SIZE, SIZE), 0.1)
        term = S.coarse_term(y + 0.01, y, [16, 32, 64], border=B)
        self.assertAlmostEqual(float(term), 1e-4, places=8)

    def test_noise_averages_out_and_a_broad_taking_does_not(self):
        y = torch.full((1, 3, SIZE, SIZE), 0.1)
        g = torch.Generator().manual_seed(3)
        noise = torch.randn(y.shape, generator=g) * 0.01
        bulge = torch.from_numpy(np.stack([gauss(64, 64, 0.02, 25.0)] * 3)).float().unsqueeze(0)
        noise_only = S.coarse_term(y + noise, y, [32, 64], border=B)
        taken = S.coarse_term(y + noise - bulge, y, [32, 64], border=B)
        pixel_noise = float(((noise) ** 2).mean())
        self.assertLess(float(noise_only), pixel_noise / 100.0, "a 32 px block holds 1,024 pixels: the noise's square falls 1,000 times")
        self.assertGreater(float(taken), 10.0 * float(noise_only), "the bulge taken stands out of it")

    def test_a_block_under_half_counted_is_left_out(self):
        y = torch.full((1, 3, SIZE, SIZE), 0.1)
        pred = y + 0.05
        keep = torch.zeros((1, 1, SIZE - 2 * B, SIZE - 2 * B))
        keep[:, :, ::4, ::4] = 1.0  # one pixel in sixteen counted: under half, so every block is left out
        self.assertAlmostEqual(float(S.coarse_term(pred, y, [16], keep=keep, border=B)), 0.0, places=8)
        keep[:, :, ::2, :] = 1.0  # half counted: the blocks stand
        self.assertGreater(float(S.coarse_term(pred, y, [16], keep=keep, border=B)), 1e-3)

    def test_the_whole_interior_is_read_at_the_real_tile_size(self):
        n, rim = 256, 16
        y = torch.full((1, 3, n, n), 0.1)
        for scale in (32, 64, 128):
            pred = y.clone()
            pred[:, :, n - rim - 32:n - rim, n - rim - 32:n - rim] += 0.05
            self.assertGreater(float(S.coarse_term(pred, y, [scale], border=rim)), 0.0, f"scale {scale}: the bottom-right corner")


class ExtraKeepTests(unittest.TestCase):
    def test_a_mask_file_reads_against_its_own_cache_and_is_refused_by_another(self):
        meta = {"cells": 2, "keys": [["s|a", 0, 0], ["s|a", 128, 0]]}
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, "keep.u8")
            data = np.zeros((2, 1, S.TILE, S.TILE), dtype=np.uint8)
            data[1, 0, 5, 7] = 1
            data.tofile(path)
            with open(path + ".json", "w", encoding="utf-8") as fh:
                json.dump({"cells": 2, "draws": 1, "keys_sha256": S.keys_digest(meta)}, fh)
            keep, draws = S.open_keep_file(path, meta)
            self.assertEqual(draws, 1)
            self.assertEqual(int(keep[1, 0, 5, 7]), 1)
            keep._mmap.close()  # Windows holds a mapped file open; the folder is removed after this
            del keep
            other = {"cells": 2, "keys": [["s|a", 128, 0], ["s|a", 0, 0]]}
            with self.assertRaises(SystemExit):
                S.open_keep_file(path, other)

    def test_the_logs_mask_line_counts_masks_kept_apart_from_their_cache(self):
        # R14's first launch stopped on a KeyError: the line read keep_planes off the teacher cache's meta.json, which a
        # mask file kept apart from its cache never writes. The count is the masks' own.
        keep = np.zeros((3, 2, 4, 4), dtype=np.uint8)
        self.assertIn("(teach1r11-r14.keep.u8, 6 draw masks)", S.extra_mask_note(keep, "C:/masks/teach1r11-r14.keep.u8"))
        self.assertIn(f"({S.KEEP_FILE}, 6 draw masks)", S.extra_mask_note(keep))


if __name__ == "__main__":
    unittest.main()
