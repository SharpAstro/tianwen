"""Screen an export's truth tiles with Claude's vision, to ORDER the training board's review (the owner, 2026-12-21: every
tile trains and the review is for finding faults to fix; the screen only orders it and decides nothing).

Each truth (a manifest row whose Frame is "master") is shown as stored and with its contrast raised, and Claude scores the
five faults the board names (TileFault: residue, speckles, colour, galaxy, texture) from 0 to 1 with where it saw each.
The answers are appended to <export>/tile-screen.jsonl, one line per tile, against the digest of the tile's bytes
(TileReviews.Digest: the first 16 hex of its SHA-256), so a tile screened before a re-export is screened again and the
board shows a stale screen as such. Probed on 36 tiles of known faults before it was written (#2207, 2026-12-20): it
found every drawn galaxy and the black pits, and it also flags faint real blobs, which is why a person decides.

By default the tiles go through the Message Batches API (half the price, most batches end within the hour); the batches'
ids are kept in <export>/tile-screen.batches.json, so a run that is stopped or dies picks its batches up again rather than
paying twice. --direct asks one tile at a time instead, for a handful.

Catalogued galaxies (--galaxies, the file `tianwen dataset galaxy-nuclei --ellipses-out` writes for the export's bake):
each truth is told the galaxies whose extent reaches it, where they are and how big, and that they are real. At 135 mm a
galaxy of an arcminute or two is a compact point with a soft halo, which the screen otherwise scores as residue: on
#2288's rep4c export, 7 of 12 residue flags were NGC 5292, IC 4251, NGC 5150 and NGC 5153, each on its catalogued
centre (2026-12-20). The line records which galaxies it was told of. A tile is screened again when its bytes changed, and,
when --galaxies is given, when the galaxies it was told of (the line's `galaxies`; none before this
was recorded) differ from the ones it would be told now; its new line then replaces the old one on the board (the last line wins). Without --galaxies
a tile is screened again only when its bytes changed. A galaxy is told of when its ellipse (axes and angle) meets the tile.

usage: python -I screen_tiles.py <export folder> [--limit N] [--direct] [--key-file PATH] [--model claude-opus-5-5]
                                 [--max-wait HOURS] [--galaxies ELLIPSES.tsv]
Credentials: the SDK's own (ANTHROPIC_API_KEY, or an `ant auth login` profile), or a file holding a key (--key-file).
Stop: create <export>/tile-screen.stop; the run ends at its next poll and its batches stay resumable. The stop file is
removed when the next run starts (it stops the run that finds it at the end, not every run after), and a stop file that
exists at the start is the one the previous run left, so it is cleared and never ends the new run at once.
Deadline: the wait for the batches ends after --max-wait hours (default 26: the Batches API ends a batch within 24 hours),
the same way the stop file ends it, with the batches kept in tile-screen.batches.json for the next run to pick up.
"""
import argparse
import base64
import hashlib
import io
import json
import math
import os
import sys
import time

import numpy as np
from PIL import Image

import anthropic

FAULTS = ("residue", "speckles", "colour", "galaxy", "texture")
SCREEN = "tile-screen.jsonl"
BATCHES = "tile-screen.batches.json"
STOP = "tile-screen.stop"
PER_BATCH = 400          # two 768 px PNGs a request: well inside a batch's 256 MB
POLL_SECONDS = 60

SYSTEM = """You review training images for an astronomical star-removal model. Each image is a TARGET: what the model should output
once every star is removed. A clean target looks like a real deep-sky photograph without stars: smooth sky with fine even noise grain,
real nebula structure (glow, filaments, dark dust lanes, Bok globules), and galaxies that look photographed (a bright core fading
into blurred, mottled starlight, uneven arms, dust lanes). Natural colours are neutral grey sky, red/pink emission, blue reflection,
brown dust, yellowish galaxy cores.
Faults to find:
- residue: anything left by a removed star: a small point of light, a faint ring or halo, a small blotch or smudge (bright, dark or coloured).
- speckles: small dark spots, pits, holes or speckles clearly darker than what is around them (not real broad dust lanes).
- texture: painted or synthetic-looking texture: streaky, mottled, smeared patterns, flat patches with hard edges, a stained-glass or faceted look.
- colour: unnatural colour: green glows or objects, colour fringes, small specks of colour unlike their surroundings.
- galaxy: a galaxy that looks drawn: a perfect geometric spiral, thin smooth arms, or round blobs set along its arms like planets round a sun. Score 0 when there is no galaxy.
Score each fault from 0 (certainly absent) to 1 (certainly present), and say briefly where it is (e.g. 'lower left'). Be strict:
a target is only clean if all scores are low."""

SCHEMA = {"type": "object", "additionalProperties": False, "required": [*FAULTS, "summary"],
          "properties": {**{f: {"type": "object", "additionalProperties": False, "required": ["score", "where"],
                                "properties": {"score": {"type": "number"}, "where": {"type": "string"}}} for f in FAULTS},
                         "summary": {"type": "string"}}}


def digest(path):
    with open(path, "rb") as fh:
        return hashlib.sha256(fh.read()).hexdigest()[:16]


def views(path, channels, size):
    """The tile as stored and with its contrast raised (1st to 99.7th percentile of every channel, gamma 0.8), each 3x."""
    a = np.fromfile(path, np.float16).astype(np.float32).reshape(channels, size, size)
    if channels == 1:
        a = np.repeat(a, 3, axis=0)
    a = a.transpose(1, 2, 0)
    stored = np.clip(a, 0, 1)
    lo, hi = np.percentile(a, 1), np.percentile(a, 99.7)
    raised = np.clip((a - lo) / max(hi - lo, 1e-9), 0, 1) ** 0.8
    out = []
    for v in (stored, raised):
        buf = io.BytesIO()
        Image.fromarray((v * 255).astype(np.uint8)).resize((size * 3, size * 3), Image.NEAREST).save(buf, format="PNG")
        out.append(base64.standard_b64encode(buf.getvalue()).decode("ascii"))
    return out


def read_galaxies(path):
    """session id -> [(name, x, y, semi-major px, semi-minor px, angle rad)] from galaxy-nuclei's --ellipses-out file (the
    angle is the major axis's, in degrees in the file, from +x towards +y as GalaxyNuclei.Inside reads it)."""
    out = {}
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            if line.startswith("#") or not line.strip():
                continue
            f = line.rstrip("\r\n").split("\t")
            out.setdefault(f[0], []).append((f[1], float(f[2]), float(f[3]), float(f[4]), float(f[5]), math.radians(float(f[6]))))
    return out


def _segment_reaches(ellipse_frame, p, q):
    """Whether the segment p-q passes through the ellipse: the least of u^2 + v^2 along it, a quadratic, clamped to [0, 1]."""
    (cx, cy, a, b, sin, cos) = ellipse_frame

    def uv(x, y):
        dx, dy = x - cx, y - cy
        return (dx * cos + dy * sin) / a, (-dx * sin + dy * cos) / b

    u0, v0 = uv(*p)
    u1, v1 = uv(*q)
    du, dv = u1 - u0, v1 - v0
    span = du * du + dv * dv
    t = 0.0 if span == 0 else min(max(-(u0 * du + v0 * dv) / span, 0.0), 1.0)
    return (u0 + t * du) ** 2 + (v0 + t * dv) ** 2 <= 1.0


def ellipse_reaches_tile(x, y, a, b, angle, size):
    """Whether the filled ellipse centred (x, y) in the tile's pixels meets the tile [0, size] x [0, size]. The centre in the
    tile, or else a tile edge through the ellipse (an ellipse that meets a tile its centre is outside must cross its edge)."""
    if 0 <= x <= size and 0 <= y <= size:
        return True
    a, b = max(a, 1e-6), max(b, 1e-6)
    sin, cos = math.sin(angle), math.cos(angle)
    frame = (x, y, a, b, sin, cos)
    corners = [(0, 0), (size, 0), (size, size), (0, size)]
    return any(_segment_reaches(frame, corners[i], corners[(i + 1) % 4]) for i in range(4))


def galaxies_on(galaxies, session, cell_x, cell_y, size):
    """The catalogued galaxies whose ellipse (its axes and angle) meets the tile at (cell_x, cell_y), each as
    (name, x, y in the tile's pixels, semi-major px)."""
    on = []
    for name, x, y, a, b, angle in galaxies.get(session, []):
        tx, ty = x - cell_x, y - cell_y
        if ellipse_reaches_tile(tx, ty, a, b, angle, size):
            on.append((name, tx, ty, a))
    return on


def galaxy_note(on, size):
    """The words that tell the screen of a tile's catalogued galaxies, or None when there are none."""
    if not on:
        return None
    parts = []
    for name, tx, ty, a in on:
        where = (f"centred {tx / size:.0%} from the left and {ty / size:.0%} from the top" if 0 <= tx <= size and 0 <= ty <= size
                 else "centred off the target, its outer part reaching onto it")
        parts.append(f"{name}, {where}, its long axis about {2 * a:.0f} px in a {size} px target")
    return ("Catalogued galaxies in this target, real and kept on purpose: " + "; ".join(parts) + ". A small one "
            "is a compact point of light with a soft halo and a large one a faint broad glow: neither is residue, so do not score "
            "them as residue. Score the galaxy fault as you would for any galaxy, these included: a catalogued galaxy "
            "can still be drawn badly (geometric spiral, round blobs on its arms), and a galaxy not listed here can be drawn.")


def request_params(model, path, channels, size, note=None):
    stored, raised = views(path, channels, size)
    content = ([{"type": "text", "text": note}] if note else []) + [{"type": "text", "text": "View 1: the target as stored (enlarged 3x)."},
               {"type": "image", "source": {"type": "base64", "media_type": "image/png", "data": stored}},
               {"type": "text", "text": "View 2: the same target with its contrast raised, so faint faults show."},
               {"type": "image", "source": {"type": "base64", "media_type": "image/png", "data": raised}},
               {"type": "text", "text": "Score the five faults for this target."}]
    return {"model": model, "max_tokens": 8000, "system": SYSTEM, "messages": [{"role": "user", "content": content}],
            "output_config": {"effort": "medium", "format": {"type": "json_schema", "schema": SCHEMA}}}


def line_of(tile, tile_digest, message, told=()):
    """The screen line for one answered tile, or None with why when the answer is not one. told: the galaxies it was told of."""
    if message.stop_reason == "refusal":
        return None, "refused"
    text = next((b.text for b in message.content if b.type == "text"), "")
    try:
        d = json.loads(text)
        scores = {f: float(d[f]["score"]) for f in FAULTS}
    except (json.JSONDecodeError, KeyError, TypeError, ValueError):
        return None, f"stopped {message.stop_reason}, no answer"
    if any(not 0 <= s <= 1 for s in scores.values()):
        return None, "a score outside 0 to 1"
    return {"tile": tile, "digest": tile_digest, "model": message.model, "scores": scores,
            "where": {f: str(d[f]["where"]) for f in FAULTS}, "summary": str(d.get("summary", "")),
            "galaxies": list(told), "at": time.strftime("%Y-%m-%dT%H:%M:%S%z")}, None


def truths(root):
    """The export's truth tiles: (tile, channels, size, session id, cell x, cell y), in manifest order."""
    out, seen = [], set()
    with open(os.path.join(root, "tiles-manifest.jsonl"), encoding="utf-8") as fh:
        for line in fh:
            if not line.strip():
                continue
            row = json.loads(line)
            if row.get("Frame") == "master" and row["Tile"] not in seen:
                seen.add(row["Tile"])
                out.append((row["Tile"], int(row.get("Channels", 3)), int(row.get("TileSize", 256)),
                            row.get("SessionId", ""), int(row.get("CellX", 0)), int(row.get("CellY", 0))))
    return out


def screened(root):
    """tile -> (digest, the galaxies it was told of) of every tile the screen already holds an answer for (the last line wins,
    as the board reads it; a line from before --galaxies was recorded was told of none)."""
    path = os.path.join(root, SCREEN)
    done = {}
    if os.path.exists(path):
        with open(path, encoding="utf-8") as fh:
            for line in fh:
                try:
                    row = json.loads(line)
                    done[row["tile"]] = (row.get("digest", ""), sorted(row.get("galaxies") or []))
                except (json.JSONDecodeError, KeyError):
                    continue
    return done


def append(root, lines):
    with open(os.path.join(root, SCREEN), "a", encoding="utf-8") as fh:
        for line in lines:
            fh.write(json.dumps(line) + "\n")


def client_of(key_file):
    if key_file:
        with open(key_file, encoding="utf-8") as fh:
            secret = fh.read().strip()
        return anthropic.Anthropic(auth_token=secret) if secret.startswith("sk-ant-oat") else anthropic.Anthropic(api_key=secret)
    return anthropic.Anthropic()


def main():
    p = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    p.add_argument("export")
    p.add_argument("--limit", type=int, default=None, help="screen at most this many tiles not yet screened")
    p.add_argument("--direct", action="store_true", help="one request at a time instead of a batch")
    p.add_argument("--key-file", default=None, help="a file holding an API key (else the SDK's own credentials)")
    p.add_argument("--model", default="claude-opus-5-5")
    p.add_argument("--max-wait", type=float, default=26.0, metavar="HOURS",
                   help="stop waiting for the batches after this many hours (they stay resumable)")
    p.add_argument("--galaxies", default=None, metavar="ELLIPSES.tsv",
                   help="galaxy-nuclei --ellipses-out of the export's bake: each truth is told the catalogued galaxies on it")
    args = p.parse_args()
    galaxies = read_galaxies(args.galaxies) if args.galaxies else {}
    root = os.path.abspath(args.export)
    stop_path = os.path.join(root, STOP)
    if os.path.exists(stop_path):
        os.remove(stop_path)
        print("removed the stop file the previous run was ended by", flush=True)
    deadline = time.monotonic() + args.max_wait * 3600
    client = client_of(args.key_file)

    pending_path = os.path.join(root, BATCHES)
    pending = json.load(open(pending_path, encoding="utf-8")) if os.path.exists(pending_path) else {"batches": []}
    waiting = {t for b in pending["batches"] for t in b["tiles"].values()}
    done = screened(root)
    todo = []
    for tile, channels, size, session, cell_x, cell_y in truths(root):
        if tile in waiting:
            continue
        d = digest(os.path.join(root, tile))
        on = galaxies_on(galaxies, session, cell_x, cell_y, size)
        told = [name for name, *_ in on]
        before = done.get(tile)
        # Stale: its bytes changed, or (only when --galaxies is given) it was told of other galaxies than it would be now.
        if before is None or before[0] != d or (args.galaxies and before[1] != sorted(told)):
            todo.append((tile, channels, size, d, galaxy_note(on, size), told))
    if args.limit is not None:
        todo = todo[:args.limit]
    print(f"{len(todo)} truths to screen, {len(waiting)} in batches already sent, {len(done)} screened before"
          + (f", {sum(1 for t in todo if t[4])} told of catalogued galaxies" if galaxies else ""), flush=True)

    if args.direct:
        for tile, channels, size, d, note, told in todo:
            if os.path.exists(stop_path):
                print("stopped", flush=True)
                return 4
            message = client.messages.create(**request_params(args.model, os.path.join(root, tile), channels, size, note))
            line, why = line_of(tile, d, message, told)
            if line:
                append(root, [line])
            print(tile, "screened" if line else why, flush=True)
        print("SCREEN DONE", flush=True)
        return 0

    for start in range(0, len(todo), PER_BATCH):
        chunk = todo[start:start + PER_BATCH]
        ids = {f"t{start + i}": (tile, d, told) for i, (tile, _, _, d, _, told) in enumerate(chunk)}
        batch = client.messages.batches.create(requests=[
            {"custom_id": cid, "params": request_params(args.model, os.path.join(root, tile), channels, size, note)}
            for cid, (tile, channels, size, _, note, _) in zip(ids, chunk)])
        pending["batches"].append({"id": batch.id, "tiles": {cid: t for cid, (t, _, _) in ids.items()},
                                   "digests": {cid: d for cid, (_, d, _) in ids.items()},
                                   "galaxies": {cid: told for cid, (_, _, told) in ids.items()}})
        with open(pending_path, "w", encoding="utf-8") as fh:
            json.dump(pending, fh)
        print(f"batch {batch.id}: {len(chunk)} tiles sent", flush=True)

    while pending["batches"]:
        if os.path.exists(stop_path):
            print("stopped; the batches stay in", BATCHES, flush=True)
            return 4
        if time.monotonic() >= deadline:
            print(f"waited {args.max_wait:g} hours; the batches stay in {BATCHES}, run this again to collect them", flush=True)
            return 5
        for entry in list(pending["batches"]):
            batch = client.messages.batches.retrieve(entry["id"])
            if batch.processing_status != "ended":
                print(f"batch {entry['id']}: {batch.processing_status}, {batch.request_counts.processing} processing", flush=True)
                continue
            lines, failed = [], {}
            for result in client.messages.batches.results(entry["id"]):
                tile = entry["tiles"].get(result.custom_id)
                if tile is None:
                    continue
                if result.result.type == "succeeded":
                    line, why = line_of(tile, entry["digests"][result.custom_id], result.result.message,
                                        entry.get("galaxies", {}).get(result.custom_id, []))
                    if line:
                        lines.append(line)
                    else:
                        failed[why] = failed.get(why, 0) + 1
                else:
                    failed[result.result.type] = failed.get(result.result.type, 0) + 1
            append(root, lines)
            pending["batches"].remove(entry)
            with open(pending_path, "w", encoding="utf-8") as fh:
                json.dump(pending, fh)
            print(f"batch {entry['id']}: {len(lines)} screened" + "".join(f", {n} {why}" for why, n in failed.items()), flush=True)
        if pending["batches"]:
            time.sleep(POLL_SECONDS)
    if os.path.exists(pending_path):
        os.remove(pending_path)
    print("SCREEN DONE", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
