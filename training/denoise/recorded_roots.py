"""A record that names folders (a JSON list of inputs a script reads) stays as it was recorded; its `roots` entry says which
settings key each recorded folder stands for, and a script that reads it moves those folders to today's (#2778).

    {"roots": {"rounds": "D:/temp/tianwen-scratch", "scratch": "C:/temp/tianwen-scratch"}, "reads": [...]}

`load_record(path)` is the file read and every string that starts with a recorded folder (slashes and letter case aside)
given the folder `machine_path(key)` names today, the rest of the path as recorded. `swapped_set(path, work)` writes that
record into `work` as dig-set.json and returns its path, for a program that takes the file by name. A record on disk is never
changed, and a record with no `roots` entry comes back as it is.
"""
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from machine_paths import machine_path


def swap_roots(node, roots):
    """`node` (parsed JSON) with each path under a recorded folder of `roots` ({key: the folder it was recorded with}) moved to
    the folder that key names on this machine."""
    swaps = [(recorded.replace("\\", "/").rstrip("/").lower(), machine_path(key)) for key, recorded in roots.items()]

    def one(s):
        t = s.replace("\\", "/")
        for recorded, now in swaps:
            if t.lower().startswith(recorded) and (len(t) == len(recorded) or t[len(recorded)] == "/"):
                return now + t[len(recorded):]
        return s

    def walk(x):
        if isinstance(x, str):
            return one(x)
        if isinstance(x, list):
            return [walk(v) for v in x]
        if isinstance(x, dict):
            return {k: walk(v) for k, v in x.items()}
        return x

    return walk(node)


def load_record(path):
    with open(path, encoding="utf-8") as f:
        record = json.load(f)
    return swap_roots(record, record.get("roots", {}))


def swapped_set(path, work):
    out = os.path.join(str(work), "dig-set.json")
    with open(out, "w", encoding="utf-8") as f:
        json.dump(load_record(path), f, indent=1)
    return out
