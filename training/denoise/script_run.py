"""Runs one of this folder's scripts in the test's own process, for the tests that run the trainer by its command line.

A training run of a few steps on a tiny cache takes 1 to 2 s, and starting a Python that imports torch for it took 2 to 3 s
more; the tests start the trainer over a hundred times. `run_script` takes the command `subprocess.run` took and answers as
it did (returncode, stdout, stderr), and the script's own `__main__` block still parses the command line. A run that has to
be killed, or that needs a patched interpreter, still needs a process of its own.

The CPU only, as every test here: two runs of one seed then agree to the bit on any machine.
"""
import contextlib
import gc
import io
import os
import runpy
import subprocess
import sys
import traceback

# Before torch first asks for a device. "-1" and not "": Windows drops a variable set to the empty string.
os.environ["CUDA_VISIBLE_DEVICES"] = "-1"


def run_script(command, cwd=None, check=False):
    """The CompletedProcess of `command` (sys.executable, a script of this folder, its arguments), run here. `check` raises
    on a failure, as subprocess.run does, with what the script said."""
    torch = sys.modules.get("torch")      # a test that needs no torch starts none: the script imports it when it must
    if command[0] != sys.executable or not command[1].endswith(".py"):
        raise ValueError(f"not a script's command line: {command[:2]}")
    if torch and torch.cuda.is_available():
        raise RuntimeError("the tests run on the CPU, and torch has the GPU: it was asked for before script_run was imported")
    out, err, code = io.StringIO(), io.StringIO(), 0
    argv, folder, path = sys.argv, os.getcwd(), list(sys.path)
    here = os.path.dirname(os.path.abspath(command[1]))
    # The script imports this folder's modules afresh, as a process would, and the test's own come back after: one of them
    # keeps the channel count of the last cache it opened.
    held = {n: m for n, m in sys.modules.items() if n.startswith("n2n_")}
    for name in held:
        del sys.modules[name]
    state = (torch.get_rng_state(), torch.get_num_threads()) if torch else None
    sys.argv = list(command[1:])
    sys.path.insert(0, here)
    try:
        if cwd:
            os.chdir(cwd)
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            try:
                runpy.run_path(command[1], run_name="__main__")
            except SystemExit as stop:
                # As the interpreter does: None is 0, a number is the code, and anything else is printed and is 1.
                code = 0 if stop.code is None else stop.code if isinstance(stop.code, int) else 1
                if code == 1 and not isinstance(stop.code, int):
                    print(stop.code, file=sys.stderr)
            except Exception:
                code = 1
                traceback.print_exc()
    finally:
        sys.argv, sys.path[:] = argv, path
        for name in [n for n in sys.modules if n.startswith("n2n_")]:
            del sys.modules[name]
        sys.modules.update(held)
        os.chdir(folder)
        if state:
            torch.set_rng_state(state[0])
            torch.set_num_threads(state[1])
        gc.collect()      # the run's memmaps: while one is open, Windows lets no test replace or delete its file
    if check and code:
        raise RuntimeError(f"{os.path.basename(command[1])} ended with {code}:\n{err.getvalue()[-3000:]}")
    return subprocess.CompletedProcess(command, code, out.getvalue(), err.getvalue())
