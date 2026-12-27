"""Pins what run-capped.ps1 promises, on real processes: a run that has filled its memory still ends when its time is up, the program gets its arguments as they
were given, its exit code comes back, and what it started ends with it, and with the script. And, reading the script alone, that each line of it that ends a
process says in an evidence comment why what it ends is the script's own.
Windows only, and some fifteen seconds; `.github/workflows/run-capped.yml` runs it on a PR that changes the script.
Run with `python -m unittest tools/test_run_capped.py`."""
import ctypes
import json
import os
import re
import subprocess
import sys
import time
import unittest

_SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "run-capped.ps1")

# Takes memory until not a page is left, and sleeps.
FILL = """
import ctypes, time
allocate = ctypes.windll.kernel32.VirtualAlloc
allocate.restype = ctypes.c_void_p
allocate.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_ulong, ctypes.c_ulong]
for size in (1 << 20, 1 << 16, 1 << 12):
    while allocate(None, size, 0x3000, 4):
        pass
print("full", flush=True)
time.sleep(60)
"""

LEAVE_ONE_BEHIND = """
import subprocess, sys
quiet = subprocess.DEVNULL
print(subprocess.Popen([sys.executable, "-c", "import time; time.sleep(60)"], stdin=quiet, stdout=quiet, stderr=quiet).pid, flush=True)
sys.exit(7)
"""


def command(*args, limit=300, seconds=20):
    return ["pwsh", "-NoProfile", "-File", _SCRIPT, "-LimitMB", str(limit), "-Seconds", str(seconds), sys.executable, *args]


def run(*args, **kwargs):
    return subprocess.run(command(*args, **kwargs), capture_output=True, text=True, encoding="utf-8", timeout=60)


def has_ended(pid):
    """Whether the process is gone, or goes within five seconds."""
    kernel32 = ctypes.WinDLL("kernel32")
    kernel32.OpenProcess.restype = ctypes.c_void_p
    kernel32.WaitForSingleObject.argtypes = [ctypes.c_void_p, ctypes.c_ulong]
    kernel32.CloseHandle.argtypes = [ctypes.c_void_p]
    process = kernel32.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE
    if not process:
        return True
    try:
        return kernel32.WaitForSingleObject(process, 5000) == 0
    finally:
        kernel32.CloseHandle(process)


@unittest.skipUnless(sys.platform == "win32", "run-capped.ps1 uses a Windows job object")
class RunCappedTests(unittest.TestCase):
    def test_each_line_that_ends_a_process_says_whose_it_is(self):
        # pilot's script review reads a script that is handed to it by path, and refuses a line that ends a process without this comment. `//` stands before
        # the `#` because the line is C# in a here-string, where a line that starts with `#` does not compile.
        with open(_SCRIPT, encoding="utf-8") as script:
            ending = [
                line
                for line in script.read().splitlines()
                if re.search(r"\b(TerminateProcess|TerminateJobObject|CloseHandle)\(", line) and " extern " not in line
            ]
        self.assertEqual(len(ending), 3, ending)
        for line in ending:
            self.assertRegex(line, r"// # evidence: \w.*$")

    def test_a_run_that_has_filled_its_memory_ends_when_its_time_is_up(self):
        # The script was in the job it watched once: with no memory left its own runtime went round, and the time was never looked at.
        start = time.monotonic()
        done = run("-c", FILL, seconds=5)
        self.assertIn("full", done.stdout, "premise: " + done.stderr)
        self.assertEqual(done.returncode, 124, done.stdout + done.stderr)
        # Windows counts the request it refused as well, so the most can read a little over the limit.
        self.assertRegex(done.stdout, r"ended after 5 s, its time; it took (29|30)\d MB at most, of 300 allowed")
        self.assertLess(time.monotonic() - start, 30)

    def test_the_program_gets_its_arguments_as_they_were_given(self):
        given = ["a b", 'x"y', "end\\", "with space\\", "", "\\\\server\\a share\\", 'a\\"b', "a\tb", "-verbose", "-LimitMB", "/p:A=b;c"]
        done = run("-c", "import json, sys; print(json.dumps(sys.argv[1:]))", *given)
        self.assertEqual(done.returncode, 0, done.stdout + done.stderr)
        self.assertEqual(json.loads(done.stdout.splitlines()[0]), given)

    def test_the_exit_code_comes_back_and_what_was_left_behind_is_ended(self):
        done = run("-c", LEAVE_ONE_BEHIND)
        self.assertEqual(done.returncode, 7, done.stdout + done.stderr)
        self.assertTrue(has_ended(int(done.stdout.splitlines()[0])))

    def test_the_program_ends_with_the_script(self):
        with subprocess.Popen(command("-c", "import os, time; print(os.getpid(), flush=True); time.sleep(60)"), stdout=subprocess.PIPE, text=True) as script:
            program = int(script.stdout.readline())
            script.kill()
            self.assertTrue(has_ended(program))

    def test_nothing_is_started_where_too_little_is_free(self):
        done = run("-c", "print('started')", limit=1_000_000)
        self.assertEqual(done.returncode, 3, done.stdout + done.stderr)
        self.assertRegex(done.stdout, r"\ANot started: .+\n\Z")


if __name__ == "__main__":
    unittest.main()
