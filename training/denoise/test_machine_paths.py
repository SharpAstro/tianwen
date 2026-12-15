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
        env["LOCALAPPDATA"] = os.path.join(self.home, "AppData", "Local")
        env["XDG_DATA_HOME"] = os.path.join(self.home, ".local", "share")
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

    def test_key_is_matched_by_case_in_every_reader(self):
        capital = os.path.join(self.temp, "capital.json")
        with open(capital, "w", encoding="utf-8") as f:
            json.dump({"Scratch": "the wrong case"}, f)
        both = os.path.join(self.temp, "both.json")
        with open(both, "w", encoding="utf-8") as f:
            json.dump({"scratch": "the right case", "Scratch": "the wrong case"}, f)
        for reader in self.each_reader():
            self.assert_stops(reader, "scratch", self.env(TIANWEN_MACHINE_PATHS=capital), capital, "TIANWEN_SCRATCH")
            self.assert_stops(reader, "Scratch", self.env(TIANWEN_MACHINE_PATHS=self.settings), self.settings, "TIANWEN_SCRATCH")
            code, out, err = reader.run("scratch", self.env(TIANWEN_MACHINE_PATHS=both))
            self.assertEqual(code, 0, err)
            self.assertEqual(out.decode("utf-8").rstrip("\r\n"), "the right case")

    def host_data_root(self):
        """TianWen's data folder on this host, under the test's own home (the env() below points the host's variables there)."""
        if sys.platform == "win32":
            return os.path.join(self.home, "AppData", "Local", "TianWen")
        if sys.platform == "darwin":
            return os.path.join(self.home, "Library", "Application Support", "TianWen")
        return os.path.join(self.home, ".local", "share", "TianWen")

    def write_settings_in(self, folder, scratch):
        os.makedirs(folder, exist_ok=True)
        with open(os.path.join(folder, "machine-paths.json"), "w", encoding="utf-8") as f:
            json.dump({"scratch": scratch}, f)

    def test_missing_default_file_stops_naming_it(self):
        default = os.path.join(self.host_data_root(), "machine-paths.json")
        for reader in self.each_reader():
            self.assert_stops(reader, "scratch", self.env(), default, "TIANWEN_SCRATCH")

    def test_default_file_is_machine_paths_json_in_the_host_data_folder(self):
        folder = self.host_data_root()
        self.write_settings_in(folder, "from the data folder")
        try:
            for reader in self.each_reader():
                code, out, err = reader.run("scratch", self.env())
                self.assertEqual(code, 0, err)
                self.assertEqual(out.decode("utf-8").rstrip("\r\n"), "from the data folder")
        finally:
            shutil.rmtree(self.home, ignore_errors=True)
            os.makedirs(self.home)

    def test_data_root_variable_moves_the_default_file(self):
        root = os.path.join(self.temp, "other root")
        self.write_settings_in(root, "from the named root")
        for reader in self.each_reader():
            code, out, err = reader.run("scratch", self.env(TIANWEN_DATA_ROOT=root))
            self.assertEqual(code, 0, err)
            self.assertEqual(out.decode("utf-8").rstrip("\r\n"), "from the named root")

    def test_blank_data_root_is_ignored(self):
        default = os.path.join(self.host_data_root(), "machine-paths.json")
        for reader in self.each_reader():
            self.assert_stops(reader, "scratch", self.env(TIANWEN_DATA_ROOT="  "), default, "TIANWEN_SCRATCH")

    def test_machine_paths_variable_wins_over_the_data_root(self):
        root = os.path.join(self.temp, "losing root")
        self.write_settings_in(root, "from the data root")
        for reader in self.each_reader():
            code, out, err = reader.run("scratch", self.env(TIANWEN_DATA_ROOT=root, TIANWEN_MACHINE_PATHS=self.settings))
            self.assertEqual(code, 0, err)
            self.assertEqual(out.decode("utf-8").rstrip("\r\n"), SETTINGS["scratch"])

    def test_data_root_on_each_platforms_counterpart(self):
        sys.path.insert(0, HERE)
        try:
            import machine_paths
        finally:
            sys.path.remove(HERE)
        home = os.path.expanduser("~")
        cases = [
            ("win32", {"LOCALAPPDATA": os.path.join("C:", os.sep, "L")}, os.path.join("C:", os.sep, "L", "TianWen")),
            ("linux", {"XDG_DATA_HOME": "/x"}, os.path.join("/x", "TianWen")),
            ("linux", {}, os.path.join(home, ".local", "share", "TianWen")),
            ("darwin", {}, os.path.join(home, "Library", "Application Support", "TianWen")),
        ]
        saved_env, saved_platform = dict(os.environ), sys.platform
        try:
            for platform, extra, expected in cases:
                with self.subTest(platform=platform, env=extra):
                    for k in ("TIANWEN_DATA_ROOT", "LOCALAPPDATA", "XDG_DATA_HOME"):
                        os.environ.pop(k, None)
                    os.environ.update(extra)
                    sys.platform = platform
                    self.assertEqual(machine_paths.data_root(), expected)
        finally:
            sys.platform = saved_platform
            os.environ.clear()
            os.environ.update(saved_env)

    def test_powershell_data_root_on_each_platforms_counterpart(self):
        # $IsWindows and $IsMacOS are constants pwsh will not let a caller set, so each case runs a copy of the
        # reader with the two replaced by literals. Nothing else in the copy differs from the tracked file.
        reader = next((r for r in self.readers if r.name == "pwsh"), None)
        if reader is None:
            self.skipTest("pwsh is not installed")
        with open(os.path.join(HERE, "machine-paths.ps1"), encoding="utf-8") as f:
            source = f.read()
        for name in ("$IsWindows", "$IsMacOS"):
            self.assertEqual(source.count(name), 1, name)
        cases = [
            ("windows", "LOCALAPPDATA", ("local",)),
            ("windows", None, ("home", "AppData", "Local")),
            ("linux", "XDG_DATA_HOME", ("xdg",)),
            ("linux", None, ("home", ".local", "share")),
            ("macos", None, ("home", "Library", "Application Support")),
        ]
        for i, (platform, variable, parts) in enumerate(cases):
            with self.subTest(platform=platform, variable=variable):
                root = os.path.join(self.temp, f"platform{i}")
                home, base = os.path.join(root, "home"), os.path.join(root, *parts)
                os.makedirs(home)
                self.write_settings_in(os.path.join(base, "TianWen"), f"case {i}")
                script = os.path.join(root, "machine-paths.ps1")
                with open(script, "w", encoding="utf-8") as f:
                    f.write(source.replace("$IsWindows", "$true" if platform == "windows" else "$false")
                            .replace("$IsMacOS", "$true" if platform == "macos" else "$false"))
                env = self.env(HOME=home, USERPROFILE=home)
                for name in ("LOCALAPPDATA", "XDG_DATA_HOME"):
                    env.pop(name)
                if variable:
                    env[variable] = base
                command = reader.build_command("scratch")
                command[command.index("-File") + 1] = script
                p = subprocess.run(command, env=env, capture_output=True, timeout=TIMEOUT)
                self.assertEqual(p.returncode, 0, p.stderr.decode("utf-8", "replace"))
                self.assertEqual(p.stdout.decode("utf-8").strip(), f"case {i}")

    def test_named_file_that_does_not_exist_stops_naming_it(self):
        for reader in self.each_reader():
            self.assert_stops(reader, "scratch", self.env(TIANWEN_MACHINE_PATHS=self.no_file), self.no_file, "TIANWEN_SCRATCH")

    def test_n2n_paths_resolves_each_root_only_when_asked(self):
        code = "\n".join([
            "import n2n_paths",
            "print(n2n_paths.cache('c'))",
            "try:",
            "    n2n_paths.DATASETS",
            "except SystemExit as e:",
            "    print('stopped', e)",
        ])
        p = subprocess.run([sys.executable, "-c", code], cwd=HERE, timeout=TIMEOUT, capture_output=True, text=True,
                           env=self.env(TIANWEN_MACHINE_PATHS=self.no_file, TIANWEN_SCRATCH="s"))
        self.assertEqual(p.returncode, 0, p.stderr)
        lines = p.stdout.splitlines()
        self.assertEqual(lines[0], os.path.join("s", "c"))
        self.assertIn("TIANWEN_DATASETS", lines[1])


if __name__ == "__main__":
    unittest.main()
