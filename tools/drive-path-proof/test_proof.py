"""Tests for proof.py (#2778). Texts are in memory; drive paths are built from parts so the guard does not count them.

    python tools/drive-path-proof/test_proof.py
"""
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import proof  # noqa: E402

D = "D" + ":/"
VALUES = {"rounds": D + "temp/rounds", "datasets": D + "data/sets", "experiments": "C" + ":/temp/e2"}
RR = VALUES["rounds"]
DS = VALUES["datasets"]

PS_HEAD = '$MachinePaths = "$PSScriptRoot/../denoise/machine-paths.ps1"\n'
SH_HEAD = 'source "$(dirname "${BASH_SOURCE[0]}")/../denoise/machine-paths.sh"\nmachine_path ROUNDS rounds\n'
PY_HEAD = ('import os, sys\n'
           'sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))\n'
           'from machine_paths import machine_path\n')


def run(name, old, new, explained=()):
    return proof.compare(name, old, new, VALUES, explained)


class Proves(unittest.TestCase):
    def assertProved(self, name, old, new):
        r = run(name, old, new)
        self.assertEqual(r.errors, [], f"{name}: {r.errors}")
        return r

    def assertCaught(self, name, old, new, text=None):
        r = run(name, old, new)
        self.assertNotEqual(r.errors, [], f"{name} was not caught: {new!r}")
        if text:
            self.assertTrue(any(text in m for _, m in r.errors), r.errors)
        return r


class Python(Proves):
    OLD = (f'import argparse\n'
           f'# scratch is {RR}/i1 and nothing else\n'
           f'SCR = "{RR}/i1"\n'
           f'BIN = f"{{SCR}}/bin/x.exe"\n'
           f'DATA = "{DS}/planetary" + "/opal"\n'
           f'N = 3\n'
           f'def run(a, b):\n'
           f'    return a, b\n'
           f'p = argparse.ArgumentParser()\n'
           f'p.add_argument("--n", default=4, help="the root is {RR}")\n'
           f'run(1, 2)\n'
           f'run(3, 4)\n')
    NEW = (f'import argparse\n' + PY_HEAD +
           f'# scratch is <rounds>/i1 and nothing else\n'
           f'SCR = machine_path("rounds") + "/i1"\n'
           f'BIN = f"{{SCR}}/bin/x.exe"\n'
           f'DATA = f"{{machine_path(\'datasets\')}}/planetary" + "/opal"\n'
           f'N = 3\n'
           f'def run(a, b):\n'
           f'    return a, b\n'
           f'p = argparse.ArgumentParser()\n'
           f'p.add_argument("--n", default=4, help="the root is <rounds>")\n'
           f'run(1, 2)\n'
           f'run(3, 4)\n')

    def test_a_right_conversion_passes_and_its_paths_are_counted(self):
        r = self.assertProved("x.py", self.OLD, self.NEW)
        self.assertEqual((r.paths, r.exact), (4, 4))   # SCR, DATA, the comment and the help text

    def test_the_wrong_key(self):
        self.assertCaught("x.py", self.OLD, self.NEW.replace('machine_path("rounds")', 'machine_path("datasets")'))

    def test_a_changed_suffix(self):
        self.assertCaught("x.py", self.OLD, self.NEW.replace('"/i1"', '"/i2"'))

    def test_a_changed_number(self):
        self.assertCaught("x.py", self.OLD, self.NEW.replace("N = 3", "N = 4"))

    def test_a_changed_option(self):
        self.assertCaught("x.py", self.OLD, self.NEW.replace('"--n"', '"--m"'))

    def test_two_swapped_lines(self):
        self.assertCaught("x.py", self.OLD, self.NEW.replace("run(1, 2)\nrun(3, 4)", "run(3, 4)\nrun(1, 2)"))

    def test_a_changed_comment(self):
        self.assertCaught("x.py", self.OLD, self.NEW.replace("and nothing else", "and more"))

    def test_a_missing_key_is_said(self):
        self.assertCaught("x.py", self.OLD, self.NEW.replace('machine_path("rounds")', 'machine_path("nokey")'), "nokey")

    def test_a_slash_only_difference_is_listed_not_an_error(self):
        old = f'P = "{RR.replace("/", chr(92) * 2)}"\n'
        new = PY_HEAD + 'P = machine_path("rounds")\n'
        r = self.assertProved("x.py", old, new)
        self.assertEqual(len(r.slash), 1)

    def test_a_case_difference_inside_the_value_is_listed(self):
        old = f'P = "{RR.upper()}/x"\n'
        new = PY_HEAD + 'P = machine_path("rounds") + "/x"\n'
        r = self.assertProved("x.py", old, new)
        self.assertEqual(len(r.case), 1)

    def test_a_case_difference_in_the_suffix_is_an_error(self):
        self.assertCaught("x.py", f'P = "{RR}/Bin"\n', PY_HEAD + 'P = machine_path("rounds") + "/bin"\n')

    def test_lower_of_a_constant_is_folded(self):
        self.assertProved("x.py", f'P = "{RR}/a"\n', PY_HEAD + 'P = (machine_path("rounds") + "/A").lower()\n')

    def test_an_explained_line_is_by_hand(self):
        old = f'P = "{D}old/example"\n'
        new = 'P = "<folder>/example"\n'
        entry = ("x.py", old.strip(), new.strip(), "an example folder that never existed")
        r = run("x.py", old, new, [entry])
        self.assertEqual(r.errors, [])
        self.assertEqual(len(r.byhand), 1)
        self.assertEqual(r.used, {0})


class PowerShell(Proves):
    OLD = (f"param([string]$Run = '{RR}/r7')\n"
           f"# the data is {DS}/x\n"
           f"$Out = '{RR}/out'\n"
           f"Set-Location {RR}/deploy\n"
           f"Write-Host \"made $Out\" -ForegroundColor Green\n"
           f"python -u {DS}/a.py run 3 >> run.out\n")
    NEW = (f"param([string]$Run = (& \"$PSScriptRoot/../denoise/machine-paths.ps1\" rounds) + '/r7')\n"
           f"# the data is <datasets>/x\n" + PS_HEAD +
           f"$Out = \"$(& $MachinePaths rounds)/out\"\n"
           f"Set-Location \"$(& $MachinePaths rounds)/deploy\"\n"
           f"Write-Host \"made $Out\" -ForegroundColor Green\n"
           f"python -u \"$(& $MachinePaths datasets)/a.py\" run 3 >> run.out\n")

    def setUp(self):
        # (a parameter default: a value on the command line must still win, so the default is the expression itself)
        self.new = self.NEW.replace(
            "param([string]$Run = (& \"$PSScriptRoot/../denoise/machine-paths.ps1\" rounds) + '/r7')",
            "param([string]$Run = \"$(& \"$PSScriptRoot/../denoise/machine-paths.ps1\" rounds)/r7\")")

    def test_a_right_conversion_passes(self):
        r = self.assertProved("x.ps1", self.OLD, self.new)
        self.assertEqual((r.paths, r.exact), (5, 5))

    def test_the_wrong_key(self):
        self.assertCaught("x.ps1", self.OLD, self.new.replace("$(& $MachinePaths rounds)/out", "$(& $MachinePaths datasets)/out"))

    def test_a_changed_suffix(self):
        self.assertCaught("x.ps1", self.OLD, self.new.replace("/deploy", "/deployed"))

    def test_a_changed_number(self):
        self.assertCaught("x.ps1", self.OLD, self.new.replace("run 3", "run 4"))

    def test_a_changed_option(self):
        self.assertCaught("x.ps1", self.OLD, self.new.replace("Green", "Red"))

    def test_two_swapped_lines(self):
        a = "Set-Location \"$(& $MachinePaths rounds)/deploy\"\n"
        b = "Write-Host \"made $Out\" -ForegroundColor Green\n"
        self.assertCaught("x.ps1", self.OLD, self.new.replace(a + b, b + a))

    def test_a_changed_comment(self):
        self.assertCaught("x.ps1", self.OLD, self.new.replace("the data is", "the info is"))

    def test_a_dollar_that_came_alive(self):
        old = f"$A = '{RR}/$x'\n"
        new = PS_HEAD + '$A = "$(& $MachinePaths rounds)/$x"\n'
        self.assertCaught("x.ps1", old, new, "came alive")

    def test_a_backtick_that_came_alive(self):
        old = f"$A = '{RR}/a`tb'\n"
        new = PS_HEAD + '$A = "$(& $MachinePaths rounds)/a`tb"\n'
        self.assertCaught("x.ps1", old, new, "came alive")

    def test_double_quotes_over_single_with_no_dollar_pass(self):
        self.assertProved("x.ps1", f"$A = '{RR}/a'\n", PS_HEAD + '$A = "$(& $MachinePaths rounds)/a"\n')

    def test_a_null_coalescing_default_is_the_reader(self):
        old = f"$S = ($env:TIANWEN_ROUNDS ?? '{RR}')\n"
        new = PS_HEAD + "$S = (& $MachinePaths rounds)\n"
        self.assertProved("x.ps1", old, new)

    def test_a_slash_only_difference_is_listed(self):
        old = f"$A = '{RR.replace('/', chr(92))}{chr(92)}bin'\n"
        r = self.assertProved("x.ps1", old, PS_HEAD + '$A = "$(& $MachinePaths rounds)\\bin"\n')
        self.assertEqual(len(r.slash), 1)


class Bash(Proves):
    OLD = (f"T={RR}/bin/t.exe\n"
           f"# the data is {DS}/x\n"
           f"O=\"{RR}/out\"\n"
           f"EDGE='{RR}/a b.ser'\n"
           f"run --n 3 \"$T\" \"$O\"\n"
           f"echo done\n")
    NEW = (SH_HEAD + "machine_path DATASETS datasets\n"
           "T=$ROUNDS/bin/t.exe\n"
           "# the data is <datasets>/x\n"
           "O=\"${ROUNDS}/out\"\n"
           "EDGE=\"$ROUNDS/a b.ser\"\n"
           "run --n 3 \"$T\" \"$O\"\n"
           "echo done\n")

    def test_a_right_conversion_passes(self):
        r = self.assertProved("x.sh", self.OLD, self.NEW)
        self.assertEqual((r.paths, r.exact), (4, 4))

    def test_the_wrong_key(self):
        self.assertCaught("x.sh", self.OLD, self.NEW.replace("machine_path ROUNDS rounds", "machine_path ROUNDS datasets"))

    def test_a_changed_suffix(self):
        self.assertCaught("x.sh", self.OLD, self.NEW.replace("/bin/t.exe", "/bin/u.exe"))

    def test_a_changed_number(self):
        self.assertCaught("x.sh", self.OLD, self.NEW.replace("--n 3", "--n 4"))

    def test_a_changed_option(self):
        self.assertCaught("x.sh", self.OLD, self.NEW.replace("--n", "--m"))

    def test_two_swapped_lines(self):
        self.assertCaught("x.sh", self.OLD, self.NEW.replace('run --n 3 "$T" "$O"\necho done\n', 'echo done\nrun --n 3 "$T" "$O"\n'))

    def test_a_changed_comment(self):
        self.assertCaught("x.sh", self.OLD, self.NEW.replace("the data is", "the info is"))

    def test_a_dollar_that_came_alive(self):
        old = f"echo '{RR}/$x'\n"
        new = SH_HEAD + 'echo "$ROUNDS/$x"\n'
        self.assertCaught("x.sh", old, new, "came alive")

    def test_a_backtick_that_came_alive(self):
        old = f"echo '{RR}/`x`'\n"
        new = SH_HEAD + 'echo "$ROUNDS/`x`"\n'
        self.assertCaught("x.sh", old, new, "came alive")


class Guard(unittest.TestCase):
    def test_a_drive_path_is_counted_and_a_regular_expression_is_not(self):
        self.assertEqual(proof.drive_paths("a " + "C" + ":\\x and " + "D" + ":/y and http://z and e:"), 2)
        self.assertEqual(proof.drive_paths(r"re.match(r'\d:\d', s)"), 0)


class ParseCheck(unittest.TestCase):
    """parse_errors must fail on a script PowerShell rejects (a reader line inside param( was missed once)."""

    def _parse(self, text):
        import tempfile
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, "x.ps1")
            with open(path, "w", encoding="utf-8", newline="\n") as f:
                f.write(text)
            return proof.parse_errors([path])

    def test_a_reader_line_inside_param_is_reported(self):
        bad = 'param(\n$MachinePaths = "$PSScriptRoot/m.ps1"\n  [string]$A = "1",\n  [string]$B)\n'
        self.assertNotEqual(self._parse(bad), [])

    def test_a_clean_script_is_not_reported(self):
        good = 'param([string]$A = "1", [string]$B)\n$MachinePaths = "$PSScriptRoot/m.ps1"\n'
        self.assertEqual(self._parse(good), [])


if __name__ == "__main__":
    unittest.main()
