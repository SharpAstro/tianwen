"""Noise2Noise smoke run on the calgated archive: does a denoiser actually learn anything?

Reads the P0 tiles as stored (post-stretch [0,1], CHW fp16) and never re-implements
preprocessing, per DatasetTileExporter's zero-skew contract. Trains sub -> different sub of
the SAME cell, then asks the only question that matters: measured against the session
master (integrated from ~120 subs, so ~9x less noise), is a denoised sub closer than the
raw sub was, and does it beat a tuned Gaussian blur?

Staged so the slow part happens once:
  --prepare   pack the chosen sessions' tiles from the USB spindle into one NVMe memmap
  --train     train from that memmap
  --eval      score held-out sessions + write comparison PNGs

A pair of subs can only be made so quiet: 8 subs per cell caps the disjoint average at 4v4,
which measured 2.96x the master's own background noise, while the model is DEPLOYED on the
master itself. --half-pairs closes most of that by training on the exported half-masters, each
integrating an interleaved half of the session, measured at ~1.41x the master. Use n2n_depth.py
to re-measure rather than assuming 1/sqrt(n): the halves carry correlated residue that ideal
shot-noise scaling does not predict, and the sqrt(n) figure is the optimistic bound, not the
level.
"""
import argparse
import copy
import hashlib
import json
import os
import random
import struct
import time
from collections import defaultdict, deque

import numpy as np

from pilot_progress import progress as pilot_progress, state as pilot_state

TILE, CH = 256, 3
BORDER = 16          # AiNafnetInputs.StitchBorderPx: no output pixel ever comes from a chunk edge
BYTES = CH * TILE * TILE * 2
SUBS_PER_CELL = 8
VAL_WINDOW = 3        # --schedule plateau judges the mean of this many consecutive held-out scores
MIX_LEVELS = (1, 2, 4)   # subs averaged per side; 8 subs per cell caps the disjoint pair at 4
HALF = "half"            # the half-master regime, which is not a count of subs
SYNTH = "synth"          # supervised against slot 0, only meaningful on an injected cache

# Cache slot map. Subs occupy 1..SUBS_PER_CELL so a sub index doubles as its slot.
SLOT_MASTER = 0
SLOT_HALF_A = SUBS_PER_CELL + 1
SLOT_HALF_B = SUBS_PER_CELL + 2
SLOTS_SUBS_ONLY = SUBS_PER_CELL + 1     # what every cache before the half-master bake had
SLOTS_WITH_HALVES = SUBS_PER_CELL + 3


def use_channels(channels):
    """Set the tile channel count every reader, the model and the metrics take (H7: a mono cache is one channel).

    One process works on one cache, so the count is the module's, set from the cache it opened (`open_tiles`), the
    checkpoint it loaded (`load_model`) or `--channels` at prepare; every script reads `S.CH` at call time and follows.
    """
    global CH, BYTES
    if channels not in (1, 3):
        raise SystemExit(f"a cache holds 1 or 3 channels, not {channels}")
    CH = int(channels)
    BYTES = CH * TILE * TILE * 2


def open_tiles(cache, meta):
    """The tile memmap at whatever slot and channel count this cache was written with.

    A cache predating the half-master slots carries no `slots` key, so it reads back as 9 and
    keeps working, and one predating H7 carries no `channels` key, so it reads back as 3. Every
    script goes through here rather than restating the shape, which is what makes adding a slot a
    one-line change instead of a seven-file sweep.
    """
    use_channels(meta.get("channels", 3))
    return np.memmap(os.path.join(cache, "tiles.f16"), dtype=np.float16, mode="r",
                     shape=(meta["cells"], meta.get("slots", SLOTS_SUBS_ONLY), CH, TILE, TILE))


def open_cache(cache):
    """(mm, meta) in one call, for the scripts that want both."""
    meta = json.load(open(os.path.join(cache, "meta.json"), encoding="utf-8"))
    return open_tiles(cache, meta), meta


# E16's per-pixel conditioning plane (docs/plans/denoiser-training.md, run log "Detail kept"): one channel of
# fp16 beside its tile, named by ONE rule (DatasetDegradationExporter.SigmaPathFor in C#: the tile's .f16
# replaced by .sigma.f16), computed by StretchedNoise.Plane in C# and only READ here, so the plane a model
# trains on and the one the runner computes at inference come from the same code. --prepare packs every slot's
# plane it finds into sigma.f16, aligned with tiles.f16, and sigma_has.npy says which slots have one.
TILE_EXT = ".f16"
SIGMA_EXT = ".sigma.f16"
SIGMA_FILE = "sigma.f16"
SIGMA_HAS_FILE = "sigma_has.npy"
# A plane value per unit of stretched sigma: StretchedNoise.PlaneScale in C# (the scalar plane's convention, 0.6745
# sigma for pure noise, times SIGMA_SCALE). Planes arrive in these units; divide to read a sigma back.
PLANE_SCALE = 0.6745 * 100.0


def sigma_path_for(rel):
    """A tile's conditioning-plane sidecar: the C# SigmaPathFor rule, verbatim."""
    if not rel.endswith(TILE_EXT):
        raise ValueError(f"{rel} is not a {TILE_EXT} tile")
    return rel[:-len(TILE_EXT)] + SIGMA_EXT


def open_sigma(cache, meta):
    """(planes, has): planes [cells, slots, TILE, TILE] fp16 and has [cells, slots] bool, or (None, None) for a
    cache prepared without any plane."""
    if not meta.get("sigma_planes"):
        return None, None
    planes = np.memmap(os.path.join(cache, SIGMA_FILE), dtype=np.float16, mode="r",
                       shape=(meta["cells"], meta.get("slots", SLOTS_SUBS_ONLY), TILE, TILE))
    return planes, np.load(os.path.join(cache, SIGMA_HAS_FILE))


# R2d's D4 loss mask (docs/plans/star-remover-training.md): one channel of fp16 beside each injected draw, named by
# StarRemovalMasks.KeepPathFor in C# (the tile's .f16 replaced by .keep.f16), 0 on the sky near a source the plate itself
# kept and 1 elsewhere, computed by the eval's own rule and only READ here. --prepare-keep packs the draws' masks into
# keep.u8 beside an existing cache, [cells, draws, TILE, TILE], so a cache need not be prepared again for it.
KEEP_EXT = ".keep.f16"
KEEP_FILE = "keep.u8"


def keep_path_for(rel):
    """A draw's loss-mask sidecar: the C# KeepPathFor rule, verbatim."""
    if not rel.endswith(TILE_EXT):
        raise ValueError(f"{rel} is not a {TILE_EXT} tile")
    return rel[:-len(TILE_EXT)] + KEEP_EXT


def open_keep(cache, meta):
    """The masks [cells, draws, TILE, TILE] uint8 (1 = counts in the loss), or None for a cache without them."""
    if not meta.get("keep_planes"):
        return None
    return np.memmap(os.path.join(cache, KEEP_FILE), dtype=np.uint8, mode="r",
                     shape=(meta["cells"], meta["keep_draws"], TILE, TILE))


def keys_digest(meta):
    """A cache's cells in their order, as one SHA-256: what a mask file packed apart from its cache (--extra-keep) states, so
    it is never read against a cache whose cells or order differ."""
    import hashlib
    return hashlib.sha256(json.dumps(meta["keys"], separators=(",", ":")).encode("utf-8")).hexdigest()


def open_keep_file(path, meta):
    """R14's --extra-keep: masks [cells, draws, TILE, TILE] uint8 packed in a cache's own cell order but kept apart from it
    (`tianwen dataset teacher-mask`), so a cache another run reads is never written to. Its sidecar `<path>.json`
    states the cells, the draws and the cache's keys_digest, and a file that does not match `meta` is refused."""
    side = path + ".json"
    if not os.path.exists(path) or not os.path.exists(side):
        raise SystemExit(f"--extra-keep {path}: the mask file and its {os.path.basename(side)} are both needed")
    stated = json.load(open(side, encoding="utf-8"))
    if int(stated["cells"]) != int(meta["cells"]) or stated["keys_sha256"] != keys_digest(meta):
        raise SystemExit(f"--extra-keep {path} was packed for another cache ({stated['cells']} cells, keys "
                         f"{stated['keys_sha256'][:12]}), not this one ({meta['cells']} cells, keys {keys_digest(meta)[:12]})")
    draws = int(stated["draws"])
    expected = int(meta["cells"]) * draws * TILE * TILE
    if os.path.getsize(path) != expected:
        raise SystemExit(f"--extra-keep {path} is {os.path.getsize(path)} bytes, {expected} expected")
    return np.memmap(path, dtype=np.uint8, mode="r", shape=(int(meta["cells"]), draws, TILE, TILE)), draws


def prepare_keep(args):
    """Packs every draw slot's .keep.f16 into keep.u8 beside an existing cache, in the cache's own cell and slot order
    (the draws sorted, as --prepare reads them), and records it in meta.json. A draw without a mask stops it: a cache
    half masked would train half of its cells against the target the mask exists to correct."""
    meta_path = os.path.join(args.cache, "meta.json")
    with open(meta_path, encoding="utf-8") as fh:
        meta = json.load(fh)
    draws = int(meta.get("draws", SUBS_PER_CELL))
    cells = load_cells(args.root, args.manifest)
    keys = [tuple(k) for k in meta["keys"]]
    keep = np.memmap(os.path.join(args.cache, KEEP_FILE), dtype=np.uint8, mode="w+", shape=(len(keys), draws, TILE, TILE))
    dropped = 0
    for i, key in enumerate(keys):
        subs = sorted(cells[key]["subs"])[:draws]
        if len(subs) != draws:
            raise SystemExit(f"cell {key} has {len(subs)} draws in {args.root}, the cache {draws}")
        for d, rel in enumerate(subs):
            p = os.path.join(args.root, keep_path_for(rel).replace("/", os.sep))
            if not os.path.exists(p):
                raise SystemExit(f"{p} is missing: run tianwen dataset plate-masks --export {args.root} first")
            with open(p, "rb") as fh:
                raw = fh.read()
            if len(raw) != TILE * TILE * 2:
                raise SystemExit(f"mask {p} is {len(raw)} bytes, expected {TILE * TILE * 2}")
            m = np.frombuffer(raw, "<f2").reshape(TILE, TILE) > 0.5
            keep[i, d] = m
            dropped += int((~m[BORDER:-BORDER, BORDER:-BORDER]).sum())
        if (i + 1) % 500 == 0:
            print(f"  {i + 1}/{len(keys)} cells", flush=True)
            pilot_progress(i + 1, len(keys), "cells", f"preparing {os.path.basename(os.path.normpath(args.cache))}")
    keep.flush()
    pilot_progress(len(keys), len(keys), "cells", f"preparing {os.path.basename(os.path.normpath(args.cache))}")
    inside = len(keys) * draws * (TILE - 2 * BORDER) ** 2
    meta["keep_planes"] = len(keys) * draws
    meta["keep_draws"] = draws
    with open(meta_path, "w", encoding="utf-8") as fh:
        json.dump(meta, fh, indent=1)
    print(f"packed {len(keys) * draws} draw masks into {KEEP_FILE}: {100.0 * dropped / inside:.2f} percent of the pixels "
          f"inside the rim left out of the loss")


# R15's context (docs/plans/star-remover-training.md, "R15: a wider view (2026-12-10)", #2702). Beside each injected draw
# <stem>.f16 the exporter (tianwen dataset degrade --context-px 1024 --context-down 4) writes <stem>.ctx.f16, the window
# of ContextPx round the tile ContextDown times down by block mean (C x side x side fp16, side = ContextPx / ContextDown, the
# draw's own stars, background and stretch), and beside the draw's plane <stem>.ctx.sigma.f16, the same mean over that plane
# (side x side, PLANE_SCALE units like the plane). The truth and the master get none; the manifest's draw rows state
# ContextPx and ContextDown. --prepare packs them into context.f16 [cells, draws, C, side, side] and context_sigma.f16
# [cells, draws, side, side] in the cache's own cell and draw order (draw d is sub slot d + 1), and --context reads them.
CONTEXT_EXT = ".ctx.f16"
CONTEXT_SIGMA_EXT = ".ctx.sigma.f16"
CONTEXT_FILE = "context.f16"
CONTEXT_SIGMA_FILE = "context_sigma.f16"
CONTEXT_EXPORT = "tianwen dataset degrade --context-px 1024 --context-down 4"
CONTEXT_PREFIX = "ctx."           # the context branch's weights in a state dict; every other key is the plain net's


def context_path_for(rel):
    """A draw's context sidecar: its .f16 replaced by .ctx.f16."""
    if not rel.endswith(TILE_EXT):
        raise ValueError(f"{rel} is not a {TILE_EXT} tile")
    return rel[:-len(TILE_EXT)] + CONTEXT_EXT


def context_sigma_path_for(rel):
    """The plane of a draw's context: its .f16 replaced by .ctx.sigma.f16."""
    if not rel.endswith(TILE_EXT):
        raise ValueError(f"{rel} is not a {TILE_EXT} tile")
    return rel[:-len(TILE_EXT)] + CONTEXT_SIGMA_EXT


def open_context(cache, meta):
    """(contexts, planes): contexts [cells, context_draws, C, side, side] fp16 and their planes [cells, context_draws, side,
    side] fp16 (None when the export wrote no planes), or (None, None) for a cache prepared without contexts."""
    if not meta.get("context_px"):
        return None, None
    side = int(meta["context_px"]) // int(meta["context_down"])
    shape = (int(meta["cells"]), int(meta["context_draws"]))
    contexts = np.memmap(os.path.join(cache, CONTEXT_FILE), dtype=np.float16, mode="r",
                         shape=shape + (int(meta.get("channels", 3)), side, side))
    path = os.path.join(cache, CONTEXT_SIGMA_FILE)
    planes = np.memmap(path, dtype=np.float16, mode="r", shape=shape + (side, side)) if os.path.exists(path) else None
    return contexts, planes


def load_context_geometry(root, manifest):
    """{tile: (ContextPx, ContextDown)} for every manifest row that states a context (R15's draw rows); empty for an export
    drawn without one."""
    out = {}
    with open(os.path.join(root, manifest), encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            d = json.loads(line)
            if d.get("ContextPx") is not None:
                out[d["Tile"]] = (int(d["ContextPx"]), int(d.get("ContextDown") or 0))
    return out


def prepare_context_geometry(root, cells, keys, draws, stated):
    """(ContextPx, ContextDown) of the contexts the cache's draws carry (the first `draws` of each cell, sorted as --prepare
    packs them), or None when none carries one. Then every one must carry its <stem>.ctx.f16 and state one and the same
    geometry in its manifest row: a draw without, while others have one, stops the prepare, as --prepare-keep stops on a draw
    without its mask (a cache half with contexts would train half its rows on a branch shown nothing)."""
    packed = [rel for key in keys for rel in sorted(cells[key]["subs"])[:draws]]
    present = [os.path.exists(os.path.join(root, context_path_for(rel).replace("/", os.sep))) for rel in packed]
    if not any(present) and not any(rel in stated for rel in packed):
        return None
    for rel, here in zip(packed, present):
        if not here:
            raise SystemExit(f"{os.path.join(root, context_path_for(rel))} is missing while other draws carry their context: "
                             f"a cache is prepared from an export that drew every draw's context ({CONTEXT_EXPORT}) or none")
        if rel not in stated:
            raise SystemExit(f"{rel} has a context beside it but its manifest row states no ContextPx and ContextDown")
    shapes = sorted({stated[rel] for rel in packed})
    if len(shapes) != 1:
        raise SystemExit(f"the draws' contexts state {len(shapes)} geometries ({shapes[:3]}); one cache is one window")
    px, down = shapes[0]
    if px <= 0 or down <= 0 or px % down:
        raise SystemExit(f"a context of {px} px {down} times down is not a whole number of pixels")
    return px, down


def context_cut(frame, x0, y0, tile=TILE, px=1024, down=4):
    """The context of the `tile` px tile at (x0, y0) on `frame` [C, H, W], by the format's rule (R15, the exporter's and the
    runner's): the `px` window round the tile on the frame's `down` px grid, block row floor((y0 + tile / 2 - px / 2) / down)
    and block column likewise (Python's // floors toward minus infinity, so a window off the top-left has negative blocks),
    each context pixel the float32 mean of its down x down pixels, every coordinate first clamped into the frame (beyond it
    a pixel takes the nearest one's). [C, px / down, px / down] float32. A reference for the probes, not the exporter's
    summation order to the bit."""
    c, h, w = frame.shape
    side = px // down
    by0 = (y0 + tile // 2 - px // 2) // down
    bx0 = (x0 + tile // 2 - px // 2) // down
    rows = np.clip(down * by0 + np.arange(side * down), 0, h - 1)
    cols = np.clip(down * bx0 + np.arange(side * down), 0, w - 1)
    window = np.asarray(frame, dtype=np.float32)[:, rows][:, :, cols]
    return window.reshape(c, side, down, side, down).mean(axis=(2, 4), dtype=np.float32)


def context_offsets(y0, tile=TILE, px=1024, down=4):
    """Each context row's centre in full-resolution px from the tile's centre pixel (row y0 + tile // 2), on context_cut's
    grid; the same for columns with x0. Where a reach probe places a context pixel's gradient: with an x0 a multiple of
    `down` the tile's own rows are context rows 96 to 159 (for 256, 1024 and 4) at -126.5 to +125.5 px."""
    by0 = (y0 + tile // 2 - px // 2) // down
    return down * (by0 + np.arange(px // down)) + (down - 1) / 2.0 - (y0 + tile // 2)


# R16's catalogue planes (#2713; the format: CATALOGUE-SPEC.md, the plan's "R16: the catalogue as input"). Beside each
# injected draw <stem>.f16 the exporter (tianwen dataset degrade --catalogue) writes <stem>.cat.f16, CATALOGUE_CHANNELS x
# TILE x TILE fp16 (channel-major, then row-major, little-endian): `solved`, catalogued stars, galaxies and nebulae, each in
# [0, 1], drawn from the frame's plate solution by the ONE C# renderer (CataloguePlanes.Render), which the runner also
# uses, so Python never draws a plane. The truth and the master get none; the manifest's draw rows state CatalogueVersion
# and CatalogueSolved. --prepare packs them into catalogue.f16 [cells, draws, CATALOGUE_CHANNELS, TILE, TILE] in the
# cache's own cell and draw order (draw d is sub slot d + 1), and --catalogue reads them.
CATALOGUE_EXT = ".cat.f16"
CATALOGUE_FILE = "catalogue.f16"
CATALOGUE_EXPORT = "tianwen dataset degrade --catalogue"
CATALOGUE_PREFIX = "cat."          # the catalogue stem's weights in a state dict
CATALOGUE_CHANNELS = 4             # solved, stars, galaxies, nebulae (CataloguePlanes, version 1)
CATALOGUE_MAX_MAGNITUDE = 11.0     # the embedded Tycho-2's cut the planes are drawn to (the contract states it)
CATALOGUE_SOURCE = "embedded"      # never Gaia: every install sees the catalogue the model was trained on
CATALOGUE_BLANK_DEFAULT = 0.2      # --catalogue-blank's share of rows fed blank planes, as an unsolved frame is fed
CATALOGUE_BLANK_STREAM = 0xCA7A    # the blanking generator's second seed word: a stream apart from the batches'


def catalogue_path_for(rel):
    """A draw's catalogue planes: its .f16 replaced by .cat.f16."""
    if not rel.endswith(TILE_EXT):
        raise ValueError(f"{rel} is not a {TILE_EXT} tile")
    return rel[:-len(TILE_EXT)] + CATALOGUE_EXT


def open_catalogue(cache, meta):
    """The draws' planes [cells, catalogue_draws, CATALOGUE_CHANNELS, TILE, TILE] fp16, or None for a cache prepared
    without them."""
    if not meta.get("catalogue_version"):
        return None
    return np.memmap(os.path.join(cache, CATALOGUE_FILE), dtype=np.float16, mode="r",
                     shape=(int(meta["cells"]), int(meta["catalogue_draws"]), CATALOGUE_CHANNELS, TILE, TILE))


# A cache's files are read by row: cell i's tiles, its planes and its catalogue planes are row i of three files, and the only
# thing that said so was that --prepare had written them together. A row moved or lost in one of them trained on, silently,
# each draw beside another cell's planes. So --prepare stamps each cell's row of each file into meta.json, and training
# reads the stamps back before its first step (check_cache_rows).
ROW_STAMP_KEY = "row_stamp"
ROW_STAMP_STEP = 16                # every 16th pixel row of a block is in its stamp: it reaches every object a plane draws


def cache_blocks(cache, meta):
    """{file: (its shape, the block of cell i that its stamp reads)} for every file `meta` says the cache holds and a row of
    which is a cell. Of the draws one is stamped, 1 + i modulo their count, the same one in each file; the truth always."""
    n, slots = int(meta["cells"]), int(meta.get("slots", SLOTS_SUBS_ONLY))
    draws = int(meta.get("draws", SUBS_PER_CELL))
    # A pair cache fills no draw slot: its two nights are the half slots, and the first of them stands for the draw.
    draw_slot = (lambda i: 1 + i % draws) if draws else (lambda i: SLOT_HALF_A if slots > SLOT_HALF_A else SLOT_MASTER)
    out = {"tiles.f16": ((n, slots, int(meta.get("channels", 3)), TILE, TILE), lambda i: [(SLOT_MASTER,), (draw_slot(i),)])}
    if meta.get("sigma_planes"):
        out[SIGMA_FILE] = ((n, slots, TILE, TILE), lambda i: [(draw_slot(i),)])
    if meta.get("context_px"):
        side, held = int(meta["context_px"]) // int(meta["context_down"]), int(meta["context_draws"])
        out[CONTEXT_FILE] = ((n, held, int(meta.get("channels", 3)), side, side), lambda i: [(i % held,)])
        if os.path.exists(os.path.join(cache, CONTEXT_SIGMA_FILE)):
            out[CONTEXT_SIGMA_FILE] = ((n, held, side, side), lambda i: [(i % held,)])
    if meta.get("catalogue_version"):
        drawn = int(meta["catalogue_draws"])
        out[CATALOGUE_FILE] = ((n, drawn, CATALOGUE_CHANNELS, TILE, TILE), lambda i: [(i % drawn,)])
    return out


def check_cache_sizes(cache, meta):
    """Stops at a file that is not exactly the size `meta` states: a memmap of a file too long opens without a word, and
    reads every row after the gap from the wrong place."""
    for name, (shape, _) in cache_blocks(cache, meta).items():
        path, want = os.path.join(cache, name), int(np.prod(shape, dtype=np.int64)) * 2
        if not os.path.exists(path):
            raise SystemExit(f"{path} is missing: meta.json names it, and the whole cache is checked and stamped, whether or not "
                             f"this run opens the file. Prepare the cache again")
        if os.path.getsize(path) != want:
            raise SystemExit(f"{path} is {os.path.getsize(path)} bytes and {shape[0]} cells are {want}: rows are missing or "
                             f"left over, so every row after them is another cell's. Prepare the cache again")


def row_stamps(cache, meta):
    """{file: one stamp a cell}: 16 hex digits of the SHA-256 of the cell's key and every ROW_STAMP_STEP-th pixel row of the
    blocks cache_blocks names."""
    check_cache_sizes(cache, meta)
    keys = [json.dumps(k, separators=(",", ":")).encode("utf-8") for k in meta["keys"]]
    if len(keys) != int(meta["cells"]):
        raise SystemExit(f"{cache}: meta.json states {meta['cells']} cells and lists {len(keys)} keys")
    out = {}
    for name, (shape, blocks) in cache_blocks(cache, meta).items():
        mm = np.memmap(os.path.join(cache, name), dtype=np.float16, mode="r", shape=shape)
        out[name] = []
        for i, key in enumerate(keys):
            h = hashlib.sha256(key)
            for block in blocks(i):
                h.update(np.ascontiguousarray(mm[(i, *block)][..., ::ROW_STAMP_STEP, :]).tobytes())
            out[name].append(h.hexdigest()[:16])
    return out


def stamp_rows(cache):
    """Writes the stamps of a cache as it stands into its meta.json: --prepare's last act, and what a script that edits a
    copied cache's tiles on purpose calls after it."""
    path = os.path.join(cache, "meta.json")
    with open(path, encoding="utf-8") as fh:
        meta = json.load(fh)
    meta[ROW_STAMP_KEY] = row_stamps(cache, meta)
    with open(path, "w", encoding="utf-8") as fh:
        json.dump(meta, fh, indent=1)


def check_cache_rows(cache, meta):
    """Stops a run on a cache whose rows are not the ones --prepare wrote, naming the file and the first such cell. A cache
    from before the stamps has its files' sizes checked and says that is all."""
    t0 = time.perf_counter()
    stated = meta.get(ROW_STAMP_KEY)
    if stated is None:
        check_cache_sizes(cache, meta)
        print(f"rows of {cache}: NOT checked (prepared before the stamps), the files' sizes are as stated", flush=True)
        return
    found = row_stamps(cache, meta)
    if sorted(found) != sorted(stated):
        raise SystemExit(f"{cache}: stamped for {sorted(stated)}, and it holds {sorted(found)}. Prepare the cache again")
    for name, stamps in found.items():
        off = [i for i, (a, b) in enumerate(zip(stamps, stated[name])) if a != b]
        if off or len(stamps) != len(stated[name]):
            at = off[0] if off else min(len(stamps), len(stated[name]))
            raise SystemExit(f"{os.path.join(cache, name)}: {len(off)} of {len(stamps)} rows are not the ones --prepare wrote, the "
                             f"first is cell {at} ({meta['keys'][at]}). They were moved, cut or changed since. Prepare the cache "
                             f"again, or, after a change made on purpose, stamp it (n2n_smoke.stamp_rows)")
    print(f"rows of {cache}: {meta['cells']} cells of {len(found)} files are the ones --prepare wrote "
          f"({time.perf_counter() - t0:.1f} s)", flush=True)


def load_catalogue_versions(root, manifest):
    """{tile: CatalogueVersion} for every manifest row that states one (R16's draw rows); empty for an export drawn
    without the catalogue."""
    out = {}
    with open(os.path.join(root, manifest), encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            d = json.loads(line)
            if d.get("CatalogueVersion") is not None:
                out[d["Tile"]] = int(d["CatalogueVersion"])
    return out


def prepare_catalogue_version(root, cells, keys, draws, stated):
    """The version of the planes the cache's draws carry (the first `draws` of each cell, sorted as --prepare packs them),
    or None when none carries any. Then every one must carry its <stem>.cat.f16 and state one and the same version in its
    manifest row: a draw without, while others have one, stops the prepare, as a draw without its context does (a cache
    half with planes would train half its rows with a catalogue that says nothing)."""
    packed = [rel for key in keys for rel in sorted(cells[key]["subs"])[:draws]]
    present = [os.path.exists(os.path.join(root, catalogue_path_for(rel).replace("/", os.sep))) for rel in packed]
    if not any(present) and not any(rel in stated for rel in packed):
        return None
    for rel, here in zip(packed, present):
        if not here:
            raise SystemExit(f"{os.path.join(root, catalogue_path_for(rel))} is missing while other draws carry their "
                             f"catalogue planes: a cache is prepared from an export that drew every draw's planes "
                             f"({CATALOGUE_EXPORT}) or none")
        if rel not in stated:
            raise SystemExit(f"{rel} has catalogue planes beside it but its manifest row states no CatalogueVersion")
    versions = sorted({stated[rel] for rel in packed})
    if len(versions) != 1:
        raise SystemExit(f"the draws' catalogue planes state {len(versions)} versions ({versions}); one cache is one rule")
    if versions[0] < 1:
        raise SystemExit(f"catalogue version {versions[0]} is not a version")
    return versions[0]


def catalogue_rows(catalogue, idx, a, extra=None, pick=None):
    """A batch's planes [B, CATALOGUE_CHANNELS, TILE, TILE] (numpy, R16's --catalogue): row i the planes of draw a[i] of
    cell idx[i] (index a - 1, as a context is indexed), or with an extra cache's pick an extra row's own."""
    if pick is None:
        return np.ascontiguousarray(catalogue[idx, a - 1])
    fe, ie, ae = pick
    return mixed_rows(catalogue, idx, a - 1, extra.catalogue, ie, ae - 1, fe)


def blank_catalogue_rows(rows, share, rng):
    """--catalogue-blank: each row's whole planes set to zero with probability `share` (all four channels, so `solved` is 0
    too), as a frame with no plate solution is fed; the rest come back as they were. `rows` is torch [B, 4, H, W] or numpy;
    `rng` the run's OWN blanking generator, never the batch's, so the batches stay a plain run's."""
    import torch
    if not share:
        return rows
    drop = rng.random(rows.shape[0]) < share
    if not drop.any():
        return rows
    if torch.is_tensor(rows):
        keep = torch.from_numpy(~drop).to(rows.device)[:, None, None, None]
        return torch.where(keep, rows, torch.zeros_like(rows))
    out = np.array(rows, copy=True)
    out[drop] = 0
    return out


def masked_mean(err, mask):
    """The mean of err [B, C, H, W] over the pixels mask [B, 1, H, W] keeps, every channel alike."""
    return (err * mask).sum() / (mask.sum() * err.shape[1]).clamp_min(1.0)


def channel_weights(truth):
    """Each channel's weight [B, C, 1, 1] for --channel-noise (R2j, docs/plans/star-remover-training.md): the inverse of
    its share of the noise, so an error counts by how far it stands out of the noise of ITS channel, as
    StarRemovalEval's ColourDetail and the eye judge it. The share is read on the truth tile [B, C, H, W], which carries
    the background's noise and no injected star, as the spread (median absolute deviation) of horizontal neighbour
    differences in the channel over the same in the luminance, ColourDetail's own reading. The shares are divided by
    their RMS over the channels, so a tile whose channels are equally noisy keeps the plain objective exactly, and only
    the channels' weights against EACH OTHER move: never the weight of a bright core against the sky, which a per-pixel
    sigma would have moved too (measured 2026-10-15: in each pixel's own sigma, the worst 1 % of a converged model's
    pixels hold 66 % of the objective). A sample whose luminance has no spread to read keeps equal weights."""
    import torch
    d = truth[:, :, :, 1:] - truth[:, :, :, :-1]

    def mad(t):
        f = t.flatten(2)
        return (f - f.median(dim=2, keepdim=True).values).abs().median(dim=2).values

    lum = mad(d.mean(dim=1, keepdim=True))                              # [B, 1]
    share = mad(d) / lum.clamp_min(1e-12)                               # [B, C]
    share = torch.where((lum > 0) & (share > 0), share, torch.ones_like(share))
    share = share / share.pow(2).mean(dim=1, keepdim=True).sqrt()
    return share[:, :, None, None]


def bright_weights(x, y, plane, sigma_floor, weight):
    """The per-pixel weight map [B, 1, H, W] for --bright-weight (R2l, docs/plans/star-remover-training.md): `weight` where
    the star layer (the draw x less its truth y, the channels' mean) stands at least `sigma_floor` of the draw's own noise
    (plane [B, H, W] in PLANE_SCALE units) above zero, grown by one pixel, and 1 elsewhere. A bright core's error counts
    in the tile's units like any sky pixel's, and such pixels are few: on A's draws the 100 sigma region is 0.61 % of the
    pixels and 7.2 % of R2i's squared error, while the eval asks its core to within one sigma. Used as masked_mean's mask,
    it is a weighted mean, so a tile with no bright star keeps the plain objective's scale."""
    import torch
    z = star_layer_sigmas(x, y, plane)
    bright = (z >= sigma_floor).float()
    bright = torch.nn.functional.max_pool2d(bright, kernel_size=3, stride=1, padding=1)
    return 1.0 + (weight - 1.0) * bright


def crowd_weights(x, y, plane, sigma_floor, radius, start, full, weight):
    """The per-pixel weight map [B, 1, H, W] for --crowd-weight (docs/plans/star-remover-training.md, "The routes not yet
    tried"): how crowded the drawn stars stand about each pixel, as the count of the star layer's local maxima (3 x 3, the
    draw x less its truth y in the draw's own noise, `star_layer_sigmas`) at or above `sigma_floor` inside the square of
    side 2 * radius + 1 about it, ramped from 1 at `start` stars to `weight` at `full` stars and over. The crowded rows the
    scorecard reads (stars with neighbours, and the Tarantula's most crowded Gaia cell) are where the models fall short,
    and a drawn star stands that crowded rarely, so their pixels count for little in a plain mean. Used as masked_mean's
    mask, it is a weighted mean, so a batch with no crowded pixel keeps the plain objective's scale."""
    import torch
    z = star_layer_sigmas(x, y, plane)
    peaks = ((z >= sigma_floor) & (z == torch.nn.functional.max_pool2d(z, kernel_size=3, stride=1, padding=1))).float()
    side = 2 * radius + 1
    count = torch.nn.functional.avg_pool2d(peaks, kernel_size=side, stride=1, padding=radius,
                                           count_include_pad=True) * (side * side)
    ramp = ((count - start) / (full - start)).clamp(0.0, 1.0)
    return 1.0 + (weight - 1.0) * ramp


def ground_weights(x, y, plane, level_floor, sigma_floor, weight):
    """R9a's per-pixel weight map [B, 1, H, W] for --ground-weight (#2653; the R8 diagnosis, <experiments>/r8/why): `weight`
    on a drawn star's pixels whose GROUND, the truth's channels' mean low-passed at 4 px (why_stars.py's level), stands at
    `level_floor` or brighter, and 1 elsewhere. A drawn star is where the star layer (the draw x less its truth y, the
    channels' mean, in the draw's own noise sigmas, `star_layer_sigmas`) low-passed at 1 px stands `sigma_floor` times that
    low-pass's own noise (0.282 of a pixel's) or more, grown by one pixel. On cells they trained on, R7 and R8 left 30 % of
    the 20 to 40 sigma drawn stars on ground 0.3 to 0.45 and over 70 % above it, against 5 % on dark sky, and such stars
    are 2.5 % of the drawn stars at that light. Used as masked_mean's mask, it is a weighted mean, so a tile with no such
    star keeps the plain objective's scale. Noise peaks are marked too: noise alone lifts about 0.85 % of a 256 px
    tile to a floor of 3 (0.63 to 1.12 % over 40 tiles; about 10.6 % at 2), about 8 % of a starless bright patch's
    weight at a weight of 10. A floor of 5 marks at most 0.009 % on those tiles."""
    import torch
    z = star_layer_sigmas(x, y, plane)
    zb = _blur(z, _gauss_kernel(1.0, z.device)) / 0.282
    star = torch.nn.functional.max_pool2d((zb >= sigma_floor).float(), kernel_size=3, stride=1, padding=1)
    level = _blur(y.float().mean(dim=1, keepdim=True), _gauss_kernel(4.0, y.device))
    return 1.0 + (weight - 1.0) * star * (level >= level_floor).float()


def star_layer_sigmas(x, y, plane):
    """The star layer [B, 1, H, W] in the draw's own noise sigmas: the draw x less its truth y (the channels' mean) over the
    sigma its plane [B, H, W] (PLANE_SCALE units) states. What --bright-weight and --speckle-weight both read."""
    sigma = plane.float().unsqueeze(1) / PLANE_SCALE
    return (x - y).mean(dim=1, keepdim=True) / sigma.clamp_min(1e-12)


def speckle_term(pred, x, y, plane, floor):
    """The --speckle-weight term (#1362, docs/plans/star-remover-training.md, "The speckle teacher"): `n2n_speckle`'s
    one-sided penalty on the output's luminance at the sites of the stars the draw's truth removed. The tile's sites are the
    local maxima of its star layer at or above `floor` sigmas (`star_layer_sigmas`, the planes --bright-weight reads, so
    --cond-map's planes are needed), kept off the rim the pixel term leaves out; the noise cap is read from the INPUT x once
    per tile. Detached statistics, as the module says. pred, x, y are [B, C, H, W], plane [B, H, W]."""
    import n2n_speckle as SP
    return SP.site_penalty(pred, x.mean(dim=1), star_layer_sigmas(x, y, plane), floor, BORDER)


def add_speckle(loss, args, pred, x, y, plane):
    """(loss, term) with --speckle-weight's term joined to `loss`, for the training step and the held-out objective alike.
    Off (weight 0) it returns `loss` itself and None before touching anything, which is what keeps a run without the option
    the run it always was. `plane` is the draw's noise plane as stored (a numpy array [B, H, W]), read only when on."""
    if not args.speckle_weight:
        return loss, None
    import torch
    term = speckle_term(pred, x, y, torch.from_numpy(np.ascontiguousarray(plane)).to(pred.device), args.speckle_sigma)
    return loss + args.speckle_weight * term, term


UNDERSHOOT_HUBER = 3.0   # --undershoot-weight's term is squared to this many sigmas and linear past it


def undershoot_term(pred, x, y, plane, floor, reach, blur_px, keep=None, border=None):
    """The --undershoot-weight term (R14, docs/plans/star-remover-training.md, "R14: the teacher's galaxies masked, and losses
    that see digs and large structure"): the dig, charged on its own side. As trained every model digs under 10 to 48 % of
    Andromeda's dark-sky stars (investigator 4, 2026-12-09: R9c s0 48.3 % dug, its blue ring at 1.5 to 3 px at -0.5 to -1.4
    sigma), which the chain's dig fill hides; the pixel term charges a dig as it charges light left, and a coherent ring a
    sigma deep costs little beside a tile's noise. Here the error truth less output is low-passed at `blur_px` (the hole's
    scale, so the pixel noise averages out), read in the draw's own noise (plane / PLANE_SCALE), kept only where positive
    (the output under the truth) and only within `reach` px (a square) of a removed star (the star layer low-passed at 1 px
    at `floor` sigmas or more, as --ground-weight finds a drawn star), and squared to UNDERSHOOT_HUBER sigmas, linear past
    it: the mean over those pixels and the channels. On a crowded synthetic draw the reach covers most of the tile (93.7 %
    of a 48-draw batch of R9c's cache at the defaults), so the term reads every coherent undershoot there, a dug ring and a
    nebula or galaxy taken alike; the pixel term still charges light left. A pixel a loss mask leaves out (`keep`, [B, 1, H, W] or None) is left out here too. Returns (term, share of the
    pixels inside the rim it reads); a tile with no removed star adds 0. pred, x, y are [B, C, H, W], plane [B, H, W]."""
    import torch
    b = BORDER if border is None else border
    z = star_layer_sigmas(x, y, plane)
    zb = _blur(z, _gauss_kernel(1.0, z.device)) / 0.282
    star = (zb >= floor).float()
    # The square as its rows and then its columns: the same maximum, and 50 reads a pixel where the square takes 625 (a third
    # of a small CPU step went here).
    near = torch.nn.functional.max_pool2d(star, kernel_size=(2 * reach + 1, 1), stride=1, padding=(reach, 0))
    near = torch.nn.functional.max_pool2d(near, kernel_size=(1, 2 * reach + 1), stride=1, padding=(0, reach))
    sigma = (plane.float().unsqueeze(1) / PLANE_SCALE).clamp_min(1e-12)
    d = torch.relu(_blur(y - pred, _gauss_kernel(blur_px, pred.device)) / sigma)
    # Squared to UNDERSHOOT_HUBER sigmas and linear past it (2 h d - h^2), so a galaxy's body taken hundreds of sigmas deep
    # cannot own a step's gradient (R9c on a hand-made galaxy tile reads 325 squared, 2026-12-10).
    h = UNDERSHOOT_HUBER
    under = torch.where(d <= h, d * d, 2.0 * h * d - h * h)
    near = near[:, :, b:-b, b:-b]
    if keep is not None:
        near = near * keep
    under = under[:, :, b:-b, b:-b]
    count = near.sum() * pred.shape[1]
    if float(count) <= 0.0:
        return pred.sum() * 0.0, 0.0
    return (under * near).sum() / count, float(near.mean())


def coarse_term(pred, y, scales, keep=None, border=None):
    """The --coarse-loss term (R14, the same section): the error's mean over blocks of each of `scales` px, squared, so taking
    a glow, a galaxy's bulge or a nebula over tens to hundreds of pixels costs what it should. The band term stops at 8 px
    (R9c's --band-scales '2,4 4,8') and the pixel term reads a coherent offset of a few hundredths through a tile's noise;
    a block mean averages the noise away and leaves the offset. Each block is the mean over the pixels a loss mask counts
    (`keep`, [B, 1, H, W] or None) and a block with under half of them counted is left out. The blocks tile the WHOLE
    interior from its top-left corner: where a size does not divide it, the last row and column of blocks are as wide as
    what is left (ceil_mode, whose partial window averages only the pixels it has: a 224 px interior is a 128 and a 96 px
    block at 128 px), so no strip is unread (PR #2700's review: without ceil_mode the 128 px scale read only the top-left
    block). The mean over the blocks, the channels and the scales, in the tile's units squared as the pixel term is.
    pred, y are [B, C, H, W]."""
    import torch
    b = BORDER if border is None else border
    err = (pred - y)[:, :, b:-b, b:-b]
    mask = torch.ones_like(err[:, :1]) if keep is None else keep
    total = pred.sum() * 0.0
    used = 0
    for s in scales:
        k = (min(s, err.shape[-2]), min(s, err.shape[-1]))   # a scale past the interior is the interior, one block
        num = torch.nn.functional.avg_pool2d(err * mask, kernel_size=k, stride=k, ceil_mode=True)
        den = torch.nn.functional.avg_pool2d(mask, kernel_size=k, stride=k, ceil_mode=True)
        ok = (den >= 0.5).float()
        if float(ok.sum()) <= 0.0:
            continue
        mean = num / den.clamp_min(1e-6)
        total = total + ((mean ** 2) * ok).sum() / (ok.sum() * err.shape[1])
        used += 1
    return total / max(used, 1)


def parse_coarse_scales(text):
    """--coarse-scales' block sizes in pixels, each at least 2."""
    scales = [int(v) for v in str(text).replace(",", " ").split()]
    if not scales or any(s < 2 for s in scales):
        raise ValueError(f"--coarse-scales {text!r}: give block sizes of 2 px or more")
    return scales


# #2652's --top-hinge (docs/plans/denoiser-training.md, "Bright pixels on a starless plate are thrown to the ceiling"): the
# stored plane states the noise at a LOW-PASSED level (StretchedNoise.Plane: the level blurred at 2 px, the plane at 4 px),
# so at a compact bright core it states its surroundings' stretched noise, 100 to 1000 times the core's own, and the stretched
# L2 weighs a move of one plane sigma there like one in the sky. Past the top of the stretch the inverse multiplies that move
# 30 to 160 times, and the runner's bound (N2nLinearRunner.MaxMoveInSigmas, 32 of the pixel's OWN noise) is what holds it.
TOP_LEVEL_PX = (2.0 ** 2 + 4.0 ** 2) ** 0.5   # the plane's two low-passes composed, for the level the plane was read at
TOP_SKY = 0.25                                # the exporter's stretch puts each channel's median here (AiNafnetInputs.TargetMedian)


def stretched_noise_shape(s):
    """How a pixel's own stretched noise goes with its stretched level s, up to a factor fixed per tile: the shot model the
    exporter injects (LinearDegradation.NoiseCalibration.SigmaAt: variance linear in the level, clamped to 0.25 to 1000 of
    the background's) through the stretch's slope, in the small-balance limit every linear master stands in, where the MTF
    is s = x / (x + m) with m three times the median above the floor: ds/dx = (1 - s)^2 / m and x over the median is
    3 s / (1 - s). Against the exact ratio (test_n2n_top_hinge) it is within 6 percent to 0.5 at balances from 2.3e-4 to
    3e-2, to 0.8 up to 1e-2 and to 0.97 at eta Car's 2.3e-4, and never over it: where the linear level nears the ceiling, which the limit leaves
    out, a bright-sky master's top is held tighter than the runner holds it, and there a draw and its truth hold the same
    fp16 value anyway. The cache records no balance (prepare's --bake would, but its proof reads a ringed master's floor
    otherwise than the exporter, #1401), which is why the limit and not the exact form. A torch tensor in, the same out."""
    s = s.clamp(0.0, 1.0 - 1e-6)
    return (1.0 - s) ** 2 * (3.0 * s / (1.0 - s)).clamp(0.25, 1000.0).sqrt()


def own_noise(y, plane):
    """Each channel's OWN stretched noise per pixel [B, C, H, W] of a draw whose truth is y [B, C, H, W] and whose stored plane
    is plane [B, H, W] (PLANE_SCALE units): the plane's sigma, which is the channels' mean's (times the root of the channel
    count for one channel's), carried from the level the plane was read at (y low-passed at TOP_LEVEL_PX) to the pixel's own
    by stretched_noise_shape. On a flat patch the two levels agree and this is the plane; on a core of a few pixels at 0.997
    it is a few thousandths of it, which is the pixel noise the runner's bound measures a move in."""
    import torch
    told = plane.float().unsqueeze(1) / PLANE_SCALE * float(y.shape[1]) ** 0.5
    level = _blur(y.float(), _gauss_kernel(TOP_LEVEL_PX, y.device))
    return told * stretched_noise_shape(y.float()) / stretched_noise_shape(level).clamp_min(1e-12)


def top_hinge_term(pred, y, plane, sigmas):
    """--top-hinge's term: the squared excess of |pred - y| over `sigmas` times each channel-pixel's own noise (own_noise),
    as a mean over the channel-pixels inside the rim the pixel term leaves out, in the tile's stretched units. Zero wherever
    the output stays within the runner's bound of the truth, so on the sky, where a move is about one sigma, it is nothing;
    it acts where the plain objective is blind, on a move of a plane sigma or two at a core whose own noise is a thousandth
    of the plane's. No floor at the fp16 step: at the top a draw and its truth sit on the same fp16 value (their noise is
    far under the step), so the term asks for the draw's own value, and where they straddle a step it is label noise with
    zero mean. Returns (term, share of channel-pixels over the bound)."""
    import torch
    own = own_noise(y, plane)
    excess = ((pred - y).abs() - sigmas * own).clamp_min(0.0)[:, :, BORDER:-BORDER, BORDER:-BORDER]
    return (excess ** 2).mean(), float((excess > 0).float().mean())


def add_top_hinge(loss, args, pred, y, plane):
    """(loss, term, share) with --top-hinge's weighted term joined to `loss`, for the training step and the held-out objective
    alike. Off (weight 0) it returns `loss` itself and Nones before touching anything, so a run without the option is the run
    it always was. `plane` is the draw's stored noise plane (a numpy array [B, H, W]), read only when on."""
    if not getattr(args, "top_hinge", 0.0):
        return loss, None, None
    import torch
    term, share = top_hinge_term(pred, y, torch.from_numpy(np.ascontiguousarray(plane)).to(pred.device), args.top_sigmas)
    return loss + args.top_hinge * term, term, share


FLUX_HUBER = 0.5     # R3o: the flux term is r^2 up to |r| = 0.5 and linear past it (flux_term)


def flux_footprints(x, y, plane, floor, grow, border):
    """The --flux-loss footprints (R3o, <experiments>/r3o.prereg): per tile, the pixels where the star layer (the draw x less
    its truth y, the channels' mean, in the draw's own noise sigmas) stands at `floor` or more, grown by `grow` pixels and
    split into connected components, inside the `border` the pixel term leaves out. A footprint that reaches the border is
    dropped: a star cut by the crop keeps a faint wing inside, so its flux sums to little and its ratio to the error beside it
    is huge (one such footprint sent the term from 0.1 to 3 on synth18's batch 1100). Returns (labels, count): labels is an
    int64 tensor [B, H', W'] of the cropped tile, 0 off every footprint and 1..count on one, numbered across the batch so
    one scatter sums every footprint at once. Detached: where a star IS is the truth's fact, not something to learn."""
    import torch
    from scipy import ndimage
    with torch.no_grad():
        z = star_layer_sigmas(x, y, plane)
        mask = (z >= floor).float()
        if grow > 0:
            mask = torch.nn.functional.max_pool2d(mask, kernel_size=2 * grow + 1, stride=1, padding=grow)
        mask = mask[:, 0].cpu().numpy() > 0.5
    h, w = mask.shape[1] - 2 * border, mask.shape[2] - 2 * border
    labels = np.zeros((mask.shape[0], h, w), dtype=np.int64)
    count = 0
    for b in range(mask.shape[0]):
        lab, n = ndimage.label(mask[b])
        if not n:
            continue
        inner = lab[border:-border, border:-border]
        # A component with any pixel outside the interior, or on its first or last row or column, is cut by the crop.
        outside = np.ones(n + 1, bool)
        outside[np.unique(inner)] = False
        cut = np.unique(np.concatenate([inner[0], inner[-1], inner[:, 0], inner[:, -1]]))
        whole = ~outside
        whole[cut] = False
        whole[0] = False
        ids = np.flatnonzero(whole)
        if ids.size:
            remap = np.zeros(n + 1, dtype=np.int64)
            remap[ids] = np.arange(1, ids.size + 1) + count
            labels[b] = remap[inner]
            count += ids.size
    return torch.from_numpy(labels).to(x.device), count


def flux_term(pred, x, y, labels, count, border):
    """The --flux-loss term (R3o): for each footprint F of `flux_footprints`, r_F = sum_F (pred - y) / sum_F (x - y) on the
    channels' mean, the share of the star's light the output left in (+) or dug past (-), and the term is the mean of a Huber
    of r_F (r^2 to |r| = 0.5, linear past it, so one wild footprint cannot own the step's gradient) with every footprint
    counted once, faint or bright: the fair oracle's view, which fits ONE flux per star, where the pixel
    term grades each pixel and lets a wrong flux under a bright core cost what the hidden background's texture costs. A
    footprint whose star layer sums to nothing (a grown rim alone, never in practice) is left out rather than divided by.
    pred, x, y are [B, C, H, W]; returns (term, footprints counted)."""
    import torch
    lab = labels.flatten()
    keep = lab > 0
    idx = lab[keep]
    err = (pred - y).mean(dim=1)[:, border:-border, border:-border].flatten()[keep]
    star = (x - y).mean(dim=1)[:, border:-border, border:-border].flatten()[keep].detach()
    num = torch.zeros(count + 1, device=pred.device, dtype=err.dtype).scatter_add(0, idx, err)[1:]
    den = torch.zeros(count + 1, device=pred.device, dtype=star.dtype).scatter_add(0, idx, star)[1:]
    ok = den > 0
    if not bool(ok.any()):
        return pred.sum() * 0.0, 0
    r = num[ok] / den[ok]
    return torch.nn.functional.huber_loss(r, torch.zeros_like(r), delta=FLUX_HUBER) * 2.0, int(ok.sum())


def init_weights(model, saved, args):
    """Loads a finished run's weights (its --out file) into `model` for --init-from, refusing a file of another shape: the
    base width and the upsample switch are in the file, and the state must fit the model key for key.

    A context net (R15's --context) also takes a plain net's file: every plain weight is loaded and the branch keeps the
    weights it was built with (its join at zero, so the net begins as the file's to the bit). A catalogue net (R16's
    --catalogue) takes a plain net's or a context net's file the same way, its stem left at zero. Returns the names of the
    parts left fresh ("context", "catalogue"; empty, so false, when the file held the whole model). A file with a part the
    model lacks is refused, as is a context file of another window and a catalogue file of another version; a part is
    loaded whole or left whole, never half."""
    if "model" not in saved:
        raise SystemExit(f"--init-from: {args.init_from} holds no model state")
    for key in ("base", "upsample"):
        if key in saved and saved[key] != getattr(args, key):
            raise SystemExit(f"--init-from: {args.init_from} was trained with {key} {saved[key]}, this run asks {getattr(args, key)}")
    parts = {}
    if getattr(model, "has_context", False):
        if saved.get("context") and (saved.get("context_px"), saved.get("context_down")) != (model.context_px, model.context_down):
            raise SystemExit(f"--init-from: {args.init_from}'s context branch reads a {saved.get('context_px')} px window "
                             f"{saved.get('context_down')} times down, this run's a {model.context_px} px window "
                             f"{model.context_down} times down")
        parts["context"] = {k for k in model.state_dict() if k.startswith(CONTEXT_PREFIX)}
    if getattr(model, "has_catalogue", False):
        version = getattr(args, "catalogue_version", None)
        if saved.get("catalogue") and version is not None and saved.get("catalogue_version") != version:
            raise SystemExit(f"--init-from: {args.init_from}'s catalogue stem reads planes of version "
                             f"{saved.get('catalogue_version')}, this run's cache version {version}")
        parts["catalogue"] = {k for k in model.state_dict() if k.startswith(CATALOGUE_PREFIX)}
    if not parts:
        try:
            model.load_state_dict(saved["model"])
        except RuntimeError as e:
            raise SystemExit(f"--init-from: {args.init_from} does not fit this model: {e}")
        return []
    fresh_keys = set().union(*parts.values())
    try:
        missing, unexpected = model.load_state_dict(saved["model"], strict=False)
    except RuntimeError as e:
        raise SystemExit(f"--init-from: {args.init_from} does not fit this model: {e}")
    missing = set(missing)
    fresh = [name for name, keys in parts.items() if keys and keys <= missing]
    whole = set().union(*(parts[name] for name in fresh)) if fresh else set()
    if unexpected or missing != whole:
        raise SystemExit(f"--init-from: {args.init_from} does not fit this model: missing {sorted(missing - fresh_keys)[:4]} "
                         f"of the plain net, {len(missing & fresh_keys)} of {len(fresh_keys)} branch and stem keys missing "
                         f"(a part is loaded whole or not at all), unexpected {sorted(unexpected)[:4]}")
    return sorted(fresh)


def should_init_from(args, resume_path):
    """Whether --init-from loads its file: when it is given, unless --resume has this run's own checkpoint to continue,
    which wins (a resumed run must not restart from the init file's weights)."""
    return bool(args.init_from) and not (args.resume and os.path.exists(resume_path))


def snapshot_state(module):
    """A copy of a module's weights on the CPU that later training steps cannot change (--save-best)."""
    return {k: t.detach().to("cpu", copy=True) for k, t in module.state_dict().items()}


def best_path_of(out):
    """Where --save-best writes the best step's weights: beside --out, never in its place."""
    root, ext = os.path.splitext(out)
    return root + ".best" + ext


def resume_fingerprint(args, meta):
    """What makes two invocations the SAME run, for --resume to refuse anything else: the recipe's switches, the seed, and
    the cache's shape. The step cap is left out under --schedule plateau, where it only bounds the run (a resumed run may
    raise it), and kept under cosine, whose schedule is drawn from it."""
    keys = ("synthetic", "synthetic_target", "loss", "channel_noise", "upsample", "cond_map", "band_loss", "band_scales",
            "base", "seed", "batch", "lr", "schedule", "patience", "max_decays", "min_improve", "val_every",
            "val_loss_cells", "loss_mask", "star_loss", "half_pairs", "pair_time", "snapshot_at")
    fp = {k: getattr(args, k, None) for k in keys}
    # Only when set, so a checkpoint written before R2l (or R2n) still resumes.
    if getattr(args, "dihedral", False) or getattr(args, "ema", 0.0):
        fp.update(dihedral=args.dihedral, ema=args.ema)
    if getattr(args, "levels", 2) != 2 or getattr(args, "max_ch", 0):
        fp.update(levels=args.levels, max_ch=args.max_ch)
    # Only when set, so a checkpoint written before --init-from still resumes: the weights a run began from are part of
    # what it is (their file's name, not its path, so a run moved with its weights still resumes).
    if getattr(args, "init_from", None):
        fp.update(init_from=os.path.basename(args.init_from))
    if getattr(args, "bright_weight", 0.0):
        fp.update(bright_weight=args.bright_weight, bright_sigma=args.bright_sigma)
    # R9a: only when set, so every earlier checkpoint still resumes.
    if getattr(args, "ground_weight", 0.0):
        fp.update(ground_weight=args.ground_weight, ground_level=args.ground_level, ground_sigma=args.ground_sigma)
    if getattr(args, "crowd_weight", 0.0):
        fp.update(crowd_weight=args.crowd_weight, crowd_sigma=args.crowd_sigma, crowd_radius=args.crowd_radius,
                  crowd_from=args.crowd_from, crowd_full=args.crowd_full)
    # R14: only when set, so every earlier checkpoint still resumes.
    if getattr(args, "undershoot_weight", 0.0):
        fp.update(undershoot_weight=args.undershoot_weight, undershoot_sigma=args.undershoot_sigma,
                  undershoot_reach=args.undershoot_reach, undershoot_blur=args.undershoot_blur)
    if getattr(args, "coarse_loss", 0.0):
        fp.update(coarse_loss=args.coarse_loss, coarse_scales=args.coarse_scales)
    # #2652: only when set, so every earlier checkpoint still resumes.
    if getattr(args, "top_hinge", 0.0):
        fp.update(top_hinge=args.top_hinge, top_sigmas=args.top_sigmas)
    if getattr(args, "speckle_weight", 0.0):
        fp.update(speckle_weight=args.speckle_weight, speckle_sigma=args.speckle_sigma)
    if getattr(args, "flux_loss", None):
        fp.update(flux_loss=args.flux_loss, flux_sigma=args.flux_sigma, flux_grow=args.flux_grow,
                  flux_from=getattr(args, "flux_from", 1))
    if getattr(args, "oversample_factor", 1.0) != 1.0:
        if getattr(args, "oversample_cells", None):
            fp.update(oversample_cells=sorted(f"{s}|{x}|{y}" for s, x, y in read_cell_list(args.oversample_cells)),
                      oversample_factor=args.oversample_factor)
        else:
            fp.update(oversample_sessions=sorted(read_session_list(args.oversample_sessions)), oversample_factor=args.oversample_factor)
    if getattr(args, "clip_grad", 0.0):
        fp.update(clip_grad=args.clip_grad)
    if getattr(args, "teacher", None):
        fp.update(teacher=os.path.basename(os.path.normpath(args.teacher)))
    if getattr(args, "extra_cache", None):
        fp.update(extra_cache=os.path.basename(os.path.normpath(args.extra_cache)))
    if getattr(args, "schedule_on", "combined") != "combined":
        fp.update(schedule_on=args.schedule_on)
    if getattr(args, "grey_share", 0.0):
        fp.update(grey_share=args.grey_share)
    if getattr(args, "extra_loss_mask", False):
        fp.update(extra_loss_mask=True)
    if getattr(args, "extra_keep", None):
        fp.update(extra_keep=os.path.basename(args.extra_keep))
    # R15: only when set, so every earlier checkpoint still resumes; the window's geometry is the cache's.
    if getattr(args, "context", False):
        fp.update(context=True, context_px=meta.get("context_px"), context_down=meta.get("context_down"))
    if getattr(args, "context_lr", None) is not None:
        fp.update(context_lr=args.context_lr)
    # R16: likewise only when set; the planes' version is the cache's.
    if getattr(args, "catalogue", False):
        fp.update(catalogue=True, catalogue_version=meta.get("catalogue_version"),
                  catalogue_blank=getattr(args, "catalogue_blank", None))
    if getattr(args, "catalogue_lr", None) is not None:
        fp.update(catalogue_lr=args.catalogue_lr)
    fp.update(cells=meta["cells"], train_cells=meta["train_cells"])
    if args.schedule == "cosine":
        fp["steps"] = args.steps
    return fp


def read_session_list(path):
    """A session list file: one session id per line, as the cache's meta.json names it; '#' starts a comment."""
    out = []
    for line in open(path, encoding="utf-8"):
        line = line.split("#", 1)[0].strip()
        if line:
            out.append(line)
    return out


def cell_draw_weights(keys, n_train, sessions, factor):
    """#1947's oversampling: each training cell's probability of being drawn, a listed session's cells `factor` times any
    other's. A listed session the training cells do not hold is refused, never ignored: a typo would otherwise train the
    plain recipe under the oversampled one's name."""
    if not factor > 0.0:
        raise ValueError(f"--oversample-factor {factor}: a factor is positive")
    listed = set(sessions)
    held = {k[0] for k in keys[:n_train]}
    missing = sorted(listed - held)
    if missing:
        raise ValueError(f"--oversample-sessions names {len(missing)} session(s) the training cells do not hold: {missing[:3]}")
    w = np.array([factor if k[0] in listed else 1.0 for k in keys[:n_train]], dtype=np.float64)
    return w / w.sum()


def cell_list_draw_weights(keys, n_train, cells, factor):
    """R11's dose (#1658): each training cell's probability of being drawn, a listed CELL's `factor` times any other's, the
    cells as read_cell_list keys them ((session, x, y)). A listed cell the cache holds in its held-out split is not drawn
    and is counted, since the prepare put it where its session is; a list none of whose cells the training split holds,
    or one naming a cell the cache does not hold at all, is refused, never ignored. Returns the weights and the count of
    listed cells drawn."""
    if not factor > 0.0:
        raise ValueError(f"--oversample-factor {factor}: a factor is positive")
    listed = {(s, int(x), int(y)) for s, x, y in cells}
    every = {(k[0], int(k[1]), int(k[2])) for k in keys}
    missing = sorted(listed - every, key=str)
    if missing:
        raise ValueError(f"--oversample-cells names {len(missing)} cell(s) the cache does not hold: {missing[:3]}")
    hit = [(k[0], int(k[1]), int(k[2])) in listed for k in keys[:n_train]]
    if not any(hit):
        raise ValueError("--oversample-cells names no cell of the training split")
    w = np.array([factor if h else 1.0 for h in hit], dtype=np.float64)
    return w / w.sum(), sum(hit)


def dihedral_views(rng, n):
    """R2o's training views: for each of n samples, whether it is mirrored left to right and how many quarter turns follow,
    drawn from the trainer's own generator so a seed fixes them."""
    return rng.integers(0, 2, n), rng.integers(0, 4, n)


def apply_views(t, views):
    """Each sample of a torch [N, C, H, W] or numpy [N, H, W] batch in its view: mirrored left to right when its flip is set,
    then turned a quarter that many times over the last two axes, as r2_infer.py makes a view (torch.rot90's direction)."""
    import torch
    flips, turns = views
    if torch.is_tensor(t):
        return torch.stack([torch.rot90(t[i].flip(-1) if flips[i] else t[i], int(turns[i]), dims=(-2, -1)) for i in range(len(t))])
    return np.ascontiguousarray(np.stack([np.rot90(np.flip(t[i], -1) if flips[i] else t[i], int(turns[i]), axes=(-2, -1))
                                          for i in range(len(t))]))


INFERENCE_VIEWS = {1: [(False, 0)], 2: [(False, 0), (True, 0)], 4: [(False, t) for t in range(4)],
                   8: [(f, t) for f in (False, True) for t in range(4)]}
"""The views a model is averaged over at inference, keyed by their count, in r2_infer.py's order (each a mirror left to
right, then that many quarter turns): 1 the tile as it is, 2 adds its mirror, 4 the quarter turns, 8 all of them. The C#
runners use the same four sets (StarRemoverRunner.Views)."""


def model_views(spec):
    """A scorer's model path with its views, `path#vN` (N 1, 2, 4 or 8); a path with no suffix is run once."""
    import re
    m = re.fullmatch(r"(.+)#v([1248])", spec)
    return (m.group(1), int(m.group(2))) if m else (spec, 1)


# E18a (#2652): the C# runner's per-chunk level restore (N2nLinearRunner.RestoreLevel, N2nLevelRestore), which every scorer
# before E18a left out (a scored tile is the net's own output). A model spec takes it as a suffix after its views,
# `path#v4@stretched` or `path#v4@pedestal`; no suffix is the net alone, as E17 scored.
RESTORES = ("stretched", "pedestal")
SLOT_FRAMES = {SLOT_MASTER: "master", SLOT_HALF_A: "halfmaster_a", SLOT_HALF_B: "halfmaster_b"}


def model_restore(spec):
    """(spec without the suffix, restore or None) for a scorer's `...@stretched` / `...@pedestal`."""
    head, at, tail = spec.rpartition("@")
    return (head, tail) if at and tail in RESTORES else (spec, None)


def _mtf(m, v):
    """Image.MidtonesTransferFunction, in double, its clamp included (numpy arrays or scalars)."""
    v = np.asarray(v, dtype=np.float64)
    clamped = np.clip(v, 0.0, 1.0)
    out = (m - 1.0) * clamped / ((2.0 * m - 1.0) * clamped - m)
    return np.where(v == clamped, out, clamped)


def restore_level(out, src, mode, balances=None):
    """N2nLinearRunner.RestoreLevel on a batch, in place: per tile and channel the offset median(src) - median(out) (each
    the float32 median MedianFast takes, the two middle values' mean for an even count) over the WHOLE tile, as the runner
    takes it over the whole chunk, added as a constant (`stretched`, what ships) or as one linear pedestal (`pedestal`: the
    two medians' difference in linear units added to each output pixel in linear and stretched back, so the median lands
    where the constant puts it and a core at the top of the stretch keeps the net's answer). `balances` [N, C] is each
    tile's midtones balance per channel (the export's StretchBalance; 0.5, the identity, adds the constant as the runner
    does). out and src are float32 [N, C, H, W]."""
    if mode is None:
        return out
    if mode not in RESTORES:
        raise ValueError(f"restore {mode!r} is not one of {RESTORES}")
    if mode == "pedestal" and balances is None:
        raise SystemExit("the pedestal restore needs each tile's stretch balance (tile_balances)")
    for n in range(out.shape[0]):
        for c in range(out.shape[1]):
            src_median = np.float32(np.median(np.ascontiguousarray(src[n, c], dtype=np.float32)))
            out_median = np.float32(np.median(out[n, c]))
            offset = np.float32(src_median - out_median)
            if offset == 0 or not np.isfinite(offset):
                continue
            m = 0.5 if balances is None else float(balances[n, c])
            if mode == "stretched" or m == 0.5:
                out[n, c] += offset
                continue
            pedestal = float(_mtf(1.0 - m, float(src_median)) - _mtf(1.0 - m, float(out_median)))
            out[n, c] = _mtf(m, _mtf(1.0 - m, out[n, c]) + pedestal).astype(np.float32)
    return out


def tile_balances(meta, idx, slot, roots):
    """[len(idx), C] each listed cell's midtones balance per channel for one slot (SLOT_FRAMES), read off the export's own
    tiles-manifest.jsonl rows (StretchBalance) in the first of `roots` that holds the cell. A cell no root holds refuses."""
    import json
    frame = SLOT_FRAMES[slot]
    import re
    want = {(meta["keys"][i][0], int(meta["keys"][i][1]), int(meta["keys"][i][2])): j for j, i in enumerate(idx)}
    # A cheap filter on the raw line before it is parsed: each id's leading run of characters JSON never escapes (the
    # exporter writes '+' as +, so a whole id need not appear verbatim). The parsed id is matched whole below.
    sessions = {re.split(r"[^A-Za-z0-9/_\-. ]", k[0])[0] for k in want}
    out = np.full((len(idx), CH), np.nan, dtype=np.float64)
    for root in roots:
        path = os.path.join(root, "tiles-manifest.jsonl")
        if not os.path.exists(path):
            continue
        tag = f'"Frame":"{frame}"'
        with open(path, encoding="utf-8") as fh:
            for line in fh:
                if tag not in line or not any(s in line for s in sessions):
                    continue
                row = json.loads(line)
                j = want.get((row["SessionId"], int(row["CellX"]), int(row["CellY"])))
                if j is not None and np.isnan(out[j, 0]) and row.get("StretchBalance"):
                    out[j] = row["StretchBalance"]
        if not np.isnan(out[:, 0]).any():
            break
    missing = int(np.isnan(out[:, 0]).sum())
    if missing:
        raise SystemExit(f"{missing} of {len(idx)} cells have no {frame} StretchBalance in {roots}")
    return out


def is_cond_map(cache, name):
    """Whether a model takes the stored per-pixel plane: a checkpoint says so in its own flag; an ONNX graph does when it is
    the `mapped` export (inputs image and plane), the only ONNX shape the scorers run."""
    path = name if os.path.isabs(name) else os.path.join(cache, name)
    if path.lower().endswith(".onnx"):
        return [i.name for i in _onnx_session(path).get_inputs()] == ["image", "plane"]
    import torch
    return bool(torch.load(path, map_location="cpu").get("cond_map", False))


_ONNX_SESSIONS = {}


def _onnx_session(path):
    import onnxruntime as ort
    if path not in _ONNX_SESSIONS:
        _ONNX_SESSIONS[path] = ort.InferenceSession(path, providers=["CPUExecutionProvider"])
    return _ONNX_SESSIONS[path]


def _view(a, flip, turns):
    """One view of a numpy or torch array over its last two axes: mirrored left to right, then turned."""
    import torch
    if torch.is_tensor(a):
        return torch.rot90(a.flip(-1) if flip else a, turns, dims=(-2, -1))
    return np.rot90(np.flip(a, -1) if flip else a, turns, axes=(-2, -1))


def _unview(a, flip, turns):
    """The view undone: turned back, then mirrored back."""
    import torch
    if torch.is_tensor(a):
        a = torch.rot90(a, -turns, dims=(-2, -1))
        return a.flip(-1) if flip else a
    a = np.rot90(a, -turns, axes=(-2, -1))
    return np.flip(a, -1) if flip else a


def with_plane(x, plane, strength=1.0):
    """Append a STORED per-pixel conditioning plane [B, H, W] to an image batch: --cond-map, in place of
    with_sigma's broadcast scalar. `strength` keeps the scalar's meaning (overstating the noise is the dial)."""
    import torch
    p = plane if torch.is_tensor(plane) else torch.from_numpy(np.ascontiguousarray(plane, dtype=np.float32))
    return torch.cat([x, p.to(x.device, dtype=x.dtype).unsqueeze(1) * strength], dim=1)


def grey_rows(x, y, plane, grey):
    """--grey-share (docs/plans/star-remover-training.md, "R6, pre-registered"): the rows of a batch that `grey` marks,
    shown as a mono frame is run. The runner puts a one-plane master in all three channels (`--mono-as-rgb`), and no
    cache holds such a frame, so a marked row's tile x and its target y [B, C, H, W] become their channels' mean in
    every channel. Its plane [B, H, W] (PLANE_SCALE units) becomes the one the runner gives such a frame: a stored plane
    is the noise of the channels' mean, the root of the channels' summed squares over their count (StretchedNoise.Plane);
    a mono frame's channels are one and the same and each carries that noise, so the same formula reads a root of the
    channel count lower. Rows `grey` does not mark come back as they were. Returns (x, y, plane); the plane is a numpy
    array when a row was marked. That plane is the one the net is CONDITIONED on (with_plane) and nothing else: what
    reads a draw's star layer in its noise (star_layer_sigmas, for --bright-weight, --crowd-weight, --speckle-weight
    and --flux-loss) keeps the stored plane, since a marked row's star layer is the colour row's channels' mean and
    its noise the stored one. Against the lowered plane it would stand a root of the channel count too high.

    A y of None stays None: R15's context and its plane are shown so with no target of their own (augment_rows)."""
    import torch
    mark = np.asarray(grey, dtype=bool)
    if not mark.any():
        return x, y, plane
    sel = torch.from_numpy(mark).to(x.device)[:, None, None, None]
    x = torch.where(sel, x.mean(dim=1, keepdim=True).expand_as(x), x)
    if y is not None:
        y = torch.where(sel, y.mean(dim=1, keepdim=True).expand_as(y), y)
    if plane is not None:
        plane = plane.detach().cpu().numpy() if torch.is_tensor(plane) else np.asarray(plane)
        plane = np.where(mark[:, None, None], plane.astype(np.float32) / np.sqrt(x.shape[1]), plane.astype(np.float32))
    return x, y, plane


def augment_rows(x, y, plane, keep, context=None, context_plane=None, views=None, grey=None):
    """A synthetic batch in its training views and grey share, the tile, its target, its planes, its loss mask and R15's
    context and the context's plane ALIKE: the views first (dihedral_views: each row mirrored, then turned), then the rows
    `grey` marks shown as a mono frame is run (grey_rows). Returns (x, y, plane, cond, keep, context, context_cond): `plane`
    is the draw's stored plane in its view (what the star-layer readers take), `cond` the plane the net is conditioned on
    (lowered on a marked row) and `context_cond` the context's. A None stays None; with neither views nor a mark every array
    comes back as it was given."""
    if views is not None:
        x, y = apply_views(x, views), apply_views(y, views)
        plane = apply_views(np.asarray(plane), views) if plane is not None else None
        keep = apply_views(np.asarray(keep), views) if keep is not None else None
        if context is not None:
            context = apply_views(context, views)
            context_plane = apply_views(np.asarray(context_plane), views) if context_plane is not None else None
    cond, context_cond = plane, context_plane
    if grey is not None:
        x, y, cond = grey_rows(x, y, plane, grey)
        if context is not None:
            context, _, context_cond = grey_rows(context, None, context_plane, grey)
    return x, y, plane, cond, keep, context, context_cond


def context_rows(contexts, planes, idx, a, extra=None, pick=None):
    """A batch's contexts [B, C, S, S] and their planes [B, S, S] (numpy, R15's --context): row i the context of draw a[i] of
    cell idx[i] (its context index a - 1, as a keep mask is indexed), or with an extra cache's pick (pick_extra) an extra
    row's own, read off the extra cache's contexts as its tile is."""
    if pick is None:
        return np.ascontiguousarray(contexts[idx, a - 1]), np.ascontiguousarray(planes[idx, a - 1])
    fe, ie, ae = pick
    return (mixed_rows(contexts, idx, a - 1, extra.context, ie, ae - 1, fe),
            mixed_rows(planes, idx, a - 1, extra.context_sigma, ie, ae - 1, fe))


def catalogue_batch(rows, views, blank_share, blank_rng):
    """R16's --catalogue planes of a batch [B, 4, H, W] taken into the batch's training views (the tile's own turn and
    mirror: apply_views) and then --catalogue-blank's rows blanked from the blanking generator. The grey share leaves them
    (a mono frame has the same sky), so it is not an argument."""
    if views is not None:
        rows = apply_views(rows, views)
    return blank_catalogue_rows(rows, blank_share, blank_rng)


def net_forward(model, x, plane, context=None, context_plane=None, catalogue=None):
    """The --cond-map net on a batch: the plain net on the tile with its plane appended (with_plane), or R15's context net
    on its four inputs, the tile x [B, C, H, W], its plane, the context [B, C, S, S] and the context's plane, each plane
    [B, H, W] (numpy or torch, PLANE_SCALE units) taken as one channel on the tile's device and dtype. A net with R16's
    catalogue stem takes the planes [B, CATALOGUE_CHANNELS, H, W] (numpy or torch) as well, and with them the context
    when it has the branch too. A net and its inputs that do not match are refused, never run on what was there."""
    import torch
    has_cat = getattr(model, "has_catalogue", False)
    if has_cat != (catalogue is not None):
        raise ValueError("a --catalogue net takes each tile's catalogue planes, and only it does")
    if context is None and not has_cat:
        return model(with_plane(x, plane))

    def channel(p):
        t = p if torch.is_tensor(p) else torch.from_numpy(np.ascontiguousarray(p, dtype=np.float32))
        return t.to(x.device, dtype=x.dtype).unsqueeze(1)
    if not has_cat:
        return model(x, channel(plane), context, channel(context_plane))
    cat = catalogue if torch.is_tensor(catalogue) else torch.from_numpy(np.ascontiguousarray(catalogue, dtype=np.float32))
    cat = cat.to(x.device, dtype=x.dtype)
    if getattr(model, "has_context", False):
        return model(x, channel(plane), cat, context, channel(context_plane))
    return model(x, channel(plane), cat)


# --------------------------------------------------------------------------- a second cache (R2q, the synthetic clusters)
# --extra-cache joins a second synthetic cache's cells to the training draw (docs/plans/star-remover-training.md, "Synthetic
# crowded clusters"). Its tiles train toward their OWN truth (slot 0) whatever the main cache's target is: the synthetic
# clusters regress onto their noisy starless truth while synth4's draws keep R2p's teacher. So the target is per tile: a
# main row reads what it always read, an extra row its own slot 0.
class ExtraCache:
    """A second synthetic cache's arrays: tiles, metadata, its training cells, its filled draws, and its planes and masks."""

    def __init__(self, cache, mm, meta, sigma=None, has=None, keep=None, context=None, context_sigma=None, catalogue=None):
        self.cache, self.mm, self.meta = cache, mm, meta
        self.n_train = int(meta["train_cells"])
        self.draws = int(meta.get("draws", SUBS_PER_CELL))
        self.sigma, self.has, self.keep = sigma, has, keep
        self.context, self.context_sigma = context, context_sigma
        self.catalogue = catalogue

    @classmethod
    def open(cls, cache, channels, need_sigma, need_keep, black_point=None, black_point_quantile=None, keep_file=None,
             context=None, catalogue=None):
        """Opens `cache` as an extra cache for a main cache of `channels`, refusing one that cannot join: a cache of real subs,
        another channel count, no draw, a plane or mask the run needs and the cache lacks, or tiles stretched from another
        black point than the main cache's `black_point` and `black_point_quantile` (#2309: one model has one domain, stated
        once in its contract). With `keep_file` (R14's --extra-keep) the masks are that file's, not the cache's keep.u8.
        With `context` (R15's --context: the main cache's (context_px, context_down)) its draws' contexts and their planes
        too, of that same window."""
        meta = json.load(open(os.path.join(cache, "meta.json"), encoding="utf-8"))
        if not meta.get("injected"):
            raise SystemExit(f"--extra-cache {cache} holds real subs; only an injected (synthetic) cache has a truth to train toward")
        if int(meta.get("channels", 3)) != channels:
            raise SystemExit(f"--extra-cache {cache} holds {meta.get('channels', 3)} channels, the main cache {channels}")
        check_cache_rows(cache, meta)
        if meta.get(BLACK_POINT_KEY) != black_point:
            raise SystemExit(f"--extra-cache {cache} is stretched from {describe_black_point(meta.get(BLACK_POINT_KEY))}, "
                             f"the main cache from {describe_black_point(black_point)}")
        if meta.get(BLACK_POINT_QUANTILE_KEY) != black_point_quantile:
            raise SystemExit(f"--extra-cache {cache} is stretched from "
                             f"{describe_black_point_quantile(meta.get(BLACK_POINT_QUANTILE_KEY))}, the main cache from "
                             f"{describe_black_point_quantile(black_point_quantile)}")
        mm = np.memmap(os.path.join(cache, "tiles.f16"), dtype=np.float16, mode="r",
                       shape=(meta["cells"], meta.get("slots", SLOTS_SUBS_ONLY), channels, TILE, TILE))
        out = cls(cache, mm, meta)
        if out.draws < 1 or out.n_train < 1:
            raise SystemExit(f"--extra-cache {cache} has {out.draws} draws and {out.n_train} training cells")
        if need_sigma:
            out.sigma, out.has = open_sigma(cache, meta)
            if out.sigma is None or not out.has[:, :out.draws + 1].all():
                raise SystemExit(f"--extra-cache {cache}: --cond-map needs every truth and draw slot's plane")
        if need_keep and keep_file:
            out.keep, keep_draws = open_keep_file(keep_file, meta)
            if keep_draws < out.draws:
                raise SystemExit(f"--extra-keep {keep_file}: its masks cover {keep_draws} draws, the cache trains {out.draws}")
        elif need_keep:
            out.keep = open_keep(cache, meta)
            if out.keep is None:
                raise SystemExit(f"--extra-cache {cache}: --loss-mask and --extra-loss-mask need its keep.u8 "
                                 "(tianwen dataset plate-masks, then --prepare-keep)")
            if int(meta["keep_draws"]) < out.draws:
                raise SystemExit(f"--extra-cache {cache}: its masks cover {meta['keep_draws']} draws, it trains {out.draws}")
        if context is not None:
            out.context, out.context_sigma = open_context(cache, meta)
            if out.context is None or out.context_sigma is None:
                raise SystemExit(f"--extra-cache {cache}: --context needs its draws' contexts and their planes too: export it "
                                 f"with `{CONTEXT_EXPORT}` and re-run --prepare")
            if (int(meta["context_px"]), int(meta["context_down"])) != tuple(int(v) for v in context):
                raise SystemExit(f"--extra-cache {cache}: its contexts are a {meta['context_px']} px window "
                                 f"{meta['context_down']} times down, the main cache's a {context[0]} px window {context[1]} "
                                 f"times down")
            if int(meta["context_draws"]) < out.draws:
                raise SystemExit(f"--extra-cache {cache}: its contexts cover {meta['context_draws']} draws, it trains {out.draws}")
        if catalogue is not None:
            out.catalogue = open_catalogue(cache, meta)
            if out.catalogue is None:
                raise SystemExit(f"--extra-cache {cache}: --catalogue needs its draws' catalogue planes too: export it with "
                                 f"`{CATALOGUE_EXPORT}` and re-run --prepare")
            if int(meta["catalogue_version"]) != int(catalogue):
                raise SystemExit(f"--extra-cache {cache}: its catalogue planes are version {meta['catalogue_version']}, the "
                                 f"main cache's version {catalogue}")
            if int(meta["catalogue_draws"]) < out.draws:
                raise SystemExit(f"--extra-cache {cache}: its catalogue planes cover {meta['catalogue_draws']} draws, it "
                                 f"trains {out.draws}")
        return out


def extra_mask_note(keep, keep_file=None):
    """The training log's line for --extra-loss-mask, its count read off the masks themselves [cells, draws, TILE, TILE]. With
    --extra-keep they are a file kept apart from the cache, whose meta.json then has no keep_planes: R14's first launch
    (2026-12-11) stopped on that KeyError before its first step."""
    source = os.path.basename(keep_file) if keep_file else KEEP_FILE
    return (f"  its rows leave the sky near their plate's own sources out of the loss ({source}, "
            f"{keep.shape[0] * keep.shape[1]} draw masks); a main row weighs every pixel")


def extra_loss_mask_refusal(extra_loss_mask, extra_cache, main_has_keep):
    """Why --extra-loss-mask cannot run as asked, or None when it can (or was not asked): it needs an extra cache to mask,
    and is for a main cache without masks, since with --loss-mask the extra cache's masks are read already."""
    if not extra_loss_mask:
        return None
    if not extra_cache:
        return "--extra-loss-mask needs --extra-cache"
    if main_has_keep:
        return "--extra-loss-mask is for a main cache without masks; with --loss-mask the extra cache's are read already"
    return None


def extra_share(n_train_main, draws_main, n_train_extra, draws_extra):
    """The extra cache's share of the training draw: its training input tiles over both caches' (a cell counts once per
    filled draw, so a tile of either cache is drawn as often as any other)."""
    main, extra = n_train_main * draws_main, n_train_extra * draws_extra
    return extra / float(main + extra)


def pick_extra(rng, batch, share, n_train_extra, draws_extra):
    """Which rows of a batch the extra cache supplies, and their cells and draws. Drawn AFTER the main cache's own draws,
    so every main row of a batch is the row a run without the extra cache would draw at that step."""
    from_extra = rng.random(batch) < share
    idx = rng.integers(0, n_train_extra, batch)
    a = rng.integers(1, draws_extra + 1, batch)
    return from_extra, idx, a


def mixed_rows(main, main_idx, main_slot, extra, extra_idx, extra_slot, from_extra):
    """[B, ...] rows of a per-row source: row i is main[main_idx[i], main_slot[i]] unless from_extra[i], then
    extra[extra_idx[i], extra_slot[i]]. Only the rows each source supplies are read, and a main row is read exactly as a
    run without the extra cache reads it."""
    fe = np.asarray(from_extra, dtype=bool)
    first = main[main_idx[:1], main_slot[:1]] if (~fe).any() else extra[extra_idx[:1], extra_slot[:1]]
    out = np.empty((len(fe),) + first.shape[1:], dtype=first.dtype)
    if (~fe).any():
        out[~fe] = main[main_idx[~fe], main_slot[~fe]]
    if fe.any():
        out[fe] = extra[extra_idx[fe], extra_slot[fe]]
    return out


def extra_only_keep(extra_keep, extra_idx, extra_slot, from_extra):
    """[B, H, W] loss masks for a batch whose MAIN cache carries none (--extra-loss-mask, R4g): a main row keeps every
    pixel and an extra row reads its own draw's mask. None when no row of the batch is the extra cache's, so that batch's
    loss is the plain mean a run without the mask takes."""
    fe = np.asarray(from_extra, dtype=bool)
    if not fe.any():
        return None
    out = np.ones((len(fe),) + extra_keep.shape[2:], dtype=extra_keep.dtype)
    out[fe] = extra_keep[extra_idx[fe], extra_slot[fe]]
    return out


def synth_batch(mm, idx, a, target_of, extra=None, pick=None):
    """One synthetic batch's (x, y) as numpy: the input is each row's draw and the target the row's own source's, a main row's
    `target_of(idx, a)` (its clean slot, or with --teacher the teacher's output on that draw) and an extra row's own slot 0
    (its truth). Without an extra cache it is exactly the batch the trainer always drew."""
    if extra is None:
        return np.ascontiguousarray(mm[idx, a]), np.ascontiguousarray(target_of(idx, a))
    fe, ie, ae = pick
    x = mixed_rows(mm, idx, a, extra.mm, ie, ae, fe)
    y = np.empty_like(x)
    if (~fe).any():
        y[~fe] = target_of(idx[~fe], a[~fe])
    if fe.any():
        y[fe] = extra.mm[ie[fe], np.zeros(int(fe.sum()), dtype=np.int64)]
    return x, y


def combined_objective(main, extra, share):
    """The held-out objective the schedule stops on with an extra cache: each cache's own held-out objective (every val tile
    against its truth), weighed by its share of the training draw."""
    return (1.0 - share) * main + share * extra


def scheduled_objective(main, extra, share, on):
    """What the plateau reads with an extra cache, and the three parts it logs. `on` is "combined" (R2q: the two weighed by
    share) or "main" (R2r: the main cache's alone, as R2p's schedule read it; the combined objective flattened sooner and
    halved R2q's rate at half R2p's steps)."""
    combined = combined_objective(main, extra, share)
    return (combined if on == "combined" else main), {"main": main, "extra": extra, "combined": combined}


# --------------------------------------------------------------------------- index
def load_cells(root, manifest):
    """(session, cx, cy) -> {'subs': [relpath...], 'master': relpath, 'half_a'/'half_b': relpath}

    The two halves integrate disjoint runs of the same session (subs 1..n/2 and n/2+1..n), so
    they are an N2N pair whose noise sits at the level the model is actually DEPLOYED at,
    unlike a pair of subs. Absent for a session too shallow to halve.
    """
    cells = defaultdict(lambda: {"subs": [], "master": None, "half_a": None, "half_b": None, "night_c": None})
    with open(os.path.join(root, manifest), encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            d = json.loads(line)
            key = (d["SessionId"], d["CellX"], d["CellY"])
            frame = d["Frame"]
            if frame == "master":
                cells[key]["master"] = d["Tile"]
            elif frame == "halfmaster_a":
                cells[key]["half_a"] = d["Tile"]
            elif frame == "halfmaster_b":
                cells[key]["half_b"] = d["Tile"]
            elif frame == "nightc":
                # A triple export's measurement night. It sits on the pair's grid and is a THIRD
                # observation of the same sky, which is what separates a night's photon noise from its
                # systematic; it is not an input and not a target, and the `else` below would file it
                # as a sub slot, which is exactly the silent way to train on it.
                cells[key]["night_c"] = d["Tile"]
            else:
                cells[key]["subs"].append(d["Tile"])
    return cells


def has_halves(entry):
    return entry["half_a"] is not None and entry["half_b"] is not None


def mono_as_rgb_sessions(root, cells):
    """--mono-as-rgb (docs/plans/star-remover-training.md, R7): the sessions of `cells` whose tiles are one channel, found
    the way drop_foreign_channel_sessions finds a foreign session (one stat of a session's first master tile), so a
    three-channel cache can take them in all three channels. An empty set when the cache is not three-channel."""
    if CH != 3:
        return frozenset()
    one = TILE * TILE * 2
    first = {}
    for key in cells:
        first.setdefault(key[0], key)
    return frozenset(s for s, key in first.items()
                     if os.path.getsize(os.path.join(root, cells[key]["master"].replace("/", os.sep))) == one)


def mono_tile_as_rgb(raw):
    """A one-channel tile's bytes as the [3, TILE, TILE] tile the runner makes of a mono master: the one plane in every
    channel (`image remove-stars --mono-as-rgb`)."""
    return np.repeat(np.frombuffer(raw, "<f2").reshape(1, TILE, TILE), 3, axis=0)


def mono_plane_as_rgb(plane):
    """A one-channel tile's stored plane [TILE, TILE] as the plane the runner gives the same frame in three equal channels.
    StretchedNoise.Plane is the root of the channels' summed squares over their count: one channel of noise s reads s,
    three equal ones read the root of 3 s^2 over 3, s over the root of three (the rule grey_rows applies to a colour
    row's channel mean)."""
    return (np.asarray(plane, dtype=np.float32) / np.sqrt(3.0)).astype(np.float16)


def mono_cell_flags(meta):
    """A bool array over the cache's cells: True for a cell of a session --mono-as-rgb held (meta mono_as_rgb_sessions)."""
    held = set(meta.get("mono_as_rgb_sessions", ()))
    return np.array([k[0] in held for k in meta["keys"]], dtype=bool)


def star_layer_planes(plane, mono_rows):
    """The plane the star-layer readers (star_layer_sigmas: --bright-weight, --crowd-weight, --speckle-weight, --flux-loss)
    divide by. A mono-as-rgb cell stores the plane the runner gives three equal channels, the one-channel sigma over the
    root of three (mono_plane_as_rgb), and that is what the net is conditioned on. But the cell's star layer is one
    channel's, which carries the full sigma (three identical channels average to one channel, not to a root of three
    lower), so the readers take the stored plane scaled back up by the root of three: one channel's full sigma. The
    ratio of that to the conditioning plane, the root of three, is the one grey_rows keeps for a colour row. `mono_rows` is a bool array [B] (None or all False leaves
    `plane` as it is, the object itself); rows it marks come back as float32."""
    if plane is None or mono_rows is None or not np.any(mono_rows):
        return plane
    plane = np.asarray(plane)
    return np.where(np.asarray(mono_rows, dtype=bool)[:, None, None],
                    plane.astype(np.float32) * np.sqrt(3.0), plane.astype(np.float32))


def drop_foreign_channel_sessions(root, cells, keep=frozenset()):
    """Drop sessions whose tiles are not CH-channel, BEFORE a single tile is read; a session in `keep` (the one-channel
    sessions --mono-as-rgb takes, `mono_as_rgb_sessions`) stays.

    The dataset carries mono sessions (2 of 67, both ASI1600MM Pro) whose tiles are one channel
    against the OSC three. The 8-session smoke split never met one, so the trainer assumed 3
    everywhere; widening to 60 sessions hit one and prepare died 1100 cells in, five minutes of
    disk work after the decision that doomed it. One stat per session up front turns that into a
    line of output. The strict per-tile size check in prepare stays as the backstop, so a session
    with MIXED tile sizes is still caught rather than silently half-read.

    Excluding them rather than mixing them is deliberate: a mono session is a different problem and
    folding it into an OSC model silently would be a confound rather than more data. A mono cache
    (H7, `--prepare --channels 1`) keeps the one-channel sessions and drops the OSC ones the same way.
    Folding them in as the runner serves a mono master, three equal channels, is a choice an arm states
    (`--mono-as-rgb`, R7), not a default.
    """
    by_session = defaultdict(list)
    for key in cells:
        by_session[key[0]].append(key)
    dropped = {}
    stale = {}
    for session, keys in by_session.items():
        if session in keep:
            continue
        rel = cells[keys[0]]["master"]
        path = os.path.join(root, rel.replace("/", os.sep))
        if not os.path.exists(path):
            # A manifest row whose tile is gone: a session re-baked under another key leaves its old rows behind
            # (2026-09-29-full holds 2,700 rows of an Orion H-alpha bake whose tiles were replaced). Such a session has
            # nothing on disk to read, so it is no more in the store than one never baked; a list that names it then
            # fails in the pick, loudly, as for any session the root does not hold.
            stale[session] = len(keys)
            continue
        size = os.path.getsize(path)
        if size != BYTES:
            dropped[session] = (len(keys), size)
    if stale:
        print(f"skipping {len(stale)} session(s) whose manifest rows name tiles not on disk (stale rows):")
        for session, n_cells in sorted(stale.items()):
            print(f"  {n_cells:4d} cells  {session}")
    if dropped:
        print(f"skipping {len(dropped)} session(s) whose tiles are not {CH}-channel:")
        for session, (n_cells, size) in sorted(dropped.items()):
            print(f"  {size // (TILE * TILE * 2)}ch  {n_cells:4d} cells  {session}")
    if stale or dropped:
        cells = {k: v for k, v in cells.items() if k[0] not in dropped and k[0] not in stale}
    return cells


def read_val_names(meta_path):
    """The val session names recorded in an existing cache's meta.json, or None."""
    if not meta_path:
        return None
    with open(meta_path, "r", encoding="utf-8") as fh:
        return json.load(fh)["val_sessions"]


def read_val_list(path):
    """An explicit val session list.

    The companion to --train-from-list, and it exists for the same reason --train-from-list does:
    when sessions must be EXCLUDED (E2 excludes every session that shares a camera and target with
    an eval4 observer, or the arm is scored on scenes it trained on), the exclusion has to hold for
    both splits. Pinning val to a meta.json only copies whatever the first cache happened to pick,
    which is not an exclusion.
    """
    return read_name_list(path, "val")


def read_name_list(path, what):
    """An explicit session list: one name per line, blanks and # comments ignored."""
    if not path:
        return None
    names = []
    with open(path, "r", encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if line and not line.startswith("#"):
                names.append(line)
    if not names:
        raise SystemExit(f"{what} session list {path} is empty")
    return names


def read_train_names(path):
    """An explicit train session list: one name per line, blanks and # comments ignored.

    Pinning TRAIN by name exists for subset experiments, and the obvious alternative does not
    work. Dropping N sessions and re-slicing `sessions[:count - N]` looks equivalent and is not:
    the shuffle runs over the WHOLE session list, so removing 8 entries pulls the next 8 up into
    the gap. The resulting arm would differ from the run it is compared against by 16 sessions
    while claiming to differ by 8, which is a confound built into the instrument.
    """
    return read_name_list(path, "train")


def choose(cells, n_train_sessions, n_val_sessions, cells_per_session, seed=42,
           require_halves=False, val_names=None, val_cells_per_session=None,
           train_names=None, exclude=frozenset(), only=None):
    by_session = defaultdict(list)
    for key, entry in cells.items():
        if require_halves and not has_halves(entry):
            continue
        by_session[key[0]].append(key)
    sessions = sorted(by_session)
    rng = random.Random(seed)
    rng.shuffle(sessions)
    if not val_names:
        # Original behaviour: val is whatever follows the train block, so it MOVES when the
        # train count changes.
        train_s = sessions[:n_train_sessions]
        val_s = sessions[n_train_sessions:n_train_sessions + n_val_sessions]
    else:
        # Pin val BY NAME, so growing the train set cannot swallow the held-out sessions and
        # every gate threshold stays calibrated against the session it was measured on.
        # By name rather than by index because the shuffle runs over the whole session list:
        # baking one extra session reorders all of it, so an index that reproduced a split
        # yesterday silently selects different sessions today. Names survive that.
        missing = [s for s in val_names if s not in by_session]
        if missing:
            raise SystemExit("val sessions not present in this root:\n  " + "\n  ".join(missing))
        val_s = list(val_names)
        train_s = [s for s in sessions if s not in set(val_s)][:n_train_sessions]
    if train_names:
        # Explicit train set. Overrides the count entirely; --train-sessions is ignored, and a
        # name that is not in this root is fatal rather than silently dropped, because a subset
        # arm that quietly trains on 51 of the 52 it names is not the arm anyone reasoned about.
        missing = [s for s in train_names if s not in by_session]
        if missing:
            raise SystemExit("train sessions not present in this root:\n  " + "\n  ".join(missing))
        overlap = sorted(set(train_names) & set(val_s))
        if overlap:
            raise SystemExit("train list contains held-out val session(s):\n  "
                             + "\n  ".join(overlap))
        train_s = list(train_names)
    val_n = cells_per_session if val_cells_per_session is None else val_cells_per_session

    def pick(session_list, per_session):
        out = []
        for s in session_list:
            # An excluded cell never enters the shuffle, so a session whose export also holds listed cells picks
            # exactly what it would without them; one whose cells are ALL listed picks none and stays nameable.
            # With --only-cells (a review's confirmed-clean list) a cell off the list never enters it either.
            keys = sorted(k for k in by_session[s] if k not in exclude and (only is None or k in only))
            # Seeded per session name so the same cells are chosen on a re-run, independent
            # of how many sessions were requested.
            random.Random(f"{seed}:{s}").shuffle(keys)
            out.extend(keys[:per_session])
        return out

    return (pick(train_s, cells_per_session), pick(val_s, val_n), train_s, val_s)


def report_only_cells(only_path, train_keys, train_s, val_keys, val_s):
    """With --only-cells, say per split how many cells and sessions the confirmed list left; a split left with no cell
    stops the run, never a cache of nothing (np.memmap takes a zero-cell shape) nor a validation set quietly empty.
    A split that chose no sessions (--val-sessions 0) was never asked for and may be empty."""
    if only_path is None:
        return
    for split, split_keys, split_s in (("train", train_keys, train_s), ("val", val_keys, val_s)):
        left = len({k[0] for k in split_keys})
        print(f"only cells, {split}: {len(split_keys)} cells in {left} of {len(split_s)} sessions left by the confirmed list")
        if not split_keys and (split == "train" or split_s):
            raise SystemExit(f"--only-cells {only_path} leaves the {split} split with no cell ({len(split_s)} {split} "
                             f"sessions chosen, none with a cell confirmed clean): review more truths on the training board "
                             f"or name other sessions")


# --------------------------------------------------------------------------- cache
def load_psf01(root):
    """psf01 per degraded tile, keyed by the tile's own relative path.

    Read from `degradations.jsonl`, which `tianwen dataset degrade` writes beside the tile manifest.
    Keyed on the PATH rather than on (session, cell, frame) because that tuple would have to be
    re-derived here and the path is already the join key both files agree on.

    Absent, null or star-less rows are dropped rather than defaulted. A missing label is not a zero:
    the exporter writes null exactly when its estimator found no stars and fell back to a constant
    radius, and training on that constant would condition the model on a number nothing measured.
    """
    path = os.path.join(root, "degradations.jsonl")
    if not os.path.exists(path):
        return {}

    out = {}
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue

            row = json.loads(line)
            value = row.get("Psf01Estimated")
            if value is None or not np.isfinite(value):
                continue

            out[row["Tile"]] = float(value)
    return out


BLACK_POINT_KEY = "stretch_black_point_sigma"


def load_black_point_sigma(root):
    """The depth an export's stretch set every channel's black point at, in sky-noise sigma under the channel's median
    (#2309): `StretchBlackPointSigma` of `degradations.jsonl`, or None where the black point is the channel's minimum,
    which is every export before 2026-11-21 and every row that does not carry the field.

    It is one value for a whole export. A model is told its domain once, in its contract, and the runner stretches a
    frame that one way, so rows that disagree stop the prepare here.
    """
    path = os.path.join(root, "degradations.jsonl")
    if not os.path.exists(path):
        return None

    seen = set()
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if line:
                seen.add(json.loads(line).get("StretchBlackPointSigma"))
    if len(seen) > 1:
        raise SystemExit(f"{path}: its rows are stretched from more than one black point ({sorted(seen, key=str)}); "
                         f"one cache is one domain")
    return next(iter(seen), None)


def describe_black_point(sigma):
    return "each channel's minimum" if sigma is None else f"{sigma:g} sky-noise sigma under each channel's median"


BLACK_POINT_QUANTILE_KEY = "stretch_black_point_quantile"


def load_black_point_quantile(root):
    """The quantile of each channel's pixels an export's stretch set every black point at (R11, #2309):
    `StretchBlackPointQuantile` of `degradations.jsonl`, or None where the rows carry none, which is every export before
    it. One value for a whole export, as the depth is; beside a depth it bounds it (#2870)."""
    path = os.path.join(root, "degradations.jsonl")
    if not os.path.exists(path):
        return None
    seen = set()
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if line:
                seen.add(json.loads(line).get("StretchBlackPointQuantile"))
    if len(seen) > 1:
        raise SystemExit(f"{path}: its rows are stretched from more than one black point quantile ({sorted(seen, key=str)}); "
                         f"one cache is one domain")
    return next(iter(seen), None)


def describe_black_point_quantile(quantile):
    return "no quantile" if quantile is None else f"the {quantile:g} quantile of each channel's pixels"


WELL_COVERED_KEY = "stretch_well_covered"


def load_well_covered(root):
    """Whether an export read every master's unit range and stretch statistics over its well-covered area alone (the
    owner's rule of 2026-12-07, `StretchWellCovered` of `degradations.jsonl`, C# WellCoveredStretch): True, or False for
    every export before it and every row without the field. One value for a whole export, as the black point is."""
    path = os.path.join(root, "degradations.jsonl")
    if not os.path.exists(path):
        return False
    seen = set()
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if line:
                seen.add(bool(json.loads(line).get("StretchWellCovered")))
    if len(seen) > 1:
        raise SystemExit(f"{path}: some rows read the stretch over the well-covered area and some over the whole frame; "
                         f"one cache is one domain")
    return next(iter(seen), False)


def load_kernel_rows(root):
    """The operator's kernel per degraded tile, keyed by tile path like `load_psf01`.

    Columns are `n2n_operator.KERNEL_COLUMNS`. `EstimatedKernelFwhmPx` / `EstimatedKernelBeta` are
    what the operator convolves with: the estimator step's reading where it returned, the drawn
    kernel's effective width and beta where it was refused (`KernelSource` "drawn"), which is the
    whole-frame fallback inference will use. `SourceEstimated` says which, so a run can report what
    fraction of its cells trained on a measured kernel. A row without the columns (an export before
    `--estimate-kernels`) is dropped, and the cache then carries no kernel file at all.
    """
    import n2n_operator as OP
    path = os.path.join(root, "degradations.jsonl")
    if not os.path.exists(path):
        return {}
    out = {}
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            row = json.loads(line)
            fwhm = row.get("EstimatedKernelFwhmPx")
            beta = row.get("EstimatedKernelBeta")
            if fwhm is None or beta is None:
                continue
            values = np.full(len(OP.KERNEL_COLUMNS), np.nan, dtype=np.float32)
            for j, col in enumerate(OP.KERNEL_COLUMNS):
                if col == "SourceEstimated":
                    values[j] = 1.0 if str(row.get("KernelSource", "")).lower() == "estimated" else 0.0
                else:
                    v = row.get(col)
                    if v is not None and np.isfinite(v):
                        values[j] = float(v)
            out[row["Tile"]] = values
    return out


def prepare_stretch(bake, keys, cells, read_tile):
    """Per-cell session stretch parameters `[cells, 6]`, each session's proved against its own tiles.

    See `n2n_operator`'s module docstring for why these exist: the operator deconvolves in linear
    units and the exporter recorded the stretch nowhere. Recomputed from the retained master in
    `bake`, and every session's parameters have to reproduce up to three of the cache's clean tiles to
    within two half-ulps before they are written; a session that does not refuses the whole prepare.
    Returns the array and a per-session record for `stretch.json`.
    """
    import n2n_operator as OP
    sessions = sorted({k[0] for k in keys}, key=str)
    per_session = {}
    for s in sessions:
        master, header, path = OP.read_master(bake, s)
        data_max = float(np.nanmax(master))
        candidates = [data_max if data_max > 1.0 else 1.0]
        if "DATAMAX" in header:
            try:
                dm = float(header["DATAMAX"])
                if dm > 1.0 and dm not in candidates:
                    candidates.append(dm)
            except (TypeError, ValueError):
                pass
        proof_cells = [(int(k[1]), int(k[2]), cells[k]["master"]) for k in keys if k[0] == s]
        divisor, mins, betas, worst_max, worst_med = OP.prove_stretch_params(
            master, header, candidates, lambda d: OP.session_stretch_params(master, d),
            proof_cells, read_tile, TILE)
        per_session[s] = {"master": path, "divisor": divisor, "min": [float(v) for v in mins],
                          "beta": [float(v) for v in betas], "parity_max_abs": worst_max,
                          "parity_median_abs": worst_med, "proof_cells": min(3, len(proof_cells))}
        print(f"  stretch {s[:60]}: divisor {divisor:.6g} beta ({betas[0]:.4f}, {betas[1]:.4f}, {betas[2]:.4f}) "
              f"min ({mins[0]:.5f}, {mins[1]:.5f}, {mins[2]:.5f}) parity max {worst_max:.2e} med {worst_med:.2e}")
    out = np.zeros((len(keys), len(OP.STRETCH_COLUMNS)), dtype=np.float32)
    for i, k in enumerate(keys):
        rec = per_session[k[0]]
        out[i, :3] = rec["min"]
        out[i, 3:] = rec["beta"]
    return out, per_session


def read_cell_list(path):
    """A cell list as tianwen dataset bright-cells writes it (DatasetCellList): 'x TAB y TAB session id' per
    line, '#' comments. The set of (session, x, y) keys, the form load_cells keys a cell by."""
    out = set()
    if not path:
        return out
    with open(path, encoding="utf-8") as fh:
        for n, line in enumerate(fh, 1):
            line = line.rstrip("\r\n")
            if not line or line.startswith("#"):
                continue
            parts = line.split("\t")
            if len(parts) != 3:
                raise SystemExit(f"{path}:{n}: expected 'x<TAB>y<TAB>session id', got {line!r}")
            out.add((parts[2], int(parts[0]), int(parts[1])))
    return out


def prepare(args):
    use_channels(args.channels)
    mono_as_rgb = bool(getattr(args, "mono_as_rgb", False))
    if mono_as_rgb and CH != 3:
        raise SystemExit("--mono-as-rgb puts a mono tile in three channels: it is for a three-channel cache (--channels 3)")
    if mono_as_rgb and args.bake:
        raise SystemExit("--mono-as-rgb with --bake: the session stretch parameters are three per session and a mono "
                         "session's export holds one channel's, so the proof against its tiles cannot run; prepare the "
                         "operator's cache without --mono-as-rgb")
    cells = load_cells(args.root, args.manifest)
    mono = mono_as_rgb_sessions(args.root, cells) if mono_as_rgb else frozenset()
    cells = drop_foreign_channel_sessions(args.root, cells, keep=mono)
    exclude = read_cell_list(args.exclude_cells)
    extra = read_cell_list(args.extra_cells)
    # The training board's review (the owner, 2026-12-21: every tile trains): the clean list is an opt-in filter, so only a run
    # that passes --only-cells is held to the confirmed list: nothing off it enters the pick or the extra cells. An empty list trains on nothing, never on all.
    only = frozenset(read_cell_list(args.only_cells)) if args.only_cells else None
    if only is not None:
        dropped = sorted(k for k in extra if k not in only)
        extra = {k for k in extra if k in only}
        print(f"only cells: {sum(1 for k in only if k in cells)} of {len(cells)} cells in this root are on the confirmed list "
              f"({args.only_cells})" + (f"; {len(dropped)} extra cells off it left out" if dropped else ""))
    train_keys, val_keys, train_s, val_s = choose(
        cells, args.train_sessions, args.val_sessions, args.cells_per_session,
        require_halves=args.require_halves,
        val_names=read_val_list(args.val_from_list) or read_val_names(args.val_from_meta),
        val_cells_per_session=args.val_cells_per_session,
        train_names=read_train_names(args.train_from_list),
        exclude=frozenset(exclude), only=only)
    if exclude:
        print(f"excluded {sum(1 for k in exclude if k in cells)} listed cells from the pick ({args.exclude_cells})")
    if extra:
        missing = sorted(k for k in extra if k not in cells)
        if missing:
            raise SystemExit(f"{len(missing)} listed cells are not in this root, e.g. {missing[:3]}")
        have = set(train_keys) | set(val_keys)
        in_train, in_val = set(train_s), set(val_s)
        add_train = sorted(k for k in extra if k[0] in in_train and k not in have)
        add_val = sorted(k for k in extra if k[0] in in_val and k not in have)
        outside = sum(1 for k in extra if k[0] not in in_train and k[0] not in in_val)
        train_keys = train_keys + add_train
        val_keys = val_keys + add_val
        print(f"extra cells: {len(add_train)} train, {len(add_val)} val added ({args.extra_cells})"
              + (f"; {outside} in sessions of neither split, not added" if outside else ""))
    report_only_cells(args.only_cells if only is not None else None, train_keys, train_s, val_keys, val_s)
    keys = train_keys + val_keys
    print(f"sessions: {len(train_s)} train / {len(val_s)} val; cells: "
          f"{len(train_keys)} train / {len(val_keys)} val")
    if args.require_halves:
        print("  (restricted to sessions carrying a half-master pair)")
    # The one-channel sessions this cache actually holds (a session --mono-as-rgb kept but neither split picked is not one).
    mono_held = sorted({k[0] for k in keys} & mono)
    if mono_as_rgb:
        print(f"  --mono-as-rgb: {len(mono_held)} one-channel session(s) held in three equal channels, the plane a root of "
              f"three lower: {sum(1 for k in train_keys if k[0] in mono)} train / {sum(1 for k in val_keys if k[0] in mono)} "
              f"val cells")
        for s in mono_held:
            print(f"    {s}")

    os.makedirs(args.cache, exist_ok=True)
    n = len(keys)
    # [cell, 11, C, H, W]: slot 0 master, 1..8 subs, 9 half_a, 10 half_b. The half slots are
    # written for every cell that has them even when nothing will train on them, so one cache
    # serves the control run and the half-pair run and the two cannot diverge on their tiles.
    # --compact (R2q): only the slots the cells fill, the master and its subs or draws, for a cache whose cells hold no
    # half pair: the synthetic clusters fill one draw of eight, and eleven slots a cell would leave nine of them zeros.
    slots = SLOTS_WITH_HALVES
    if getattr(args, "compact", False):
        if any(has_halves(cells[k]) for k in keys):
            raise SystemExit("--compact leaves out the half slots, and some of these cells carry a half pair")
        slots = 1 + max(min(len(cells[k]["subs"]), SUBS_PER_CELL) for k in keys)
        print(f"  compact: {slots} slots a cell (the master and {slots - 1} sub or draw slot(s)), no half slots")
    # How many sub slots EVERY cell fills. An injected export may write fewer draws than there are slots (R1's
    # star exports write 4 of 8), and a slot it does not fill stays a zero tile, which a trainer drawing from all
    # eight would regress onto the target half the time, silently. Recorded so the trainer samples only these.
    draws = min((min(len(cells[key]["subs"]), SUBS_PER_CELL) for key in keys if cells[key]["subs"]), default=0)
    # R15's contexts, all or none, settled before a byte is written: a draw without its context while others have one stops
    # the prepare here (prepare_context_geometry). None, the cache is the file it always was.
    context = prepare_context_geometry(args.root, cells, keys, draws, load_context_geometry(args.root, args.manifest))
    # R16's catalogue planes, likewise all or none, and of one version.
    catalogue_version = prepare_catalogue_version(args.root, cells, keys, draws,
                                                  load_catalogue_versions(args.root, args.manifest))
    path = os.path.join(args.cache, "tiles.f16")
    mm = np.memmap(path, dtype=np.float16, mode="w+",
                   shape=(n, slots, CH, TILE, TILE))
    halves = []
    # The deconvolver's conditioning label, per (cell, sub slot). NaN means "no label", which is a
    # state the trainer has to see rather than a zero it would silently condition on.
    psf01_by_tile = load_psf01(args.root)
    psf01 = np.full((n, SUBS_PER_CELL), np.nan, dtype=np.float32)
    # The operator's kernel per (cell, sub slot), from the same rows. NaN where a tile has no row.
    kernel_by_tile = load_kernel_rows(args.root)
    kernels = np.full((n, SUBS_PER_CELL, 6), np.nan, dtype=np.float32)

    def read_tile(rel, as_rgb=False):
        """A tile as [CH, TILE, TILE]; `as_rgb` (a session --mono-as-rgb holds) reads one channel and puts it in three."""
        with open(os.path.join(args.root, rel.replace("/", os.sep)), "rb") as fh:
            raw = fh.read()
        want = TILE * TILE * 2 if as_rgb else BYTES
        if len(raw) != want:
            raise SystemExit(f"tile {rel} is {len(raw)} bytes, expected {want}")
        return mono_tile_as_rgb(raw) if as_rgb else np.frombuffer(raw, "<f2").reshape(CH, TILE, TILE)

    # E16's per-pixel planes, by the sidecar rule, under --sigma-root (the export root by default). The array is
    # made only when the first cell has one, so a cache of an export from before E16 is byte for byte unchanged.
    sigma_root = args.sigma_root or args.root

    def read_sigma(rel):
        p = os.path.join(sigma_root, sigma_path_for(rel).replace("/", os.sep))
        if not os.path.exists(p):
            return None
        with open(p, "rb") as fh:
            raw = fh.read()
        if len(raw) != TILE * TILE * 2:
            raise SystemExit(f"plane {p} is {len(raw)} bytes, expected {TILE * TILE * 2}")
        return np.frombuffer(raw, "<f2").reshape(TILE, TILE)

    # Any cell may be the first with a plane: an eval cache's training sessions carry none (noise-planes wrote the
    # eval sessions only), so the check looks at every cell's master and half A, which costs a stat each.
    def has_sidecar(rel):
        return bool(rel) and os.path.exists(os.path.join(sigma_root, sigma_path_for(rel).replace("/", os.sep)))

    sigma = sigma_has = None
    if any(has_sidecar(cells[k]["master"]) or has_sidecar(cells[k].get("half_a"))
           or (cells[k]["subs"] and has_sidecar(cells[k]["subs"][0])) for k in keys):
        sigma = np.memmap(os.path.join(args.cache, SIGMA_FILE), dtype=np.float16, mode="w+",
                          shape=(n, slots, TILE, TILE))
        sigma_has = np.zeros((n, slots), dtype=bool)

    def put_sigma(i, slot, rel, as_rgb=False):
        if sigma is None or not rel:
            return
        plane = read_sigma(rel)
        if plane is not None:
            sigma[i, slot] = mono_plane_as_rgb(plane) if as_rgb else plane
            sigma_has[i, slot] = True

    # R15's contexts: [cells, draws, C, side, side] and, when the cache holds planes, the contexts' planes beside them. A
    # session --mono-as-rgb holds takes its one-channel context in all three channels and its context's plane a root of three
    # lower, as its tile and plane.
    contexts = context_planes = None
    if context is not None:
        context_side = context[0] // context[1]
        contexts = np.memmap(os.path.join(args.cache, CONTEXT_FILE), dtype=np.float16, mode="w+",
                             shape=(n, draws, CH, context_side, context_side))
        if sigma is not None:
            context_planes = np.memmap(os.path.join(args.cache, CONTEXT_SIGMA_FILE), dtype=np.float16, mode="w+",
                                       shape=(n, draws, context_side, context_side))

    def put_context(i, d, rel, slot, as_rgb=False):
        """Draw `rel`'s context into draw index d of cell i, and its plane where the draw (sub slot `slot`) has one."""
        p = os.path.join(args.root, context_path_for(rel).replace("/", os.sep))
        with open(p, "rb") as fh:
            raw = fh.read()
        want = context_side * context_side * 2 * (1 if as_rgb else CH)
        if len(raw) != want:
            raise SystemExit(f"context {p} is {len(raw)} bytes, expected {want}")
        one = np.frombuffer(raw, "<f2").reshape(-1, context_side, context_side)
        contexts[i, d] = np.repeat(one, 3, axis=0) if as_rgb else one
        if context_planes is None or not sigma_has[i, slot]:
            return
        p = os.path.join(sigma_root, context_sigma_path_for(rel).replace("/", os.sep))
        if not os.path.exists(p):
            raise SystemExit(f"{p} is missing beside a draw that has its plane: the export writes a context's plane "
                             f"wherever its draw has one")
        with open(p, "rb") as fh:
            raw = fh.read()
        if len(raw) != context_side * context_side * 2:
            raise SystemExit(f"context plane {p} is {len(raw)} bytes, expected {context_side * context_side * 2}")
        plane = np.frombuffer(raw, "<f2").reshape(context_side, context_side)
        context_planes[i, d] = mono_plane_as_rgb(plane) if as_rgb else plane

    # R16's catalogue planes: [cells, draws, CATALOGUE_CHANNELS, TILE, TILE]. The planes say what the catalogue holds where,
    # whatever the camera, so a session --mono-as-rgb holds takes its planes as they are.
    catalogue = None
    if catalogue_version is not None:
        catalogue = np.memmap(os.path.join(args.cache, CATALOGUE_FILE), dtype=np.float16, mode="w+",
                              shape=(n, draws, CATALOGUE_CHANNELS, TILE, TILE))

    def put_catalogue(i, d, rel):
        """Draw `rel`'s planes into draw index d of cell i."""
        p = os.path.join(args.root, catalogue_path_for(rel).replace("/", os.sep))
        with open(p, "rb") as fh:
            raw = fh.read()
        if len(raw) != CATALOGUE_CHANNELS * TILE * TILE * 2:
            raise SystemExit(f"catalogue planes {p} are {len(raw)} bytes, expected {CATALOGUE_CHANNELS * TILE * TILE * 2}")
        catalogue[i, d] = np.frombuffer(raw, "<f2").reshape(CATALOGUE_CHANNELS, TILE, TILE)

    # The E3 operator's session stretch parameters, BEFORE the tile read: the proof against the cache's
    # clean tiles reads them straight from the export, so a parameter set that fails costs seconds
    # here rather than the fifteen minutes of tile packing it would otherwise sit behind.
    stretch = None
    stretch_info = None
    if args.bake:
        print("  session stretch parameters, proved against the export's clean tiles:")
        stretch, stretch_info = prepare_stretch(args.bake, keys, cells, read_tile)
    else:
        print("  session stretch parameters: NOT written (no --bake); the operator cannot run on this cache")

    t0 = time.perf_counter()
    for i, key in enumerate(keys):
        entry = cells[key]
        as_rgb = key[0] in mono
        paths = [entry["master"]] + sorted(entry["subs"])[:SUBS_PER_CELL]
        for slot, rel in enumerate(paths):
            mm[i, slot] = read_tile(rel, as_rgb)
            put_sigma(i, slot, rel, as_rgb)
            if contexts is not None and 1 <= slot <= draws:
                put_context(i, slot - 1, rel, slot, as_rgb)
            if catalogue is not None and 1 <= slot <= draws:
                put_catalogue(i, slot - 1, rel)
            if slot > 0 and rel in psf01_by_tile:
                psf01[i, slot - 1] = psf01_by_tile[rel]
            if slot > 0 and rel in kernel_by_tile:
                kernels[i, slot - 1] = kernel_by_tile[rel]
        pair = has_halves(entry)
        halves.append(pair)
        if pair:
            mm[i, SLOT_HALF_A] = read_tile(entry["half_a"], as_rgb)
            mm[i, SLOT_HALF_B] = read_tile(entry["half_b"], as_rgb)
            put_sigma(i, SLOT_HALF_A, entry["half_a"], as_rgb)
            put_sigma(i, SLOT_HALF_B, entry["half_b"], as_rgb)
        if (i + 1) % 100 == 0:
            done = i + 1
            rate = done / (time.perf_counter() - t0)
            print(f"  {done}/{n} cells  {rate:5.1f} cells/s  "
                  f"eta {(n - done) / rate / 60:5.1f} min", flush=True)
            pilot_progress(done, n, "cells", f"preparing {os.path.basename(os.path.normpath(args.cache))}")
    mm.flush()
    pilot_progress(n, n, "cells", f"preparing {os.path.basename(os.path.normpath(args.cache))}")
    sigma_planes = 0
    if sigma is not None:
        sigma.flush()
        np.save(os.path.join(args.cache, SIGMA_HAS_FILE), sigma_has)
        sigma_planes = int(sigma_has.sum())
        per_slot = sigma_has.sum(axis=0)
        halves_note = (f", half A {per_slot[SLOT_HALF_A]}, half B {per_slot[SLOT_HALF_B]}" if slots > SLOT_HALF_B
                       else ", no half slots")
        print(f"  per-pixel noise planes: {sigma_planes} (master {per_slot[0]}, draws/subs {int(per_slot[1:SUBS_PER_CELL + 1].sum())}"
              f"{halves_note}) from {sigma_root}")
    else:
        print("  per-pixel noise planes: NONE (no .sigma.f16 beside the tiles; an export from before E16)")

    print(f"  half-master pairs: {sum(halves)}/{n} cells")
    # Whether the sub slots hold INJECTED draws (frame names deg000..) rather than real subs. The
    # trainer needs to know, because --synthetic pairs a slot against slot 0 and that is only a
    # supervised pair when slot 0 is the clean target of the degradation rather than an integration
    # the subs are noisy views OF. Recorded from the tiles that were actually read, not from a flag,
    # so a cache cannot claim to be something its bytes are not.
    # A cross-night pair cache (tianwen dataset pair) has NO sub tiles: its two nights sit in the half
    # slots and the sub slots stay zero. `all()` over nothing is True, so without this a pair cache
    # would read as injected and --synthetic would regress zeros onto the master.
    has_subs = any(cells[key]["subs"] for key in keys)
    injected = has_subs and all(
        os.path.basename(rel).rsplit("_", 1)[-1].startswith("deg")
        for key in keys for rel in cells[key]["subs"][:SUBS_PER_CELL])
    print(f"  sub slots: {'INJECTED draws' if injected else 'real subs' if has_subs else 'EMPTY (a pair cache: train with --half-only)'}")
    if has_subs:
        print(f"  filled sub slots per cell: {draws} of {SUBS_PER_CELL}")
    if contexts is not None:
        contexts.flush()
        if context_planes is not None:
            context_planes.flush()
        print(f"  contexts: {n * draws} draws' {context[0]} px windows {context[1]} times down ({context_side} px) -> "
              f"{CONTEXT_FILE}" + (f", their planes -> {CONTEXT_SIGMA_FILE}" if context_planes is not None
                                   else ", no planes (the cache holds none)"))
    else:
        print("  contexts: NONE (no .ctx.f16 beside the draws)")
    if catalogue is not None:
        catalogue.flush()
        print(f"  catalogue planes: {n * draws} draws' {CATALOGUE_CHANNELS} planes (version {catalogue_version}) -> "
              f"{CATALOGUE_FILE}")
    else:
        print(f"  catalogue planes: NONE (no {CATALOGUE_EXT} beside the draws)")

    labelled = int(np.isfinite(psf01).sum())
    if labelled:
        np.save(os.path.join(args.cache, "psf01.npy"), psf01)
        finite = psf01[np.isfinite(psf01)]
        print(f"  psf01 labels: {labelled}/{psf01.size} degraded slots, "
              f"p5 {np.quantile(finite, 0.05):.3f} p50 {np.quantile(finite, 0.5):.3f} "
              f"p95 {np.quantile(finite, 0.95):.3f}")
    else:
        # Said out loud rather than left to be discovered at train time, because a deconvolution arm
        # launched against an unlabelled cache would fall back to the noise plane and train something
        # nobody asked for.
        print("  psf01 labels: NONE (no degradations.jsonl, or no row carried a measured label)")

    # E3's operator labels. The kernel file is written whenever the export carried the columns; the
    # stretch file needs the bake the masters live in (--bake) and is PROVED against the tiles first.
    import n2n_operator as OP
    kernel_labelled = int(np.isfinite(kernels[..., 0]).sum())
    if kernel_labelled:
        np.save(os.path.join(args.cache, OP.KERNELS_FILE), kernels)
        with open(os.path.join(args.cache, "kernels.json"), "w", encoding="utf-8") as fh:
            json.dump({"columns": list(OP.KERNEL_COLUMNS), "slots": "sub slots 1..8 as index 0..7"}, fh, indent=1)
        est = kernels[..., 3][np.isfinite(kernels[..., 3])]
        fw = kernels[..., 0][np.isfinite(kernels[..., 0])]
        print(f"  operator kernels: {kernel_labelled}/{kernels[..., 0].size} degraded slots, "
              f"{est.mean() * 100:.0f}% estimated (the rest the drawn kernel's effective width), "
              f"fwhm p5 {np.quantile(fw, 0.05):.2f} p50 {np.quantile(fw, 0.5):.2f} p95 {np.quantile(fw, 0.95):.2f} px")
    else:
        print("  operator kernels: NONE (the export predates --estimate-kernels)")
    if stretch is not None:
        np.save(os.path.join(args.cache, OP.STRETCH_FILE), stretch)
        with open(os.path.join(args.cache, "stretch.json"), "w", encoding="utf-8") as fh:
            json.dump({"columns": list(OP.STRETCH_COLUMNS), "target_median": OP.TARGET_MEDIAN,
                       "bake": args.bake, "sessions": stretch_info}, fh, indent=1)

    meta = {
        "cells": n, "slots": slots, "injected": bool(injected), "has_subs": bool(has_subs),
        "draws": draws, "channels": CH,
        "train_cells": len(train_keys), "val_cells": len(val_keys),
        "train_sessions": train_s, "val_sessions": val_s,
        "extra_cells": args.extra_cells, "exclude_cells": args.exclude_cells, "only_cells": args.only_cells,
        "has_halves": halves,
        "psf01_labels": labelled,
        "kernel_labels": kernel_labelled,
        "bake": args.bake,
        "stretch_proved": bool(stretch_info),
        "sigma_planes": sigma_planes,
        "keys": [[k[0], k[1], k[2]] for k in keys],
    }
    # Written only when the switch is on, so a cache prepared without it is the file it always was.
    if mono_as_rgb:
        meta["mono_as_rgb_sessions"] = mono_held
    # R15: only when the draws carried contexts, likewise.
    if contexts is not None:
        meta["context_px"], meta["context_down"], meta["context_draws"] = int(context[0]), int(context[1]), int(draws)
    # R16: only when the draws carried catalogue planes, likewise.
    if catalogue is not None:
        meta["catalogue_version"], meta["catalogue_draws"] = int(catalogue_version), int(draws)
    # The black point the export's stretch was written with (#2309), kept only when it is not the minimum, so a cache of
    # an older export is the file it always was. n2n_export.py states it in the model's contract.
    black_point = load_black_point_sigma(args.root)
    if black_point is not None:
        meta[BLACK_POINT_KEY] = black_point
    # R11: the black point at a quantile, likewise kept only when set. Beside a depth it bounds it (#2870): the export
    # stated both on every row, and the cache keeps both keys for the contract to state.
    black_quantile = load_black_point_quantile(args.root)
    if black_quantile is not None:
        meta[BLACK_POINT_QUANTILE_KEY] = black_quantile
        if black_point is not None:
            print(f"  stretched from {describe_black_point(black_point)}, bounded by {describe_black_point_quantile(black_quantile)}")
        else:
            print(f"  stretched from {describe_black_point_quantile(black_quantile)}")
    else:
        print(f"  stretched from {describe_black_point(black_point)}")
    # The well-covered stretch (2026-12-07), likewise only when on, so an older cache is the file it always was.
    if load_well_covered(args.root):
        meta[WELL_COVERED_KEY] = True
        print("  stretch statistics and unit range read over each master's well-covered area")
    with open(os.path.join(args.cache, "meta.json"), "w", encoding="utf-8") as fh:
        json.dump(meta, fh, indent=1)
    stamp_rows(args.cache)
    gb = os.path.getsize(path) / 2**30
    print(f"cached {n} cells ({gb:.2f} GiB) in {(time.perf_counter()-t0)/60:.1f} min -> {path}")
    prepare_stars(args.cache, args.star_max)


STARS_FILE = "stars.npy"
EMPTY_FILE = "empty.npy"


def prepare_stars(cache, max_per_tile=32):
    """Write `stars.npy` beside the tiles: each cell's CLEAN target (slot 0) run through the gate's own
    detector, so the star-term loss (--star-loss) and the gate see the same stars.

    A separate stage from the tile packing, and re-runnable on an EXISTING cache (--prepare-stars),
    because E2.8 has to train on the very cache E2.7 trained on: re-preparing would re-read 1.9 GiB
    of tiles from the export and put an assumption ("the bytes came out the same") between the arm
    and its paired control. This touches nothing but the new file.

    Layout: float32 [cells, max_per_tile, 4] of (y, x, peak over median in MAD, valid), in CROPPED
    coordinates (BORDER removed), which is the frame the loss and the gate both work in. The sidecar
    `stars.json` records the detector bar and the selection rule so a later reader need not guess.
    """
    import n2n_deconv_gate as DG           # imported here: it imports this module back
    import n2n_metrics as M
    mm, meta = open_cache(cache)
    n = meta["cells"]
    out = np.zeros((n, max_per_tile, len(DG.STAR_TARGET_COLUMNS)), dtype=np.float32)
    # The counterpart: as many EMPTY windows a tile as it has star targets (E2.8b arm N). Written
    # beside the stars from the same pass, so the two files can never describe different tiles.
    empty = np.zeros_like(out)
    counts = []
    empties = []
    t0 = time.perf_counter()
    for i in range(n):
        t = crop(np.asarray(mm[i, SLOT_MASTER], dtype=np.float32)).mean(axis=0)
        med = float(np.median(t))
        _, mad = M.bg_stats(t)
        out[i] = DG.star_targets(t, med, mad, max_per_tile)
        counts.append(int(out[i, :, 3].sum()))
        empty[i] = DG.empty_targets(t, med, mad, counts[-1], max_per_tile, seed=i)
        empties.append(int(empty[i, :, 3].sum()))
    np.save(os.path.join(cache, STARS_FILE), out)
    np.save(os.path.join(cache, EMPTY_FILE), empty)
    with open(os.path.join(cache, "stars.json"), "w", encoding="utf-8") as fh:
        json.dump({"columns": list(DG.STAR_TARGET_COLUMNS), "sigma": DG.STAR_SIGMA,
                   "max_per_tile": max_per_tile, "coordinates": f"cropped by BORDER={BORDER}",
                   "selection": "evenly spaced in peak rank when a tile exceeds max_per_tile",
                   "cells": n, "cells_with_stars": int(sum(c > 0 for c in counts)),
                   "empty_file": EMPTY_FILE, "empty_sigma": DG.STAR_SIGMA_LOW,
                   "empty_rule": "no low-bar detection within the 7x7 window plus one pixel, window max under the low bar, seeded per cell"},
                  fh, indent=1)
    counts = np.array(counts)
    empties = np.array(empties)
    print(f"star targets: {n} cells, stars/tile p10 {np.percentile(counts, 10):.0f} "
          f"p50 {np.median(counts):.0f} p90 {np.percentile(counts, 90):.0f}, "
          f"{int((counts == 0).sum())} cells with none, {int((counts == max_per_tile).sum())} at the "
          f"{max_per_tile} cap, in {time.perf_counter() - t0:.0f} s -> {os.path.join(cache, STARS_FILE)}")
    print(f"empty targets: {int(empties.sum())} windows over {n} cells (wanted {int(counts.sum())}), "
          f"{int((empties < counts).sum())} cells short of their star count -> {os.path.join(cache, EMPTY_FILE)}")


# --------------------------------------------------------------------------- model
CONTEXT_WIDTHS = (32, 64, 128, 256)   # R15's context encoder, a level each
CONTEXT_GRID = 16                     # the side the context encoder pools down to; the tile's footprint is its middle


def build_model(base, upsample=False, cond=0, levels=2, max_ch=0, context=None, catalogue=False):
    """cond is a PLANE COUNT, not a flag: 0 off, 1 the scalar background sigma, COND_BANDS the
    per-band profile. It reads as a bool at every call site that only asks "is conditioning on",
    and `int(True) == 1`, so checkpoints written when it really was a bool still load correctly.

    `levels` is how many times the net halves the tile on the way down (R2n, 2026-10-18): 2, the default, is the net every
    model before R2n is (256, 128 and 64 px, about 66 px of reach), with the same parameter names, so their checkpoints
    load unchanged. Each level doubles the channels, capped at `max_ch` when it is set (0: no cap), and doubles the reach:
    4 levels take a 256 px tile down to 16 px, a reach about the tile's own size, the way StarNet2's eight levels reach
    across its 512 px window.

    `context` (R15's --context, docs/plans/star-remover-training.md, "R15: a wider view") is None for the plain net, or
    (window px, down): the net then also reads the window round its tile `down` times down, with that window's plane, through
    an encoder of its own (ContextBranch, the `ctx.` weights) joined at the bottleneck by a 1 x 1 conv that starts at zero,
    so at its start it is the plain net to the bit and --init-from a plain net's file starts from that net. Its forward
    takes (x, plane, context, context_plane), each plane one channel; it is built for one plane (--cond-map) only. The
    branch is built after the plain net, so a seed draws the plain net's weights as a plain build draws them.

    `catalogue` (R16's --catalogue, #2713, "R16: the catalogue as input") adds the stem `cat`: a 3 x 3 conv from the
    CATALOGUE_CHANNELS planes to the first block's channels, its weight and bias at zero, added to the first conv's output
    before the first LeakyReLU. At its start the net is the plain one (or the context one) to the bit, and since its input
    is not zero its weights take a gradient from the first step. Its forward takes (x, plane, catalogue) or, with
    `context` as well, (x, plane, catalogue, context, context_plane). Built last of all, so a seed draws the plain net and
    the context branch as a build without it draws them; --cond-map only, as the branch."""
    import torch.nn as nn

    def block(cin, cout):
        return nn.Sequential(
            nn.Conv2d(cin, cout, 3, padding=1), nn.LeakyReLU(0.1, inplace=True),
            nn.Conv2d(cout, cout, 3, padding=1), nn.LeakyReLU(0.1, inplace=True))

    import torch

    class UNet(nn.Module):
        """Deliberately small. The question here is whether the DATA supports N2N, not
        whether a big net wins; a 4 M-param net that cannot denoise means the pairing is
        wrong, and that is worth knowing before renting anything.

        With cond=1 the input carries a 4th plane holding the tile's own measured
        background sigma, so denoising strength is an INPUT rather than a constant baked in
        at training time. Without it the model assumes forever the noise level it was trained
        on, which is exactly why a sub-trained net over-cleans a master.

        With cond=COND_BANDS the single plane becomes a per-band profile, because a scalar
        cannot express noise SHAPE and the shape here is not a detail: measured scene-free, all
        three sub-derived regimes share one shape (band1/band0 = 0.601/0.596/0.589) while a
        half-master reads 0.320. So sub-averaging only ever closed the LEVEL half of the
        deployment gap, and one number labels two genuinely different distributions."""

        def __init__(self):
            super().__init__()
            cin = CH + int(cond)
            # Encoder ei at level i (1 is the full tile) holds ch(i) channels; the deepest, e{levels+1}, feeds `mid`. The
            # names are the two-level net's (e1 e2 e3 mid u3 d3 u2 d2 out), so every checkpoint before R2n loads as it was.
            ch = [None] + [base * 2 ** (i - 1) if not max_ch else min(base * 2 ** (i - 1), max_ch) for i in range(1, levels + 2)]
            for i in range(1, levels + 2):
                setattr(self, f"e{i}", block(cin if i == 1 else ch[i - 1], ch[i]))
            self.mid = block(ch[levels + 1], ch[levels + 1])
            # ConvTranspose(k=2,s=2) is the textbook checkerboard generator: the kernel does
            # not evenly tile the stride, so output pixels get uneven numbers of contributions
            # and flat areas mottle. Nearest-upsample + 3x3 conv has no such asymmetry.
            def up(cin, cout):
                if upsample:
                    return nn.Sequential(nn.Upsample(scale_factor=2, mode="nearest"),
                                         nn.Conv2d(cin, cout, 3, padding=1))
                return nn.ConvTranspose2d(cin, cout, 2, stride=2)
            # Decoder: u{j} brings level j up to j-1, d{j} joins it with e{j-1}'s skip.
            for j in range(levels + 1, 1, -1):
                setattr(self, f"u{j}", up(ch[j], ch[j - 1]))
                setattr(self, f"d{j}", block(2 * ch[j - 1], ch[j - 1]))
            self.out = nn.Conv2d(base, CH, 1)
            self.pool = nn.MaxPool2d(2)
            self.levels = levels
            self.deepest = ch[levels + 1]      # the bottleneck's channels, which R15's join projects onto

        has_context = False
        has_catalogue = False

        def encode(self, x, catalogue=None):
            """The skips, finest first; the last is the bottleneck (the deepest skip), which only `mid` reads. With
            `catalogue` (R16's stem) the stem's output is added to the first conv's, before the first LeakyReLU."""
            if catalogue is None:
                first = getattr(self, "e1")(x)
            else:
                e1 = getattr(self, "e1")
                first = e1[0](x) + self.cat(catalogue)
                for layer in list(e1)[1:]:
                    first = layer(first)
            skips = [first]
            for i in range(2, self.levels + 2):
                skips.append(getattr(self, f"e{i}")(self.pool(skips[-1])))
            return skips

        def decode(self, x, skips):
            d = self.mid(skips[-1])
            for j in range(self.levels + 1, 1, -1):
                d = getattr(self, f"d{j}")(torch.cat([getattr(self, f"u{j}")(d), skips[j - 2]], 1))
            # Residual: the net predicts the CORRECTION, so an untrained net is the identity
            # rather than noise, which makes "did it help" readable from step one. The
            # conditioning plane is an input only, so the residual adds to the IMAGE channels.
            return x[:, :CH] + self.out(d)

        def forward(self, x):
            return self.decode(x, self.encode(x))

    if context is None and not catalogue:
        return UNet()

    class ContextBranch(nn.Module):
        """R15's second encoder. The context and its plane (CH + 1 channels, window / down px square) go through
        CONTEXT_WIDTHS, one block a level with a 2 x 2 pool between, are pooled on to CONTEXT_GRID px and take two blocks
        across there (r15_context_probe.py's design, which the plan's costs were measured on), every convolution drawn at
        He's initialisation so the fresh branch sees its input. The features are then cut to
        the tile's footprint (the middle CONTEXT_GRID * TILE / window of them: 4 x 4 for a 1024 px window), resampled onto
        the bottleneck's grid by NEAREST neighbour (each feature repeated over the bottleneck cells inside its footprint, so
        a cell reads the context cell it lies in), and projected onto the bottleneck's channels by a 1 x 1 conv whose
        weight and bias start at zero."""

        def __init__(self, cin, out_ch, grid, window, down):
            super().__init__()
            side = window // down
            if window % down or side % 2 ** (len(CONTEXT_WIDTHS) - 1):
                raise ValueError(f"a {window} px window {down} times down is not a context this branch can read")
            layers, c = [], cin
            for i, width in enumerate(CONTEXT_WIDTHS):
                layers += ([nn.MaxPool2d(2)] if i else []) + [block(c, width)]
                c = width
            size = side // 2 ** (len(CONTEXT_WIDTHS) - 1)
            while size > CONTEXT_GRID and size % 2 == 0:
                layers.append(nn.MaxPool2d(2))
                size //= 2
            if size != CONTEXT_GRID:
                raise ValueError(f"a {side} px context does not pool down to {CONTEXT_GRID} px")
            layers += [block(c, c), block(c, c)]
            self.enc = nn.Sequential(*layers)
            # He's initialisation for the LeakyReLU (fan in, zero biases), not PyTorch's default: at the default a dozen
            # convolutions in a row with no skip leave the features of two different contexts 5e-5 apart (relative, R14's
            # widths), all bias, so a fresh branch would start blind to its input and spend a short run's steps finding it;
            # at He's they stand 6e-2 apart. The join below still starts at zero, so the net starts as the plain one.
            for m in self.enc.modules():
                if isinstance(m, nn.Conv2d):
                    nn.init.kaiming_normal_(m.weight, a=0.1, nonlinearity="leaky_relu")
                    nn.init.zeros_(m.bias)
            k = CONTEXT_GRID * TILE // window
            if k < 1 or CONTEXT_GRID * TILE % window or (CONTEXT_GRID - k) % 2 or grid % k:
                raise ValueError(f"a {TILE} px tile's footprint in a {window} px window is not whole cells of the "
                                 f"{CONTEXT_GRID} x {CONTEXT_GRID} features, or does not tile a {grid} x {grid} bottleneck")
            self.k, self.c0, self.grid = k, (CONTEXT_GRID - k) // 2, grid
            self.proj = nn.Conv2d(c, out_ch, 1)
            nn.init.zeros_(self.proj.weight)
            nn.init.zeros_(self.proj.bias)

        def forward(self, ctx):
            f = self.enc(ctx)
            f = f[..., self.c0:self.c0 + self.k, self.c0:self.c0 + self.k]
            f = nn.functional.interpolate(f, size=(self.grid, self.grid), mode="nearest")
            return self.proj(f)

    class ContextUNet(UNet):
        """The plain net and R15's context branch, added to its bottleneck (the deepest skip) before `mid`."""

        has_context = True

        def __init__(self):
            super().__init__()
            self.context_px, self.context_down = int(context[0]), int(context[1])
            # Built LAST, so a seed draws the plain net's weights exactly as a plain build does.
            self.ctx = ContextBranch(CH + 1, self.deepest, TILE // 2 ** levels, self.context_px, self.context_down)

        def forward(self, x, plane, context, context_plane):
            xc = torch.cat([x, plane], dim=1)
            skips = self.encode(xc)
            skips[-1] = skips[-1] + self.ctx(torch.cat([context, context_plane], dim=1))
            return self.decode(xc, skips)

    class CatalogueUNet(UNet):
        """The plain net with R16's catalogue stem (`cat`) on its first conv, and R15's context branch at its bottleneck
        when `context` is given too."""

        has_catalogue = True

        def __init__(self):
            super().__init__()
            self.has_context = context is not None
            if self.has_context:
                self.context_px, self.context_down = int(context[0]), int(context[1])
                self.ctx = ContextBranch(CH + 1, self.deepest, TILE // 2 ** levels, self.context_px, self.context_down)
            # Built LAST, so a seed draws the plain net (and the branch) exactly as a build without the stem does; drawn
            # by PyTorch's default and then set to zero, so the net begins as the one without it.
            self.cat = nn.Conv2d(CATALOGUE_CHANNELS, getattr(self, "e1")[0].out_channels, 3, padding=1)
            nn.init.zeros_(self.cat.weight)
            nn.init.zeros_(self.cat.bias)

        def forward(self, x, plane, catalogue, context=None, context_plane=None):
            xc = torch.cat([x, plane], dim=1)
            skips = self.encode(xc, catalogue)
            if self.has_context:
                skips[-1] = skips[-1] + self.ctx(torch.cat([context, context_plane], dim=1))
            return self.decode(xc, skips)

    if int(cond) != 1:
        raise ValueError(f"the {'context branch' if context is not None else 'catalogue stem'} is the --cond-map net's: one "
                         f"plane beside the tile, not {int(cond)}")
    return CatalogueUNet() if catalogue else ContextUNet()


# --------------------------------------------------------------------- noise conditioning
def bg_sigma_torch(t):
    """Per-sample background sigma: MAD of the darkest half of the luminance.

    Every pixel in the darkest half sits below the median, so |v - med| there is med - v and
    its median is exactly the 25th percentile measured down from the median. That closed form
    avoids a masked median on the GPU and matches the numpy estimator the metrics use.
    """
    b = t.shape[0]
    flat = t[:, :CH].mean(dim=1).reshape(b, -1).float()
    med = flat.quantile(0.5, dim=1, keepdim=True)
    return (med - flat.quantile(0.25, dim=1, keepdim=True)).view(b, 1, 1, 1)


SIGMA_SCALE = 100.0  # a single sub sits near 0.01, so this puts the plane around 1.0

# Difference-of-Gaussian band edges in sigma-pixels, covering roughly 2-4, 4-8 and 8-16 px
# wavelengths. Every band is a BANDPASS with zero DC, so none can pick up the smooth scene.
COND_BAND_SIGMAS = ((0.0, 1.0), (1.0, 2.0), (2.0, 4.0))
COND_BANDS = len(COND_BAND_SIGMAS)
# Measured (n2n_bandprobe.py, 160 val cells) so a single sub lands near 1.0 in every plane.
COND_BAND_SCALES = (167.4, 267.6, 389.5)
COND_SCENE_SIGMA = 8.0   # coarse low-pass standing in for "how bright is the scene here"
COND_FAINT_FRAC = 0.25   # measure each band only over the faintest quarter


def band_sigma_torch(t):
    """Per-sample, per-band robust noise sigma. Returns [N, COND_BANDS, 1, 1].

    Two things this must get right, and the naive version gets both wrong:

    A band-passed image is NOT scene-free. Band-passing removes only the smooth component, and
    nebulosity plus star wings sit squarely in the 1-4 px bands, so a whole-tile MAD per band
    reads scene as noise. Restricting to the faintest quarter by a coarse low-pass is the same
    trick the scalar estimator's darkest-half does, applied per band, and it matters: against the
    scene-free truth it recovers 87% of the sub-to-half shape movement in band1 and 62% in band2,
    where the unmasked version manages 72% and only 31%.

    And it has to be computable from ONE image, because that is all inference ever has. The
    scene-free measurement needs two independent views of the same scene and exists only as the
    yardstick this estimator is calibrated against.
    """
    import torch
    dev = t.device
    ks = {s: _gauss_kernel(s, dev) for pair in COND_BAND_SIGMAS for s in pair if s > 0}
    ks[COND_SCENE_SIGMA] = _gauss_kernel(COND_SCENE_SIGMA, dev)

    lum = t[:, :CH].mean(dim=1, keepdim=True).float()
    scene = _blur(lum, ks[COND_SCENE_SIGMA]).flatten(1)
    keep = scene <= scene.quantile(COND_FAINT_FRAC, dim=1, keepdim=True)

    def masked_median(v, keepdim=False):
        # Excluded pixels pushed to +inf, so the kept values are exactly the lowest
        # COND_FAINT_FRAC of each sorted row and their median sits at quantile FRAC/2.
        # A ragged gather has no batched form; this does the same thing in one kernel.
        pushed = torch.where(keep, v, torch.full_like(v, float("inf")))
        return torch.quantile(pushed, COND_FAINT_FRAC / 2, dim=1, keepdim=keepdim)

    out = []
    for lo, hi in COND_BAND_SIGMAS:
        a = lum if lo == 0 else _blur(lum, ks[lo])
        band = (a - _blur(lum, ks[hi])).flatten(1)
        out.append(masked_median((band - masked_median(band, keepdim=True)).abs()))
    return torch.stack(out, dim=1).view(-1, COND_BANDS, 1, 1)


def with_sigma(x, strength=1.0, planes=1):
    """Append the conditioning plane(s) to an image batch.

    `strength` deliberately LIES to the model about how noisy its input is. Because denoising
    strength is an input rather than a constant learned at training time, overstating sigma is
    a free strength dial at inference with no retraining: 1.0 is honest, >1 denoises harder,
    <1 gentler. The catch is that it walks the model away from the conditioning it was trained
    on, so it has to be measured rather than assumed monotone-and-safe.

    With planes=COND_BANDS the dial becomes per-band for free, which is the per-frequency
    strength control the plan had deferred: `strength` may be a scalar or a COND_BANDS-long
    sequence. Nothing user-facing is required for it to exist.
    """
    import torch
    if planes == COND_BANDS:
        s = band_sigma_torch(x) * torch.tensor(
            COND_BAND_SCALES, device=x.device, dtype=torch.float32).view(1, COND_BANDS, 1, 1)
        if not isinstance(strength, (int, float)):
            strength = torch.tensor(list(strength), device=x.device,
                                    dtype=torch.float32).view(1, COND_BANDS, 1, 1)
        s = s * strength
    else:
        s = bg_sigma_torch(x) * SIGMA_SCALE * strength
    return torch.cat([x, s.expand(-1, -1, x.shape[2], x.shape[3])], dim=1)


def load_model(cache, name, dev):
    """One loader for every eval script, so a checkpoint flag can never be read two ways.

    Returns the conditioning PLANE COUNT, which is falsy when off. Checkpoints predating the
    band profile stored `cond` as a bool and `int(True) == 1` is the scalar plane, so they load
    unchanged and no migration is needed.
    """
    import torch
    ck = torch.load(os.path.join(cache, name), map_location="cpu")
    # The net's channel count is the checkpoint's own; one from before H7 is 3-channel.
    use_channels(ck.get("channels", 3))
    planes = int(ck.get("cond", 0))
    if ck.get("operator") == "rl":
        # An E3.1 checkpoint: the operator around its prior. `planes` stays the label-plane count the
        # gate appends (1), which is what every caller uses it for; the prior itself takes no planes.
        import n2n_operator as OP
        prior = OP.StretchedPrior(build_model(ck["prior_base"], ck.get("upsample", False), 0),
                                  every=ck.get("prior_every", 1))
        model = OP.RLOperator(ck["rl_k"], prior=prior).to(dev)
    else:
        # R15: a --context checkpoint says so, with its window; the net then takes (x, plane, context, context_plane).
        # R16: a --catalogue checkpoint says so too; the net then takes the planes after the tile's plane.
        geometry = (ck["context_px"], ck["context_down"]) if ck.get("context") else None
        model = build_model(ck["base"], ck.get("upsample", False), planes, ck.get("levels", 2), ck.get("max_ch", 0),
                            context=geometry, catalogue=bool(ck.get("catalogue", False))).to(dev)
        if ck.get("catalogue"):
            model.catalogue_version = int(ck["catalogue_version"])
            model.catalogue_blank = float(ck.get("catalogue_blank", 0.0))
    model.load_state_dict(ck["model"])
    model.eval()
    # E16: a model that conditions on the stored per-pixel plane says so, so no caller can feed it the scalar.
    model.cond_map = bool(ck.get("cond_map", False))
    return model, planes


def refuse_context_model(model, name):
    """Exit naming the checkpoint when `model` is a --context net (R15) or a --catalogue net (R16): it takes each tile's
    context and the context's plane, or its catalogue planes, as well, which a script that feeds (x, plane) alone does not
    supply."""
    if getattr(model, "has_catalogue", False):
        raise SystemExit(f"{name} is a --catalogue checkpoint (R16): it takes each tile's catalogue planes as well, which "
                         f"this script does not feed. Score it through the exported graph and the C# runner (n2n_export.py, "
                         f"then tianwen), which draws the planes from the frame's plate solution.")
    if getattr(model, "has_context", False):
        raise SystemExit(f"{name} is a --context checkpoint (R15): it takes each tile's context and the context's plane as "
                         f"well, which this script does not feed. Score it through the exported graph and the C# runner "
                         f"(n2n_export.py, then tianwen), or run the model by hand with its contexts.")


def load_plain_model(cache, name, dev):
    """load_model for a script that feeds (x, plane) only: a --context checkpoint is refused by name, not by a TypeError."""
    model, planes = load_model(cache, name, dev)
    refuse_context_model(model, name)
    return model, planes


def denoise_onnx(path, src, batch=16, strength=1.0, planes=None, views=1):
    """Run a `mapped` ONNX export (image + plane in, as N2nLinearRunner feeds the shipped graph) over an [N,3,H,W] float32
    array on the CPU, averaged over `views` (INFERENCE_VIEWS): each view of the tile and its plane is run, turned back,
    and the views' outputs averaged, as the C# runners do. Scores the shipped file itself, so no checkpoint is needed."""
    sess = _onnx_session(path)
    if [i.name for i in sess.get_inputs()] != ["image", "plane"]:
        raise SystemExit(f"{path} is not a `mapped` export (inputs image, plane); only that shape is scored here")
    if planes is None:
        raise SystemExit(f"{path} takes the per-pixel noise plane: pass the input's planes")
    if src.shape[1] != 3:
        raise SystemExit(f"{path} is a 3-channel graph and the input has {src.shape[1]}")
    chosen = INFERENCE_VIEWS[views]
    out = []
    for i in range(0, len(src), batch):
        x = np.asarray(src[i:i + batch], dtype=np.float32)
        p = np.asarray(planes[i:i + batch], dtype=np.float32) * strength
        total = None
        for flip, turns in chosen:
            y = sess.run(None, {"image": np.ascontiguousarray(_view(x, flip, turns)),
                                "plane": np.ascontiguousarray(_view(p, flip, turns)[:, None])})[0]
            y = _unview(y, flip, turns)
            total = y if total is None else total + y
        out.append(total / len(chosen))
    return np.concatenate(out)


_DENOISE_LAST = {}


def denoise(cache, name, src, dev, batch=16, strength=1.0, planes=None, replicate_mono=False, views=1, restore=None,
            balances=None):
    """`denoise_net` and then, when asked, the C# runner's level restore (restore_level, E18a), each tile's restore on the
    whole tile. The net's output for the last (model, views, strength, input, planes) is kept, so a scorer that reads one
    model under several restores runs the net once."""
    # The memo holds the input and planes themselves, so an id cannot be reused by another array while it is kept.
    key = (name, views, strength, replicate_mono)
    if not (_DENOISE_LAST.get("key") == key and _DENOISE_LAST.get("src") is src and _DENOISE_LAST.get("planes") is planes):
        _DENOISE_LAST.clear()
        _DENOISE_LAST.update(key=key, src=src, planes=planes,
                             out=denoise_net(cache, name, src, dev, batch, strength, planes, replicate_mono, views))
    return restore_level(_DENOISE_LAST["out"].copy(), src, restore, balances)


def denoise_net(cache, name, src, dev, batch=16, strength=1.0, planes=None, replicate_mono=False, views=1):
    """Run a checkpoint over an [N,C,H,W] float32 array, honouring its conditioning flag.

    `planes` [N, H, W] is the input's per-pixel noise plane, required by a --cond-map checkpoint and refused by
    any other (which would silently ignore it).

    `replicate_mono` (H7's `rgb` baseline): a 3-channel checkpoint run on a 1-channel array gets the mono plane as
    three equal channels and its output averaged back to one, which is how a colour model would serve mono with no
    new weights. Without it a channel mismatch is refused, never guessed at.

    `views` (1, 2, 4 or 8, INFERENCE_VIEWS): the model is run on each view of the tile and its plane, each output turned
    back, and the views averaged. A `.onnx` name runs the shipped graph through onnxruntime (denoise_onnx)."""
    path = name if os.path.isabs(name) else os.path.join(cache, name)
    if path.lower().endswith(".onnx"):
        if replicate_mono:
            raise SystemExit("replicate_mono is not wired for an ONNX graph")
        return denoise_onnx(path, src, batch, strength, planes, views)
    import torch
    chosen = INFERENCE_VIEWS[views]
    model, plane_count = load_model(cache, name, dev)
    net_channels = CH
    # load_model set the module's count to the checkpoint's; the array's own count is the one the caller reads back.
    refuse_context_model(model, name)
    use_channels(src.shape[1])
    replicate = net_channels != src.shape[1]
    if replicate and not (replicate_mono and net_channels == 3 and src.shape[1] == 1):
        raise SystemExit(f"{name} is a {net_channels}-channel net and the input has {src.shape[1]}; pass "
                         f"replicate_mono (--replicate-mono) to feed a mono input to a colour net as three equal channels")
    if not plane_count and strength != 1.0:
        raise ValueError(f"{name} is not conditioned, so strength has nothing to act on")
    if model.cond_map and planes is None:
        raise SystemExit(f"{name} conditions on a per-pixel noise plane (--cond-map): pass the input's planes "
                         f"(the cache's sigma.f16 for that slot)")
    if planes is not None and not model.cond_map:
        raise SystemExit(f"{name} conditions on the tile's scalar sigma, not a per-pixel plane; do not pass planes")
    out = []
    with torch.no_grad():
        for i in range(0, len(src), batch):
            x = torch.from_numpy(src[i:i + batch]).to(dev)
            if replicate:
                x = x.expand(-1, net_channels, -1, -1).contiguous()
            p = (torch.from_numpy(np.ascontiguousarray(planes[i:i + batch], dtype=np.float32))
                 if model.cond_map else None)
            total = None
            for flip, turns in chosen:
                xv = _view(x, flip, turns)
                if model.cond_map:
                    y = model(with_plane(xv, _view(p, flip, turns), strength))
                else:
                    y = model(with_sigma(xv, strength, plane_count) if plane_count else xv)
                y = _unview(y, flip, turns)
                total = y if total is None else total + y
            y = total / len(chosen)
            if replicate:
                y = y.mean(dim=1, keepdim=True)
            out.append(y.cpu().numpy())
    return np.concatenate(out)


# --------------------------------------------------------------------------- train
def _gauss_kernel(sigma, dev):
    import torch
    r = max(1, int(3 * sigma))
    x = torch.arange(-r, r + 1, device=dev, dtype=torch.float32)
    k = torch.exp(-(x ** 2) / (2 * sigma ** 2))
    return (k / k.sum()).view(1, 1, -1)


def _blur(t, k):
    import torch.nn.functional as F
    c = t.shape[1]
    r = k.shape[-1] // 2
    kh = k.expand(c, 1, 1, k.shape[-1])
    kv = k.view(1, 1, -1, 1).expand(c, 1, k.shape[-1], 1)
    t = F.conv2d(F.pad(t, (r, r, 0, 0), mode="reflect"), kh, groups=c)
    return F.conv2d(F.pad(t, (0, 0, r, r), mode="reflect"), kv, groups=c)


# The star-term loss's window: 7x7 around each detected star, an aperture of radius 3 (29 px) and a
# core of radius 1.5 (the 3x3 block, 9 px). The core is a block rather than a 5-px plus so a peak that
# lands half a pixel off the detected maximum still sits inside it.
STAR_WINDOW_R = 3
STAR_APERTURE_R = 3.0
STAR_CORE_R = 1.5


class StarTerm:
    """E2.8 / H10: a loss that counts STARS, because L2 counts pixels.

    Pixel-wise L2, banded or not, weights error by amplitude squared times pixel count, and a faint
    star is ten pixels at a few sigma: about 1e-4 of a tile's loss, so suppressing it is free. E2.7
    measured that arithmetic working (width 1.328 with 0.54 of the truth's stars against a 0.62
    floor). This term gives every detected star EQUAL weight regardless of its brightness or size, in
    three ratios that are each dimensionless and each about the star rather than the background:

      |log flux_out / flux_target|   over the aperture (r <= 3), so the star keeps its light;
      |log peak_out / peak_target|   the brightest core pixel, so it keeps its height;
      |log conc_out / conc_target|   concentration = core energy over aperture energy, which RISES
                                     when a star tightens, so it must tighten exactly as much as the
                                     target did and no more.

    Everything is background-subtracted against the TARGET tile's median and clamped at zero, with one
    MAD of the target's darkest half added inside every log so a star the output has erased reads a
    finite, large penalty instead of an infinite one. The luminance (channel mean) is used, which is
    what the gate measures on.

    The weight is set ONCE, so the term equals the L2 term on the first batch that carries a star, and
    is then fixed and logged. Never tuned on the gate: a weight chosen by watching the selection metric
    would be a second selection on the same held-out session.
    """

    def __init__(self, stars, device, empties=None):
        import torch
        self.stars = torch.as_tensor(stars, device=device, dtype=torch.float32)  # [cells, S, 4]
        # E2.8b arm N: the same ratios over windows where the target is EMPTY, concatenated onto the
        # star set so each empty window weighs exactly what a star does. Raising a peak over empty sky
        # then costs what lowering a star's peak costs, which E2.8's term never charged for.
        if empties is not None:
            self.stars = torch.cat([self.stars, torch.as_tensor(empties, device=device, dtype=torch.float32)], dim=1)
        off = torch.arange(-STAR_WINDOW_R, STAR_WINDOW_R + 1, device=device)
        self.oy = off.view(1, 1, -1, 1)
        self.ox = off.view(1, 1, 1, -1)
        dist = torch.sqrt((off.view(-1, 1) ** 2 + off.view(1, -1) ** 2).float())
        self.aperture = (dist <= STAR_APERTURE_R).float()
        self.core = (dist <= STAR_CORE_R).float()
        self.n_aperture = float(self.aperture.sum())
        self.n_core = float(self.core.sum())

    def __call__(self, pc, yc, idx, scale=1.0):
        """Mean of the three-ratio penalty over every valid star in the batch, and the star count.

        pc, yc: [B, C, H, W] CROPPED prediction and target; idx: the batch's cache cell indices.
        scale: the factor the whole tile was resampled by before the crop (E3.2's scale augmentation);
        the stored positions are in the unscaled CROPPED frame, so a position p maps to
        (p + BORDER) * scale - BORDER, and a star whose 7x7 window leaves the resampled crop is
        invalidated rather than clamped into a wrong place.
        Returns a zero (still attached) when the batch carries no star, and 0 as the count.
        """
        import torch
        st = self.stars[torch.as_tensor(idx, device=self.stars.device)]  # [B, S, 4]
        valid = st[..., 3] > 0
        if scale != 1.0:
            st = st.clone()
            st[..., :2] = ((st[..., :2] + BORDER) * scale - BORDER).round()
            h, w = pc.shape[-2], pc.shape[-1]
            valid = valid & (st[..., 0] >= STAR_WINDOW_R) & (st[..., 0] < h - STAR_WINDOW_R) \
                & (st[..., 1] >= STAR_WINDOW_R) & (st[..., 1] < w - STAR_WINDOW_R)
            # Invalid entries still index the gather below; park them inside the frame.
            st[..., 0] = st[..., 0].clamp(STAR_WINDOW_R, h - STAR_WINDOW_R - 1)
            st[..., 1] = st[..., 1].clamp(STAR_WINDOW_R, w - STAR_WINDOW_R - 1)
        n = int(valid.sum())
        if n == 0:
            return pc.sum() * 0.0, 0

        lo = pc.mean(1)      # [B, H, W]
        lt = yc.mean(1)
        flat = lt.flatten(1)
        med = flat.median(dim=1).values                                   # [B]
        mad = (med - flat.quantile(0.25, dim=1)).clamp_min(1e-6)          # bg_sigma_torch's closed form
        ys = st[..., 0].long()
        xs = st[..., 1].long()
        yy = ys[..., None, None] + self.oy                                 # [B, S, 7, 7]
        xx = xs[..., None, None] + self.ox
        b = torch.arange(pc.shape[0], device=pc.device).view(-1, 1, 1, 1)
        so = (lo[b, yy, xx] - med.view(-1, 1, 1, 1)).clamp_min(0)
        stt = (lt[b, yy, xx] - med.view(-1, 1, 1, 1)).clamp_min(0)
        eps = mad.view(-1, 1)                                              # one MAD per pixel

        flux_o = (so * self.aperture).sum((-1, -2)) + eps * self.n_aperture
        flux_t = (stt * self.aperture).sum((-1, -2)) + eps * self.n_aperture
        peak_o = (so * self.core).amax((-1, -2)) + eps
        peak_t = (stt * self.core).amax((-1, -2)) + eps
        core_o = (so * self.core).sum((-1, -2)) + eps * self.n_core
        core_t = (stt * self.core).sum((-1, -2)) + eps * self.n_core

        per_star = ((torch.log(flux_o) - torch.log(flux_t)).abs()
                    + (torch.log(peak_o) - torch.log(peak_t)).abs()
                    + (torch.log(core_o / flux_o) - torch.log(core_t / flux_t)).abs())
        return (per_star * valid).sum() / n, n


def gate_cells(meta, n_sessions, limit):
    """Val cells belonging to the FIRST n_sessions val sessions, for the mid-training probe.

    Deliberately a subset of the val sessions rather than all of them: selecting a checkpoint on
    a measurement spends the held-out-ness of whatever it was measured on, so the remaining val
    session stays clean for the report. Gating on training cells would keep val pristine but
    measure tiles the model has already fitted.
    """
    wanted = set(meta["val_sessions"][:n_sessions])
    keys, n_train = meta["keys"], meta["train_cells"]
    picked = [i for i in range(n_train, meta["cells"]) if keys[i][0] in wanted]
    return _thin(picked, limit)


def _thin(picked, limit):
    """Evenly spaced rather than the first N, so one corner of one panel cannot stand for a slice."""
    if limit and len(picked) > limit:
        step = len(picked) / limit
        picked = [picked[int(j * step)] for j in range(limit)]
    return picked


def observer_cells(meta, n_selecting, limit):
    """Per-session cell lists for the val sessions the gate does NOT select on.

    These exist to make a session-STABILITY question answerable: `spurious_over_floor` does not
    transfer between sessions, so a fixed threshold means different things depending on which one a
    run happened to probe, and the proposed remedy is a relative stopping rule on the metric whose
    ORDERING does transfer (`log_ratio`). Testing that needs the same run's trajectory measured on
    two sessions at once, which no run has ever produced.

    Observing costs no held-out-ness, because held-out-ness is spent by SELECTING on a measurement,
    not by taking it. Selection stays on the first session exactly as before, so these runs remain
    comparable to the earlier ones, and the extra trajectory is recorded and never acted on.
    """
    keys, n_train = meta["keys"], meta["train_cells"]
    out = []
    for s in meta["val_sessions"][n_selecting:]:
        cells = [i for i in range(n_train, meta["cells"]) if keys[i][0] == s]
        if cells:
            out.append((s, _thin(cells, limit)))
    return out


def optimizer_groups(model, lr, context_lr=None, catalogue_lr=None):
    """The optimiser's parameter groups: one at `lr`, or with R15's --context-lr the context branch (its encoder and its
    join, the parameters under `ctx.`) in a group of its own at `context_lr`, and with R16's --catalogue-lr the catalogue
    stem (`cat.`) in one at `catalogue_lr`, the trunk keeping `lr`. Every parameter is in exactly one group, a part without
    its own rate stays in the trunk's, and a net without the part refuses its rate. The trunk's group comes first, then
    the context's, then the catalogue's; each extra group carries its `name` for the log."""
    named = list(model.named_parameters())
    extra = []
    for rate, prefix, name, option, switch in ((context_lr, CONTEXT_PREFIX, "context", "--context-lr", "--context"),
                                               (catalogue_lr, CATALOGUE_PREFIX, "catalogue", "--catalogue-lr", "--catalogue")):
        if rate is None:
            continue
        if not rate > 0:
            part = "branch" if name == "context" else "stem"
            raise SystemExit(f"{option} {rate} is not a rate: give a positive one (a {part} to leave untrained is left out "
                             f"of the net by dropping {switch}, not frozen by a zero)")
        params = [p for n, p in named if n.startswith(prefix)]
        if not params:
            raise SystemExit(f"{option} is the {name} {'branch' if name == 'context' else 'stem'}'s rate: give {switch} with it")
        extra.append((prefix, {"params": params, "lr": rate, "name": name}))
    if not extra:
        return [{"params": list(model.parameters())}]
    own = tuple(prefix for prefix, _ in extra)
    return [{"params": [p for n, p in named if not n.startswith(own)]}] + [g for _, g in extra]


def halve_group_rates(opt):
    """The plateau halving: each parameter group halves its own rate (--context-lr's and --catalogue-lr's groups have one
    of their own)."""
    for g in opt.param_groups:
        g["lr"] = g["lr"] * 0.5


def rates_text(opt):
    """The log's rate: the trunk's, and each group with a rate of its own beside it, by name."""
    groups = opt.param_groups
    text = f"{groups[0]['lr']:.2e}"
    extra = [f"{g.get('name', 'context')} {g['lr']:.2e}" for g in groups[1:]]
    return text if not extra else f"{text} ({', '.join(extra)})"


def train(args):
    import torch
    import torch.nn as nn

    # Before open_cache, whose memmap of a file too short says only that memory ran out.
    with open(os.path.join(args.cache, "meta.json"), encoding="utf-8") as fh:
        check_cache_rows(args.cache, json.load(fh))
    mm, meta = open_cache(args.cache)
    n = meta["cells"]
    if args.half_only:
        # A cross-night pair cache: the two nights are the half slots and the sub slots are empty,
        # so the half regime is the only one with pixels in it. Implied here, before the RAM load
        # below decides on it, and the regime list is emptied further down.
        args.half_pairs = True
    if args.pair_avg > 1 or args.mix_avg or args.half_pairs:
        # Averaging K subs per side multiplies the per-sample reads by K, and fancy-indexing a
        # memmap per sample is far slower than the GPU step it feeds, so the whole cache is
        # resident. It stays float16 here (asarray on an f16 memmap does not widen), which is
        # what keeps it affordable: the v17 cache is 2940 cells = 11.8 GiB, and a f32 copy would
        # be 23.7 GiB and would not fit. Sizing a cache is therefore bounded by RAM, not disk --
        # cells x 11 x 3 x 256 x 256 x 2 bytes, or 4.33 MiB per cell.
        print("loading tiles into RAM for the averaging path ...", flush=True)
        mm = np.asarray(mm)
    n_train = meta["train_cells"]
    # #1947: with --oversample-factor the listed sessions' cells are drawn that many times as often as any other; off, the
    # draw below is the one it always was, the rng stream included.
    cell_p = None
    if args.oversample_factor != 1.0 and getattr(args, "oversample_cells", None):
        # R11 (#1658): listed cells, not whole sessions, drawn that many times as often.
        if args.oversample_sessions:
            raise SystemExit("--oversample-cells and --oversample-sessions are two lists for one factor; give one")
        try:
            cell_p, n_listed = cell_list_draw_weights(meta["keys"], n_train, read_cell_list(args.oversample_cells), args.oversample_factor)
        except ValueError as e:
            raise SystemExit(str(e))
        n_list = len(read_cell_list(args.oversample_cells))
        print(f"oversampling {n_listed} listed training cells (of {n_list} listed; the rest are held out) x {args.oversample_factor:g}: "
              f"their share of the draws {100.0 * n_listed * args.oversample_factor / (n_train - n_listed + n_listed * args.oversample_factor):.1f} % "
              f"(was {100.0 * n_listed / n_train:.1f} %)", flush=True)
    elif args.oversample_factor != 1.0:
        if not args.oversample_sessions:
            raise SystemExit("--oversample-factor needs --oversample-sessions or --oversample-cells")
        cell_p = cell_draw_weights(meta["keys"], n_train, read_session_list(args.oversample_sessions), args.oversample_factor)
        listed = set(read_session_list(args.oversample_sessions))
        n_listed = sum(1 for k in meta["keys"][:n_train] if k[0] in listed)
        print(f"oversampling {len(listed)} sessions ({n_listed} of {n_train} training cells) x {args.oversample_factor:g}: "
              f"their share of the draws {100.0 * cell_p[[k[0] in listed for k in meta['keys'][:n_train]]].sum():.1f} % "
              f"(was {100.0 * n_listed / n_train:.1f} %)", flush=True)
    # The sub slots that hold pixels (prepare's "draws"). A cache from before the field fills all of them, so it
    # draws exactly as it always did, the rng stream included.
    draws = int(meta.get("draws", SUBS_PER_CELL))

    # Which regimes one model sees. A half-master pair is not K subs averaged: it integrates an
    # interleaved HALF of the session, measured at ~1.41x the master's own background noise
    # against 2.96x for the deepest pair 8 subs allow (4v4). That is the regime the model is
    # deployed in and, until this bake, the training set had no pair anywhere near it.
    regimes = list(MIX_LEVELS) if args.mix_avg else [args.pair_avg]
    if args.half_only:
        regimes = []            # HALF is appended below; nothing else has pixels on this cache
    elif not meta.get("has_subs", True):
        raise SystemExit("this cache has no sub tiles (a cross-night pair cache from "
                         "`tianwen dataset pair`); train it with --half-only")
    if args.synthetic:
        # Supervised, and EXCLUSIVE: an arm that mixed noise-to-clean with noise-to-noise would not
        # answer H1, which asks whether supervised injection beats N2N at deployment depth. Refused
        # on a cache of real subs, where slot 0 is an integration the subs are noisy views of and
        # "supervised" would silently mean "regress a sub onto a 9x quieter version of itself".
        if not meta.get("injected"):
            raise SystemExit("--synthetic needs a cache prepared from an injected export "
                             "(tianwen dataset degrade); this one holds real subs")
        if args.half_pairs:
            raise SystemExit("--synthetic and --half-pairs are different regimes; pick one")
        regimes = [SYNTH]
        if args.synthetic_target == "master":
            print("regime: synthetic (a degraded draw against the clean target in slot 0). "
                  "Note the target is a MASTER, so it carries its own 1/sqrt(N) noise and the model "
                  "learns to leave that; score against a held-out half, never against this target.")
        else:
            print(f"regime: synthetic (a degraded draw against {args.synthetic_target}). Note the target "
                  "is a MASTER, so it carries its own 1/sqrt(N) noise and the model learns to leave that; "
                  "score against a held-out half, never against this target.")
    # Which frame the supervised regime regresses onto. On a pair cache the two half slots are two
    # NIGHTS of one sky, so half-b is a target whose noise is independent of the input's by
    # construction, and half-a is the same night the input was degraded from: the same inputs, the
    # same cells, and the only difference is whether the target shares the input's noise. That is the
    # one axis H8 is about, and every earlier cross-night arm varied it together with the input
    # distribution, which is why its kill said nothing about the mechanism.
    if draws < SUBS_PER_CELL and regimes and regimes != [SYNTH]:
        raise SystemExit(f"this cache fills {draws} of {SUBS_PER_CELL} sub slots per cell, and the N2N regimes pair "
                         f"and average across all {SUBS_PER_CELL}; only --synthetic samples the filled ones")
    if regimes == [SYNTH] and draws < 1:
        raise SystemExit("--synthetic needs at least one injected draw per cell; this cache's sub slots are empty")
    synth_target = {"master": SLOT_MASTER, "half-a": SLOT_HALF_A, "half-b": SLOT_HALF_B}[args.synthetic_target]
    if args.synthetic and args.synthetic_target != "master":
        print(f"  supervised target: slot {synth_target} ({args.synthetic_target}), not the combined master")
    half_train = np.array([], dtype=np.int64)
    if args.half_pairs:
        flags = meta.get("has_halves")
        if flags is None:
            raise SystemExit("this cache predates the half-master slots; re-run --prepare")
        half_train = np.flatnonzero(np.asarray(flags[:n_train], dtype=bool))
        if half_train.size == 0:
            raise SystemExit("--half-pairs but no training cell carries a pair; "
                             "prepare with --require-halves")
        regimes.append(HALF)
        print(f"regimes {regimes}; {half_train.size}/{n_train} train cells carry a pair")

    dev = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    # Seed torch BEFORE the model is built, because the weights are the thing this fixes.
    #
    # This was missing for the whole smoke series and it cost a wrong conclusion. The numpy
    # stream was seeded (so two runs drew the same tiles in the same order, and their per-regime
    # step counts matched exactly, which is what made the runs LOOK controlled) while the weight
    # initialisation came from torch's unseeded default generator. So every run started somewhere
    # different, and two runs of one config diverged as much on the selection metrics as two
    # different configs did: v9h and v9g_final are the same config and read 0.038 vs 0.273
    # residual correlation. Any A/B without this is measuring initialisation.
    torch.manual_seed(args.seed)
    # Seeding alone left ~7e-7 of drift between two runs of one seed, from cudnn picking
    # different (equally valid) kernels. That is tiny next to the 0.31 the unseeded init caused,
    # but it compounds over 4000 Adam steps, so pin the kernels too and let an A/B be exact.
    # benchmark=False because autotuning is what chooses the varying kernel in the first place.
    if not args.nondeterministic:
        torch.backends.cudnn.deterministic = True
        torch.backends.cudnn.benchmark = False
    # One resolved plane count from here down, so the model, the training step, the gate and the
    # checkpoint cannot disagree about what the input looks like.
    cond_planes = COND_BANDS if args.cond_bands else (1 if args.cond else 0)

    # E16: condition on the STORED per-pixel noise plane (sigma.f16, written by the C# exporter) instead of the
    # tile's darkest-half MAD broadcast as one number, which told a bright core the sky's noise and read a
    # nebula-filled tile's texture as noise (run log, "Detail kept"). The synthetic regime only: an injected
    # draw's plane IS its noise, while a real sub's or half's would have to be estimated, which is the runner's
    # job at inference and the eval caches' planes, never the trainer's.
    sigma_planes = None
    if args.cond_map:
        if args.cond_bands or args.cond_psf01 or args.operator == "rl" or getattr(args, "scale_aug", None):
            raise SystemExit("--cond-map replaces the scalar noise plane; it does not combine with --cond-bands, "
                             "--cond-psf01, --operator or --scale-aug")
        if regimes != [SYNTH]:
            raise SystemExit("--cond-map is for the synthetic regime (--synthetic): only an injected draw's plane "
                             "is its noise")
        sigma_planes, sigma_has = open_sigma(args.cache, meta)
        if sigma_planes is None:
            raise SystemExit(f"--cond-map needs per-pixel planes in {args.cache}: export with a build that writes "
                             f".sigma.f16 beside each draw (tianwen dataset degrade, E16) and re-run --prepare")
        missing = int((~sigma_has[:, :draws + 1]).sum())
        if missing:
            raise SystemExit(f"--cond-map: {missing} master or draw slots carry no plane, so this cache is not an "
                             f"E16 export throughout")
        cond_planes = 1
        sample = np.asarray(sigma_planes[:min(64, meta["cells"]), 1], dtype=np.float32)
        print(f"conditioning on the STORED per-pixel noise plane (sigma.f16): draw planes p5 "
              f"{np.percentile(sample, 5):.3f} p50 {np.percentile(sample, 50):.3f} p95 {np.percentile(sample, 95):.3f}")
    # R15's --context: each draw's context (the window round its tile, packed by --prepare from the export's .ctx.f16) and
    # the context's plane, read with the tile and turned with it, into the net's second encoder (build_model).
    context = context_sigma = context_geometry = None
    if args.context:
        if sigma_planes is None:
            raise SystemExit("--context reads each context's plane beside the tile's own: it needs --cond-map")
        if args.gate_every > 0:
            raise SystemExit("--context: the gate's probes feed the net a tile alone; run it with --gate-every 0")
        context, context_sigma = open_context(args.cache, meta)
        if context is None:
            raise SystemExit(f"--context needs each draw's context in {args.cache}, and this cache holds none: export with "
                             f"`{CONTEXT_EXPORT}` and re-run --prepare")
        if context_sigma is None:
            raise SystemExit(f"--context: {args.cache} holds contexts without their planes ({CONTEXT_SIGMA_FILE})")
        if int(meta["context_draws"]) < draws:
            raise SystemExit(f"--context: the cache's contexts cover {meta['context_draws']} draws, training draws {draws}")
        context_geometry = (int(meta["context_px"]), int(meta["context_down"]))
        print(f"context ON (--context, R15): each draw's {context_geometry[0]} px window {context_geometry[1]} times down "
              f"({context.shape[-1]} px) and its plane, into an encoder of its own joined at the bottleneck by a 1 x 1 conv "
              f"that starts at zero; views and the grey share turn and grey it with its tile")
    # R16's --catalogue: each draw's catalogue planes (packed by --prepare from the export's .cat.f16), read with the tile
    # and turned with it, into a stem on the net's first conv (build_model). --catalogue-blank feeds a share of the rows
    # blank planes, as a frame with no plate solution is fed, from a generator of its own so the batches stay a plain run's.
    catalogue_planes = blank_rng = None
    if getattr(args, "catalogue_blank", None) is not None and not getattr(args, "catalogue", False):
        raise SystemExit("--catalogue-blank is the share of --catalogue's rows fed blank planes: give --catalogue with it")
    if getattr(args, "catalogue", False):
        if sigma_planes is None:
            raise SystemExit("--catalogue is the --cond-map net's stem: it needs --cond-map")
        if args.gate_every > 0:
            raise SystemExit("--catalogue: the gate's probes feed the net a tile alone; run it with --gate-every 0")
        catalogue_planes = open_catalogue(args.cache, meta)
        if catalogue_planes is None:
            raise SystemExit(f"--catalogue needs each draw's catalogue planes in {args.cache}, and this cache holds none: "
                             f"export with `{CATALOGUE_EXPORT}` and re-run --prepare")
        if int(meta["catalogue_draws"]) < draws:
            raise SystemExit(f"--catalogue: the cache's planes cover {meta['catalogue_draws']} draws, training draws {draws}")
        if args.catalogue_blank is None:
            args.catalogue_blank = CATALOGUE_BLANK_DEFAULT
        if not 0.0 <= args.catalogue_blank < 1.0:
            raise SystemExit(f"--catalogue-blank {args.catalogue_blank} is not a share of the rows (0 to under 1)")
        args.catalogue_version = int(meta["catalogue_version"])
        blank_rng = np.random.default_rng([int(args.seed), CATALOGUE_BLANK_STREAM])
        print(f"catalogue ON (--catalogue, R16): each draw's {CATALOGUE_CHANNELS} catalogue planes (version "
              f"{args.catalogue_version}) into a 3 x 3 stem on the first conv that starts at zero; views turn them with their "
              f"tile, the grey share leaves them; {args.catalogue_blank:.0%} of the rows fed blank planes (--catalogue-blank)")
    if args.channel_noise:
        if CH == 1:
            raise SystemExit("--channel-noise weighs the channels against each other: a mono cache has one")
        print("objective: each channel's error over its share of the noise (--channel-noise, R2j)")
    if args.bright_weight:
        if sigma_planes is None:
            raise SystemExit("--bright-weight reads the star layer in the draw's own noise: it needs --cond-map's planes")
        if not args.bright_weight > 1.0 or not args.bright_sigma > 0.0:
            raise SystemExit("--bright-weight takes a weight over 1 and --bright-sigma a floor over 0")
        print(f"objective: pixels where the star layer stands {args.bright_sigma:g} sigma or more (grown by one pixel) "
              f"weighed {args.bright_weight:g} times (--bright-weight, R2l)")
    if args.ground_weight:
        if sigma_planes is None:
            raise SystemExit("--ground-weight reads the star layer in the draw's own noise: it needs --cond-map's planes")
        if not args.ground_weight > 1.0 or not args.ground_sigma > 0.0:
            raise SystemExit("--ground-weight takes a weight over 1 and --ground-sigma a floor over 0")
        print(f"objective: drawn stars' pixels (star layer low-passed at 1 px, {args.ground_sigma:g} times its noise, grown by "
              f"one pixel) on ground {args.ground_level:g} or brighter weighed {args.ground_weight:g} times (--ground-weight, "
              f"R9a)")
    if args.top_hinge:
        if sigma_planes is None:
            raise SystemExit("--top-hinge reads each pixel's own noise off the draw's stored plane: it needs --cond-map's planes")
        if not args.top_hinge > 0.0 or not args.top_sigmas > 0.0:
            raise SystemExit("--top-hinge takes a weight over 0 and --top-sigmas a bound over 0")
        print(f"objective: + {args.top_hinge:g} x the squared excess of |output - truth| over {args.top_sigmas:g} times each "
              f"channel-pixel's own noise (the stored plane carried to the pixel's own level; --top-hinge, #2652), in the "
              f"held-out objective too")
    if args.crowd_weight:
        if sigma_planes is None:
            raise SystemExit("--crowd-weight counts the star layer's peaks in the draw's own noise: it needs --cond-map's planes")
        if (not args.crowd_weight > 1.0 or not args.crowd_sigma > 0.0 or args.crowd_radius < 1
                or not 0.0 <= args.crowd_from < args.crowd_full):
            raise SystemExit("--crowd-weight takes a weight over 1, --crowd-sigma a floor over 0, --crowd-radius 1 or more "
                             "and 0 <= --crowd-from < --crowd-full")
        print(f"objective (training only; the plateau reads the plain held-out objective): pixels weighed from 1 where "
              f"{args.crowd_from:g} star-layer peaks of {args.crowd_sigma:g} sigma or more stand in the "
              f"{2 * args.crowd_radius + 1} px square about them up to {args.crowd_weight:g} times at {args.crowd_full:g} "
              f"or more (--crowd-weight)")
    if args.undershoot_weight:
        if sigma_planes is None:
            raise SystemExit("--undershoot-weight reads the dig in the draw's own noise: it needs --cond-map's planes")
        if (not args.undershoot_weight > 0.0 or not args.undershoot_sigma > 0.0 or args.undershoot_reach < 1
                or not args.undershoot_blur > 0.0):
            raise SystemExit("--undershoot-weight takes a weight over 0, --undershoot-sigma a floor over 0, --undershoot-reach "
                             "1 px or more and --undershoot-blur a width over 0")
        print(f"objective (training only; the plateau reads the plain held-out objective): plus {args.undershoot_weight:g} x "
              f"the output's undershoot of the truth low-passed at {args.undershoot_blur:g} px, in the draw's own noise, "
              f"squared, within {args.undershoot_reach} px of a removed star of {args.undershoot_sigma:g} sigma or more "
              f"(--undershoot-weight)")
    if args.coarse_loss:
        if not args.coarse_loss > 0.0:
            raise SystemExit("--coarse-loss takes a weight over 0")
        try:
            scales = parse_coarse_scales(args.coarse_scales)
        except ValueError as e:
            raise SystemExit(str(e))
        print(f"objective (training only; the plateau reads the plain held-out objective): plus {args.coarse_loss:g} x the "
              f"error's mean over {', '.join(f'{s} px' for s in scales)} blocks, squared (--coarse-loss)")
    if args.grey_share:
        if not 0.0 < args.grey_share <= 1.0:
            raise SystemExit("--grey-share takes a share over 0 and at most 1")
        if not args.synthetic or CH != 3:
            raise SystemExit("--grey-share shows a three-channel synthetic row as a mono frame is run: it needs --synthetic "
                             "and a three-channel cache")
        print(f"training draw: {100 * args.grey_share:.1f} % of each batch's rows shown as a mono frame is run, their "
              f"channels' mean in every channel and the plane a root of three lower (--grey-share)")
    if args.speckle_weight:
        # The sites are where the star layer peaks (the draw less its truth, in the draw's own noise sigma), the same
        # planes --bright-weight reads, so the option needs them too: no plane, no way to say what a significant star is.
        if sigma_planes is None:
            raise SystemExit("--speckle-weight takes its sites from the star layer in the draw's own noise: it needs "
                             "--cond-map's planes")
        if not args.speckle_weight > 0.0 or not args.speckle_sigma > 0.0:
            raise SystemExit("--speckle-weight takes a weight over 0 and --speckle-sigma a floor over 0")
        print(f"objective: + {args.speckle_weight:g} x the speckle penalty at the peaks of the star layer "
              f"({args.speckle_sigma:g} sigma or more, the output's core pixels under its own sky less 4 sigma; "
              f"--speckle-weight, #1362)")
    if args.flux_loss:
        # The footprints are where the star layer stands in the draw's own noise, the planes --bright-weight reads.
        if sigma_planes is None:
            raise SystemExit("--flux-loss finds each star's footprint in the star layer in the draw's own noise: it needs "
                             "--cond-map's planes")
        if args.flux_loss != "auto":
            try:
                ok = float(args.flux_loss) > 0.0
            except ValueError:
                ok = False
            if not ok:
                raise SystemExit("--flux-loss takes 'auto' or a weight over 0")
        if not args.flux_sigma > 0.0 or args.flux_grow < 0 or args.flux_from < 1:
            raise SystemExit("--flux-sigma takes a floor over 0, --flux-grow a growth of 0 or more pixels and "
                             "--flux-from a step of 1 or more")
        print(f"objective: + the flux term, each star's share of its flux left in or dug, squared, one per footprint "
              f"(star layer {args.flux_sigma:g} sigma or more, grown {args.flux_grow} px; weight {args.flux_loss}, "
              f"from step {args.flux_from}; "
              f"--flux-loss, R3o)")

    # R2d's D4: the sky near a source the plate itself kept is left out of the pixel and band terms, in training and in
    # the plateau's held-out objective alike, so neither asks the net to keep a faint star it is asked to remove elsewhere.
    keep_planes = None
    if args.loss_mask:
        if regimes != [SYNTH] or getattr(args, "scale_aug", None):
            raise SystemExit("--loss-mask is for the synthetic regime without --scale-aug: the mask is a draw's own")
        keep_planes = open_keep(args.cache, meta)
        if keep_planes is None:
            raise SystemExit(f"--loss-mask needs keep.u8 in {args.cache}: tianwen dataset plate-masks, then --prepare-keep")
        if meta["keep_draws"] < draws:
            raise SystemExit(f"--loss-mask: the cache's masks cover {meta['keep_draws']} draws, training draws {draws}")
        print(f"loss mask: the sky near the plate's own sources left out ({KEEP_FILE}, {meta['keep_planes']} draw masks)")

    # R2q's --extra-cache: a second synthetic cache's training cells join the draw by their share of the input tiles, each
    # regressing onto its own truth (slot 0) whatever --teacher says for the main cache's.
    extra, share = None, 0.0
    refusal = extra_loss_mask_refusal(args.extra_loss_mask, args.extra_cache, keep_planes is not None)
    if refusal:
        raise SystemExit(refusal)
    if args.extra_keep and not args.extra_loss_mask:
        raise SystemExit("--extra-keep is the extra cache's masks for --extra-loss-mask: give --extra-loss-mask with it")
    if args.extra_cache:
        if regimes != [SYNTH] or synth_target != SLOT_MASTER or getattr(args, "scale_aug", None) or args.cond_psf01 \
                or args.star_loss is not None or args.operator == "rl":
            raise SystemExit("--extra-cache is for the plain synthetic regime against the clean tile (no --scale-aug, "
                             "--cond-psf01, --star-loss or --operator)")
        # R4g's --extra-loss-mask: the extra cache's rows carry D4's mask though the main cache's do not (its truths are
        # stored plates, which keep sources of their own; the main cache's are synthetic and keep none).
        extra = ExtraCache.open(args.extra_cache, CH, sigma_planes is not None, keep_planes is not None or args.extra_loss_mask,
                                black_point=meta.get(BLACK_POINT_KEY), black_point_quantile=meta.get(BLACK_POINT_QUANTILE_KEY),
                                keep_file=args.extra_keep, context=context_geometry,
                                catalogue=meta.get("catalogue_version") if catalogue_planes is not None else None)
        share = extra_share(n_train, draws, extra.n_train, extra.draws)
        print(f"extra cache ON: {extra.n_train} training cells x {extra.draws} draw(s) of {args.extra_cache}, "
              f"{share:.1%} of the training draw, each regressing onto its own truth; "
              f"{extra.meta['cells'] - extra.n_train} held-out cells", flush=True)
        if args.extra_loss_mask:
            print(extra_mask_note(extra.keep, args.extra_keep), flush=True)

    # A DECONVOLUTION arm conditions on a stored psf01 label rather than on the input's measured
    # noise, and is selected on width and ringing rather than on noise: the denoiser's gate would
    # pick whichever checkpoint irons the frame flattest, which is selecting a deconvolver for
    # blurring. Both switch together on purpose, because a run with one and not the other is a
    # combination nobody wants: labelled but scored wrong, or scored right but conditioned on the
    # wrong quantity.
    psf01_labels = None
    if args.cond_psf01:
        psf01_path = os.path.join(args.cache, "psf01.npy")
        if not os.path.exists(psf01_path):
            raise SystemExit(f"--cond-psf01 needs {psf01_path}; re-run --prepare against an export "
                             f"that carries degradations.jsonl with measured labels")

        psf01_labels = np.load(psf01_path)
        finite = np.isfinite(psf01_labels)
        if not finite.any():
            raise SystemExit("psf01.npy holds no finite label; every degraded tile lacked a "
                             "measurement, so there is nothing to condition on")

        cond_planes = 1
        print(f"conditioning on STORED psf01 ({int(finite.sum())} labelled slots, "
              f"p5 {np.quantile(psf01_labels[finite], 0.05):.3f} "
              f"p95 {np.quantile(psf01_labels[finite], 0.95):.3f}), not on measured noise")

    # E3.1: the unrolled Richardson-Lucy operator with a learned residual prior between iterations
    # (n2n_operator). The operator needs the deconvolution gate (--cond-psf01) and the supervised
    # regime against the clean master, and its labels are the nine-column rows load_operator_labels
    # packs (psf01, the row's kernel, the session's stretch) rather than psf01 alone.
    operator_labels = None
    if args.operator == "rl":
        import n2n_operator as OP
        if psf01_labels is None or not args.synthetic or args.synthetic_target != "master":
            raise SystemExit("--operator rl needs --cond-psf01 (the deconvolution gate) and --synthetic "
                             "against the master (the operator is supervised on the clean target)")
        operator_labels, _ = load_operator_labels(args.cache, meta)
        prior = OP.StretchedPrior(build_model(args.prior_base, args.upsample, 0), every=args.prior_every)
        model = OP.RLOperator(args.rl_k, prior=prior, recompute=args.recompute).to(dev)
        params = sum(p.numel() for p in model.parameters())
        print(f"E3.1 operator: Richardson-Lucy K={args.rl_k} with a residual U-Net prior (base {args.prior_base}, "
              f"every {args.prior_every} iteration(s), zero-initialised so step 0 IS E3.0), "
              f"{params/1e6:.2f} M params; the row's kernel and the session's stretch ride on the label planes")
    else:
        model = build_model(args.base, args.upsample, cond_planes, args.levels, args.max_ch, context=context_geometry,
                            catalogue=catalogue_planes is not None).to(dev)
        params = sum(p.numel() for p in model.parameters())
        if context_geometry is not None:
            print(f"  the context branch: {sum(p.numel() for p in model.ctx.parameters()) / 1e6:.2f} M of the params, joined "
                  f"at the {model.ctx.grid} x {model.ctx.grid} bottleneck from the middle {model.ctx.k} x {model.ctx.k} of its "
                  f"{CONTEXT_GRID} x {CONTEXT_GRID} features (nearest)", flush=True)
        if catalogue_planes is not None:
            print(f"  the catalogue stem: {sum(p.numel() for p in model.cat.parameters())} params, "
                  f"{CATALOGUE_CHANNELS} planes onto the first conv's {model.cat.out_channels} channels", flush=True)
    # R2o's running average of the weights: a shadow the optimiser never touches, updated after every step and saved as the
    # run's output, with the live weights saved beside it (_raw). The schedule still reads the live weights, so the raw
    # model is exactly the recipe without the average.
    ema = None
    if args.ema:
        ema = copy.deepcopy(model).eval()
        for q in ema.parameters():
            q.requires_grad_(False)
        print(f"weight average ON: decay {args.ema} (about {1 / (1 - args.ema):.0f} steps), saved as the output, the live "
              f"weights beside it as _raw", flush=True)
    if args.dihedral:
        print("training views ON: each sample mirrored and turned at random (the 8 views averaging used at inference)", flush=True)
    opt = torch.optim.Adam(optimizer_groups(model, args.lr, getattr(args, "context_lr", None),
                                            getattr(args, "catalogue_lr", None)), args.lr)
    if getattr(args, "context_lr", None) is not None:
        print(f"context branch at its own rate: {args.context_lr:.2e} (the trunk {args.lr:.2e}), each group scheduled from "
              f"its own rate", flush=True)
    if getattr(args, "catalogue_lr", None) is not None:
        print(f"catalogue stem at its own rate: {args.catalogue_lr:.2e} (the trunk {args.lr:.2e}), each group scheduled "
              f"from its own rate", flush=True)
    print(f"device {dev}, U-Net base={args.base}, levels={args.levels}{f' (channels capped at {args.max_ch})' if args.max_ch else ''}, {params/1e6:.2f} M params, "
          f"{n_train} train cells, conditioning planes {cond_planes}")
    gate_labels = operator_labels if operator_labels is not None else psf01_labels

    # E2.8's star term. Only meaningful against the CLEAN target the stars were detected on, so it
    # is refused on any regime whose target is a noisy view (the stars.npy positions would then
    # index a tile nobody detected on).
    star_term = None
    star_w = None
    if args.star_loss is not None:
        if not args.synthetic or args.synthetic_target != "master":
            raise SystemExit("--star-loss needs --synthetic against the master: the star targets in "
                             "stars.npy were detected on slot 0")
        stars_path = os.path.join(args.cache, STARS_FILE)
        if not os.path.exists(stars_path):
            raise SystemExit(f"--star-loss needs {stars_path}; run --prepare-stars --cache {args.cache} "
                             f"(it adds the file to an existing cache without touching the tiles)")
        stars = np.load(stars_path)
        if stars.shape[0] != n:
            raise SystemExit(f"{stars_path} holds {stars.shape[0]} cells for a cache of {n}")
        empties = None
        if args.star_loss_empty:
            empty_path = os.path.join(args.cache, EMPTY_FILE)
            if not os.path.exists(empty_path):
                raise SystemExit(f"--star-loss-empty needs {empty_path}; re-run --prepare-stars")
            empties = np.load(empty_path)
            if empties.shape != stars.shape:
                raise SystemExit(f"{empty_path} is {empties.shape}, stars are {stars.shape}")
        star_term = StarTerm(stars, dev, empties)
        with_stars = int((stars[:n_train, :, 3] > 0).any(axis=1).sum())
        print(f"star-term loss ON: {int(stars[:n_train, :, 3].sum())} star targets over {with_stars}/{n_train} "
              f"train cells (<= {stars.shape[1]} a tile)"
              + (f" plus {int(empties[:n_train, :, 3].sum())} EMPTY windows weighted as stars" if empties is not None else "")
              + f"; weight {'matched to the pixel term on the first starred batch, then FIXED' if args.star_loss == 'auto' else args.star_loss}"
              + (f", re-fixed once at step {args.star_loss_refix}" if args.star_loss_refix else ""))

    # The mid-training probe. Loss cannot select a denoiser here (it falls fastest for a model
    # that irons the frame flat, because the background is most of the pixels) and neither can
    # PSNR. So selection runs on the two measures that reversed verdicts in the smoke runs.
    gate = None
    observers = []
    if args.gate_every > 0:
        import n2n_gate                       # imported here: it imports this module back
        cells = gate_cells(meta, args.gate_sessions, args.gate_cells)
        # The probe's noisy input: sub slot 1, or night A's half slot on a pair cache whose sub
        # slots are empty (n2n_gate.Gate's docstring).
        gate_input = SLOT_HALF_A if args.half_only else 1
        if psf01_labels is not None:
            import n2n_deconv_gate
            gate = n2n_deconv_gate.DeconvGate(
                mm, cells, dev, psf01=gate_labels[cells, gate_input - 1], input_slot=gate_input)
            print(f"deconv gate: {len(cells)} cells from {args.gate_sessions} val session(s), "
                  f"probing every {args.gate_every} steps; the probed input sits at "
                  f"{np.nanmean(gate.input_fwhm / gate.truth_fwhm):.2f}x the truth width")
        else:
            gate = n2n_gate.Gate(mm, cells, dev, input_slot=gate_input, sigma=sigma_planes)
            print(f"gate: {len(cells)} cells from {args.gate_sessions} val session(s), probing every "
                  f"{args.gate_every} steps; floor {gate.floor_spurious:.1f} spurious/tile")
        if args.gate_observe:
            for s, ocells in observer_cells(meta, args.gate_sessions, args.gate_cells):
                # The observers have to be the SAME KIND of gate as the selector, or they report a
                # different set of keys under the selector's column headers. They were left as
                # denoiser gates when the selector became a deconvolution one, and the run died on
                # the first observed probe with a KeyError: better than printing noise-metric numbers
                # under width headings, which is what a looser formatter would have done.
                if psf01_labels is not None:
                    observers.append((s, n2n_deconv_gate.DeconvGate(
                        mm, ocells, dev, psf01=gate_labels[ocells, gate_input - 1],
                        input_slot=gate_input)))
                    # The observer's own star NULL is printed because E2.8b's kill line is stated
                    # against it ("under 2x the observer's input null"); E2.8's read had to compute it
                    # offline, and a number the log does not carry is a number a later reader guesses.
                    print(f"  OBSERVING (never selected on) {len(ocells)} cells from {s[:44]}; "
                          f"input at {np.nanmean(observers[-1][1].input_fwhm / observers[-1][1].truth_fwhm):.2f}x truth, "
                          f"input stars null {observers[-1][1].stars_null:.3f} (stars@{int(n2n_deconv_gate.STAR_SIGMA_LOW)} null "
                          f"{observers[-1][1].stars_null_lo:.3f})")
                else:
                    observers.append((s, n2n_gate.Gate(mm, ocells, dev, input_slot=gate_input, sigma=sigma_planes)))
                    print(f"  OBSERVING (never selected on) {len(ocells)} cells from {s[:44]}; "
                          f"floor {observers[-1][1].floor_spurious:.1f} spurious/tile")
        # Names the three gates that are actually in the pass condition. It used to print the
        # residual threshold too, left behind when resid became report-only, which read as a
        # fourth gate in six runs' worth of logs.
        if psf01_labels is not None:
            # The star floor is ANCHORED ON THE MEASURED INPUT NULL, not on 1.0. The two bounds
            # answer to different references on purpose: destroying stars is measured against what
            # the model was HANDED (it cannot be blamed for the ones the blur already erased), while
            # inventing them is measured against the TRUTH (a deconvolution may not create a star the
            # clean master does not have). A single band centred on 1.0 conflated the two, sat above
            # the input's own 0.763, and failed 240 consecutive probes across six seeds.
            stars_floor = gate.stars_null * args.gate_min_stars_frac
            # The DECONVOLUTION criteria. Printed separately because the denoiser's lines below name
            # three thresholds none of which this run applies, and a log that states the wrong pass
            # condition is read as truth months later by whoever is diagnosing the run.
            print(f"  pass requires out/truth width >= 1.0 (under it is fabrication rather than "
                  f"success: an oracle handed the exact kernel never goes under) and stars kept in "
                  f"[{stars_floor:.3f}, {args.gate_max_stars_kept}]")
            print(f"  the star floor is {args.gate_min_stars_frac} x the INPUT's own measured "
                  f"{gate.stars_null:.3f}, because the blur is what erased those stars; the ceiling "
                  f"stays anchored on the truth, because fabrication is measured against it")
            print(f"  ring excess is REPORTED ONLY (nobody has calibrated what a value means yet)")
            print(f"  among passers the NARROWEST wins (doing nothing scores the input's own ratio)")
        else:
            print(f"  pass requires spurious-over-floor <= {args.gate_max_spurious}, faint amp >= "
                  f"{args.gate_min_faint_amp}, noise <= {args.gate_max_noise}x")
            print(f"  |resid corr| is REPORTED ONLY (it does not transfer between sessions)")
            print(f"  among passers the QUIETEST wins (doing nothing is 1.00x, the worst answer)")
        header = (n2n_deconv_gate.DeconvGate.header() if psf01_labels is not None
                  else n2n_gate.Gate.header())
        print(f"  step   {header}   {'obj':>6}  {'':4}")

    band_scales = [tuple(float(v) for v in p.split(",")) for p in args.band_scales.split()]
    kernels = {s: _gauss_kernel(s, dev) for pair in band_scales for s in pair}
    # --pair-time restricts which sub pairs may train, by SLOT distance. Slots 1..8 are the
    # exported subs in chronological order (sampled spread across the session), so slot distance
    # is a monotone proxy for time separation. v22 measured that residuals of time-adjacent subs
    # correlate 1.5-3x more than distant ones on every session (time-correlated residue: seeing
    # bursts, drift, walking pattern -- the N2N independence premise violated), and that the
    # many-session models transfer a residue-keeping disposition to unseen sessions. "far" trains
    # only on the pairs whose shared residue is smallest; "near" only on the most contaminated
    # pairs, as the dose control. "any" leaves the draw byte-for-byte on the original stream.
    pair_pool = None
    if args.pair_time == "far":
        pair_pool = np.array([(p, q) for p in range(1, SUBS_PER_CELL + 1)
                              for q in range(1, SUBS_PER_CELL + 1) if abs(p - q) >= 4],
                             dtype=np.int64)
    elif args.pair_time == "near":
        pair_pool = np.array([(p, q) for p in range(1, SUBS_PER_CELL + 1)
                              for q in range(1, SUBS_PER_CELL + 1) if abs(p - q) == 1],
                             dtype=np.int64)
    if pair_pool is not None:
        print(f"pair-time {args.pair_time}: {len(pair_pool)} of "
              f"{SUBS_PER_CELL * (SUBS_PER_CELL - 1)} ordered sub pairs; averaged regimes use "
              f"{'blocked' if args.pair_time == 'far' else 'interleaved'} splits")
    rng = np.random.default_rng(args.seed)
    scale_aug = None
    if args.scale_aug:
        lo, hi = (float(v) for v in args.scale_aug.split(","))
        # Under 1.0 the tiles shrink (E3.2, E3.3: sharper truths than the pool offers); over 1.0 they
        # grow (E3.4a: the prior meets the bicubic-upsampled frame the 1.28x runtime path hands it,
        # which it had never seen, and on which it took a third of the stars' skirt away).
        if not (0.25 <= lo <= hi <= 1.5):
            raise SystemExit(f"--scale-aug wants lo,hi with 0.25 <= lo <= hi <= 1.5, got {args.scale_aug}")
        if args.operator != "rl":
            raise SystemExit("--scale-aug is the operator's augmentation (its kernel label scales with the tile)")
        scale_aug = (lo, hi)
        print(f"scale augmentation ON: each synthetic batch resampled by a factor in [{lo}, {hi}] (sides a multiple of 16), "
              f"kernel labels and star positions scaled with it")
    steps = args.steps
    held_out = None
    if args.schedule == "cosine":
        sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=steps)
    else:
        # E12 (2026-09-26): every recipe before this annealed a cosine to zero at a step count chosen
        # in advance, and at 4000 steps the val noise was still falling when the schedule stopped it.
        # Here the run stops when the objective it is minimising stops improving on cells it never
        # trains on. That objective is the TRAINING one (pixel term plus band term, rim masked) on the
        # synthetic regime, so the plateau means "learned what this loss can teach", not "strong";
        # the gate still reports strength beside it. Fixed cells and fixed draws, so between two
        # scores only the weights change, and no draw from the training rng, so its stream is intact.
        sched = None
        if regimes != [SYNTH] or psf01_labels is not None or scale_aug is not None:
            raise SystemExit("--schedule plateau is implemented for the plain synthetic denoiser only "
                             "(--synthetic, no psf01 labels, no --scale-aug)")
        vall = np.arange(n_train, meta["cells"])
        if len(vall) == 0:
            raise SystemExit("--schedule plateau needs val cells in the cache")
        vsel = vall[np.linspace(0, len(vall) - 1, min(args.val_loss_cells, len(vall))).round().astype(int)]
        print(f"schedule: plateau on the held-out objective over {len(vsel)} val cells x 2 fixed draws, "
              f"every {args.val_every} steps, patience {args.patience}, min gain {args.min_improve:g}, "
              f"{args.max_decays} halvings from lr {args.lr:g}, cap {steps} steps")

        # The extra cache's held-out cells (R2q): its val cells (whole held-out scenes), picked by the same rule.
        evsel = None
        if extra is not None:
            evall = np.arange(extra.n_train, extra.meta["cells"])
            if len(evall) == 0:
                raise SystemExit(f"--schedule plateau with --extra-cache needs val cells in {args.extra_cache}")
            evsel = evall[np.linspace(0, len(evall) - 1, min(args.val_loss_cells, len(evall))).round().astype(int)]
            reads = (f"the two objectives weighed by their share of the training draw ({1 - share:.3f} / {share:.3f})"
                     if args.schedule_on == "combined" else "the main cache's objective alone, the other two logged")
            print(f"  and {len(evsel)} of the extra cache's held-out cells, each against its truth; the schedule stops on {reads}")
        held_parts = {}
        mono_parts = {}

        def score(mm_, sigma_, keep_, cells, draws_, target_slot, grey=False, mono_flags=None, ctx_=None, ctx_sigma_=None,
                  cat_=None, blank_cat=False):
            """The training objective (pixel plus band terms, rim masked) over `cells`, two fixed draws each, every tile
            against slot `target_slot` (the clean truth): the main cache as it always was, or the extra cache's. With
            `grey`, every tile is shown as a mono frame is run (grey_rows): --grey-share's logged objective. With R15's
            `ctx_` and `ctx_sigma_` each tile's context and its plane go to the net with it, greyed with it. With R16's
            `cat_` each tile's catalogue planes go with it as the export wrote them (never greyed); with `blank_cat` they are
            fed blank (all zero, `solved` too), as an unsolved frame's are: the logged blank read."""
            total = 0.0
            for j0 in range(0, len(cells), 16):
                vi = cells[j0:j0 + 16]
                y0 = torch.from_numpy(np.ascontiguousarray(mm_[vi, target_slot])).to(dev).float()
                for shift in (0, draws_ // 2):
                    slots = 1 + (np.arange(j0, j0 + len(vi)) + shift) % draws_
                    x = torch.from_numpy(np.ascontiguousarray(mm_[vi, slots])).to(dev).float()
                    # cond_v is the plane the net is conditioned on. The star-layer helpers below keep the stored one.
                    y, cond_v = y0, (sigma_[vi, slots] if sigma_ is not None else None)
                    ctx_v = ctx_cond_v = None
                    if ctx_ is not None:
                        ctx_v = torch.from_numpy(np.ascontiguousarray(ctx_[vi, slots - 1])).to(dev).float()
                        ctx_cond_v = np.ascontiguousarray(ctx_sigma_[vi, slots - 1])
                    mono_v = mono_flags[vi] if mono_flags is not None else None
                    if grey:
                        # A mono-as-rgb cell is a mono frame already (its plane lowered in the cache): not marked again.
                        x, y, _, cond_v, _, ctx_v, ctx_cond_v = augment_rows(
                            x, y0, cond_v, None, ctx_v, ctx_cond_v,
                            grey=np.ones(len(vi), dtype=bool) if mono_v is None else ~mono_v)
                    star_v = star_layer_planes(sigma_[vi, slots], mono_v) if sigma_ is not None else None
                    yc = y[:, :, BORDER:-BORDER, BORDER:-BORDER]
                    cat_v = np.ascontiguousarray(cat_[vi, slots - 1]) if cat_ is not None else None
                    if cat_v is not None and blank_cat:
                        cat_v = np.zeros_like(cat_v)
                    pred = (net_forward(model, x, cond_v, ctx_v, ctx_cond_v, catalogue=cat_v) if sigma_ is not None
                            else model(with_sigma(x, planes=cond_planes) if cond_planes else x))
                    pc = pred[:, :, BORDER:-BORDER, BORDER:-BORDER]
                    mc = None
                    if keep_ is not None:
                        mc = torch.from_numpy(np.ascontiguousarray(keep_[vi, slots - 1])).to(dev).float() \
                            .unsqueeze(1)[:, :, BORDER:-BORDER, BORDER:-BORDER]
                    if args.bright_weight:
                        bw = bright_weights(x, y, torch.from_numpy(np.ascontiguousarray(star_v)).to(dev),
                                            args.bright_sigma, args.bright_weight)[:, :, BORDER:-BORDER, BORDER:-BORDER]
                        mc = bw if mc is None else mc * bw
                    if args.ground_weight:
                        gw = ground_weights(x, y, torch.from_numpy(np.ascontiguousarray(star_v)).to(dev),
                                            args.ground_level, args.ground_sigma, args.ground_weight
                                            )[:, :, BORDER:-BORDER, BORDER:-BORDER]
                        mc = gw if mc is None else mc * gw
                    pw, yw = pc, yc
                    if args.channel_noise:
                        w = channel_weights(yc)
                        pw, yw = pc / w, yc / w
                    if mc is not None:
                        obj = masked_mean((pw - yw).abs() if args.loss == "l1" else (pw - yw) ** 2, mc)
                    else:
                        obj = (nn.functional.l1_loss(pw, yw) if args.loss == "l1"
                               else nn.functional.mse_loss(pw, yw))
                    if args.band_loss > 0:
                        band = 0.0
                        for s1, s2 in band_scales:
                            k1, k2 = kernels[s1], kernels[s2]
                            dp, dy = _blur(pw, k1) - _blur(pw, k2), _blur(yw, k1) - _blur(yw, k2)
                            band = band + (masked_mean((dp - dy) ** 2, mc) if mc is not None
                                           else nn.functional.mse_loss(dp, dy))
                        obj = obj + args.band_loss * band / len(band_scales)
                    obj, _ = add_speckle(obj, args, pred, x, y, star_v)
                    obj, _, _ = add_top_hinge(obj, args, pred, y, star_v)
                    total += float(obj.item()) * len(vi)
            return total / (2 * len(cells))

        def held_out():
            was = model.training
            model.eval()
            with torch.no_grad():
                main = score(mm, sigma_planes, keep_planes, vsel, draws, synth_target, mono_flags=mono_cell,
                             ctx_=context, ctx_sigma_=context_sigma, cat_=catalogue_planes)
                if args.grey_share:
                    # Logged, never scheduled on: the main cache's held-out cells shown as a mono frame is run.
                    mono_parts["mono"] = score(mm, sigma_planes, keep_planes, vsel, draws, synth_target, grey=True,
                                           mono_flags=mono_cell, ctx_=context, ctx_sigma_=context_sigma,
                                           cat_=catalogue_planes)
                if catalogue_planes is not None:
                    # Logged, never scheduled on: the same cells with blank planes, how the net does on an unsolved frame.
                    mono_parts["blank"] = score(mm, sigma_planes, keep_planes, vsel, draws, synth_target,
                                                mono_flags=mono_cell, ctx_=context, ctx_sigma_=context_sigma,
                                                cat_=catalogue_planes, blank_cat=True)
                if extra is not None:
                    other = score(extra.mm, extra.sigma, extra.keep, evsel, extra.draws, SLOT_MASTER,
                                  ctx_=extra.context, ctx_sigma_=extra.context_sigma, cat_=extra.catalogue)
                    main, parts = scheduled_objective(main, other, share, args.schedule_on)
                    held_parts.update(parts)
            if was:
                model.train()
            return main
        held_out = held_out
    val_best, val_best_step, val_bad, val_decays = float("inf"), 0, 0, 0
    val_hist = []
    stop_now = False
    t0 = time.perf_counter()
    running = []
    running_star = []
    running_speckle = []
    running_top = []
    running_flux = []
    running_under = []
    running_coarse = []
    coarse_scales = parse_coarse_scales(args.coarse_scales) if args.coarse_loss else []
    flux_w = None
    regime_steps = defaultdict(int)
    best = (-1.0, 0, None, None)      # (score, step, metrics, state_dict)
    # The same tuple, tracked WITHOUT the noise threshold: the best-by-noise probe among those
    # meeting the structure criteria. It never becomes --out, and exists for the case below where
    # no probe passes all three, because the fallback there is the FINAL weights and those can be
    # strictly worse than a probe at equal noise. Measured on the WIDE arm 2026-09-06: seed 1's
    # step 2200 and its step 4000 both read 0.880x, but 2200 holds faint amplitude 0.82 against
    # 0.76 and sits 14.6 under the spurious floor against 23.8. Saving it alongside makes that
    # visible instead of leaving it to a re-run with a different threshold.
    best_struct = (-1.0, 0, None, None)
    # --snapshot-at: the weights as they stand at that step, kept beside the run's own output. With no gate the
    # output IS the last step's weights, so this is what a run capped at that step saves, taken from a longer
    # run without touching anything the run computes (R2h, docs/plans/star-remover-training.md).
    snapshots = []
    # --checkpoint-every / --resume (2026-10-15, for spot VMs that can be taken away mid-run): everything the loop
    # carries from one step to the next, so a resumed run continues the SAME run, not a similar one.
    resume_path = os.path.join(args.cache, args.out.replace(".pt", ".resume.pt"))
    # --save-best (2026-11-21): the weights at the held-out objective's best so far, kept in memory, carried in the
    # resume checkpoint and written beside --out at the end. The run and its --out are untouched. R4f's objective was
    # best at step 69,500 and its last step's weights, the ones every arm is scored on, read half again worse.
    if args.save_best and args.schedule != "plateau":
        raise SystemExit("--save-best needs --schedule plateau: the best step is the held-out objective's, and no other "
                         "schedule reads it")
    best_state = None
    # R2p's --teacher: each synthetic draw regresses onto a teacher's output on that same draw (n2n_teacher.py) instead of
    # the clean tile, so one model is trained toward an average's answer. The held-out objective still reads the clean
    # tile, so the schedule stops on the truth and not on the teacher.
    teacher = None
    if args.teacher:
        if regimes != [SYNTH] or synth_target != SLOT_MASTER or scale_aug is not None or psf01_labels is not None:
            raise SystemExit("--teacher is implemented for the plain synthetic regime against the clean tile only")
        with open(os.path.join(args.teacher, "teacher.json"), encoding="utf-8") as fh:
            tmeta = json.load(fh)
        with open(os.path.join(args.cache, "meta.json"), "rb") as fh:
            cache_sha = hashlib.sha256(fh.read()).hexdigest()
        if tmeta["cells"] != meta["cells"] or tmeta["draws"] != draws or tmeta["cache_meta_sha256"] != cache_sha:
            raise SystemExit(f"--teacher: {args.teacher} was made over another cache ({tmeta['cells']} cells x "
                             f"{tmeta['draws']} draws, meta {tmeta['cache_meta_sha256'][:12]}) than {args.cache} ({meta['cells']} "
                             f"x {draws}, meta {cache_sha[:12]})")
        done_path = os.path.join(args.teacher, "teacher.done")
        if not os.path.exists(done_path) or int(open(done_path).read()) != meta["cells"]:
            raise SystemExit(f"--teacher: {args.teacher} is not finished (teacher.done short of {meta['cells']} cells)")
        teacher = np.memmap(os.path.join(args.teacher, "teacher.f16"), dtype=np.float16, mode="r",
                            shape=(meta["cells"], draws, CH, TILE, TILE))
        print(f"teacher ON: each draw regresses onto {', '.join(tmeta['members'])} over {tmeta['views']} views "
              f"({args.teacher}); the held-out objective still reads the clean tile", flush=True)
    # R2nc's --clip-grad: the gradient's norm held to that many times the median of the last 200 steps' norms, so one step
    # cannot throw the net off as R2n's did at step 12,200, while an ordinary step passes untouched.
    grad_hist, clipped, grad_max = deque(maxlen=200), 0, 0.0
    if args.clip_grad:
        print(f"gradient clipping ON: the norm held to {args.clip_grad:g} x the median of the last 200 steps' norms "
              f"(none before 50 steps)", flush=True)
    fingerprint = resume_fingerprint(args, meta)
    start = 1
    resumed = False
    # --init-from: the model begins at another run's saved weights (a continuation with a changed objective), with a
    # fresh optimiser, schedule and plateau history. A resume checkpoint of THIS run, when one exists, wins below.
    if should_init_from(args, resume_path):
        fresh_parts = init_weights(model, torch.load(args.init_from, map_location=dev, weights_only=False), args)
        print(f"init from {args.init_from}: the model begins at those weights; optimiser, schedule and plateau are fresh", flush=True)
        if "context" in fresh_parts:
            print("  the file is a plain net's: every weight of it is loaded and the context branch begins fresh, its join at "
                  "zero, so the net begins as the file's to the bit", flush=True)
        if "catalogue" in fresh_parts:
            print("  the file has no catalogue stem: every weight of it is loaded and the stem begins fresh at zero, so the "
                  "net begins as the file's to the bit", flush=True)
    if args.resume and os.path.exists(resume_path):
        ck = torch.load(resume_path, map_location=dev, weights_only=False)
        if ck["fingerprint"] != fingerprint:
            diff = sorted(k for k in set(ck["fingerprint"]) | set(fingerprint) if ck["fingerprint"].get(k) != fingerprint.get(k))
            raise SystemExit(f"--resume: {resume_path} is another run's (differs in {', '.join(diff)}); move it aside "
                             f"or drop --resume")
        model.load_state_dict(ck["model"])
        if ema is not None:
            ema.load_state_dict(ck["ema"])
        opt.load_state_dict(ck["opt"])
        if sched is not None:
            sched.load_state_dict(ck["sched"])
        rng.bit_generator.state = ck["rng"]
        # --catalogue-blank's own generator continues too (read with get: a checkpoint written before it still resumes).
        if blank_rng is not None and ck.get("blank_rng") is not None:
            blank_rng.bit_generator.state = ck["blank_rng"]
        # map_location moves every tensor in the checkpoint to the device, the saved generator states too, and both
        # setters take a CPU ByteTensor only: a resume on a GPU failed here (R2i seed 1 on the T4, 2026-10-17), where the
        # CPU check of #1602 had passed.
        torch.set_rng_state(ck["torch_rng"].cpu())
        if ck["cuda_rng"] is not None and torch.cuda.is_available():
            torch.cuda.set_rng_state_all([s.cpu() for s in ck["cuda_rng"]])
        val_best, val_best_step, val_bad, val_decays = ck["plateau"]
        val_hist, star_w, running, running_star = ck["val_hist"], ck["star_w"], ck["running"], ck["running_star"]
        flux_w = ck.get("flux_w")
        regime_steps = defaultdict(int, ck["regime_steps"])
        best, best_struct, snapshots = ck["best"], ck["best_struct"], ck["snapshots"]
        best_state = ck.get("best_state")
        if ck.get("clip") is not None:
            hist, clipped, grad_max = ck["clip"]
            grad_hist.extend(hist)
        t0 = time.perf_counter() - ck["elapsed"]
        start = ck["step"] + 1
        resumed = True
        print(f"resumed from {resume_path} after step {ck['step']} (best {val_best:.6e} at {val_best_step}, "
              f"{val_decays} halvings, lr {rates_text(opt)})", flush=True)
    # The main cache's target: its clean tile, or with --teacher the teacher's output on the draw (R2p).
    def target_of(i, slot):
        return mm[i, synth_target] if teacher is None else teacher[i, slot - 1]
    mono_cell = mono_cell_flags(meta)    # the cells --mono-as-rgb held (star_layer_planes)
    for step in range(start, steps + 1):
        pick = None
        idx = rng.integers(0, n_train, args.batch) if cell_p is None else rng.choice(n_train, args.batch, p=cell_p)
        # Two DIFFERENT subs of the same cell: independent noise, same scene. That is the
        # whole N2N premise, and it is why no clean target is needed.
        a = rng.integers(1, draws + 1, args.batch)
        b = (a - 1 + rng.integers(1, max(draws, 2), args.batch)) % draws + 1
        if pair_pool is not None:
            # Overrides the draw above instead of replacing it, so --pair-time any consumes the
            # rng stream exactly as every earlier version did and stays comparable against them.
            pick = pair_pool[rng.integers(0, len(pair_pool), args.batch)]
            a, b = pick[:, 0], pick[:, 1]
        # Which regime this step trains at. Drawn per step, so ONE model sees the 1-sub, 2-sub,
        # 4-sub and (with --half-pairs) half-master noise levels; paired with --cond that turns
        # denoising strength into a function the model learns rather than a constant it assumes.
        k = regimes[int(rng.integers(0, len(regimes)))] if len(regimes) > 1 else regimes[0]
        regime_steps[k] += 1
        aug_scale = 1.0
        if k == SYNTH:
            # Input: one injected draw. Target: the undegraded tile every draw was made from, or on a
            # pair cache whichever night --synthetic-target names.
            # A main row reads its draw and its target exactly as before (the clean tile, or the teacher's output on that
            # draw); with --extra-cache the rows the extra cache supplies read its draw and its own truth (synth_batch).
            if extra is not None:
                pick = pick_extra(rng, args.batch, share, extra.n_train, extra.draws)
            xs, ys = synth_batch(mm, idx, a, target_of, extra, pick)
            x = torch.from_numpy(xs).to(dev).float()
            y = torch.from_numpy(ys).to(dev).float()
            if scale_aug is not None:
                # E3.2's scale augmentation: the whole batch resampled by one factor so its stars
                # are narrower in pixels than the pool's masters offer (seed 0's prior carried its
                # training truths' 2.07 px floor onto a 1.81 px real frame and returned the input).
                # One factor per batch keeps the tensors rectangular; the side stays a multiple of 16
                # for the prior's poolings; the kernel label and the star positions scale with it.
                f = float(rng.uniform(scale_aug[0], scale_aug[1]))
                side = max(16, int(round(TILE * f / 16)) * 16)
                aug_scale = side / TILE
                if side != TILE:
                    x = torch.nn.functional.interpolate(x, size=(side, side), mode="bicubic", align_corners=False, antialias=True)
                    y = torch.nn.functional.interpolate(y, size=(side, side), mode="bicubic", align_corners=False, antialias=True)
        elif k == HALF:
            # The two halves are already integrated, so there is nothing to average: this is a
            # plain N2N pair that happens to be quiet. The split is INTERLEAVED upstream
            # (SessionRegistrar takes i%2), so the two sides are statistically exchangeable and
            # neither is "early in the night"; the swap is only so the model cannot learn a
            # systematic a->b direction from the slot order.
            hidx = half_train[rng.integers(0, half_train.size, args.batch)]
            swap = rng.random(args.batch) < 0.5
            sa = np.where(swap, SLOT_HALF_B, SLOT_HALF_A)
            sb = np.where(swap, SLOT_HALF_A, SLOT_HALF_B)
            x = torch.from_numpy(np.ascontiguousarray(mm[hidx, sa])).to(dev).float()
            y = torch.from_numpy(np.ascontiguousarray(mm[hidx, sb])).to(dev).float()
        elif k > 1:
            # Disjoint halves of the cell's 8 subs, averaged. Both sides stay independent, so
            # N2N still holds, but the noise level now resembles what the model meets at
            # inference on an integrated master rather than a single frame.
            if pair_pool is None:
                perm = np.stack([rng.permutation(SUBS_PER_CELL) + 1 for _ in range(args.batch)])
                side_x = perm[:, :k]
                side_y = perm[:, k:2 * k]
            else:
                # far: the sides come from opposite time-blocks (slots 1-4 vs 5-8), so the
                # averaged pair is as time-separated as 8 slots allow; near: the sides interleave
                # odd and even slots, the maximally time-mixed split (the half-master
                # construction), so they share the most drift. The random swap keeps the a->b
                # direction unlearnable, same reason as the half-pair regime's.
                if args.pair_time == "far":
                    g1 = np.arange(1, SUBS_PER_CELL // 2 + 1)
                    g2 = np.arange(SUBS_PER_CELL // 2 + 1, SUBS_PER_CELL + 1)
                else:
                    g1 = np.arange(1, SUBS_PER_CELL + 1, 2)
                    g2 = np.arange(2, SUBS_PER_CELL + 1, 2)
                s1 = np.stack([rng.permutation(g1)[:k] for _ in range(args.batch)])
                s2 = np.stack([rng.permutation(g2)[:k] for _ in range(args.batch)])
                swap = rng.random(args.batch) < 0.5
                side_x = np.where(swap[:, None], s2, s1)
                side_y = np.where(swap[:, None], s1, s2)
            xs = np.stack([mm[idx[j], side_x[j]].mean(axis=0) for j in range(args.batch)])
            ys = np.stack([mm[idx[j], side_y[j]].mean(axis=0) for j in range(args.batch)])
            x = torch.from_numpy(xs).to(dev).float()
            y = torch.from_numpy(ys).to(dev).float()
        else:
            x = torch.from_numpy(np.ascontiguousarray(mm[idx, a])).to(dev).float()
            y = torch.from_numpy(np.ascontiguousarray(mm[idx, b])).to(dev).float()

        # This step's per-pixel planes, picked once so a training view turns them with the tile; an extra row's are its own.
        if pick is None:
            plane_now = sigma_planes[idx, a] if sigma_planes is not None else None
            keep_now = keep_planes[idx, a - 1] if keep_planes is not None else None
        else:
            fe, ie, ae = pick
            plane_now = mixed_rows(sigma_planes, idx, a, extra.sigma, ie, ae, fe) if sigma_planes is not None else None
            keep_now = (mixed_rows(keep_planes, idx, a - 1, extra.keep, ie, ae - 1, fe) if keep_planes is not None
                        else extra_only_keep(extra.keep, ie, ae - 1, fe) if args.extra_loss_mask else None)
        # R15's --context: each row's context and the context's plane, the draw's own (an extra row's its own), picked with
        # the tile so the views and the grey share below take them alike. No draw from the rng: the batches are a plain
        # run's, so a run with the branch and its control train on the same rows.
        ctx_now = ctx_plane_now = None
        if context is not None:
            ctx_rows, ctx_plane_now = context_rows(context, context_sigma, idx, a, extra, pick)
            ctx_now = torch.from_numpy(ctx_rows).to(dev).float()
        # R2o: the tile, its target and its planes in one random view per sample, so one model learns the answer averaging
        # its eight views gave (E2: +6.0 points on bright stars). Drawn only when on, so earlier runs keep their generator
        # stream.
        views = dihedral_views(rng, args.batch) if args.dihedral and k == SYNTH else None
        # A mono-as-rgb row stores the lowered plane (conditioning keeps it); the star-layer readers get it scaled back up
        # (star_layer_planes). Only main-cache rows: an extra cache's cells are never mono-as-rgb.
        mono_rows = None
        if mono_cell.any() and k == SYNTH:
            mono_rows = mono_cell[idx]
            if extra is not None:
                mono_rows = mono_rows & ~np.asarray(pick[0], dtype=bool)
        grey = None
        if args.grey_share and k == SYNTH:
            # --grey-share: a share of the batch's rows shown as a mono frame is run, tile, target and conditioning plane
            # (grey_rows). Drawn only when on, so earlier runs keep their generator stream. A mono-as-rgb row is a mono
            # frame already, its plane lowered in the cache, so it is not marked again (it would be lowered twice).
            grey = rng.random(args.batch) < args.grey_share
            grey = grey if mono_rows is None else grey & ~mono_rows
        # cond_now is the plane the net is conditioned on. plane_now stays the draw's stored noise, which the star-layer
        # helpers below read (bright_weights, crowd_weights, add_speckle, flux_footprints). The context and its plane take
        # the views and the grey share with the tile (augment_rows).
        x, y, plane_now, cond_now, keep_now, ctx_now, ctx_cond_now = augment_rows(
            x, y, plane_now, keep_now, ctx_now, ctx_plane_now, views, grey)
        plane_now = star_layer_planes(plane_now, mono_rows)
        # R16's --catalogue: each row's planes, the draw's own (an extra row's its own), in the row's view; the grey share
        # leaves them (a mono frame has the same sky). Then --catalogue-blank's rows fed blank planes, drawn from the
        # blanking generator, never the batch's, so the catalogue run and its control train on the same rows.
        cat_now = None
        if catalogue_planes is not None:
            cat_now = catalogue_batch(torch.from_numpy(catalogue_rows(catalogue_planes, idx, a, extra, pick)).to(dev).float(),
                                      views, args.catalogue_blank, blank_rng)

        if psf01_labels is not None:
            # Each sample's label follows the SLOT it was drawn from, since that is the tile the
            # exporter measured. A cell with an unlabelled slot falls back to the batch's median
            # rather than to zero, which would tell the model "no blur" about a blurred tile.
            import n2n_deconv_gate as DG
            if operator_labels is not None:
                # The operator's nine label columns per drawn slot; a NaN (an unlabelled psf01, the
                # one column that can be) takes the batch's column median, never zero.
                lab = operator_labels[idx, np.clip(a - 1, 0, operator_labels.shape[1] - 1)].copy()
                for col in range(lab.shape[1]):
                    bad = ~np.isfinite(lab[:, col])
                    if bad.any():
                        good = lab[~bad, col]
                        lab[bad, col] = float(np.median(good)) if good.size else 0.5
                if aug_scale != 1.0:
                    import n2n_operator as OP
                    lab[:, OP.LABEL_KERNEL_FWHM] *= aug_scale
                if args.kernel_jitter > 0.0:
                    # E7.3: the label the operator deconvolves with is jittered against the kernel that
                    # made the tile, one factor per sample, so the RL steps over- and under-deconvolve
                    # while the truth stays put and the prior has to read the excess from the tile
                    # rather than trust the label (E7.1: the output follows the label a tenth for a
                    # tenth; E7.2: no single-frame reading is good to a tenth).
                    import n2n_operator as OP
                    jit = rng.uniform(1.0 - args.kernel_jitter, 1.0 + args.kernel_jitter, size=lab.shape[0]).astype(np.float32)
                    lab[:, OP.LABEL_KERNEL_FWHM] *= jit
            else:
                lab = psf01_labels[idx, np.clip(a - 1, 0, psf01_labels.shape[1] - 1)]
                if not np.all(np.isfinite(lab)):
                    good = lab[np.isfinite(lab)]
                    lab = np.where(np.isfinite(lab), lab, float(np.median(good)) if good.size else 0.5)
            pred = model(DG.with_psf01(x, lab))
        elif sigma_planes is not None:
            # Each sample's plane follows the SLOT it was drawn from: the draw's own noise, per pixel. With --context the
            # net also reads the draw's context and its plane (net_forward).
            pred = net_forward(model, x, cond_now, ctx_now, ctx_cond_now, catalogue=cat_now)
        else:
            pred = model(with_sigma(x, planes=cond_planes) if cond_planes else x)
        # Mask the rim: at inference no output pixel comes from a chunk edge, so a loss over
        # the full tile optimises a condition the model never meets.
        pc = pred[:, :, BORDER:-BORDER, BORDER:-BORDER]
        yc = y[:, :, BORDER:-BORDER, BORDER:-BORDER]
        # R2d's D4: each draw's own mask, the sky near the plate's own sources left out (with --extra-loss-mask only an extra
        # row's, and none at all in a batch the extra cache gave no row).
        mc = None
        if keep_now is not None:
            mc = torch.from_numpy(np.ascontiguousarray(keep_now)).to(dev).float() \
                .unsqueeze(1)[:, :, BORDER:-BORDER, BORDER:-BORDER]
        # The loss mask alone, before any weight map multiplies it: what R14's undershoot and coarse terms leave out.
        mk = mc
        # R2l's --bright-weight: the bright cores' pixels weighed up, as a weighted mean (bright_weights).
        if args.bright_weight:
            bw = bright_weights(x, y, torch.from_numpy(np.ascontiguousarray(plane_now)).to(dev),
                                args.bright_sigma, args.bright_weight)[:, :, BORDER:-BORDER, BORDER:-BORDER]
            mc = bw if mc is None else mc * bw
        # R9a's --ground-weight: drawn stars on bright ground weighed up, as a weighted mean (ground_weights). Like
        # --bright-weight, in the held-out objective too.
        if args.ground_weight:
            gw = ground_weights(x, y, torch.from_numpy(np.ascontiguousarray(plane_now)).to(dev),
                                args.ground_level, args.ground_sigma, args.ground_weight)[:, :, BORDER:-BORDER, BORDER:-BORDER]
            mc = gw if mc is None else mc * gw
        # --crowd-weight: the pixels where the drawn stars stand crowded weighed up, as a weighted mean (crowd_weights).
        # The training objective only: the held-out objective stays plain, so the plateau stops as the parent's does.
        if args.crowd_weight:
            cw = crowd_weights(x, y, torch.from_numpy(np.ascontiguousarray(plane_now)).to(dev), args.crowd_sigma,
                               args.crowd_radius, args.crowd_from, args.crowd_full,
                               args.crowd_weight)[:, :, BORDER:-BORDER, BORDER:-BORDER]
            mc = cw if mc is None else mc * cw
        # R2j's --channel-noise: each channel's error in the pixel and band terms over its share of the noise
        # (channel_weights); the star term keeps the tile.
        pw, yw = pc, yc
        if args.channel_noise:
            w = channel_weights(yc)
            pw, yw = pc / w, yc / w
        # L1 converges to the conditional MEDIAN, which for a star near the noise floor sits
        # at the background: an L1 N2N erases faint stars while scoring well on PSNR, because
        # PSNR is dominated by the background pixels it cleans beautifully. L2 converges to the
        # conditional MEAN, which is unbiased and preserves faint flux in expectation.
        if mc is not None:
            pixel = masked_mean((pw - yw).abs() if args.loss == "l1" else (pw - yw) ** 2, mc)
        else:
            pixel = (nn.functional.l1_loss(pw, yw) if args.loss == "l1"
                     else nn.functional.mse_loss(pw, yw))
        loss = pixel

        # Structure-preserving term. Plain L2 is dominated by the flat background, which is
        # most of the frame, so the cheapest way for the model to lower it is to iron out fine
        # detail. Matching the DIFFERENCE-OF-GAUSSIANS bands as well puts explicit weight on
        # the scales that were measured to be damaged (1-2 px worst).
        #
        # This stays unbiased under N2N: the target is another noisy frame, but its bandpass
        # is the clean bandpass plus zero-mean noise, and a SQUARED penalty converges to the
        # conditional mean either way. It would NOT be safe with an L1 band term, which would
        # chase the target's own noise realisation.
        #
        # Which bands to supervise is NOT a free choice: measured on this data the 1-2 px band
        # of a single sub carries 5.18x the master's RMS, i.e. it is almost pure noise, so its
        # gradient is dominated by the target's own noise realisation. Unbiased but very high
        # variance, which at 4000 steps behaves like gradient noise. Hence --band-scales.
        if args.band_loss > 0:
            band = 0.0
            for s1, s2 in band_scales:
                k1, k2 = kernels[s1], kernels[s2]
                dp, dy = _blur(pw, k1) - _blur(pw, k2), _blur(yw, k1) - _blur(yw, k2)
                band = band + (masked_mean((dp - dy) ** 2, mc) if mc is not None else nn.functional.mse_loss(dp, dy))
            loss = loss + args.band_loss * band / len(band_scales)

        # R14's --undershoot-weight and --coarse-loss (undershoot_term, coarse_term): the training objective only, as
        # --crowd-weight's; the held-out objective stays the plain one, so the plateau schedule and --save-best, where a
        # run uses them, select on it as before. R14's line runs cosine without --save-best, as R9c's in effect did.
        # Off (weight 0), none of this runs and the step is the one it always was.
        if args.undershoot_weight:
            u_term, u_share = undershoot_term(pred, x, y, torch.from_numpy(np.ascontiguousarray(plane_now)).to(dev),
                                              args.undershoot_sigma, args.undershoot_reach, args.undershoot_blur, keep=mk)
            loss = loss + args.undershoot_weight * u_term
            running_under.append((float(u_term.item()), u_share))
        if args.coarse_loss:
            c_term = coarse_term(pred, y, coarse_scales, keep=mk)
            loss = loss + args.coarse_loss * c_term
            running_coarse.append(float(c_term.item()))

        # #1362's --speckle-weight: the one-sided penalty on the output's cores at the removed stars' sites (speckle_term),
        # logged beside the other terms. Off, none of this runs and the step is the one it always was.
        loss, sp_term = add_speckle(loss, args, pred, x, y, plane_now)
        if sp_term is not None:
            running_speckle.append(float(sp_term.item()))
        # #2652's --top-hinge: the move past the runner's bound in each pixel's own noise (top_hinge_term), logged beside the
        # other terms. Off, none of this runs and the step is the one it always was.
        loss, th_term, th_share = add_top_hinge(loss, args, pred, y, plane_now)
        if th_term is not None:
            running_top.append((float(th_term.item()), th_share))

        # R3o's --flux-loss: each star's flux left in or dug, one number per footprint (flux_term). Its weight is set ONCE,
        # as the star term's: equal to the pixel term on the first batch with a footprint, then fixed. The held-out
        # objective stays the plain one, so the plateau selects as R3l's did.
        if args.flux_loss and step >= args.flux_from:
            f_lab, f_n = flux_footprints(x, y, torch.from_numpy(np.ascontiguousarray(plane_now)).to(dev),
                                         args.flux_sigma, args.flux_grow, BORDER)
            if f_n > 0:
                f_term, f_kept = flux_term(pred, x, y, f_lab, f_n, BORDER)
                if f_kept > 0:
                    if flux_w is None:
                        if args.flux_loss == "auto":
                            flux_w = float(pixel.item()) / max(float(f_term.item()), 1e-12)
                            print(f"  flux-loss weight FIXED at {flux_w:.4e} on step {step}: pixel term "
                                  f"{pixel.item():.4e} / flux term {f_term.item():.4e} over {f_kept} footprints "
                                  f"(--flux-from {args.flux_from})",
                                  flush=True)
                        else:
                            flux_w = float(args.flux_loss)
                            print(f"  flux-loss weight {flux_w:.4e} (given)", flush=True)
                    loss = loss + flux_w * f_term
                    running_flux.append(float(f_term.item()))

        # The star term (E2.8). Its weight is set on the FIRST batch that carries a star so the term
        # equals the pixel term there, then never moves: logged once, saved in the checkpoint, and
        # never tuned on the gate.
        if star_term is not None:
            s_term, n_stars = star_term(pc, yc, idx, scale=aug_scale)
            if n_stars > 0:
                if star_w is None:
                    if args.star_loss == "auto":
                        star_w = float(pixel.item()) / max(float(s_term.item()), 1e-12)
                        print(f"  star-loss weight FIXED at {star_w:.4e} on step {step}: pixel term "
                              f"{pixel.item():.4e} / star term {s_term.item():.4e} over {n_stars} stars",
                              flush=True)
                    else:
                        star_w = float(args.star_loss)
                        print(f"  star-loss weight {star_w:.4e} (given)", flush=True)
                elif args.star_loss_refix and step == args.star_loss_refix:
                    # E2.8b arm W: the first batch's pixel term is the injected noise, not the task,
                    # so the weight matched there left the term tens of times the pixel term once the
                    # noise was gone. Re-matched ONCE here, logged, and fixed again.
                    refixed = float(pixel.item()) / max(float(s_term.item()), 1e-12)
                    print(f"  star-loss weight RE-FIXED at {refixed:.4e} on step {step} (was {star_w:.4e}): pixel term "
                          f"{pixel.item():.4e} / star term {s_term.item():.4e} over {n_stars} stars", flush=True)
                    star_w = refixed
                loss = loss + star_w * s_term
                running_star.append(float(s_term.item()))
        opt.zero_grad(set_to_none=True)
        loss.backward()
        if args.clip_grad:
            limit = args.clip_grad * float(np.median(grad_hist)) if len(grad_hist) >= 50 else float("inf")
            norm = float(torch.nn.utils.clip_grad_norm_(model.parameters(), limit))
            grad_hist.append(norm)
            clipped += norm > limit
            grad_max = max(grad_max, norm)
        opt.step()
        if ema is not None:
            # Warmed up, so the first steps do not average in the random start: decay min(d, (1 + t) / (10 + t)).
            d = min(args.ema, (1.0 + step) / (10.0 + step))
            with torch.no_grad():
                for qe, q in zip(ema.parameters(), model.parameters()):
                    qe.mul_(d).add_(q, alpha=1.0 - d)
        if sched is not None:
            sched.step()
        running.append(loss.item())

        if held_out is not None and step % args.val_every == 0:
            # Judged on the mean of the last VAL_WINDOW scores, never one: at a held rate the weights
            # jitter enough to move a single score 38 percent between two evaluations 200 steps apart
            # (the smoke run: 4.38e-5, 6.06e-5, 4.42e-5), so a lucky low would trigger every halving.
            val_hist.append(held_out())
            v = float(np.mean(val_hist[-VAL_WINDOW:]))
            lr_now = rates_text(opt)
            note = ""
            if len(val_hist) < VAL_WINDOW:
                pass
            elif v < val_best * (1.0 - args.min_improve):
                val_best, val_best_step, val_bad = v, step, 0
                if args.save_best:
                    best_state = snapshot_state(ema if ema is not None else model)
            else:
                val_bad += 1
            if val_bad >= args.patience:
                if val_decays >= args.max_decays:
                    stop_now = True
                    note = "converged: no gain after the last halving, stopping"
                else:
                    val_decays += 1
                    val_bad = 0
                    halve_group_rates(opt)
                    note = f"plateau: rate halved to {rates_text(opt)} ({val_decays}/{args.max_decays})"
            print(f"  val  {step:6d}   held-out {val_hist[-1]:.6e}   window {v:.6e}   best {val_best:.6e} at "
                  f"{val_best_step}   lr {lr_now}   {note}", flush=True)
            if held_parts:
                print(f"  val  {step:6d}   held-out main {held_parts['main']:.6e}   extra {held_parts['extra']:.6e}   "
                      f"combined {held_parts['combined']:.6e} ({1 - share:.3f} / {share:.3f}), the schedule reads "
                      f"{args.schedule_on}", flush=True)
            if "mono" in mono_parts:
                print(f"  val  {step:6d}   held-out as mono {mono_parts['mono']:.6e}   (the main cache's held-out cells shown "
                      f"as a mono frame is run; logged, the schedule does not read it)", flush=True)
            if "blank" in mono_parts:
                print(f"  val  {step:6d}   held-out with blank planes {mono_parts['blank']:.6e}   (the main cache's held-out "
                      f"cells fed blank catalogue planes, as an unsolved frame is; logged, the schedule does not read it)",
                      flush=True)
            if args.clip_grad:
                print(f"  clip {step:6d}   clipped {clipped} of the last {args.val_every} steps, median gradient norm "
                      f"{float(np.median(grad_hist)):.3e}, largest {grad_max:.3e}", flush=True)
                clipped, grad_max = 0, 0.0

        if args.snapshot_at and step == args.snapshot_at:
            snapshots.append(({k: v.detach().cpu().clone() for k, v in model.state_dict().items()}, step))

        if step % args.log_every == 0 or step == steps or stop_now:
            el = time.perf_counter() - t0
            star_note = (f"  star {np.mean(running_star[-args.log_every:]):.4f}"
                         if star_term is not None and running_star else "")
            if args.speckle_weight and running_speckle:
                star_note += f"  speckle {np.mean(running_speckle[-args.log_every:]):.4e}"
            if args.flux_loss and running_flux:
                star_note += f"  flux {np.mean(running_flux[-args.log_every:]):.4e}"
            if args.top_hinge and running_top:
                recent = running_top[-args.log_every:]
                star_note += (f"  top {np.mean([t for t, _ in recent]):.4e} over the bound "
                              f"{np.mean([s for _, s in recent]):.2e}")
            if args.undershoot_weight and running_under:
                recent = running_under[-args.log_every:]
                star_note += (f"  under {np.mean([t for t, _ in recent]):.4e} on "
                              f"{100.0 * np.mean([s for _, s in recent]):.1f} % of the pixels")
            if args.coarse_loss and running_coarse:
                star_note += f"  coarse {np.mean(running_coarse[-args.log_every:]):.4e}"
            print(f"  step {step:6d}/{steps}  loss {np.mean(running[-args.log_every:]):.5f}{star_note}  "
                  f"{step*args.batch/el:5.1f} tiles/s  elapsed {el/60:5.1f} min", flush=True)
            pilot_progress(step, steps, "steps", f"training {os.path.basename(args.out)}")
            if stop_now:
                pilot_state(f"converged at step {step}")

        if gate is not None and (step % args.gate_every == 0 or step == steps or stop_now):
            m = gate.evaluate(model) if psf01_labels is not None else gate.evaluate(model, cond_planes)
            # Three hard gates, then MINIMISE noise among whatever passes. Framing invention,
            # residual correlation and faint-flux retention as GATES rather than as terms in a
            # weighted score is deliberate: a weight lets a model buy its way past invention with
            # noise reduction, which is the trade every failed variant made.
            #
            # Minimising noise, rather than maximising a faint_amp/noise ratio, is also
            # deliberate and was a bug first: that ratio is maximised by DOING NOTHING (an
            # identity model scores exactly 1.0 and an almost-identity one slightly above it, so
            # a 600-step net beat the finished v9h on it) and it passes every other gate
            # trivially, because a model that changes nothing invents nothing. Noise as the
            # objective makes the identity the WORST possible answer at 1.0x, and the gates then
            # bound what the cleaning is allowed to cost. Which is also the trade already made by
            # hand: v8 was picked at 0.62 faint amplitude over a variant holding 0.75, because it
            # cleaned harder.
            # A FLOOR on the denoising, because minimising noise among passers still ships an
            # identity when the identity is the only passer. That happened: one seed's selection
            # read 0.849x on the gate session and 1.02x on the report's, so it had been chosen as
            # a strong denoiser and was doing nothing. A run with no probe that both cleans and
            # stays pure should SAY so, not hand back the cheapest way to satisfy a purity gate.
            #
            # Residual correlation is reported and NOT gated, which is a reversal: it was the
            # binding gate, then a relaxed one, and measuring it across two held-out sessions
            # showed it does not transfer at all. Session-to-session delta reaches 0.301 for one
            # checkpoint (+0.223 against -0.078, same weights) while the spread ACROSS six very
            # different checkpoints on one session is only 0.160. A metric whose session shift is
            # twice its model signal cannot threshold or rank, and no choice of threshold repairs
            # that. faint_amp transfers ~6:1 (delta <=0.047, spread 0.271), so it carries the gate.
            #
            # The fabrication count does NOT transfer either, and the line above used to claim it
            # did. Measured over seven checkpoints on two held-out sessions, spurious_over_floor
            # shifts +4.3 to +8.1 between them against a 4.9 spread across models on one session.
            # So the constant below is SESSION-CALIBRATED and not a universal purity bar: the same
            # weights that sit 3.3 over the floor on one session sit 1.0 UNDER it on another, and
            # 6.0 admits or rejects accordingly. Subtracting the raw-sub floor was supposed to
            # normalise exactly this and does not, because the shift is systematic and one-signed
            # rather than a per-session offset the floor tracks. So read this gate as ordering steps
            # within one run on one session, which is its actual job, and never as a portable claim
            # about a checkpoint's purity.
            #
            # No reformulation repairs it either: six candidates scored offline (n2n_gatenorm.py),
            # none reaching a usable threshold, and this difference-of-means is the best of them.
            # But the per-tile log ratio preserves the ORDERING across sessions (rho +0.86 against
            # +0.54 here), which is all a stopping rule needs, so `log_ratio` is reported on every
            # probe to make a relative rule testable. Do not gate on it yet: whether a relative rule
            # picks the same step on two sessions is the open question, which --gate-observe exists
            # to answer.
            if psf01_labels is not None:
                # A deconvolver's criteria, and deliberately only ONE of them is a threshold.
                # `fwhm_ratio >= 1` is not a tuning knob: E1 measured that an oracle handed the
                # EXACT kernel never produces a star narrower than the one that was there, so
                # crossing it is fabrication rather than success. `stars_kept` guards the other
                # failure the same measurements kept catching, a width that improves because noise
                # was sharpened into a new population. Ring excess is REPORTED and not thresholded,
                # for the reason `resid_corr` is report-only above: nobody has calibrated what value
                # means anything, and a threshold nobody measured is how the noise gate came to
                # reject the arm that scored best.
                # Bounded on BOTH sides, and the upper bound is the one that matters. The failure is
                # symmetric: a deconvolver can destroy the star population or invent one, and it is
                # the second that flatters every other number, because sharpened noise reads as
                # narrow stars. Seen immediately on the first smoke run, where a 200-step model
                # produced TEN TIMES the truth's detections and sailed through a lower bound alone.
                # A deconvolution cannot legitimately create a star the clean master does not have.
                structure_ok = (stars_floor <= m["stars_kept"] <= args.gate_max_stars_kept)
                passed = structure_ok and np.isfinite(m["fwhm_ratio"]) and m["fwhm_ratio"] >= 1.0
                # Closest to the truth width from ABOVE. Doing nothing scores the input's own
                # ratio, which is the worst answer rather than a free pass.
                gate_score = m["fwhm_ratio"] if np.isfinite(m["fwhm_ratio"]) else float("inf")
            else:
                structure_ok = (m["spurious_over_floor"] <= args.gate_max_spurious
                                and m["faint_amp"] >= args.gate_min_faint_amp)
                passed = structure_ok and m["noise"] <= args.gate_max_noise
                gate_score = m["noise"]
            # Not `score`: that is the held-out objective's function in this same scope, and a number under its name
            # made the next held-out probe call a float (E18's first try died at step 1000;
            # test_n2n_gate_and_plateau).
            mark = "pass" if passed else "FAIL"
            if passed and (best[3] is None or gate_score < best[0]):
                best = (gate_score, step, m,
                        {k: v.detach().cpu().clone() for k, v in model.state_dict().items()})
                mark = "pass *"
            if structure_ok and (best_struct[3] is None or gate_score < best_struct[0]):
                best_struct = (gate_score, step, m,
                               {k: v.detach().cpu().clone() for k, v in model.state_dict().items()})
            fmt = (n2n_deconv_gate.DeconvGate.format if psf01_labels is not None
                   else n2n_gate.Gate.format)
            print(f"  gate {step:6d}   {fmt(m)}   {gate_score:6.3f}  {mark}",
                  flush=True)
            # The observed sessions print on the SAME schedule with an "obs" tag and no verdict
            # column, so the two trajectories are aligned step-for-step in one log and neither can
            # be mistaken for the one that selected.
            for si, (_, og) in enumerate(observers):
                om = og.evaluate(model) if psf01_labels is not None else og.evaluate(model, cond_planes)
                print(f"  obs{si} {step:6d}   {fmt(om)}", flush=True)

        # Written at the END of a step, once every draw this step makes from the rng streams is made, and through a
        # rename, so a run taken away while writing leaves the previous checkpoint whole.
        if args.checkpoint_every and step % args.checkpoint_every == 0 and not stop_now:
            tmp = resume_path + ".tmp"
            torch.save({"fingerprint": fingerprint, "step": step, "model": model.state_dict(),
                        "ema": ema.state_dict() if ema is not None else None, "opt": opt.state_dict(),
                        "sched": sched.state_dict() if sched is not None else None, "rng": rng.bit_generator.state,
                        "torch_rng": torch.get_rng_state(),
                        "cuda_rng": torch.cuda.get_rng_state_all() if torch.cuda.is_available() else None,
                        "blank_rng": blank_rng.bit_generator.state if blank_rng is not None else None,
                        "plateau": (val_best, val_best_step, val_bad, val_decays), "val_hist": val_hist,
                        "star_w": star_w, "flux_w": flux_w, "running": running[-args.log_every:],
                        "running_star": running_star[-args.log_every:], "regime_steps": dict(regime_steps),
                        "best": best, "best_struct": best_struct, "snapshots": snapshots,
                        "best_state": best_state,
                        "clip": (list(grad_hist), clipped, grad_max) if args.clip_grad else None,
                        "elapsed": time.perf_counter() - t0}, tmp)
            os.replace(tmp, resume_path)

        if stop_now:
            print(f"  stopped at step {step}: the held-out objective's best was {val_best:.6e} at step "
                  f"{val_best_step}", flush=True)
            steps = step
            break
    else:
        if held_out is not None:
            print(f"  reached the {steps}-step cap BEFORE the held-out objective converged "
                  f"(best {val_best:.6e} at {val_best_step}, {val_decays} halvings); the cap, not the "
                  f"data, ended this run", flush=True)

    if len(regimes) > 1:
        print("  steps per regime: " + "  ".join(
            f"{k}={regime_steps[k]}" for k in regimes))
    if dev.type == "cuda":
        # R15's step 2 reads a net's memory off this line beside the log's tiles/s.
        print(f"  peak GPU memory: {torch.cuda.max_memory_allocated(dev) / 2**30:.2f} GiB allocated, "
              f"{torch.cuda.max_memory_reserved(dev) / 2**30:.2f} GiB reserved", flush=True)

    def save(state, path, selected_at):
        saved = {"model": state, "base": args.base, "upsample": args.upsample, "channels": CH,
                 "levels": args.levels, "max_ch": args.max_ch, "dihedral": args.dihedral, "ema": args.ema,
                 "cond": cond_planes, "cond_map": sigma_planes is not None, "half_pairs": args.half_pairs,
                 "loss_mask": keep_planes is not None, "extra_cache": args.extra_cache,
                 "extra_loss_mask": bool(args.extra_loss_mask),
                 "regimes": [str(k) for k in regimes], "selected_at_step": selected_at,
                 "pair_time": args.pair_time, "star_loss_w": star_w,
                 "operator": args.operator, "rl_k": args.rl_k,
                 "prior_base": args.prior_base, "prior_every": args.prior_every}
        # R15: a context net's file says so, with its window (load_model builds the branch from it); a plain net's file is
        # the one it always was.
        if context_geometry is not None:
            saved.update(context=True, context_px=context_geometry[0], context_down=context_geometry[1])
        # R16: a catalogue net's file says so, with the planes' version and the share of rows it was fed blank (the
        # contract's catalogueBlankShare: a runner feeds a blank tensor only to a model trained with blanks).
        if catalogue_planes is not None:
            saved.update(catalogue=True, catalogue_version=args.catalogue_version, catalogue_blank=args.catalogue_blank)
        torch.save(saved, os.path.join(args.cache, path))
        print(f"saved -> {os.path.join(args.cache, path)}")

    for state, at in snapshots:
        save(state, args.out.replace(".pt", f"_at{at}.pt"), at)

    if gate is not None and best[3] is not None:
        # The FINAL weights are kept beside the selected ones rather than discarded, so the
        # choice stays auditable: if the last step also passes, "selection helped" has to be
        # demonstrated against it, not assumed.
        final_out = args.out_final or args.out.replace(".pt", "_final.pt")
        save(best[3], args.out, best[1])
        print(f"  selected step {best[1]} of {steps}, score {best[0]:.3f}")
        save(model.state_dict(), final_out, steps)
    else:
        if gate is not None:
            print("  NO probe passed every gate; saving the final weights and saying so rather "
                  "than quietly shipping the least-bad one.")
            # Which criterion blocked it is the useful half, and the two answers mean opposite
            # things. If the STRUCTURE criteria were met throughout and only the noise threshold
            # failed, the run is a gentle model on this val, not a bad one, and the threshold is
            # an absolute on a quantity that trades against the criteria it is paired with -- read
            # the arm's own eval, not this. If the structure criteria failed, the run really did
            # fabricate or flatten and the fallback weights deserve the suspicion.
            #
            # This gate orders STEPS WITHIN ONE RUN ON ONE SESSION (see the note beside the
            # criteria above); it is not a portable purity bar, so "N of 3 seeds failed the gate"
            # is not a fact about an arm. Measured 2026-09-06: all 120 WIDE probes met the
            # structure criteria and only 20 met the noise one, while the arm it was being
            # compared against violated the structure criteria on most of its probes and reached a
            # lower noise where it did not. Same gate, opposite failure, and the arm that never
            # fabricates is the one it rejects.
            if best_struct[3] is not None:
                struct_out = args.out.replace(".pt", "_bestprobe.pt")
                print(f"  the structure criteria WERE met at {best_struct[1]} (noise "
                      f"{best_struct[0]:.3f}x, over the {args.gate_max_noise} threshold); saving "
                      f"that probe beside the final weights for audit, NOT as the output.")
                save(best_struct[3], struct_out, best_struct[1])
            else:
                print("  no probe met the structure criteria either, so the run has nothing to "
                      "audit against: it fabricated or flattened at every probe.")
        if ema is not None:
            save(ema.state_dict(), args.out, steps)
            save(model.state_dict(), args.out.replace(".pt", "_raw.pt"), steps)
        else:
            save(model.state_dict(), args.out, steps)
    if args.save_best and best_state is not None:
        # Beside --out and never in its place: the arms before this were all scored on their last step.
        save(best_state, best_path_of(args.out), val_best_step)
    elif args.save_best:
        # Said, so that a missing file is never read as a file that was lost on the way home. The resume is named only for
        # a run that was resumed: on a fresh one "its best step (0) lies before that resume" read as if it had been (#2340).
        last = f"{val_hist[-1]:.6e}" if val_hist else "none"
        causes = [f"the run judged fewer than {VAL_WINDOW} evaluations (it read {len(val_hist)})",
                  f"its objective was never a finite number (the last score: {last})"]
        if resumed:
            causes.append(f"it was resumed from a checkpoint made without the switch and its best step "
                          f"({val_best_step}) lies before that resume")
        print(f"--save-best: nothing written. No step improved the held-out objective while the switch was on. The causes "
              f"known: {'; '.join(causes[:-1])}; or {causes[-1]}.", flush=True)
    # The run is over and its outputs are written: a checkpoint left now would resume a finished run.
    if os.path.exists(resume_path):
        os.remove(resume_path)


# --------------------------------------------------------------------------- the operator (E3)
def load_operator_labels(cache, meta):
    """`[cells, SUBS_PER_CELL, n2n_operator.LABEL_COUNT]`: psf01, the kernel (fwhm, beta), the
    session stretch (3 mins, 3 betas), in the plane order `n2n_operator` unpacks."""
    import n2n_operator as OP
    n = meta["cells"]
    psf01_path = os.path.join(cache, "psf01.npy")
    kernels_path = os.path.join(cache, OP.KERNELS_FILE)
    stretch_path = os.path.join(cache, OP.STRETCH_FILE)
    for p in (kernels_path, stretch_path):
        if not os.path.exists(p):
            raise SystemExit(f"the operator needs {p}; re-run --prepare with --bake against an export "
                             f"that carries the estimated-kernel columns")
    psf01 = np.load(psf01_path) if os.path.exists(psf01_path) else np.full((n, SUBS_PER_CELL), np.nan, np.float32)
    kernels = np.load(kernels_path)
    stretch = np.load(stretch_path)
    labels = np.full((n, SUBS_PER_CELL, OP.LABEL_COUNT), np.nan, dtype=np.float32)
    labels[..., OP.LABEL_PSF01] = psf01
    labels[..., OP.LABEL_KERNEL_FWHM] = kernels[..., 0]
    labels[..., OP.LABEL_KERNEL_BETA] = kernels[..., 1]
    labels[..., OP.LABEL_MIN] = stretch[:, None, :3]
    labels[..., OP.LABEL_BETA] = stretch[:, None, 3:]
    return labels, kernels


def operator_only(args):
    """E3.0: the operator ALONE through the gate. No training, no parameters, one probe.

    Pre-registered (docs/plans/deconvolver-training.md, "What is pre-registered before a seed is
    trained"): K = 20 with the estimated per-tile kernel, no network; selects at out/truth at or under
    1.10 with stars at or over 0.60 and the observer under 2x its null; a KILL at out/truth over 1.20
    or the observer over 2x, which says the tile-wise kernel or the unrolling is wrong before any
    learning has been asked for. The verdict lines below state those numbers so the log carries the
    pass condition next to the reading (the trainer's own rule).
    """
    import torch
    import n2n_deconv_gate as DG
    import n2n_operator as OP
    mm, meta = open_cache(args.cache)
    labels, kernels = load_operator_labels(args.cache, meta)
    dev = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    model = OP.RLOperator(args.rl_k).to(dev)
    gate_input = 1
    cells = gate_cells(meta, args.gate_sessions, args.gate_cells)
    lab = labels[cells, gate_input - 1]
    if not np.all(np.isfinite(lab[:, 1:])):
        bad = int((~np.isfinite(lab[:, 1:]).all(axis=1)).sum())
        raise SystemExit(f"{bad} of {len(cells)} gate cells lack a kernel or stretch label; the operator "
                         f"cannot run on a cell it has no kernel for")
    estimated = kernels[cells, gate_input - 1, 3]
    print(f"E3.0 operator: Richardson-Lucy K={args.rl_k}, the row's kernel "
          f"({int(estimated.sum())}/{len(cells)} gate cells on an ESTIMATED kernel, the rest on the drawn "
          f"kernel's effective width), device {dev}, {sum(p.numel() for p in model.parameters())} parameters")
    print(f"  kernel fwhm on the gate cells p5 {np.quantile(lab[:, 1], 0.05):.2f} p50 {np.quantile(lab[:, 1], 0.5):.2f} "
          f"p95 {np.quantile(lab[:, 1], 0.95):.2f} px, beta p50 {np.quantile(lab[:, 2], 0.5):.2f}")
    gate = DG.DeconvGate(mm, cells, dev, psf01=lab, input_slot=gate_input)
    print(f"deconv gate: {len(cells)} cells from {args.gate_sessions} val session(s); the probed input sits at "
          f"{np.nanmean(gate.input_fwhm / gate.truth_fwhm):.2f}x the truth width; input stars null "
          f"{gate.stars_null:.3f} (stars@{int(DG.STAR_SIGMA_LOW)} null {gate.stars_null_lo:.3f})")
    observers = []
    if args.gate_observe:
        for s, ocells in observer_cells(meta, args.gate_sessions, args.gate_cells):
            olab = labels[ocells, gate_input - 1]
            og = DG.DeconvGate(mm, ocells, dev, psf01=olab, input_slot=gate_input)
            observers.append((s, og))
            print(f"  OBSERVING {len(ocells)} cells from {s[:44]}; input at "
                  f"{np.nanmean(og.input_fwhm / og.truth_fwhm):.2f}x truth, input stars null {og.stars_null:.3f} "
                  f"(stars@{int(DG.STAR_SIGMA_LOW)} null {og.stars_null_lo:.3f})")
    print(f"  pass: out/truth <= 1.10 with stars >= 0.60 and every observer's stars under 2x its null; "
          f"KILL: out/truth > 1.20 or an observer over 2x its null")
    print(f"           {DG.DeconvGate.header()}")
    t0 = time.perf_counter()
    m = gate.evaluate(model)
    elapsed = time.perf_counter() - t0
    print(f"  gate     {DG.DeconvGate.format(m)}   ({elapsed:.1f} s)")
    obs = []
    for si, (s, og) in enumerate(observers):
        om = og.evaluate(model)
        obs.append((s, om, og.stars_null))
        print(f"  obs{si}     {DG.DeconvGate.format(om)}   null {og.stars_null:.3f} -> {om['stars_kept'] / og.stars_null:.2f}x")
    width_ok = np.isfinite(m["fwhm_ratio"]) and m["fwhm_ratio"] <= 1.10
    stars_ok = m["stars_kept"] >= 0.60
    obs_ok = all(np.isfinite(om["stars_kept"]) and om["stars_kept"] < 2.0 * null for _, om, null in obs)
    killed = (np.isfinite(m["fwhm_ratio"]) and m["fwhm_ratio"] > 1.20) or not obs_ok
    verdict = "KILLED" if killed else ("PASS" if width_ok and stars_ok else "NEITHER (between the pass and the kill line)")
    print(f"  E3.0 verdict at K={args.rl_k}: {verdict}  (out/truth {m['fwhm_ratio']:.3f}, stars {m['stars_kept']:.2f}, "
          f"observers {'ok' if obs_ok else 'OVER 2x null'})")
    out = os.path.join(args.cache, f"e30_operator_k{args.rl_k}.json")
    with open(out, "w", encoding="utf-8") as fh:
        json.dump({"k": args.rl_k, "gate_cells": len(cells), "estimated_kernels": int(estimated.sum()),
                   "gate": m, "input_ratio": float(np.nanmean(gate.input_fwhm / gate.truth_fwhm)),
                   "stars_null": gate.stars_null,
                   "observers": [{"session": s, "metrics": om, "stars_null": null} for s, om, null in obs],
                   "verdict": verdict, "seconds": elapsed}, fh, indent=1)
    print(f"  written -> {out}")


# --------------------------------------------------------------------------- eval
def crop(t):
    return t[..., BORDER:-BORDER, BORDER:-BORDER]


def psnr(a, b):
    mse = float(np.mean((a.astype(np.float64) - b.astype(np.float64)) ** 2))
    return 10 * np.log10(1.0 / mse) if mse > 0 else float("inf")


def evaluate(args):
    import torch
    from scipy.ndimage import gaussian_filter

    mm, meta = open_cache(args.cache)
    n, n_train = meta["cells"], meta["train_cells"]

    ck = torch.load(os.path.join(args.cache, "n2n.pt"), map_location="cpu")
    dev = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    model = build_model(ck["base"]).to(dev)
    model.load_state_dict(ck["model"])
    model.eval()

    val = range(n_train, n)
    raw_p, den_p, gau_p = [], [], []
    best_sigma = args.sigma
    with torch.no_grad():
        for i in val:
            master = np.asarray(mm[i, 0], dtype=np.float32)
            sub = np.asarray(mm[i, 1], dtype=np.float32)
            den = model(torch.from_numpy(sub)[None].to(dev)).cpu().numpy()[0]
            gau = np.stack([gaussian_filter(sub[c], best_sigma) for c in range(CH)])

            m = crop(master)
            raw_p.append(psnr(crop(sub), m))
            den_p.append(psnr(crop(den), m))
            gau_p.append(psnr(crop(gau), m))

    print(f"\nHeld-out sessions: {', '.join(meta['val_sessions'])}")
    print(f"Evaluated {len(raw_p)} cells, measured against the session master "
          f"over the central {TILE-2*BORDER}px\n")
    print(f"  raw sub          PSNR {np.mean(raw_p):6.2f} dB")
    print(f"  gaussian s={best_sigma:<4}   PSNR {np.mean(gau_p):6.2f} dB  "
          f"({np.mean(gau_p)-np.mean(raw_p):+.2f} dB)")
    print(f"  N2N denoised     PSNR {np.mean(den_p):6.2f} dB  "
          f"({np.mean(den_p)-np.mean(raw_p):+.2f} dB)")
    print(f"\n  N2N vs gaussian: {np.mean(den_p)-np.mean(gau_p):+.2f} dB")
    won = sum(1 for d, r in zip(den_p, raw_p) if d > r)
    print(f"  N2N beat the raw sub on {won}/{len(raw_p)} cells")

    # Visual: raw | denoised | master, stretched identically per row.
    if args.png:
        from PIL import Image as PImage
        rows = []
        for i in list(val)[:args.png_cells]:
            master = np.asarray(mm[i, 0], dtype=np.float32)
            sub = np.asarray(mm[i, 1], dtype=np.float32)
            with torch.no_grad():
                den = model(torch.from_numpy(sub)[None].to(dev)).cpu().numpy()[0]
            trio = [crop(sub), crop(den), crop(master)]
            trio = [np.clip(t.transpose(1, 2, 0), 0, 1) for t in trio]
            rows.append(np.concatenate(trio, axis=1))
        img = (np.concatenate(rows, axis=0) * 255).astype(np.uint8)
        out = os.path.join(args.cache, "compare_raw_denoised_master.png")
        PImage.fromarray(img).save(out)
        print(f"\n  wrote {out}  (columns: raw sub | N2N denoised | master)")


# --------------------------------------------------------------------------- cli
if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--root", default=None,
                   help="the bake the tiles come from (its tiles-manifest.jsonl is --manifest). "
                        "Required with --prepare and unused otherwise. Deliberately no default: the "
                        "shipped arm was prepared from 2025-2026-darkscaled while the original smoke "
                        "runs read 2025-2026-calgated, and a default pointing at either is how a "
                        "cache silently gets its tiles from the wrong bake")
    p.add_argument("--manifest", default="tiles-manifest.jsonl")
    p.add_argument("--cache", required=True,
                   help="the prepared cache: written by --prepare, read by --train and --eval, and "
                        "where --out lands (the checkpoint is saved INSIDE this directory, so a "
                        "re-run of a recipe needs its own --out name or it overwrites the reference). "
                        "No default, see n2n_paths.py")
    p.add_argument("--prepare", action="store_true")
    p.add_argument("--prepare-keep", action="store_true",
                   help="R2d's D4: pack every draw's .keep.f16 (tianwen dataset plate-masks) into keep.u8 beside an "
                        "existing --cache, from the export at --root")
    p.add_argument("--loss-mask", action="store_true",
                   help="R2d's D4: leave the sky near the plate's own sources (keep.u8) out of the pixel and band terms and "
                        "the plateau's held-out objective")
    p.add_argument("--train", action="store_true")
    p.add_argument("--eval", action="store_true")
    p.add_argument("--train-sessions", type=int, default=8)
    p.add_argument("--val-sessions", type=int, default=2)
    p.add_argument("--cells-per-session", type=int, default=120)
    p.add_argument("--channels", type=int, choices=(1, 3), default=3,
                   help="prepare: the tile channel count this cache holds; sessions of another are dropped. 1 is H7's "
                        "mono cache; the count is written to meta.json and every checkpoint trained on it, so readers "
                        "and the net follow the cache")
    p.add_argument("--mono-as-rgb", action="store_true",
                   help="prepare, with --channels 3: keep the one-channel (mono) sessions too, each tile in all three "
                        "channels and its plane a root of three lower, as the runner gives a mono master "
                        "(image remove-stars --mono-as-rgb; StretchedNoise.Plane). Without it they are dropped. The "
                        "sessions it admitted are written to meta.json (mono_as_rgb_sessions)")
    p.add_argument("--val-from-list", default=None,
                   help="pin the val sessions BY NAME to a list file, one name per line. The "
                        "companion to --train-from-list, for when sessions must be EXCLUDED from "
                        "both splits (E2 excludes the eval4 observers' own scenes). Wins over "
                        "--val-from-meta when both are given")
    p.add_argument("--val-from-meta", default=None,
                   help="pin the val sessions BY NAME to those recorded in an existing cache's "
                        "meta.json. Without it, raising --train-sessions moves the val split and "
                        "pulls the previously held-out sessions into training, silently rebasing "
                        "every session-calibrated gate threshold. By name, not by index: the "
                        "shuffle runs over the whole session list, so baking one more session "
                        "reorders all of it")
    p.add_argument("--train-from-list", default=None,
                   help="file of train session names, one per line. Overrides --train-sessions. "
                        "For subset arms: pinning by name keeps the arm a true SUBSET of the run "
                        "it is compared against, which dropping-and-reslicing does not.")
    p.add_argument("--val-cells-per-session", type=int, default=None,
                   help="cells per VAL session (default: --cells-per-session). Lets the train "
                        "set trade cells-per-session for session COUNT while val keeps enough "
                        "cells for --gate-cells to draw the same sample as earlier runs")
    p.add_argument("--exclude-cells", default=None,
                   help="a cell list (tianwen dataset bright-cells: x TAB y TAB session id) whose cells "
                        "never enter the seeded per-session pick, so an export that holds them picks the "
                        "cells an export without them would (E16b's control from the arm's export)")
    p.add_argument("--only-cells", default=None,
                   help="a cell list (the training board's clean list: x TAB y TAB session id) outside which no cell enters "
                        "the pick or the extra cells: a review's confirmed-clean truths and nothing else. An empty list "
                        "picks nothing")
    p.add_argument("--extra-cells", default=None,
                   help="a cell list added AFTER the seeded pick, each cell to the split its session is "
                        "in and never twice; the pick itself is unchanged, so every earlier cell stays")
    p.add_argument("--base", type=int, default=32)
    p.add_argument("--extra-cache", default=None,
                   help="R2q: a second synthetic cache (the synthetic clusters) whose training cells join the draw by their share "
                        "of the input tiles, each regressing onto its own truth (slot 0) whatever --teacher sets for this cache's; "
                        "the plateau's held-out objective reads both caches' val cells against their truths and stops on the two "
                        "weighed by that share, logging each")
    p.add_argument("--schedule-on", choices=("combined", "main"), default="combined",
                   help="with --extra-cache, which held-out objective the plateau halves and stops on: the two caches weighed "
                        "by share (R2q), or the main cache's alone (R2r), the extra cache's still logged")
    p.add_argument("--extra-loss-mask", action="store_true",
                   help="R4g, with --extra-cache and without --loss-mask: the extra cache's draws carry D4's mask (its keep.u8: "
                        "tianwen dataset plate-masks, then --prepare-keep) though this cache's carry none; an extra row leaves "
                        "the sky near its plate's own sources out of the pixel and band terms, in training and in its held-out "
                        "objective, and a main row weighs every pixel")
    p.add_argument("--extra-keep", default=None,
                   help="R14, with --extra-loss-mask: the extra cache's masks from this file (`tianwen dataset "
                        "teacher-mask`: a keep.u8 packed in the cache's own cell order, with <file>.json stating its cells, draws "
                        "and the cache's keys digest) instead of the cache's own keep.u8, so a cache another run reads is never "
                        "written to")
    p.add_argument("--teacher", default=None,
                   help="R2p: a folder from n2n_teacher.py; each synthetic draw regresses onto the teacher's output on it "
                        "instead of the clean tile (distillation), while the held-out objective still reads the clean tile")
    p.add_argument("--clip-grad", type=float, default=0.0,
                   help="R2nc: hold the gradient's norm to this many times the median of the last 200 steps' norms "
                        "(none before 50 steps); 0 (default) clips nothing")
    p.add_argument("--dihedral", action="store_true",
                   help="R2o: train each sample in a random one of its 8 flips and quarter turns, planes turned with it")
    p.add_argument("--grey-share", type=float, default=0.0,
                   help="show this share of each synthetic batch's rows as a mono frame is run (a one-plane master put in all "
                        "three channels, --mono-as-rgb): the tile and its target as their channels' mean in every channel, the "
                        "plane the net is conditioned on a root of the channel count lower (grey_rows); the options that read "
                        "the star layer in the draw's noise keep the stored plane. Under --schedule plateau the main cache's "
                        "held-out cells shown so are logged beside the objective the schedule reads. 0 (default) shows none")
    p.add_argument("--ema", type=float, default=0.0,
                   help="R2o: keep a running average of the weights with this decay (0.999 is about 1,000 steps) and save it "
                        "as the output, the live weights beside it as _raw; 0 (default) keeps none")
    p.add_argument("--levels", type=int, default=2,
                   help="how many times the U-Net halves the tile going down (R2n): 2, the default, is every model before "
                        "R2n (about 66 px of reach); each more level doubles the reach")
    p.add_argument("--max-ch", type=int, default=0,
                   help="cap each level's channel count (0: none, channels double every level)")
    p.add_argument("--batch", type=int, default=8)
    p.add_argument("--lr", type=float, default=2e-4)
    p.add_argument("--steps", type=int, default=4000,
                   help="the run's length under --schedule cosine; only a safety cap under plateau")
    p.add_argument("--schedule", choices=("cosine", "plateau"), default="cosine",
                   help="cosine (every recipe before E12): anneal the rate to zero at --steps, so the run "
                        "stops wherever that is. plateau: hold --lr, score the training objective on fixed "
                        "val cells and draws every --val-every steps, halve the rate after --patience "
                        "scores without a --min-improve relative gain, and stop at the plateau after "
                        "--max-decays halvings. The run then decides its own length.")
    p.add_argument("--val-every", type=int, default=500)
    p.add_argument("--patience", type=int, default=4)
    p.add_argument("--min-improve", type=float, default=1e-3,
                   help="relative gain in the held-out objective that counts as improving")
    p.add_argument("--max-decays", type=int, default=4)
    p.add_argument("--val-loss-cells", type=int, default=240,
                   help="val cells in the held-out objective, evenly spaced, two fixed draws each")
    p.add_argument("--nondeterministic", action="store_true",
                   help="let cudnn autotune. Faster, but two runs of one seed then differ, so "
                        "only use it when no comparison depends on the result")
    p.add_argument("--seed", type=int, default=0,
                   help="seeds BOTH the weight init and the tile draw. An A/B between two configs "
                        "needs several seeds per config: the run-to-run spread from init alone is "
                        "as large as the between-config difference on the selection metrics")
    p.add_argument("--log-every", type=int, default=200)
    p.add_argument("--loss", choices=("l1", "l2"), default="l1")
    p.add_argument("--channel-noise", action="store_true",
                   help="R2j: weigh each channel's error in the pixel and band terms (and the plateau's held-out "
                        "objective) by the inverse of its share of the noise, read on the truth (channel_weights), as "
                        "starless-eval's colour tests judge; a tile of equally noisy channels keeps the plain objective")
    p.add_argument("--bright-weight", type=float, default=0.0,
                   help="R2l: weigh the pixels where the star layer (draw less truth) stands --bright-sigma or more of the "
                        "draw's own noise, grown by one pixel, this many times in the pixel and band terms and the "
                        "plateau's held-out objective (a weighted mean); 0 keeps the plain objective. Needs --cond-map")
    p.add_argument("--ground-weight", type=float, default=0.0,
                   help="R9a (#2653): weigh drawn stars' pixels on ground --ground-level or brighter this many times "
                        "(0, the default, off)")
    p.add_argument("--ground-level", type=float, default=0.3,
                   help="R9a: the ground's floor, the truth's channels' mean low-passed at 4 px, for --ground-weight")
    p.add_argument("--ground-sigma", type=float, default=3.0,
                   help="R9a: a drawn star is where the star layer low-passed at 1 px stands this many times its noise")
    p.add_argument("--bright-sigma", type=float, default=100.0,
                   help="R2l: the star layer's floor, in the draw's own noise sigma, for --bright-weight")
    p.add_argument("--crowd-weight", type=float, default=0.0,
                   help="weigh the pixels where the drawn stars stand crowded up to this many times in the pixel and band "
                        "terms of the TRAINING objective (a weighted mean, crowd_weights); the plateau's held-out objective "
                        "stays plain. 0 keeps the plain objective. Needs --cond-map")
    p.add_argument("--crowd-sigma", type=float, default=3.0,
                   help="--crowd-weight: the star layer's floor for a peak to count, in the draw's own noise sigma")
    p.add_argument("--crowd-radius", type=int, default=16,
                   help="--crowd-weight: the peaks are counted in the square of side 2 x this + 1 about each pixel")
    p.add_argument("--crowd-from", type=float, default=12.0,
                   help="--crowd-weight: the count at and under which a pixel keeps weight 1")
    p.add_argument("--crowd-full", type=float, default=40.0,
                   help="--crowd-weight: the count at and over which a pixel takes the whole --crowd-weight")
    p.add_argument("--undershoot-weight", type=float, default=0.0,
                   help="R14: add the dig, charged on its own side, to the training objective (undershoot_term): the truth less "
                        "the output low-passed at --undershoot-blur px, in the draw's own noise, where positive, squared, within "
                        "--undershoot-reach px of a removed star. Needs --cond-map's planes. 0 (default) leaves the step as it was")
    p.add_argument("--undershoot-sigma", type=float, default=5.0,
                   help="--undershoot-weight: a removed star stands this many sigmas in the star layer low-passed at 1 px "
                        "(noise alone marks at most 0.009 %% of a tile at 5, --ground-weight's reading)")
    p.add_argument("--undershoot-reach", type=int, default=12,
                   help="--undershoot-weight: the pixels within this many px (a square) of a removed star are read")
    p.add_argument("--undershoot-blur", type=float, default=1.5,
                   help="--undershoot-weight: the error is low-passed at this Gaussian width in px, a dig's scale, not the noise's")
    p.add_argument("--coarse-loss", type=float, default=0.0,
                   help="R14: add the error's mean over large blocks, squared, to the training objective (coarse_term), so "
                        "taking a glow or a galaxy's bulge costs what it should. 0 (default) leaves the step as it was")
    p.add_argument("--coarse-scales", default="32 64 128",
                   help="--coarse-loss: the block sizes in px, space- or comma-separated")
    p.add_argument("--speckle-weight", type=float, default=0.0,
                   help="#1362: add the speckle teacher to the objective (training and the plateau's held-out objective): "
                        "the one-sided penalty (n2n_speckle.py, a port of StarlessSpeckles) on the output's luminance cores "
                        "at the removed stars' sites, in the pixel term's units, times this weight; 0 (default) is off and "
                        "leaves the run, its fingerprint and its step untouched. Sites are the local maxima of the star "
                        "layer (draw less truth) at or above --speckle-sigma. Needs --cond-map")
    p.add_argument("--top-hinge", type=float, default=0.0,
                   help="#2652: add this weight times the squared excess of |output - truth| over --top-sigmas times each "
                        "channel-pixel's OWN noise (the stored plane carried from its low-passed level to the pixel's, "
                        "own_noise) to the objective, training and the plateau's held-out objective alike: the runner's "
                        "bound as a loss, where the plain stretched L2 cannot see a core's move. 0 (default) is off and "
                        "leaves the run, its fingerprint and its step untouched. Needs --cond-map")
    p.add_argument("--top-sigmas", type=float, default=32.0,
                   help="#2652: --top-hinge's bound, in each channel-pixel's own noise (N2nLinearRunner.MaxMoveInSigmas)")
    p.add_argument("--oversample-sessions", default=None,
                   help="#1947: a file of session ids (one a line, as meta.json names them, '#' a comment) whose training "
                        "cells --oversample-factor draws more often; a listed session the training cells do not hold is refused")
    p.add_argument("--oversample-cells", default=None,
                   help="R11 (#1658): a cell list (x TAB y TAB session id, as tianwen dataset galaxy-nuclei --cells-out writes "
                        "it) whose training cells --oversample-factor draws more often, in place of --oversample-sessions; a "
                        "listed cell in the held-out split is not drawn and is counted, one the cache does not hold is refused")
    p.add_argument("--oversample-factor", type=float, default=1.0,
                   help="#1947: how many times as often a listed session's cells are drawn as any other's; 1 (default) is "
                        "off and leaves the run, its rng stream and its fingerprint untouched")
    p.add_argument("--speckle-sigma", type=float, default=100.0,
                   help="#1362: the star layer's floor, in the draw's own noise sigma, for a --speckle-weight site")
    p.add_argument("--flux-loss", default=None,
                   help="R3o: add the flux term (flux_term): per star footprint, the share of its flux the output left in "
                        "or dug, squared, every footprint counted once. 'auto' sets its weight ONCE so the term equals the "
                        "pixel term on the first batch with a footprint and fixes it (logged, saved in the checkpoint); a "
                        "number is used as given. The held-out objective stays the plain one. Needs --cond-map")
    p.add_argument("--flux-from", type=int, default=1,
                   help="R3o: the step the flux term starts, its 'auto' weight set there. A random net's flux term is "
                        "hundreds of times a trained one's (585 against 3 to 30 by step 300 on synth18), so a weight "
                        "matched on step 1 is matched to the initialisation")
    p.add_argument("--flux-sigma", type=float, default=5.0,
                   help="R3o: the star layer's floor, in the draw's own noise sigma, for a --flux-loss footprint")
    p.add_argument("--flux-grow", type=int, default=2,
                   help="R3o: pixels a --flux-loss footprint is grown by before it is split into stars")
    p.add_argument("--upsample", action="store_true")
    p.add_argument("--pair-avg", type=int, default=1)
    p.add_argument("--mix-avg", action="store_true")
    p.add_argument("--pair-time", choices=("any", "far", "near"), default="any",
                   help="restrict training pairs by slot (time) separation: 'far' pairs only "
                        "subs >=4 slots apart (and blocks the averaged regimes 1-4 vs 5-8), "
                        "'near' only adjacent subs (and interleaves the averages), 'any' is the "
                        "original unrestricted draw, byte-for-byte. v22 measured time-correlated "
                        "residue in every session's pairs; this is the causal test")
    p.add_argument("--synthetic-target", choices=["master", "half-a", "half-b"], default="master",
                   help="which frame --synthetic regresses onto. On a cross-night PAIR cache the half "
                        "slots are two nights of one sky: half-a shares the input's noise (the input is "
                        "that night degraded), half-b does not. Holding the input distribution fixed and "
                        "moving only this is the one-axis test of whether a shared-noise target is what "
                        "limits a denoiser (H8)")
    p.add_argument("--synthetic", action="store_true",
                   help="supervised regime: train an injected draw against the CLEAN target in "
                        "slot 0, instead of one noisy view against another. Needs a cache prepared "
                        "from `tianwen dataset degrade`, and is exclusive of the N2N regimes so the "
                        "arm answers H1. The target is a master, so it carries its own 1/sqrt(N) "
                        "noise: score against a held-out half, never against the target itself")
    p.add_argument("--half-pairs", action="store_true",
                   help="train on the half-master pair as a fourth regime (needs a cache "
                        "prepared from a bake that exports halves)")
    p.add_argument("--half-only", action="store_true",
                   help="train on the half-master pair ALONE: the regime for a cross-night pair cache "
                        "(tianwen dataset pair), whose two nights sit in the half slots and whose sub "
                        "slots are empty. Implies --half-pairs")
    p.add_argument("--compact", action="store_true",
                   help="--prepare: write only the slots the cells fill (the master and its subs or draws), no half slots; "
                        "refused if a cell carries a half pair (R2q's cluster cache: one draw a cell)")
    p.add_argument("--require-halves", action="store_true",
                   help="prepare only from sessions that carry a half-master pair")
    p.add_argument("--cond", action="store_true",
                   help="condition on ONE plane holding the tile's own background sigma")
    p.add_argument("--cond-map", action="store_true",
                   help="E16: condition on the STORED per-pixel noise plane (sigma.f16, the C# exporter's "
                        "StretchedNoise.Plane) instead of the tile's darkest-half MAD; --synthetic only")
    p.add_argument("--sigma-root", default=None,
                   help="--prepare: where the tiles' .sigma.f16 planes live (default --root), for an eval cache "
                        "whose planes were written apart from the bake")
    p.add_argument("--cond-bands", action="store_true",
                   help="condition on a per-band noise PROFILE instead of one scalar (implies "
                        "--cond and overrides it). A scalar cannot express noise SHAPE, and "
                        "measured scene-free the shape is what separates the training regimes "
                        "from the deployment one: all three sub-derived regimes share "
                        "band1/band0 = 0.601/0.596/0.589 while a half-master reads 0.320. So "
                        "sub-averaging closed the LEVEL half of the deployment gap only, and one "
                        "number was labelling two different distributions")
    p.add_argument("--band-loss", type=float, default=0.0)
    p.add_argument("--band-scales", default="1,2 2,4 4,8")
    p.add_argument("--star-loss", default=None,
                   help="E2.8: add the star-term loss (StarTerm) over the stars.npy targets. 'auto' "
                        "sets its weight ONCE so the term equals the pixel term on the first starred "
                        "batch and then fixes it (logged, saved in the checkpoint); a number is used as "
                        "given. Needs --synthetic against the master and a cache with stars.npy "
                        "(--prepare writes it; --prepare-stars adds it to an existing cache). Never "
                        "tune this on the gate: that is a second selection on the same session")
    p.add_argument("--star-loss-empty", action="store_true",
                   help="E2.8b arm N: add the star term's counterpart, the same ratios over windows where "
                        "the clean target has NO star (empty.npy, written by --prepare-stars), each "
                        "weighted as a star. E2.8's term without it sharpened noise into 34 to 45x the "
                        "truth's stars on the observer session")
    p.add_argument("--star-loss-refix", type=int, default=0,
                   help="E2.8b arm W: re-match the star weight to the pixel term ONCE at this step and "
                        "fix it again (0 = never). The first batch's pixel term is the injected noise, so "
                        "the weight matched there is tens of times too large once the noise is gone")
    p.add_argument("--star-max", type=int, default=32,
                   help="star targets kept per tile for stars.npy (evenly spaced in peak rank when a "
                        "tile has more; the faint end is the population L2 trades away)")
    p.add_argument("--prepare-stars", action="store_true",
                   help="write stars.npy for an EXISTING cache without touching its tiles, so an arm "
                        "can add the star term while staying paired against runs on the same cache")
    p.add_argument("--bake", default=None,
                   help="the BAKE the degradation export was cut from (its session-masters/ holds the "
                        "retained masters). --prepare needs it to recompute each session's stretch "
                        "parameters for the E3 operator, which deconvolves in LINEAR units; they are "
                        "proved against the cache's own clean tiles before stretch.npy is written")
    p.add_argument("--operator-only", action="store_true",
                   help="E3.0: run the parameter-free Richardson-Lucy operator with each tile's estimated "
                        "kernel through the deconvolution gate ONCE and print the pre-registered verdict. "
                        "Needs a cache prepared with --bake from an --estimate-kernels export")
    p.add_argument("--operator", choices=("none", "rl"), default="none",
                   help="E3.1: train the unrolled Richardson-Lucy operator with a residual U-Net prior "
                        "between iterations instead of a pixel-domain U-Net. Needs --cond-psf01 and "
                        "--synthetic, and a cache prepared with --bake (kernels.npy + stretch.npy)")
    p.add_argument("--prior-base", type=int, default=16,
                   help="channel width of the prior U-Net inside the operator (the pixel-domain arms "
                        "used --base 32; the prior runs K times per step, so it is kept smaller)")
    p.add_argument("--no-recompute", action="store_false", dest="recompute",
                   help="operator: HOLD every Richardson-Lucy iteration's activations instead of re-running "
                        "them in the backward pass. Measured on the 1070 at batch 8, K = 20, base-16 prior: "
                        "held, 11.1 GB and 31.8 s a step (past the card, paging); recomputed, 0.76 GB and "
                        "3.7 s. Only for a card with the memory")
    p.add_argument("--prior-every", type=int, default=1,
                   help="apply the prior after every Nth Richardson-Lucy iteration (1 = between every pair)")
    p.add_argument("--scale-aug", default=None,
                   help="E3.2: 'lo,hi', resample each synthetic batch by a random factor in that range (the "
                        "kernel label and the star-term positions scale with it), so the prior's training "
                        "truths span the star widths it will meet. Seed 0 of E3.1 carried its pool's 2.07 px "
                        "floor onto a 1.81 px real frame and returned the input")
    p.add_argument("--kernel-jitter", type=float, default=0.0,
                   help="E7.3: jitter the operator's kernel-width LABEL per sample by a factor uniform in "
                        "[1-j, 1+j] against the kernel that made the tile, so the prior learns to tolerate a "
                        "kernel read a quarter wrong (E7.1 measured the E3.4d prior's tolerance at a tenth). "
                        "0 (default) is E3.4d's exact label")
    p.add_argument("--rl-k", type=int, default=20,
                   help="Richardson-Lucy iterations inside the operator (E3.0 pre-registers 20). On noisy "
                        "data the count IS the regulariser, so a different value is a different arm")
    p.add_argument("--out", default="n2n.pt")
    p.add_argument("--checkpoint-every", type=int, default=0,
                   help="every N steps, write everything the loop carries (weights, optimizer, rng streams, the "
                        "plateau's history) to <out>.resume.pt beside --out, atomically; 0 (default) writes none. For a "
                        "machine that can be taken away mid-run (a spot VM)")
    p.add_argument("--resume", action="store_true",
                   help="continue from <out>.resume.pt when it exists (else start fresh): the same run, refused if the "
                        "recipe or the cache differs (resume_fingerprint)")
    p.add_argument("--save-best", action="store_true",
                   help="with --schedule plateau: also write the weights at the held-out objective's best step to "
                        "<out>.best.pt, beside --out, which with the gate off (--gate-every 0) stays the last step's as "
                        "for every run before. With --ema the file holds the averaged weights at that step, as --out "
                        "does, though the step is chosen on the live weights' objective. The best step's weights travel "
                        "in the resume checkpoint. It changes nothing the run computes; any other schedule refuses it")
    p.add_argument("--init-from", default=None,
                   help="begin at another run's saved weights (its --out file) instead of a random net, with a fresh "
                        "optimiser, schedule and plateau history: a continuation under a changed objective. The file must "
                        "fit this run's model (base, levels, channel cap, upsample). Off by default; when set it is part of "
                        "the resume fingerprint, and this run's own resume checkpoint wins over it")
    p.add_argument("--context-lr", type=float, default=None,
                   help="R15 (#2702): with --context, the context branch (its encoder and its join, the ctx. parameters) "
                        "trains at this rate in an optimiser group of its own while the trunk keeps --lr; the schedule scales "
                        "each group from its own rate. The cheap test of 2026-12-11 found a branch joined at zero barely grows "
                        "at a fine-tune's 5e-5 (0.4 to 2.6 %% of the gradient after 3,000 steps). Off by default: one group at "
                        "--lr, as before; part of the resume fingerprint when set")
    p.add_argument("--context", action="store_true",
                   help="R15 (#2702): also feed the net each draw's context, the window round its tile some times down with its "
                        "plane (context.f16 and context_sigma.f16, packed by --prepare from an export made with "
                        "`tianwen dataset degrade --context-px 1024 --context-down 4`), through an encoder of its own joined at "
                        "the bottleneck by a 1 x 1 conv that starts at zero; flips, quarter turns and the grey share take the "
                        "context with its tile. With --init-from a plain net's file the run starts from that net to the bit. "
                        "Needs --cond-map and --gate-every 0; with --extra-cache that cache needs contexts too. Off by default; "
                        "when set it is part of the resume fingerprint")
    p.add_argument("--catalogue", action="store_true",
                   help="R16 (#2713): also feed the net each draw's catalogue planes (solved, stars, galaxies, nebulae: "
                        "catalogue.f16, packed by --prepare from an export made with `tianwen dataset degrade --catalogue`) "
                        "through a 3 x 3 stem on the first conv that starts at zero; flips and quarter turns take the planes "
                        "with their tile, the grey share leaves them. With --init-from a file without the stem the run starts "
                        "from that net to the bit. Needs --cond-map and --gate-every 0; with --extra-cache that cache needs "
                        "planes of the same version too. Off by default; when set it is part of the resume fingerprint")
    p.add_argument("--catalogue-blank", type=float, default=None,
                   help=f"R16: with --catalogue, the share of rows fed blank planes (all four zero, `solved` too), as a frame "
                        f"with no plate solution is fed, drawn from a generator apart from the batches' (default "
                        f"{CATALOGUE_BLANK_DEFAULT}); written to the checkpoint, and the contract's catalogueBlankShare")
    p.add_argument("--catalogue-lr", type=float, default=None,
                   help="R16: with --catalogue, the stem (the cat. parameters) trains at this rate in an optimiser group of "
                        "its own while the trunk keeps --lr, as --context-lr does for the context branch; the schedule "
                        "scales each group from its own rate. Off by default; part of the resume fingerprint when set")
    p.add_argument("--snapshot-at", type=int, default=0,
                   help="also save the weights as they stand at this step, as <out>_at<step>.pt: what a run "
                        "capped there saves, from a longer run; 0 (default) saves none")
    p.add_argument("--out-final", default=None,
                   help="where the LAST step's weights go when a gate selected an earlier one "
                        "(default: <out> with _final before the extension)")
    p.add_argument("--gate-every", type=int, default=0,
                   help="probe the selection metrics every N steps (0 = off, and then the last "
                        "step is what gets saved)")
    p.add_argument("--gate-cells", type=int, default=64)
    p.add_argument("--gate-sessions", type=int, default=1,
                   help="how many val sessions the gate may see; the rest stay clean for the "
                        "report, since selecting on a measurement spends its held-out-ness")
    # ON by default, at ~7% throughput (45.6 against 48.6 tiles/s), because the gate's verdict turns
    # out to depend on WHICH session it probes in a way that is otherwise invisible. Measured over
    # three runs and 19 gate-passing steps, the fabrication bar rejected NOTHING on the second
    # session (every model reads more pure there, -0.6 to -2.2 over its floor, against +3.2 to +5.9
    # on the probed one), so the probed session is the STRICTER of the two and the gate is
    # conservative by luck of the val ordering -- which `choose()` sets with a seeded shuffle. Had
    # the order come out the other way the same constants would have been systematically permissive.
    # Printing the second session makes that assumption checkable instead of implicit.
    p.add_argument("--no-gate-observe", action="store_false", dest="gate_observe",
                   help="stop probing the val sessions the gate does not select on. They are probed "
                        "by default and printed as 'obs' rows on the same schedule; observation "
                        "costs no held-out-ness, since spending it requires SELECTING on the "
                        "measurement. Do NOT gate on them as well: the noise bar shifts ~0.08 "
                        "between sessions, so demanding one absolute noise figure on both is a "
                        "silent tightening by the session shift rather than a portability fix.")
    p.add_argument("--gate-max-spurious", type=float, default=6.0,
                   help="reject a probe inventing more than this many point sources per tile "
                        "OVER the raw sub's own floor")
    p.add_argument("--cond-psf01", action="store_true",
                   help="condition on the STORED psf01 label from degradations.jsonl instead of on "
                        "the input's measured noise, and select on width and ringing instead of on "
                        "noise. This is what makes a DECONVOLUTION arm possible: the denoiser's gate "
                        "picks whichever checkpoint irons the frame flattest, which for this job is "
                        "selecting for blurring. Requires a cache prepared from a blur-mode export.")
    p.add_argument("--gate-min-stars-frac", type=float, default=0.95,
                   help="deconvolution gate only: the star floor, as a fraction of the INPUT's own "
                        "measured retention rather than of the truth's count. Renamed from "
                        "--gate-min-stars-kept, which took an absolute 0.90 and was unreachable: the "
                        "blur is what erases the faint stars, so on this project's cache the input "
                        "itself scores 0.763 and a model reproducing it exactly failed. Six seeds "
                        "and 240 probes failed that way before the null was measured. Keep this at "
                        "or just under 1.0: it is jitter allowance against the input, not a target.")
    p.add_argument("--gate-max-stars-kept", type=float, default=1.10,
                   help="deconvolution gate only, and the load-bearing half: reject a probe that has "
                        "INVENTED stars. A deconvolution cannot legitimately create a star the clean "
                        "master does not have, and sharpened noise reads to a detector as narrow "
                        "stars, which is the failure that flatters every other number. The 1.10 is a "
                        "tolerance for detection jitter and is not itself measured; what is measured "
                        "is that an unbounded version passes a model producing ten times the truth's "
                        "detections, seen on this gate's first smoke run.")
    p.add_argument("--gate-max-noise", type=float, default=0.82,
                   help="reject a probe that does not clean this hard, so a near-identity cannot "
                        "win by being the only thing pure enough to pass. Needs headroom: the "
                        "same weights read 0.04-0.17 HIGHER on a second held-out session, always "
                        "in that direction, so a value chosen on the gate session flatters itself")
    p.add_argument("--gate-max-resid", type=float, default=0.0,
                   help="report-only threshold on |residual correlation|; 0 disables it and that "
                        "is the default because the metric DOES NOT TRANSFER between sessions. "
                        "Measured across two held-out sessions, one checkpoint moved 0.301 "
                        "(+0.223 to -0.078) while the spread across six different checkpoints on "
                        "one session was 0.160, so its session shift is twice its model signal. "
                        "It was the binding gate at 0.20, where it rejected 117 of 120 probes and "
                        "was the sole reason 39 times against a 5th percentile of 0.229; the one "
                        "pass landed at 0.199 by luck. Relaxing it to 0.30 was the wrong repair. "
                        "Keep reporting it, do not decide on it")
    p.add_argument("--gate-min-faint-amp", type=float, default=0.60,
                   help="reject a probe keeping less than this fraction of faint (master SNR "
                        "8-15) star amplitude. Deliberately permissive: it bounds what the "
                        "cleaning may cost, while the objective is to clean as hard as possible")
    p.add_argument("--sigma", type=float, default=0.8)
    p.add_argument("--png", action="store_true")
    p.add_argument("--png-cells", type=int, default=4)
    a = p.parse_args()
    if a.prepare and not a.root:
        p.error("--prepare needs --root, the bake to read tiles from (no default; see --root)")
    if a.prepare:
        prepare(a)
    if a.prepare_keep:
        if not a.root:
            p.error("--prepare-keep needs --root, the export the masks sit in")
        prepare_keep(a)
    if a.prepare_stars and not a.prepare:
        prepare_stars(a.cache, a.star_max)
    if a.operator_only:
        operator_only(a)
    if a.train:
        train(a)
    if a.eval:
        evaluate(a)
