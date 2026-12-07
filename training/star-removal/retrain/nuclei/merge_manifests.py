"""One export root's manifests out of several (#1658, the kept-nuclei arm): every row of the BASE roots whose session is
not re-exported, then every row of the REPLACEMENT roots, for tiles-manifest.jsonl and degradations.jsonl (the two a
trainer's --prepare reads; injections.jsonl is left out, as a prepare never reads it). A session in a replacement root
replaces that session's rows in every base root, whole. Glue: rows are copied as they are, never rewritten.

    python -I merge_manifests.py <out root> --base <root> [<root> ...] --replace <root> [<root> ...]
"""
import argparse
import json
import os

FILES = ("tiles-manifest.jsonl", "degradations.jsonl")


def sessions_of(root):
    with open(os.path.join(root, "degradations.jsonl"), encoding="utf-8") as f:
        return {json.loads(line)["SessionId"] for line in f if line.strip()}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("out")
    ap.add_argument("--base", nargs="+", required=True)
    ap.add_argument("--replace", nargs="+", required=True)
    a = ap.parse_args()
    replaced = set().union(*(sessions_of(r) for r in a.replace))
    os.makedirs(a.out, exist_ok=True)
    for name in FILES:
        kept = dropped = added = 0
        with open(os.path.join(a.out, name), "w", encoding="utf-8", newline="\n") as out:
            for root in a.base:
                with open(os.path.join(root, name), encoding="utf-8") as f:
                    for line in f:
                        if not line.strip():
                            continue
                        if json.loads(line)["SessionId"] in replaced:
                            dropped += 1
                            continue
                        out.write(line if line.endswith("\n") else line + "\n")
                        kept += 1
            for root in a.replace:
                with open(os.path.join(root, name), encoding="utf-8") as f:
                    for line in f:
                        if line.strip():
                            out.write(line if line.endswith("\n") else line + "\n")
                            added += 1
        print(f"{name}: {kept} base rows kept, {dropped} dropped for {len(replaced)} re-exported sessions, {added} added")


if __name__ == "__main__":
    main()
