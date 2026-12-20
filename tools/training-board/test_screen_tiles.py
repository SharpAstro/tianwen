"""Pins which catalogued galaxies screen_tiles.py tells a tile of, and which tiles it screens again. No network.
Run with `python -I -m unittest discover -s tools/training-board -p "test_screen*.py"` (needs numpy, Pillow, anthropic)."""
import json
import math
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import screen_tiles as st  # noqa: E402


class GalaxiesOn(unittest.TestCase):
    def test_a_thin_vertical_galaxy_600px_off_does_not_reach(self):
        # a=300, b=20, major axis vertical (90 deg), centred 600 px right of a 256 px tile: its x extent is 580..620.
        g = {"s": [("NGC X", 856.0, 128.0, 300.0, 20.0, math.radians(90))]}
        self.assertEqual(st.galaxies_on(g, "s", 0, 0, 256), [])

    def test_the_same_galaxy_lying_along_x_reaches(self):
        g = {"s": [("NGC X", 456.0, 128.0, 300.0, 20.0, 0.0)]}
        self.assertEqual([n for n, *_ in st.galaxies_on(g, "s", 0, 0, 256)], ["NGC X"])

    def test_a_centre_inside_and_a_circle_edge_reach(self):
        g = {"s": [("in", 100.0, 100.0, 5.0, 5.0, 0.0), ("edge", 300.0, 128.0, 50.0, 50.0, 0.0), ("far", 400.0, 128.0, 50.0, 50.0, 0.0)]}
        self.assertEqual([n for n, *_ in st.galaxies_on(g, "s", 0, 0, 256)], ["in", "edge"])

    def test_a_big_galaxy_covering_the_tile_with_its_centre_outside_reaches(self):
        g = {"s": [("big", -400.0, 128.0, 700.0, 300.0, 0.0)]}
        self.assertEqual(len(st.galaxies_on(g, "s", 0, 0, 256)), 1)

    def test_the_file_keeps_the_angle_and_survives_crlf(self):
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, "e.tsv")
            with open(path, "w", encoding="utf-8", newline="") as fh:
                fh.write("# header\r\ns\tNGC 1\t10.5\t20.5\t30\t10\t90\ttrue\r\n")
            (name, x, y, a, b, angle), = st.read_galaxies(path)["s"]
            self.assertEqual((name, x, y, a, b), ("NGC 1", 10.5, 20.5, 30.0, 10.0))
            self.assertAlmostEqual(angle, math.pi / 2)

    def test_the_note_keeps_the_galaxy_score_and_says_residue_is_not_it(self):
        note = st.galaxy_note([("NGC X", 10.0, 10.0, 300.0)], 256)
        self.assertIn("do not score them as residue", note)
        self.assertIn("Score the galaxy fault", note)
        self.assertNotIn("Judge it only as a galaxy", note)
        self.assertIsNone(st.galaxy_note([], 256))


class Screened(unittest.TestCase):
    def test_the_last_line_wins_and_old_lines_were_told_of_none(self):
        with tempfile.TemporaryDirectory() as d:
            with open(os.path.join(d, st.SCREEN), "w", encoding="utf-8") as fh:
                fh.write(json.dumps({"tile": "a", "digest": "d1"}) + "\n")
                fh.write(json.dumps({"tile": "b", "digest": "d2", "galaxies": ["NGC 2", "NGC 1"]}) + "\n")
                fh.write(json.dumps({"tile": "b", "digest": "d3", "galaxies": ["NGC 1"]}) + "\n")
            self.assertEqual(st.screened(d), {"a": ("d1", []), "b": ("d3", ["NGC 1"])})


if __name__ == "__main__":
    unittest.main()
