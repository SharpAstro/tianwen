"""R9a's --ground-weight (#2653): ground_weights weighs a drawn star's pixels on bright ground and nothing else.

    cd training/denoise && python -m unittest test_n2n_ground_weight -v
"""
import unittest

import numpy as np
import torch

import n2n_smoke as S

SIGMA = 0.01  # the draw's own noise, stretched units
PLANE = SIGMA * S.PLANE_SCALE


def tile(ground_left, ground_right, star_amp=20 * SIGMA, seed=0):
    """A [1, 3, 64, 64] truth with a dark left half and a bright right half (or as asked), a drawn star in each half, and
    the draw = truth + star + noise."""
    rng = np.random.default_rng(seed)
    y = np.zeros((1, 3, 64, 64), np.float32)
    y[..., :32] = ground_left
    y[..., 32:] = ground_right
    yy, xx = np.mgrid[0:64, 0:64]
    star = np.zeros((64, 64), np.float32)
    for cy, cx in ((32, 14), (32, 50)):
        star += star_amp * np.exp(-((yy - cy) ** 2 + (xx - cx) ** 2) / (2 * 1.2 ** 2))
    x = y + star[None, None] + rng.normal(0, SIGMA, y.shape).astype(np.float32)
    plane = np.full((1, 64, 64), PLANE, np.float32)
    return torch.from_numpy(x), torch.from_numpy(y), torch.from_numpy(plane)


class GroundWeightTests(unittest.TestCase):
    def test_only_the_star_on_bright_ground_is_weighed(self):
        x, y, plane = tile(ground_left=0.1, ground_right=0.5)
        w = S.ground_weights(x, y, plane, level_floor=0.3, sigma_floor=3.0, weight=10.0)[0, 0].numpy()
        assert w[32, 50] == 10.0, "the star's core on ground 0.5 is weighed"
        assert w[32, 14] == 1.0, "the star's core on ground 0.1 is not"
        assert w[5, 50] == 1.0 and w[5, 14] == 1.0, "sky away from the stars is not"
        weighed = w > 1.0
        assert weighed[:, :32].sum() == 0
        assert 9 <= weighed[:, 32:].sum() <= 120, "a footprint of a few pixels, grown by one"


    def test_noise_alone_is_not_a_star(self):
        x, y, plane = tile(ground_left=0.5, ground_right=0.5, star_amp=0.0, seed=3)
        w = S.ground_weights(x, y, plane, level_floor=0.3, sigma_floor=3.0, weight=10.0)
        assert float((w > 1.0).float().mean()) < 0.01, "pure noise at 3 sigma of its low-pass marks at most a stray pixel or so"


    def test_a_weight_of_one_is_the_plain_objective(self):
        x, y, plane = tile(ground_left=0.5, ground_right=0.5)
        w = S.ground_weights(x, y, plane, level_floor=0.3, sigma_floor=3.0, weight=1.0)
        assert torch.all(w == 1.0)


if __name__ == "__main__":
    unittest.main()
