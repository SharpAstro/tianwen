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

        # B was taken through thinner cloud, say: its stars have a twentieth more light.
        truth, cls.other = sky(places, lights), grainy(1.05 * sky(places, lights, turn=.004, down=7.3, right=-4.6))
        cls.a = grainy(truth)
        ground = np.median(cls.a)
        over = cls.a - ground
        cls.eaten = ground + np.sign(over) * np.maximum(np.abs(over) - 1.5 * faint_light.spread(over), 0)
        # Stars that a picture made up, seven and a half times A's noise high, on a sky that has lost its own.
        cls.false = random.uniform(30, SIZE - 30, (120, 2))
        sigma = faint_light.noise_of(faint_light.light(cls.a.mean(0), WIDTH)[24:-24, 24:-24])
        height_of_one = faint_light.light(sky(np.array([[400., 400.]]), [1.]), WIDTH).max()
        cls.with_false = truth + sky(cls.false, np.full(len(cls.false), 7.5 * sigma / height_of_one)) - .02
        pictures = {
            "with stars made up": cls.with_false[None].repeat(3, 0),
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
        # The sky without its noise has less grain than any blur of A leaves: the ladder runs out, and the output says so.
        self.assertTrue(self.result["pictures"][name]["widest_blur_leaves_more_grain"])
        self.assertIn("still leaves more grain", faint_light.table(self.result))

    def test_of_the_blurs_the_one_whose_grain_comes_nearest_is_taken(self):
        picture = np.stack([nd.gaussian_filter(p, .5) for p in self.a])
        read = faint_light.measure(self.a, solved(), self.other, solved(turn=.004, down=7.3, right=-4.6), {"target": picture})["pictures"]
        self.assertEqual([n for n in read if n.startswith("blur")], ["blur 0.5 px"])
        self.assertFalse(read["blur 0.5 px"]["widest_blur_leaves_more_grain"])

    def test_the_best_guess_is_the_mean_of_what_is_there(self):
        random = np.random.default_rng(5)
        there = np.where(random.random(400000) < .1, random.exponential(4, 400000), 0)
        guess = faint_light.best_guess(there + random.normal(size=len(there)), there + random.normal(size=len(there)), 1.)
        # The same by the book: every light there may be, weighed by how often it is there and how well it fits what is seen.
        light = np.arange(0, 60, .01)
        for seen in (0., 2., 3., 4., 6., 12.):
            fits_it = np.exp(-(seen - light) ** 2 / 2)
            weight = .1 * fits_it * np.exp(-light / 4) / 4 * .01
            known = (weight * light).sum() / (weight.sum() + .9 * np.exp(-seen ** 2 / 2))
            self.assertAlmostEqual(float(guess(seen)), known, delta=.12, msg=f"where {seen} is seen")

    def test_the_best_guess_dims_the_faintest_stars_and_leaves_the_others_alone(self):
        value, error = np.array(self.result["best_guess"]["kept"][:4]).T
        self.assertLess(value[0] + 4 * error[0], 1)
        np.testing.assert_allclose(value[2:], 1, atol=.03)
        # And so what the picture with small things shaved off lost is more than anybody had to lose.
        lost, its_error = self.kept("small things shaved off").T
        self.assertTrue((lost + 4 * its_error < value[:3] - 4 * error[:3]).all(), f"{lost} against {value[:3]}")

    def real(self, name):
        picture = self.result["a_as_it_is"] if name is None else self.result["pictures"][name]
        return [None if r is None else np.array(r) for r in picture["real"]]

    def test_what_a_shows_as_its_faintest_stars_is_noise_in_part(self):
        real = self.real(None)
        faintest, visible, bright = real[0], real[1], real[4]
        self.assertLess(faintest[0] + 4 * faintest[1], .9, "most of what stands three to four times over the noise is noise")
        self.assertLess(visible[0] + 4 * visible[1], 1)
        self.assertAlmostEqual(bright[0], 1, delta=.04)

    def test_a_picture_without_noise_shows_nothing_but_what_is_real(self):
        for ratio in self.real("the noise alone")[:3]:
            self.assertLess(abs(ratio[0] - 1), 4 * ratio[1])

    def test_stars_that_are_not_there_are_seen_and_how_many(self):
        width = self.result["star_width_px"]
        own = faint_light.light(self.with_false, width)
        sigma = faint_light.noise_of(faint_light.light(self.a.mean(0), width)[24:-24, 24:-24])
        tops = faint_light.peaks(own, 6 * sigma, faint_light.has_data(self.a))
        tops = tops[own[tops[:, 0], tops[:, 1]] < 9 * sigma]
        made_up = np.hypot(*(tops[:, None] - self.false[None]).transpose(2, 0, 1)).min(1) < 1.5
        lights = own[tops[:, 0], tops[:, 1]]
        self.assertGreater(made_up.sum(), 40)
        ratio = self.real("with stars made up")[faint_light.CLASSES.index((6, 9))]
        self.assertAlmostEqual(ratio[0], lights[~made_up].sum() / lights.sum(), delta=.06)

    def test_a_white_balance_that_one_of_the_two_was_given_changes_nothing(self):
        # As the enhance does it to a broadband stack before it denoises: the pictures are held against the balanced A, and B is the stack as it was.
        balance, other = np.array([.4, .7, 1.])[:, None, None], solved(turn=.004, down=7.3 + .8, right=-4.6 - .6)
        balanced = faint_light.measure(self.a * balance, solved(), self.other, other, {"eaten": self.eaten * balance})
        the_same = faint_light.measure(self.a * balance, solved(), self.other * balance, other, {"eaten": self.eaten * balance})
        np.testing.assert_allclose(balanced["stars"], the_same["stars"], atol=2, err_msg="a star on the edge of a class may fall on either side of it")
        for one, two in ((balanced["best_guess"]["kept"], the_same["best_guess"]["kept"]), (balanced["a_as_it_is"]["real"], the_same["a_as_it_is"]["real"]),
                         (balanced["pictures"]["eaten"]["kept"]["star"], the_same["pictures"]["eaten"]["kept"]["star"])):
            np.testing.assert_allclose([o[0] for o in one[:3]], [o[0] for o in two[:3]], atol=2e-3)
        self.assertGreater(balanced["best_guess"]["kept"][3][0], .95)

    def test_two_fields_that_have_nothing_in_common_are_refused(self):
        random = np.random.default_rng(9)
        elsewhere = sky(random.uniform(8, SIZE - 8, (60, 2)), np.full(60, .3))[None].repeat(3, 0) + random.normal(size=(3, SIZE, SIZE)) * NOISE
        with self.assertRaises(SystemExit):
            faint_light.measure(self.a, solved(), elsewhere, solved(down=300), {})


if __name__ == "__main__":
    unittest.main()
