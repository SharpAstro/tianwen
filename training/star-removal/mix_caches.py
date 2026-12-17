"""A training cache whose every cell is taken whole from one of two prepared caches, at even odds (R3u, 2026-11-14).

    python -I mix_caches.py <cache a> <cache b> <out> [--seed 0]
    python -I mix_caches.py --verify <out> [--cells 40]    Q1: the mix read back against its named sources; exit 1 on a miss

The two caches must be prepared from exports that differ only in a draw (the same cells in the same order, the same
star tables and noise-plane flags, and the same stretch: black-point and well-covered settings); R3u's are synth22
(channel spread 3) and synth23 (spread 2). A cache that carries context or catalogue files is refused, since only
tiles.f16 and sigma.f16 are mixed. A cell's tiles and noise
planes are copied byte for byte from the one source its draw names, so every cell of the mix is a cell an export made.
Writes tiles.f16, sigma.f16, the files the two share, and mix.json (the seed, the sources and each cell's source).
Glue only: nothing is computed from the pixels. A stop file <out>/mix.stop ends the copy between blocks.
"""
import json, os, shutil, sys
import numpy as np

SHARED = ["stars.json", "stars.npy", "empty.npy", "sigma_has.npy"]
BLOCK = 64  # cells a write
# The meta.json fields that define the cells and the layout of their files, and the stretch the cells were exported under
# (n2n_smoke BLACK_POINT_KEY, BLACK_POINT_QUANTILE_KEY, WELL_COVERED_KEY: one label per cache, so two stretches never share
# one); the other fields are counts of one export.
DEFINING = ["cells", "slots", "draws", "channels", "keys", "sigma_planes", "context_px", "context_down", "context_draws",
            "catalogue_version", "catalogue_draws", "stretch_black_point_sigma", "stretch_black_point_quantile",
            "stretch_well_covered"]
# A source naming these carries files this tool does not mix (it writes tiles.f16 and sigma.f16 only).
NOT_MIXED = ["context_px", "catalogue_version"]


def verify(out, n):
    m = json.load(open(f"{out}/mix.json"))
    cells = json.load(open(f"{out}/meta.json"))["cells"]
    from_b = set(m["from_b"])
    ok = len(from_b) == cells // 2
    print(f"{len(from_b)} of {cells} cells from {m['b']}, {cells - len(from_b)} from {m['a']}: {'held' if ok else 'MISSED'}")
    differ = 0
    for i in np.random.default_rng(1).choice(cells, n, replace=False):
        for f in ["tiles.f16", "sigma.f16"]:
            per = os.path.getsize(f"{out}/{f}") // cells
            got, own, other = (np.fromfile(f"{r}/{f}", "u1", per, offset=int(i) * per)
                               for r in (out, m["b"] if int(i) in from_b else m["a"], m["a"] if int(i) in from_b else m["b"]))
            same_other = np.array_equal(own, other)
            differ += not same_other
            if not np.array_equal(got, own) or (not same_other and np.array_equal(got, other)):
                ok = False
                print(f"cell {i} {f}: MISSED, not its named source's bytes")
    print(f"{n} cells read back, the two sources differing on {differ} of {2 * n} records: {'held' if ok else 'MISSED'}")
    raise SystemExit(0 if ok else 1)


def mixed_meta(a, b, pick):
    """The mix's meta.json: the one the two sources share, with each cell's row stamps (n2n_smoke.check_cache_rows) from the
    source the cell is taken from, whole as the cell is. Sources that differ in a field that defines the cells (DEFINING) are
    refused; per-export counts (psf01_labels, kernel_labels, stretch_proved, ...) may differ, and the mix keeps a's."""
    metas = [json.load(open(f"{r}/meta.json", encoding="utf-8")) for r in (a, b)]
    for r, m in zip((a, b), metas):
        for k in NOT_MIXED:
            if m.get(k):
                raise SystemExit(f"{r}: meta.json names {k}, so the cache carries context or catalogue files; mix_caches mixes "
                                 f"tiles.f16 and sigma.f16 only and would leave the mix without them")
    sa, sb = (m.pop("row_stamp", None) for m in metas)
    for k in DEFINING:
        if metas[0].get(k) != metas[1].get(k):
            raise SystemExit(f"meta.json field {k} differs between the two caches: they are not the same cells")
    if (sa is None) != (sb is None):
        raise SystemExit("one cache carries row stamps and the other does not (prepared before them): stamp it with "
                         "n2n_smoke.stamp_rows, or prepare it again, then mix")
    if sorted(sa or ()) != sorted(sb or ()):
        raise SystemExit(f"the two caches are stamped for different files ({sorted(sa)} and {sorted(sb)}): they are not the same cells")
    if sa is not None:
        metas[0]["row_stamp"] = {f: [sb[f][i] if p else sa[f][i] for i, p in enumerate(pick)] for f in sa}
    return metas[0]


def main():
    if "--verify" in sys.argv:
        verify(sys.argv[sys.argv.index("--verify") + 1], int(sys.argv[sys.argv.index("--cells") + 1]) if "--cells" in sys.argv else 40)
    args, seed = sys.argv[1:], 0
    if "--seed" in args:
        i = args.index("--seed")
        seed = int(args[i + 1])
        del args[i:i + 2]
    if len(args) != 3:
        raise SystemExit(__doc__)
    a, b, out = args
    for f in SHARED:
        if open(f"{a}/{f}", "rb").read() != open(f"{b}/{f}", "rb").read():
            raise SystemExit(f"{f} differs between the two caches: they are not the same cells")
    cells = json.load(open(f"{a}/meta.json"))["cells"]
    os.makedirs(out, exist_ok=True)
    pick = np.random.default_rng(seed).permutation(cells) < cells // 2  # True: the cell is b's; exactly half of them
    meta = mixed_meta(a, b, pick)
    with open(f"{out}/meta.json", "w", encoding="utf-8") as fh:
        json.dump(meta, fh, indent=1)
    for f in SHARED:
        shutil.copyfile(f"{a}/{f}", f"{out}/{f}")
    for f in ["tiles.f16", "sigma.f16"]:
        size = os.path.getsize(f"{a}/{f}")
        if size != os.path.getsize(f"{b}/{f}") or size % cells:
            raise SystemExit(f"{f}: the two caches' sizes differ or do not divide into {cells} cells")
        per = size // cells
        with open(f"{a}/{f}", "rb") as fa, open(f"{b}/{f}", "rb") as fb, open(f"{out}/{f}.partial", "wb") as fo:
            for start in range(0, cells, BLOCK):
                if os.path.exists(f"{out}/mix.stop"):
                    raise SystemExit("stopped by mix.stop")
                for i in range(start, min(start + BLOCK, cells)):
                    src = fb if pick[i] else fa
                    src.seek(i * per)
                    fo.write(src.read(per))
        os.replace(f"{out}/{f}.partial", f"{out}/{f}")
        print(f"{f}: {cells} cells of {per} bytes", flush=True)
    json.dump({"seed": seed, "a": a, "b": b, "from_b": [int(i) for i in np.flatnonzero(pick)]}, open(f"{out}/mix.json", "w"))
    print(f"mixed: {int(pick.sum())} cells from {b}, {cells - int(pick.sum())} from {a}")


if __name__ == "__main__":
    main()
