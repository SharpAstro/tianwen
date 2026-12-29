"""faint_light.py on made-up stars, of which it is known what was done to them.

    python -m unittest -v test_faint_light
"""
import unittest

import numpy as np
from astropy.io import fits
from scipy import ndimage as nd

import faint_light

SIZE, STARS, WIDTH, NOISE = 800, 7600, 1.1, 2.6e-3


def solved(turn=0., down=0., right=0.):
    """A plate solution for the sky turned by so many radians about the middle of the frame and moved by so many pixels."""
    header, scale = fits.Header(), 5.7 / 3600
    c, s = np.cos(turn), np.sin(turn)
    header["CTYPE1"], header["CTYPE2"], header["CRVAL1"], header["CRVAL2"] = "RA---TAN", "DEC--TAN", 100., -30.
    header["CRPIX1"], header["CRPIX2"] = SIZE / 2 + 1 + right, SIZE / 2 + 1 + down
    header["CD1_1"], header["CD1_2"], header["CD2_1"], header["CD2_2"] = -scale * c, scale * s, scale * s, scale * c
    return header


def sky(places, lights, turn=0., down=0., right=0.):
    c, s = np.cos(turn), np.sin(turn)
    places = (places - SIZE / 2) @ np.array([[c, -s], [s, c]]).T + SIZE / 2 + [down, right]
    picture, (y, x) = np.zeros((SIZE, SIZE)), np.mgrid[-5:6, -5:6]
    for (r, q), much in zip(places, lights):
        i, j = round(r), round(q)
        if 5 <= i < SIZE - 5 and 5 <= j < SIZE - 5:
            star = np.exp(-((y + i - r) ** 2 + (x + j - q) ** 2) / 2 / WIDTH ** 2)
            picture[i - 5:i + 6, j - 5:j + 6] += much * star / star.sum()
    return picture + .02


class FaintLight(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        random = np.random.default_rng(3)
        lights = np.minimum(4.2e-3 * random.pareto(1.1, STARS) + 2e-3, 3.)
        places = random.uniform(8, SIZE - 8, (STARS, 2))

        def grainy(picture):
            return picture + nd.gaussian_filter(random.normal(size=(3, SIZE, SIZE)), (0, .6, .6)) * NOISE * np.sqrt(3)

        truth, cls.other = sky(places, lights), grainy(sky(places, lights, turn=.004, down=7.3, right=-4.6))
        cls.a = grainy(truth)
        ground = np.median(cls.a)
        over = cls.a - ground
        cls.eaten = ground + np.sign(over) * np.maximum(np.abs(over) - 1.5 * faint_light.spread(over), 0)
        pictures = {
            "as it was": cls.a,
            "the noise alone": truth + .3 * (cls.a - truth),
            "a tenth dimmer": cls.a - .1 * (truth - .02),
            "small things shaved off": cls.eaten,
        }
        # The plate solution of B is a little off, as a solver's is: the stars that both show put it right.
        cls.result = faint_light.measure(cls.a, solved(), cls.other, solved(turn=.004, down=7.3 + .8, right=-4.6 - .6), pictures)
        cls.nearly_true = truth + random.normal(size=(3, SIZE, SIZE)) * NOISE / 100

    def kept(self, name, way="star"):
        return np.array(self.result["pictures"][name]["kept"][way][:3])

    def test_there_are_enough_faint_stars_and_a_lies_on_b(self):
        self.assertGreater(min(self.result["stars"][:3]), 50)
        self.assertLess(self.result["a_lies_on_b_px"], .6)
        self.assertAlmostEqual(self.result["star_width_px"], WIDTH, delta=.2)

    def test_what_was_not_touched_is_kept_whole(self):
        for way in ("core", "star", "wide", "red"):
            np.testing.assert_allclose(self.kept("as it was", way)[:, 0], 1, atol=1e-6)

    def test_noise_that_is_taken_away_is_not_read_as_light_lost(self):
        value, error = self.kept("the noise alone").T
        self.assertTrue((np.abs(value - 1) < 4 * error).all(), f"{value} +- {error}")
        self.assertLess(self.result["pictures"]["the noise alone"]["grain_left"], .4)

    def test_a_star_a_tenth_dimmer_reads_so(self):
        np.testing.assert_allclose(self.kept("a tenth dimmer")[:, 0], .9, atol=.02)

    def test_a_denoiser_that_eats_faint_stars_is_seen_and_by_how_much(self):
        value = self.kept("small things shaved off")[:, 0]
        self.assertLess(value[0], .7)
        self.assertTrue((np.diff(value) > 0).all(), f"the fainter the star, the more of it is gone: {value}")
        # What was really lost: the same stars' light held against the sky without its noise, which no real stack has.
        known = faint_light.measure(self.nearly_true, solved(), self.other, solved(turn=.004, down=7.3, right=-4.6), {"eaten": self.eaten})
        np.testing.assert_allclose(value, np.array(known["pictures"]["eaten"]["kept"]["star"][:3])[:, 0], atol=.02)

    def test_the_yardstick_is_a_blur_that_leaves_as_little_grain(self):
        name = next(n for n in self.result["pictures"] if n.startswith("blur"))
        self.assertLess(self.kept(name)[0, 0], .9)
        self.assertLess(self.result["pictures"][name]["grain_left"], 1)

    def test_two_fields_that_have_nothing_in_common_are_refused(self):
        random = np.random.default_rng(9)
        elsewhere = sky(random.uniform(8, SIZE - 8, (60, 2)), np.full(60, .3))[None].repeat(3, 0) + random.normal(size=(3, SIZE, SIZE)) * NOISE
        with self.assertRaises(SystemExit):
            faint_light.measure(self.a, solved(), elsewhere, solved(down=300), {})


if __name__ == "__main__":
    unittest.main()
