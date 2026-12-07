"""The gate and the plateau schedule in one run (docs/plans/denoiser-training.md, E18): the gate's verdict once took the
name of the held-out objective's scoring function, so the first held-out probe after a gate called a number and the run
died ("'float' object is not callable", E18's first try, step 1000 of 20,000, 2026-12-07).

    cd training/denoise && python -m unittest test_n2n_gate_and_plateau -v
"""
import os
import subprocess
import tempfile
import unittest

from test_n2n_save_best import ENV, HERE, build_cache, command


class GateAndPlateau(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.cache = os.path.join(cls.tmp.name, "cache")
        built = build_cache(os.path.join(cls.tmp.name, "export"), cls.cache)
        assert built.returncode == 0, built.stdout + built.stderr

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def test_a_held_out_probe_after_a_gate_still_scores(self):
        # Fifteen steps, a held-out probe and a gate at 5, 10 and 15: the probe at 10 is the first after a gate.
        out = os.path.join(self.tmp.name, "both.pt")
        done = subprocess.run(command(self.cache, out, 15, 0, "--gate-every", "5"), capture_output=True, text=True,
                              cwd=HERE, env=ENV)
        log = done.stdout + done.stderr
        self.assertEqual(0, done.returncode, log)
        self.assertNotIn("not callable", log)
        self.assertIn("  gate     10", log)
        self.assertIn("  val      15", log)


if __name__ == "__main__":
    unittest.main()
