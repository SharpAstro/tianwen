"""mix_caches.py: a mix of two prepared caches passes the trainer's row check, with each cell's stamps from the cache the cell
is from, and two caches of other cells are refused.

    cd training/star-removal && python -m unittest test_mix_caches -v
"""
import contextlib
import io
import json
import os
import sys
import tempfile
import unittest
from unittest import mock

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "denoise"))
import mix_caches  # noqa: E402
import n2n_smoke as S  # noqa: E402

CELLS = 4


def build_cache(path, seed, session="camera|rgb|s0001|none"):
    rng = np.random.default_rng(seed)
    os.makedirs(path)
    rng.random((CELLS, 2, 3, S.TILE, S.TILE)).astype("<f2").tofile(os.path.join(path, "tiles.f16"))
    rng.random((CELLS, 2, S.TILE, S.TILE)).astype("<f2").tofile(os.path.join(path, "sigma.f16"))
    for name in mix_caches.SHARED:
        with open(os.path.join(path, name), "wb") as fh:
            fh.write(b"the same in both")
    with open(os.path.join(path, "meta.json"), "w", encoding="utf-8") as fh:
        json.dump({"cells": CELLS, "slots": 2, "draws": 1, "channels": 3, "sigma_planes": 2 * CELLS,
                   "keys": [[session, 256 * i, 0] for i in range(CELLS)]}, fh)
    S.stamp_rows(path)


class Mix(unittest.TestCase):
    def mix(self, *caches):
        with mock.patch("sys.argv", ["mix_caches.py", *caches]), contextlib.redirect_stdout(io.StringIO()):
            mix_caches.main()

    def test_the_mix_is_a_cache_the_trainer_takes(self):
        with tempfile.TemporaryDirectory() as tmp:
            a, b, out, other = (os.path.join(tmp, n) for n in ("a", "b", "out", "other"))
            build_cache(a, 1)
            build_cache(b, 2)
            self.mix(a, b, out)

            def check():
                with open(os.path.join(out, "meta.json"), encoding="utf-8") as fh, contextlib.redirect_stdout(io.StringIO()) as said:
                    S.check_cache_rows(out, json.load(fh))
                return said.getvalue()
            self.assertIn("are the ones --prepare wrote", check())
            # The fault: one cell taken from the source its stamps are not from.
            with open(os.path.join(out, "mix.json"), encoding="utf-8") as fh:
                cell = json.load(fh)["from_b"][0]
            per = os.path.getsize(os.path.join(a, "tiles.f16")) // CELLS
            with open(os.path.join(a, "tiles.f16"), "rb") as src, open(os.path.join(out, "tiles.f16"), "r+b") as dst:
                src.seek(cell * per)
                dst.seek(cell * per)
                dst.write(src.read(per))
            with self.assertRaisesRegex(SystemExit, f"the first is cell {cell} "):
                check()
            build_cache(other, 3, session="camera|rgb|s0002|none")
            with self.assertRaisesRegex(SystemExit, "not the same cells"):
                self.mix(a, other, os.path.join(tmp, "no"))

    def edit_meta(self, path, change):
        p = os.path.join(path, "meta.json")
        with open(p, encoding="utf-8") as fh:
            meta = json.load(fh)
        change(meta)
        with open(p, "w", encoding="utf-8") as fh:
            json.dump(meta, fh)

    def test_a_count_of_one_export_does_not_refuse_the_mix_but_a_missing_stamp_says_so(self):
        with tempfile.TemporaryDirectory() as tmp:
            a, b = (os.path.join(tmp, n) for n in ("a", "b"))
            build_cache(a, 1)
            build_cache(b, 2)
            self.edit_meta(a, lambda m: m.update(psf01_labels=3))
            self.edit_meta(b, lambda m: m.update(psf01_labels=5))
            self.mix(a, b, os.path.join(tmp, "ok"))
            self.edit_meta(b, lambda m: m.pop("row_stamp"))
            with self.assertRaisesRegex(SystemExit, "does not"):
                self.mix(a, b, os.path.join(tmp, "no"))

    def test_a_source_with_context_files_or_another_stretch_is_refused(self):
        with tempfile.TemporaryDirectory() as tmp:
            a, b = (os.path.join(tmp, n) for n in ("a", "b"))
            build_cache(a, 1)
            build_cache(b, 2)
            self.edit_meta(b, lambda m: m.update(stretch_black_point_sigma=2.5))
            with self.assertRaisesRegex(SystemExit, "stretch_black_point_sigma differs"):
                self.mix(a, b, os.path.join(tmp, "no"))
            self.edit_meta(a, lambda m: m.update(context_px=512, context_down=2, context_draws=1))
            self.edit_meta(b, lambda m: m.update(context_px=512, context_down=2, context_draws=1))
            self.edit_meta(b, lambda m: m.pop("stretch_black_point_sigma", None))
            with self.assertRaisesRegex(SystemExit, "mixes tiles.f16 and sigma.f16 only"):
                self.mix(a, b, os.path.join(tmp, "no2"))

    def test_a_file_the_meta_names_but_the_cache_lacks_is_said_plainly(self):
        with tempfile.TemporaryDirectory() as tmp:
            a = os.path.join(tmp, "a")
            build_cache(a, 1)
            os.remove(os.path.join(a, "sigma.f16"))
            with open(os.path.join(a, "meta.json"), encoding="utf-8") as fh:
                meta = json.load(fh)
            with self.assertRaisesRegex(SystemExit, "is missing"):
                S.check_cache_rows(a, meta)


if __name__ == "__main__":
    unittest.main()
