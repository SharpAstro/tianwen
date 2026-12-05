"""R9a's --ground-weight (#2653): ground_weights weighs a drawn star's pixels on bright ground and nothing else, and the
pixels noise alone lifts to the floor at the rate the floor implies.

    cd training/denoise && python -m unittest test_n2n_ground_weight -v
"""
import unittest

import numpy as np
import torch

import n2n_smoke as S

SIGMA = 0.01  # the draw's own noise, stretched units: the noise of the CHANNELS' MEAN, which a stored plane states
PLANE = SIGMA * S.PLANE_SCALE


def tile(ground_left, ground_right, star_amp=20 * SIGMA, seed=0, size=64):
    """A [1, 3, size, size] truth with a dark left half and a bright right half (or as asked), a drawn star in each half,
    and the draw = truth + star + noise. Each channel's noise is drawn a root of three over SIGMA, so the channels' mean,
    which the star layer reads, carries SIGMA, as the plane says (grey_rows: a stored plane is the channels' mean's)."""
    rng = np.random.default_rng(seed)
    h = size // 2
    y = np.zeros((1, 3, size, size), np.float32)
    y[..., :h] = ground_left
    y[..., h:] = ground_right
    yy, xx = np.mgrid[0:size, 0:size]
    star = np.zeros((size, size), np.float32)
    for cy, cx in ((h, size * 14 // 64), (h, size * 50 // 64)):
        star += star_amp * np.exp(-((yy - cy) ** 2 + (xx - cx) ** 2) / (2 * 1.2 ** 2))
    x = y + star[None, None] + rng.normal(0, SIGMA * np.sqrt(3.0), y.shape).astype(np.float32)
    plane = np.full((1, size, size), PLANE, np.float32)
    return torch.from_numpy(x), torch.from_numpy(y), torch.from_numpy(plane)


def marked(sigma_floor, seed=3):
    """The share of a 256 x 256 tile of pure noise on ground 0.5 that the map weighs."""
    x, y, plane = tile(ground_left=0.5, ground_right=0.5, star_amp=0.0, seed=seed, size=256)
    w = S.ground_weights(x, y, plane, level_floor=0.3, sigma_floor=sigma_floor, weight=10.0)
    return float((w > 1.0).float().mean())


class GroundWeightTests(unittest.TestCase):
    def test_only_the_star_on_bright_ground_is_weighed(self):
        x, y, plane = tile(ground_left=0.1, ground_right=0.5)
        w = S.ground_weights(x, y, plane, level_floor=0.3, sigma_floor=3.0, weight=10.0)[0, 0].numpy()
        self.assertEqual(w[32, 50], 10.0, "the star's core on ground 0.5 is weighed")
        self.assertEqual(w[32, 14], 1.0, "the star's core on ground 0.1 is not")
        self.assertEqual(int((w[:, :32] > 1.0).sum()), 0, "nothing on the dark half is weighed, noise included")
        self.assertTrue(np.all(w[w > 1.0] == 10.0), "a weighed pixel takes the weight, not a share of it")
        # The star's footprint grown by one pixel, plus what the noise marks on the bright half (about 1 % of it).
        self.assertTrue(np.all(w[30:35, 48:53] == 10.0), "the core and its flanks are weighed")
        # Upper bounds that keep 'grown by one' tested: the star's own footprint (measured 77 to 84 pixels in the 17 x 17
        # window around it on five seeds, a pool kernel of 5 would add about 30) and the whole bright half (80 to 117,
        # noise marks included).
        window = int((w[24:41, 42:59] > 1.0).sum())
        self.assertGreater(window, 60, "the star's footprint is weighed")
        self.assertLess(window, 95, "the footprint is the star grown by one pixel, no wider")
        self.assertLess(int((w[:, 32:] > 1.0).sum()), 140, "the bright half's weighed count: one star plus the noise's share")

    def test_noise_alone_marks_what_the_floor_implies(self):
        # Measured on eight seeds: 0.75 to 0.99 % at a floor of 3 (one-sided 3 sigma of the low-pass, 0.135 %, grown by a
        # pixel), 10 to 11 % at 2. On seeds 0 to 39 of the same tile: 0.63 to 1.12 % at 3 (mean 0.85), 9.5 to 11.4 % at
        # 2, still inside the band. A wrong 0.282 or the plane read per channel moves the first out of its band.
        self.assertGreater(marked(3.0), 0.005)
        self.assertLess(marked(3.0), 0.013)

    def test_a_lower_floor_marks_more_noise(self):
        self.assertGreater(marked(2.0), 0.06)
        self.assertGreater(marked(2.0), 5 * marked(3.0))


if __name__ == "__main__":
    unittest.main()
