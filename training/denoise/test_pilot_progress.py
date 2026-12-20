"""pilot_progress.py writes lines pilot's own reader takes, and refuses what it would not (tianwen #2875). Torch-free."""
import contextlib
import io
import re
import unittest

import pilot_progress as P

# Copied from ReportedProgress in src/Pilot.Node/Flights/JobProgressReaders.cs (SharpAstro/pilot#262); a change there is made here too.
NUM = r"[0-9]+(?:\.[0-9]+)?"
PERCENT = re.compile(r"^\s*pilot: progress (?P<n>" + NUM + r")%(?:: (?P<s>\S.*?))?\s*$")
COUNT = re.compile(r"^\s*pilot: progress (?P<d>" + NUM + r")(?:/(?P<t>" + NUM + r"))?(?: (?P<u>[A-Za-z_][\w.-]*))?(?:: (?P<s>\S.*?))?\s*$")
STATE = re.compile(r"^\s*pilot: state (?P<s>\S.*?)\s*$")


def read(line):
    """(done, total, unit, state) the way pilot reads a count line, or None when it is no report."""
    m = COUNT.match(line)
    if m is None:
        return None
    return float(m["d"]), (float(m["t"]) if m["t"] else None), m["u"], m["s"]


class PilotProgress(unittest.TestCase):
    def test_a_count_line_reads_back(self):
        self.assertEqual((120.0, 4000.0, "steps", "training v19d"), read(P.progress_line(120, 4000, "steps", "training v19d")))

    def test_a_float_has_a_point_and_no_exponent(self):
        line = P.progress_line(0.5, 1e-07 * 1e7 + 2.5, "cells")
        self.assertEqual("pilot: progress 0.5/3.5 cells", line)
        self.assertEqual((0.5, 3.5, "cells", None), read(line))
        self.assertEqual("pilot: progress 0.0000001", P.progress_line(0.0000001))

    def test_bare_and_state_only_forms(self):
        self.assertEqual((7.0, None, None, None), read(P.progress_line(7)))
        self.assertTrue(STATE.match(P.state_line("converged at step 3400")))
        self.assertEqual("converged at step 3400", STATE.match(P.state_line("converged at step 3400"))["s"])

    def test_a_state_is_folded_to_one_line_and_dropped_when_empty(self):
        line = P.progress_line(1, 2, "steps", "a\n b \t c")
        self.assertEqual("pilot: progress 1/2 steps: a b c", line)
        self.assertEqual("pilot: progress 1/2 steps", P.progress_line(1, 2, "steps", " \n "))

    def test_what_pilot_would_not_read_is_refused(self):
        for args in ((-1,), (1, -2), (float("nan"),), (1, float("inf")), (3, 2), (1, 2, "two words"), (1, 2, "9x"), (1, 2, "")):
            with self.subTest(args=args), self.assertRaises(ValueError):
                P.progress_line(*args)
        with self.assertRaises(ValueError):
            P.state_line("  ")

    def test_print_writes_one_flushed_line(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            P.progress(3, 4, "steps", "x")
            P.state("y")
        self.assertEqual("pilot: progress 3/4 steps: x\npilot: state y\n", out.getvalue())

    def test_that_check_sees_a_loose_copy_of_the_regex(self):
        # The fault: each of these is a line pilot does not read, so a copy of the regex that took it would be loose.
        for line in ("pilot: progress 1,5/3 steps", "pilot: progress 1/3 two words", "pilot: progress 1/3 steps:x",
                     "pilot: progress 1e-05/3 steps", "pilot: progress -1/3"):
            with self.subTest(line=line):
                self.assertIsNone(PERCENT.match(line))
                self.assertIsNone(COUNT.match(line))


if __name__ == "__main__":
    unittest.main()
