"""--mono-as-rgb in n2n_smoke.py's --prepare (docs/plans/star-remover-training.md, R7): a three-channel cache takes the
export's one-channel (mono) sessions as the runner serves a mono master, the one plane in all three channels and the noise
plane the runner's formula gives three equal channels (StretchedNoise.Plane: the root of the summed squares over the
count, so a root of three lower); without the switch they are dropped as before, and a cache prepared without it is the
file it always was.

    cd training/denoise && python -m unittest test_n2n_mono_as_rgb -v
"""
import json
import os
import subprocess
import sys
import tempfile
import unittest

import numpy as np

import n2n_smoke as S

HERE = os.path.dirname(os.path.abspath(__file__))
COLOUR = [f"synthetic-cluster|m|c{n:04d}|measured" for n in range(1, 5)]
MONO = ["mono-camera|L|m0001|Luminance", "mono-camera|L|m0002|Luminance"]


def build_export(root):
    """Four colour sessions (three channels) and two mono ones (one channel), one cell each: a master and one draw, every
    tile with its plane. Three colour and one mono session train, one of each is held out."""
    rng = np.random.default_rng(7)
    rows = []
    for session in COLOUR + MONO:
        channels = 1 if session in MONO else 3
        slug = session.replace("|", "_")
        os.makedirs(os.path.join(root, "tiles", slug))
        scene = rng.random((channels, S.TILE, S.TILE)) * 0.2
        for frame in ("master", "deg000"):
            rel = f"tiles/{slug}/x0_y0_{frame}.f16"
            tile = scene if frame == "master" else scene + rng.normal(0, 0.02, scene.shape)
            tile.astype("<f2").tofile(os.path.join(root, rel))
            (0.01 + rng.random((S.TILE, S.TILE)) * 0.05).astype("<f2").tofile(os.path.join(root, S.sigma_path_for(rel)))
            rows.append({"Tile": rel, "SessionId": session, "Frame": frame, "CellX": 0, "CellY": 0})
    with open(os.path.join(root, "tiles-manifest.jsonl"), "w", encoding="utf-8") as fh:
        fh.write("".join(json.dumps(r) + "\n" for r in rows))
    # The lists a colour-only cache is prepared from, and the ones with the mono sessions added (a list that names a
    # session the prepare drops is refused, as it always was).
    for name, part in (("train.txt", COLOUR[:3]), ("val.txt", COLOUR[3:]),
                       ("train-mono.txt", COLOUR[:3] + MONO[:1]), ("val-mono.txt", COLOUR[3:] + MONO[1:])):
        with open(os.path.join(root, name), "w", encoding="utf-8") as fh:
            fh.write("".join(s + "\n" for s in part))


def prepare(root, cache, *extra, lists=("train.txt", "val.txt")):
    return subprocess.run([sys.executable, os.path.join(HERE, "n2n_smoke.py"), "--prepare", "--compact", "--root", root,
                           "--cache", cache, "--train-from-list", os.path.join(root, lists[0]),
                           "--val-from-list", os.path.join(root, lists[1]), "--cells-per-session", "4",
                           "--val-cells-per-session", "4", *extra], capture_output=True, text=True, cwd=HERE)


MONO_LISTS = ("train-mono.txt", "val-mono.txt")


def read_cache(cache):
    with open(os.path.join(cache, "meta.json"), encoding="utf-8") as fh:
        meta = json.load(fh)
    tiles = np.memmap(os.path.join(cache, "tiles.f16"), dtype=np.float16, mode="r",
                      shape=(meta["cells"], meta["slots"], meta["channels"], S.TILE, S.TILE))
    planes = np.memmap(os.path.join(cache, S.SIGMA_FILE), dtype=np.float16, mode="r",
                       shape=(meta["cells"], meta["slots"], S.TILE, S.TILE))
    rows = {k[0]: i for i, k in enumerate(meta["keys"])}
    return meta, tiles, planes, rows


def export_tile(root, session, frame, channels):
    rel = f"tiles/{session.replace('|', '_')}/x0_y0_{frame}.f16"
    tile = np.fromfile(os.path.join(root, rel), dtype="<f2").reshape(channels, S.TILE, S.TILE)
    plane = np.fromfile(os.path.join(root, S.sigma_path_for(rel)), dtype="<f2").reshape(S.TILE, S.TILE)
    return tile, plane


class PlaneRuleTests(unittest.TestCase):
    def test_the_plane_is_the_runners_for_a_frame_in_three_equal_channels(self):
        # Pinned on the C# side by StretchedNoiseTests.ThreeEqualChannelsReadThePlaneOfOneOverTheRootOfThree.
        # StretchedNoise.Plane: PlaneScale * sqrt(sum of the channels' squares) / channels. One channel of noise s reads
        # s; three equal channels read sqrt(3 s^2) / 3. The scale is common to both, so the ratio is what is checked.
        s = np.array([[0.01, 0.02], [0.05, 0.1]], dtype=np.float32)
        runner_one = np.sqrt(s ** 2) / 1
        runner_three = np.sqrt(3 * s ** 2) / 3
        np.testing.assert_allclose(S.mono_plane_as_rgb(runner_one).astype(np.float32), runner_three, rtol=1e-3)

    def test_a_mono_tile_is_its_one_plane_in_every_channel(self):
        plane = np.arange(S.TILE * S.TILE, dtype=np.float32).reshape(S.TILE, S.TILE) / (S.TILE * S.TILE)
        rgb = S.mono_tile_as_rgb(plane.astype("<f2").tobytes())
        self.assertEqual(rgb.shape, (3, S.TILE, S.TILE))
        for c in range(3):
            self.assertTrue(np.array_equal(rgb[c], plane.astype(np.float16)))


class PrepareTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.root = os.path.join(cls.tmp.name, "export")
        os.makedirs(cls.root)
        build_export(cls.root)
        cls.plain = os.path.join(cls.tmp.name, "plain")
        cls.mono = os.path.join(cls.tmp.name, "mono")
        cls.plain_run = prepare(cls.root, cls.plain)
        cls.mono_run = prepare(cls.root, cls.mono, "--mono-as-rgb", lists=MONO_LISTS)

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def test_both_prepares_run(self):
        self.assertEqual(self.plain_run.returncode, 0, self.plain_run.stderr[-2000:])
        self.assertEqual(self.mono_run.returncode, 0, self.mono_run.stderr[-2000:])

    def test_without_the_switch_the_mono_sessions_are_dropped_and_the_meta_says_nothing(self):
        meta, _, _, rows = read_cache(self.plain)
        self.assertEqual(set(rows), set(COLOUR))
        self.assertNotIn("mono_as_rgb_sessions", meta)
        self.assertIn("skipping 2 session(s) whose tiles are not 3-channel", self.plain_run.stdout)

    def test_with_the_switch_the_mono_sessions_join_and_the_meta_names_them(self):
        meta, _, _, rows = read_cache(self.mono)
        self.assertEqual(set(rows), set(COLOUR + MONO))
        self.assertEqual(meta["mono_as_rgb_sessions"], sorted(MONO))
        self.assertEqual(meta["channels"], 3)
        self.assertIn(MONO[0], meta["train_sessions"])
        self.assertIn(MONO[1], meta["val_sessions"])

    def test_a_mono_cell_holds_its_tile_in_three_equal_channels_and_its_plane_a_root_of_three_lower(self):
        _, tiles, planes, rows = read_cache(self.mono)
        for session in MONO:
            for slot, frame in enumerate(("master", "deg000")):
                tile, plane = export_tile(self.root, session, frame, 1)
                for c in range(3):
                    self.assertTrue(np.array_equal(tiles[rows[session], slot, c], tile[0]), f"{session} {frame} channel {c}")
                np.testing.assert_allclose(planes[rows[session], slot].astype(np.float32),
                                           plane.astype(np.float32) / np.sqrt(3.0), rtol=2e-3, atol=1e-5)

    def test_a_colour_cell_is_the_same_with_and_without_the_switch(self):
        _, t0, p0, r0 = read_cache(self.plain)
        _, t1, p1, r1 = read_cache(self.mono)
        for session in COLOUR:
            self.assertTrue(np.array_equal(t0[r0[session]], t1[r1[session]]), session)
            self.assertTrue(np.array_equal(p0[r0[session]], p1[r1[session]]), session)

    def test_without_the_switch_a_list_naming_a_mono_session_is_refused(self):
        with tempfile.TemporaryDirectory() as cache:
            r = prepare(self.root, cache, lists=MONO_LISTS)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("not present in this root", r.stdout + r.stderr)

    def test_the_switch_is_refused_for_a_mono_cache(self):
        with tempfile.TemporaryDirectory() as cache:
            r = prepare(self.root, cache, "--mono-as-rgb", "--channels", "1", lists=MONO_LISTS)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("--mono-as-rgb puts a mono tile in three channels", r.stdout + r.stderr)


    def test_bake_with_the_switch_is_refused_up_front(self):
        with tempfile.TemporaryDirectory() as cache:
            r = prepare(self.root, cache, "--mono-as-rgb", "--bake", self.root, lists=MONO_LISTS)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("--mono-as-rgb with --bake", r.stdout + r.stderr)


class StarLayerPlaneTests(unittest.TestCase):
    def test_a_mono_rows_star_layer_is_read_against_the_full_sigma(self):
        stored = np.full((3, 4, 4), 0.02, dtype=np.float16)
        mono = np.array([True, False, True])
        out = S.star_layer_planes(stored, mono)
        np.testing.assert_allclose(out[0], 0.02 * np.sqrt(3.0), rtol=1e-3)
        np.testing.assert_allclose(out[2], 0.02 * np.sqrt(3.0), rtol=1e-3)
        np.testing.assert_allclose(out[1], 0.02, rtol=1e-3)

    def test_no_mono_row_leaves_the_plane_itself(self):
        stored = np.ones((2, 4, 4), dtype=np.float16)
        self.assertIs(S.star_layer_planes(stored, None), stored)
        self.assertIs(S.star_layer_planes(stored, np.zeros(2, dtype=bool)), stored)

    def test_the_mono_cells_come_from_the_meta(self):
        meta = {"keys": [["a", "x"], ["m", "x"], ["b", "x"]], "mono_as_rgb_sessions": ["m"]}
        self.assertEqual(S.mono_cell_flags(meta).tolist(), [False, True, False])
        self.assertFalse(S.mono_cell_flags({"keys": meta["keys"]}).any())

    def test_a_mono_star_layer_reads_the_same_sigmas_as_its_colour_twin(self):
        import torch
        s = 0.02
        scene = torch.zeros(1, 1, 8, 8)
        scene[0, 0, 3, 3] = 0.5                                   # one channel's star layer carries the full sigma
        x, y = scene.expand(1, 3, 8, 8), torch.zeros(1, 3, 8, 8)
        stored = np.full((1, 8, 8), s / np.sqrt(3.0), dtype=np.float16) * S.PLANE_SCALE
        z = S.star_layer_sigmas(x, y, torch.from_numpy(S.star_layer_planes(stored, np.array([True]))))
        self.assertAlmostEqual(float(z[0, 0, 3, 3]), 0.5 / s, delta=0.5 / s * 2e-3)


if __name__ == "__main__":
    unittest.main()
