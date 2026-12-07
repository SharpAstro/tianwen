"""#2652's --top-hinge: own_noise carries the stored plane from its low-passed level to a pixel's own, so a compact core at
the top of the stretch is held to its own noise, and the term is nothing where the output stays within that bound.

    cd training/denoise && python -m unittest test_n2n_top_hinge -v
"""
import argparse
import unittest

import numpy as np
import torch

import n2n_smoke as S

SKY_SIGMA = 0.004   # one channel's stretched noise on the sky, about a master's on E16b's eval
PLANE = SKY_SIGMA / np.sqrt(3.0) * S.PLANE_SCALE   # the stored plane states the channels' mean's noise


def mtf(m, x):
    """Image.MidtonesTransferFunction for x in [0, 1]."""
    return (m - 1.0) * x / ((2.0 * m - 1.0) * x - m)


def mtf_slope(m, x):
    """Image.MidtonesTransferFunctionSlope."""
    d = (2.0 * m - 1.0) * x - m
    return m * (1.0 - m) / (d * d)


def exact_sigma(s, m, median):
    """StretchedNoise.SigmaAt with the floor at 0 and the background at the median above it, up to the one-sub factor."""
    x = mtf(1.0 - m, s)
    return mtf_slope(m, x) * np.sqrt(np.clip(x / median, 0.25, 1000.0))


def core_tile(core_level=0.997, size=64, radius=2):
    """A [1, 3, size, size] truth: sky at the stretch's median with a disc of `radius` px at `core_level` in the middle, the
    shape eta Car's clipped core has on the plates; and its stored plane, flat at the sky's (the plane's low-passes are
    already in the stored value: what matters here is that it does not fall to the core's own)."""
    y = np.full((1, 3, size, size), S.TOP_SKY, np.float32)
    yy, xx = np.mgrid[0:size, 0:size]
    y[..., (yy - size // 2) ** 2 + (xx - size // 2) ** 2 <= radius ** 2] = core_level
    plane = np.full((1, size, size), PLANE, np.float32)
    return torch.from_numpy(y), torch.from_numpy(plane)


def args_with(**kw):
    a = argparse.Namespace(top_hinge=0.0, top_sigmas=32.0)
    for k, v in kw.items():
        setattr(a, k, v)
    return a


class TopHingeTests(unittest.TestCase):
    def test_the_shape_is_the_exact_noise_at_a_small_balance(self):
        # The small-balance limit against the exact SigmaAt ratio, at the balances the plates and masters carry (eta Car's
        # 2.3e-4 to a bright-sky master's 3e-2; the Pleiades of E16b's pool is near 2e-2 in red): within 6 percent to 0.5
        # everywhere, to 0.8 up to 1e-2, and to 0.97 at eta Car's balance. It is NEVER over the exact, so the term's bound is never looser
        # than the runner's; near the ceiling of a bright-sky master it is far tighter (measured 0.36 of the exact at 0.97 and
        # 0.003 at 0.999 for 3e-2), where a draw and its truth hold the same fp16 value and the term asks for that value.
        for m in (2.3e-4, 3e-3, 1e-2, 3e-2):
            median = mtf(1.0 - m, S.TOP_SKY)
            levels = np.array([0.3, 0.5, 0.8, 0.9, 0.97, 0.99, 0.997, 0.999])
            exact = exact_sigma(levels, m, median) / exact_sigma(S.TOP_SKY, m, median)
            shape = (S.stretched_noise_shape(torch.tensor(levels)) / S.stretched_noise_shape(torch.tensor(S.TOP_SKY))).numpy()
            np.testing.assert_allclose(shape[:2], exact[:2], rtol=0.06, err_msg=f"balance {m}")
            self.assertTrue(bool((shape <= exact * (1.0 + 1e-9)).all()), f"balance {m}: {shape / exact}")
            if m <= 1e-2:
                np.testing.assert_allclose(shape[:3], exact[:3], rtol=0.06, err_msg=f"balance {m}")
            if m < 1e-3:
                np.testing.assert_allclose(shape[:5], exact[:5], rtol=0.06, err_msg=f"balance {m}")

    def test_on_a_flat_patch_the_own_noise_is_the_planes(self):
        y, plane = core_tile(core_level=S.TOP_SKY)
        own = S.own_noise(y, plane)
        np.testing.assert_allclose(own.numpy(), SKY_SIGMA, rtol=1e-5)

    def test_a_compact_core_is_held_to_its_own_noise_not_its_surroundings(self):
        y, plane = core_tile()
        own = S.own_noise(y, plane)[0, :, 32, 32]
        # At 0.997 the shot model through the stretch gives about 3e-4 of the sky's noise; the plane, low-passed over the
        # sky around the core, still says the sky's.
        self.assertTrue(bool((own < 0.01 * SKY_SIGMA).all()), f"own noise at the core {own.tolist()}")
        self.assertTrue(bool((own > 0).all()))

    def test_nothing_is_added_while_the_output_stays_within_the_bound(self):
        y, plane = core_tile()
        rng = np.random.default_rng(0)
        # The sky moved by one of its sigma, as a denoiser moves it; the core left exactly where it was.
        pred = y + torch.from_numpy(rng.normal(0, SKY_SIGMA, y.shape).astype(np.float32))
        pred[..., 30:35, 30:35] = y[..., 30:35, 30:35]
        term, share = S.top_hinge_term(pred, y, plane, 32.0)
        self.assertEqual(float(term), 0.0)
        self.assertEqual(share, 0.0)

    def test_a_plane_sigma_of_move_at_the_core_is_caught(self):
        # The shipped net's answer at eta Car's core on its own eval tile: 0.99756 to 0.99978, half a plane sigma here.
        y, plane = core_tile()
        pred = y.clone()
        pred[0, 2, 32, 32] += 0.0022
        term, share = S.top_hinge_term(pred, y, plane, 32.0)
        self.assertGreater(float(term), 0.0)
        self.assertAlmostEqual(share, 1.0 / (3 * (64 - 2 * S.BORDER) ** 2), places=9)
        # The same move on the sky is a fraction of its sigma and costs nothing.
        pred = y.clone()
        pred[0, 2, 20, 20] += 0.0022
        self.assertEqual(float(S.top_hinge_term(pred, y, plane, 32.0)[0]), 0.0)

    def test_off_it_returns_the_loss_itself(self):
        loss = torch.tensor(1.25)
        out, term, share = S.add_top_hinge(loss, args_with(), None, None, None)
        self.assertIs(out, loss)
        self.assertIsNone(term)
        self.assertIsNone(share)

    def test_on_it_adds_the_weighted_term(self):
        y, plane = core_tile()
        pred = y.clone()
        pred[0, 1, 32, 32] += 0.003
        loss = torch.tensor(0.5)
        out, term, _ = S.add_top_hinge(loss, args_with(top_hinge=100.0), pred, y, plane.numpy())
        self.assertAlmostEqual(float(out), 0.5 + 100.0 * float(term), places=6)

    def test_the_fingerprint_names_it_only_when_set(self):
        base = dict(synthetic=True, synthetic_target="master", loss="l2", channel_noise=False, upsample=True,
                    cond_map=True, band_loss=3.0, band_scales="2,4 4,8", base=32, seed=0, batch=8, lr=2e-4,
                    schedule="plateau", patience=4, max_decays=4, min_improve=1e-3, val_every=500, val_loss_cells=240,
                    loss_mask=False, star_loss=None, half_pairs=False, pair_time="any", snapshot_at=0, steps=60000)
        meta = {"cells": 10, "train_cells": 8}
        off = S.resume_fingerprint(argparse.Namespace(**base), meta)
        self.assertNotIn("top_hinge", off)
        self.assertEqual(off, S.resume_fingerprint(argparse.Namespace(**base, top_hinge=0.0, top_sigmas=32.0), meta))
        on = S.resume_fingerprint(argparse.Namespace(**base, top_hinge=100.0, top_sigmas=32.0), meta)
        self.assertEqual((on["top_hinge"], on["top_sigmas"]), (100.0, 32.0))


if __name__ == "__main__":
    unittest.main()
