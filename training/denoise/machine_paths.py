"""Where this machine keeps things, read from the one settings file (issue #2777).

    from machine_paths import machine_path
    scratch = machine_path("scratch")

The value comes from, in this order:

1. the environment variable `TIANWEN_` + the key in upper snake case (`scratch` -> `TIANWEN_SCRATCH`), if set and
   not empty;
2. the key in the settings file: `machine-paths.json` in TianWen's data folder (see data_root), or the file
   `TIANWEN_MACHINE_PATHS` names. The value is returned exactly as written (no slash is changed);
3. otherwise the script stops (SystemExit) and says which key, which file and which variable. There is never a
   guessed default: a wrong one has cost a scored table for the wrong tiles (see n2n_paths.py).

Keys starting with an underscore are comments in the file and are never answers.

Run as a program with a key it prints the value and one newline (no CR, also on Windows), for the bash reader:
`python -I machine_paths.py scratch`. The keys are explained in machine-paths.example.json.
"""
import json
import os
import sys

FILE_VARIABLE = "TIANWEN_MACHINE_PATHS"
DATA_ROOT_VARIABLE = "TIANWEN_DATA_ROOT"
FILE_NAME = "machine-paths.json"


def variable_name(key):
    """The environment variable for a key: TIANWEN_ plus the key in upper snake case."""
    return "TIANWEN_" + key.upper()


def data_root():
    """TianWen's data folder, by the rule of TianWenDataRoot in the apps.

    The folder TIANWEN_DATA_ROOT names (not blank), else `TianWen` in the per-user data folder: %LOCALAPPDATA% on
    Windows, $XDG_DATA_HOME or ~/.local/share on Linux, ~/Library/Application Support on macOS.
    """
    named = os.environ.get(DATA_ROOT_VARIABLE)
    if named and named.strip():
        return os.path.abspath(named)
    if sys.platform == "win32":
        base = os.environ.get("LOCALAPPDATA") or os.path.join(os.path.expanduser("~"), "AppData", "Local")
    elif sys.platform == "darwin":
        base = os.path.join(os.path.expanduser("~"), "Library", "Application Support")
    else:
        base = os.environ.get("XDG_DATA_HOME") or os.path.join(os.path.expanduser("~"), ".local", "share")
    return os.path.join(base, "TianWen")


def settings_file():
    """The settings file this process reads: the one TIANWEN_MACHINE_PATHS names, else machine-paths.json in the data folder."""
    named = os.environ.get(FILE_VARIABLE)
    if named:
        return named
    return os.path.join(data_root(), FILE_NAME)


def _stop(key, file, why):
    raise SystemExit(
        f"machine_paths: no value for '{key}': {why}. Set the variable {variable_name(key)}, or put "
        f"\"{key}\" in the settings file {file} (the file is named by {FILE_VARIABLE}, else it is "
        f"{FILE_NAME} in TianWen's data folder; see machine-paths.example.json)."
    )


def machine_path(key):
    """The folder this machine keeps for `key`; stops the script, naming key, file and variable, when none is stated."""
    from_variable = os.environ.get(variable_name(key))
    if from_variable:
        return from_variable
    file = settings_file()
    if key.startswith("_"):
        _stop(key, file, "a key starting with an underscore is a comment")
    if not os.path.isfile(file):
        _stop(key, file, "the settings file does not exist")
    try:
        with open(file, encoding="utf-8-sig") as f:
            settings = json.load(f)
    except (OSError, ValueError) as e:
        _stop(key, file, f"the settings file cannot be read ({e})")
    value = settings.get(key) if isinstance(settings, dict) else None
    if not isinstance(value, str) or not value:
        _stop(key, file, "the settings file does not hold it")
    return value


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("usage: python machine_paths.py <key>")
    sys.stdout.buffer.write(machine_path(sys.argv[1]).encode("utf-8") + b"\n")
