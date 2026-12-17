"""Every Python test under training/, each file in a process of its own, on the CPU: what CI's test-training job runs.

    python training/run_tests.py [--jobs 4] [a part of a file's name ...]

The trainer is a set of scripts with state of their own, so no file's tests can lean on another's; that also lets several run
at once, each with its share of the cores. A file's whole output is printed when it fails, and every file's time always. Kept
out: retrain/frozen, the scripts past rounds ran, which nobody changes.
"""
import argparse
import os
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

HERE = Path(__file__).resolve().parent


def run(path, threads):
    # Some files are unittest's and some are a script of asserts; python -m unittest finds nothing in the second and says OK.
    suite = "unittest.TestCase" in path.read_text(encoding="utf-8")
    command = [sys.executable, *(["-m", "unittest", "-v", path.stem] if suite else [path.name])]
    env = {**os.environ, "CUDA_VISIBLE_DEVICES": "-1", "PYTHONDONTWRITEBYTECODE": "1", "PYTHONIOENCODING": "utf-8",
           **{f"{lib}_NUM_THREADS": str(threads) for lib in ("OMP", "MKL", "OPENBLAS")}}
    began = time.perf_counter()
    done = subprocess.run(command, cwd=path.parent, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                          encoding="utf-8", errors="replace")
    # Python 3.12 and later end with 5 when a suite held no test at all: a failure here too.
    return path, done.returncode, time.perf_counter() - began, done.stdout


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("names", nargs="*", help="run only the files whose name holds one of these")
    p.add_argument("--jobs", type=int, default=1, help="files at once; the cores are shared out between them")
    args = p.parse_args()
    files = [f for f in sorted(HERE.glob("*/test_*.py")) if not args.names or any(n in f.name for n in args.names)]
    if not files:
        raise SystemExit("no test file by that name")
    # The longest first, by what they took when this was written, so that none is left to run alone at the end.
    slow = ["test_n2n_functional", "test_n2n_save_best", "test_n2n_context", "test_n2n_catalogue", "test_n2n_mono_as_rgb"]
    files.sort(key=lambda f: slow.index(f.stem) if f.stem in slow else len(slow))
    threads, began = max(1, (os.cpu_count() or 1) // args.jobs), time.perf_counter()
    failed = []
    with ThreadPoolExecutor(args.jobs) as pool:
        for path, code, seconds, output in pool.map(lambda f: run(f, threads), files):
            name = path.relative_to(HERE).as_posix()
            print(f"{'ok    ' if code == 0 else 'FAILED'} {seconds:6.1f} s  {name}", flush=True)
            if code:
                failed.append(name)
                print(output, flush=True)
    print(f"{len(files) - len(failed)} of {len(files)} files passed in {time.perf_counter() - began:.0f} s"
          + (f"; failed: {', '.join(failed)}" if failed else ""))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
