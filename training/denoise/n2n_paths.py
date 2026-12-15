"""Where this machine keeps the prepared caches and the bakes, stated once, in the settings file.

Every scorer used to carry its own scratch-drive literals, so when the scratch root moved (2026-08) three
scripts kept a default pointing at a directory that no longer existed and five more had `EVAL` constants nobody
could run without editing them. The trainer's own `--cache` is REQUIRED rather than defaulted, deliberately: a
default that points at a sibling dataset is how the v14 scoring ran cross-bake and reported a plausible table for
the wrong tiles (see the note at the top of n2n_metrics.py). The scorers name their arms by cache NAME and resolve
them here.

The two roots come from machine_paths.py, which reads the settings file (`machine-paths.json` in TianWen's data folder,
or the file TIANWEN_MACHINE_PATHS names; the keys are explained in machine-paths.example.json):

- `scratch` / TIANWEN_SCRATCH: the prepared caches (`tiles.f16` + `meta.json` + the `.pt` checkpoints the trainer
  saves beside them);
- `datasets` / TIANWEN_DATASETS: the bakes the caches were prepared from, each with its `tiles-manifest.jsonl`.

Each root is resolved only when it is asked for (SCRATCH, DATASETS, cache(), bake()), so a script that needs only
the caches does not stop over datasets. A root nobody states stops the script, naming the key, the file and the
variable; there is no guessed default, since a wrong one has cost a scored table.
"""
import os

from machine_paths import machine_path


def __getattr__(name):
    if name == "SCRATCH":
        return machine_path("scratch")
    if name == "DATASETS":
        return machine_path("datasets")
    raise AttributeError(f"module {__name__!r} has no attribute {name!r}")


def cache(name):
    """A prepared cache under the scratch root, e.g. cache("n2n-d8") for the shipped arm."""
    return os.path.join(machine_path("scratch"), name)


def bake(name):
    """A dataset bake under the datasets root, e.g. bake("2025-2026-darkscaled")."""
    return os.path.join(machine_path("datasets"), name)
