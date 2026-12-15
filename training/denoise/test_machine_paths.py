"""Tests for the settings-file readers (issue #2777): machine_paths.py, machine-paths.ps1 and machine-paths.sh.

Plain unittest, run by hand: `python training/denoise/test_machine_paths.py`. Each reader runs as a process
against one made-up settings file in a temporary folder, and they must give the same answers. A shell that is not
installed is skipped, and the skip says so.
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
TIMEOUT = 120

# Values as a person would write them; none may be changed on the way out.
SETTINGS = {
    "_scratch": "a comment, never an answer",
    "scratch": "/made/up/scratch",
    "datasets": "mixed\\slashes/and spaces\\kept as written",
    "fast_scratch": "relative/dir",
}


def _git_bash():
    """Git's bash: on Windows a bare bash is WSL's, so find Git from `git --exec-path`."""
    if os.name != "nt":
        return shutil.which("bash")
    git = shutil.which("git")
    if not git:
        return None
    exec_path = subprocess.run([git, "--exec-path"], capture_output=True, text=True, timeout=TIMEOUT).stdout.strip()
    root = os.path.dirname(os.path.dirname(os.path.dirname(exec_path)))
    for rel in ("bin", "usr/bin"):
        candidate = os.path.join(root, rel, "bash.exe")
        if os.path.isfile(candidate):
            return candidate
    return None


def _bash_path(path):
    """A Windows path as Git's bash takes it as a script argument."""
    return path.replace("\\", "/") if os.name == "nt" else path


class Reader:
    """One reader run as a process: run(key, env) -> (exit code, stdout bytes, stderr text)."""

    def __init__(self, name, build_command):
        self.name = name
        self.build_command = build_command

    def run(self, key, env):
        p = subprocess.run(self.build_command(key), env=env, capture_output=True, timeout=TIMEOUT, cwd=self.cwd)
        return p.returncode, p.stdout, p.stderr.decode("utf-8", "replace")

    cwd = None


class MachinePathsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.mkdtemp(prefix="machine-paths-test-")
        cls.home = os.path.join(cls.temp, "home")
        os.makedirs(cls.home)
        cls.settings = os.path.join(cls.temp, "settings.local.json")
        with open(cls.settings, "w", encoding="utf-8") as f:
            json.dump(SETTINGS, f)
        cls.no_file = os.path.join(cls.temp, "nowhere.json")
        cls.driver = os.path.join(cls.temp, "driver.sh")
        with open(cls.driver, "w", newline="\n") as f:
            f.write(
                "set -u\n"
                f'source "{_bash_path(HERE)}/machine-paths.sh"\n'
                'machine_path VALUE "$1"\n'
                'printf "%s\\n" "$VALUE"\n'
                'echo "reached the end" >&2\n'
            )
        cls.readers = [Reader("python", lambda key: [sys.executable, "-I", os.path.join(HERE, "machine_paths.py"), key])]
        pwsh = shutil.which("pwsh")
        if pwsh:
            cls.readers.append(Reader("pwsh", lambda key: [pwsh, "-NoProfile", "-NonInteractive", "-File", os.path.join(HERE, "machine-paths.ps1"), key]))
        bash = _git_bash()
        if bash:
            cls.readers.append(Reader("bash", lambda key: [bash, cls.driver, key]))
        cls.skipped = [n for n, found in (("pwsh", pwsh), ("bash", bash)) if not found]

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.temp, ignore_errors=True)

    def env(self, **extra):
        env = {k: v for k, v in os.environ.items() if not k.startswith("TIANWEN_")}
        env["HOME"] = env["USERPROFILE"] = self.home
        env.update(extra)
        return env

    def each_reader(self):
        for reader in self.readers:
            with self.subTest(reader=reader.name):
                yield reader

    def test_a_shell_that_is_missing_is_said_so(self):
        for name in self.skipped:
            print(f"skipped: {name} is not installed, so its reader is not tested", file=sys.stderr)

    def test_value_is_returned_exactly_as_written(self):
        for reader in self.each_reader():
            for key, value in SETTINGS.items():
                if key.startswith("_"):
                    continue
                code, out, err = reader.run(key, self.env(TIANWEN_MACHINE_PATHS=self.settings))
                self.assertEqual(code, 0, err)
                self.assertEqual(out.decode("utf-8").rstrip("\r\n"), value)

    def test_python_writes_one_lf_and_no_cr(self):
        code, out, _ = self.readers[0].run("datasets", self.env(TIANWEN_MACHINE_PATHS=self.settings))
        self.assertEqual(code, 0)
        self.assertEqual(out, SETTINGS["datasets"].encode("utf-8") + b"\n")

    def test_variable_wins_over_the_file(self):
        for reader in self.each_reader():
            code, out, err = reader.run("scratch", self.env(TIANWEN_MACHINE_PATHS=self.settings, TIANWEN_SCRATCH="from\\the variable"))
            self.assertEqual(code, 0, err)
            self.assertEqual(out.decode("utf-8").rstrip("\r\n"), "from\\the variable")

    def test_variable_answers_with_no_file_at_all(self):
        for reader in self.each_reader():
            code, out, err = reader.run("scratch", self.env(TIANWEN_MACHINE_PATHS=self.no_file, TIANWEN_SCRATCH="only/variable"))
            self.assertEqual(code, 0, err)
            self.assertEqual(out.decode("utf-8").rstrip("\r\n"), "only/variable")

    def assert_stops(self, reader, key, env, file, variable):
        code, out, err = reader.run(key, env)
        self.assertNotEqual(code, 0, "the reader must stop")
        self.assertEqual(out.strip(), b"", "nothing on stdout when it stops")
        self.assertNotIn("reached the end", err, "the calling shell must have ended")
        for needle in (f"'{key}'", file, variable):
            self.assertIn(needle, err)

    def test_missing_key_stops_naming_key_file_and_variable(self):
        for reader in self.each_reader():
            self.assert_stops(reader, "reports", self.env(TIANWEN_MACHINE_PATHS=self.settings), self.settings, "TIANWEN_REPORTS")

    def test_comment_key_is_never_an_answer(self):
        for reader in self.each_reader():
            self.assert_stops(reader, "_scratch", self.env(TIANWEN_MACHINE_PATHS=self.settings), self.settings, "TIANWEN__SCRATCH")

    def test_missing_default_file_stops_naming_it(self):
        default = os.path.join(self.home, ".tianwen", "machine-paths.local.json")
        for reader in self.each_reader():
            self.assert_stops(reader, "scratch", self.env(), default, "TIANWEN_SCRATCH")

    def test_named_file_that_does_not_exist_stops_naming_it(self):
        for reader in self.each_reader():
            self.assert_stops(reader, "scratch", self.env(TIANWEN_MACHINE_PATHS=self.no_file), self.no_file, "TIANWEN_SCRATCH")

    def test_n2n_paths_resolves_each_root_only_when_asked(self):
        code = (
            "import n2n_paths, os\n"
            "print(n2n_paths.cache('c'))\n"
            "try:\n"
            "    n2n_paths.DATASETS\n"
            "except SystemExit as e:\n"
            "    print('stopped:', e)\n"
        )
        p = subprocess.run([sys.executable, "-c", code], cwd=HERE, timeout=TIMEOUT, capture_output=True, text=True,
                           env=self.env(TIANWEN_MACHINE_PATHS=self.no_file, TIANWEN_SCRATCH="s"))
        self.assertEqual(p.returncode, 0, p.stderr)
        lines = p.stdout.splitlines()
        self.assertEqual(lines[0], os.path.join("s", "c"))
        self.assertIn("TIANWEN_DATASETS", lines[1])


if __name__ == "__main__":
    unittest.main()
