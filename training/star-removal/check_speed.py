"""remover_check2.py's two costs, made cheaper without moving a number (#2688): the 25 px median of the blotch band-pass, in
overlapping strips at once, and the input's source maps, detected once per input, detector and arguments.

strip_median(plane, size, workers) is scipy.ndimage.median_filter(plane, size=size) to the bit: a median is a selection, never
a sum, and each strip is filtered with a margin of the filter's half-width on both sides, so every pixel it keeps saw the same
window as in the whole plane, and the plane's own top and bottom edges keep the filter's reflect mode (only those strips reach
them). The strips run on threads: scipy's filter works on the arrays without the interpreter's lock.

SourceCache keeps `tianwen image sources`' outputs for one input under a key of three parts, so a new detector or new arguments
never reuse another's positions:
  - the input FITS file's SHA-256 (its content, not its path or date: Sagittarius's three-plane copy is written again under
    every tag, and four models share it);
  - the detector's SHA-256 over every .exe, .dll and .json in the tianwen executable's folder (an apphost .exe is the same for
    every build, so the folder's assemblies are what says which detector ran);
  - the arguments, as given (the output folder as a placeholder).
An entry is complete or absent: it is detected into a folder of its own and renamed into place. The planes and maps are then
linked (or copied) into the check's work folder under the names remover_check2 always wrote there, which
gaia_remover_check.py reads.
"""
import hashlib
import json
import os
import shutil
import subprocess
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import numpy as np
from astropy.io import fits
from scipy.ndimage import median_filter

# The arguments remover_check2 runs `tianwen image sources <plane>` with, in its order; OUT stands for the output folder.
OUT = '{out}'
DETECT_ARGS = ('--maps', '--csv', '--sigma', '5', '-o', OUT, '--top', '0')
# What a detector's folder is digested over.
DETECTOR_EXTENSIONS = ('.exe', '.dll', '.json')
# The most strips at once; the machine trains and scores beside this.
MAX_WORKERS = 8


def strip_median(plane, size, workers=None):
    """scipy.ndimage.median_filter(plane, size=size) on a 2-D plane, in row strips on up to `workers` threads, the same values."""
    if plane.ndim != 2:
        raise ValueError('a 2-D plane')
    if size % 2 != 1:
        raise ValueError('an odd size, so the window is centred as the whole-plane filter centres it')
    workers = max(1, min(MAX_WORKERS, workers or (os.cpu_count() or 2) // 2))
    height = plane.shape[0]
    half = size // 2
    strips = min(workers, max(1, height // max(size, 64)))
    if strips <= 1:
        return median_filter(plane, size=size)
    out = np.empty_like(plane)
    bounds = np.linspace(0, height, strips + 1).astype(int)

    def one(k):
        y0, y1 = int(bounds[k]), int(bounds[k + 1])
        lo, hi = max(0, y0 - half), min(height, y1 + half)
        out[y0:y1] = median_filter(plane[lo:hi], size=size)[y0 - lo:y1 - lo]

    with ThreadPoolExecutor(max_workers=strips) as pool:
        list(pool.map(one, range(strips)))
    return out


def file_digest(path, chunk=1 << 22):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        while block := f.read(chunk):
            h.update(block)
    return h.hexdigest()


def detector_digest(cli):
    """SHA-256 over the relative name and content of every .exe, .dll and .json under the executable's folder."""
    exe = Path(cli).resolve()
    root = exe.parent
    # The executable itself is always in the key: an extensionless one (a NativeAOT build on Linux or macOS) has no .exe to match.
    found = {p for p in root.rglob('*') if p.is_file() and p.suffix.lower() in DETECTOR_EXTENSIONS}
    if exe.is_file():
        found.add(exe)
    files = sorted(found, key=lambda p: p.relative_to(root).as_posix())
    if not files:
        raise FileNotFoundError(f'no executable {exe} and no .exe, .dll or .json under {root}: no detector to digest')
    h = hashlib.sha256()
    for p in files:
        h.update(p.relative_to(root).as_posix().encode())
        h.update(b'\0')
        h.update(file_digest(p).encode())
        h.update(b'\n')
    return h.hexdigest()


class SourceCache:
    """`tianwen image sources` on an input's three planes, kept under (input digest, detector digest, arguments)."""

    def __init__(self, root, cli, args=DETECT_ARGS):
        self.root = Path(root)
        self.cli = cli
        self.args = tuple(args)
        self.detector = detector_digest(cli)

    def key(self, input_digest):
        parts = json.dumps({'input': input_digest, 'detector': self.detector, 'args': list(self.args)}, sort_keys=True)
        return hashlib.sha256(parts.encode()).hexdigest()[:32]

    def planes(self, inp, data, work):
        """The input's per-channel planes and their maps in `work`, named as remover_check2 always named them: from the cache
        when an entry for this input, detector and arguments is there, else detected into a new entry first. Returns
        (entry, True if it was detected now)."""
        inp, work = Path(inp), Path(work)
        input_digest = file_digest(inp)
        key = self.key(input_digest)
        entry = self.root / key
        detected = False
        if not (entry / 'key.json').exists():
            self.root.mkdir(parents=True, exist_ok=True)
            part = self.root / f'{key}.part-{os.getpid()}'
            if part.exists():
                shutil.rmtree(part)
            part.mkdir(parents=True)
            try:
                for c in range(data.shape[0]):
                    plane = part / f'{inp.stem}_c{c}.fits'
                    fits.PrimaryHDU(data[c].astype(np.float32)).writeto(plane, overwrite=True)
                    subprocess.run([self.cli, 'image', 'sources', str(plane), *(str(part) if a == OUT else a for a in self.args)],
                                   capture_output=True, text=True, check=True)
                (part / 'key.json').write_text(json.dumps({'input': str(inp), 'stem': inp.stem, 'input_sha256': input_digest,
                                                           'detector': str(Path(self.cli).resolve()), 'detector_sha256': self.detector,
                                                           'args': list(self.args)}, indent=1))
            except BaseException:
                # A failed detection leaves no half entry behind.
                shutil.rmtree(part, ignore_errors=True)
                raise
            try:
                part.rename(entry)
                detected = True
            except OSError:
                if not (entry / 'key.json').exists():
                    raise
                shutil.rmtree(part)
        # The entry's files carry the stem of the input it was detected for; the same content under another name (a copy) takes
        # them under its own, as remover_check2 and gaia_remover_check.py look them up by the input's stem.
        stem = json.loads((entry / 'key.json').read_text())['stem']
        work.mkdir(parents=True, exist_ok=True)
        for f in entry.iterdir():
            if f.name == 'key.json' or not f.name.startswith(f'{stem}_c'):
                continue
            dst = work / (f'{inp.stem}_c' + f.name[len(f'{stem}_c'):])
            if dst.exists():
                dst.unlink()
            try:
                os.link(f, dst)
            except OSError:
                shutil.copy2(f, dst)
        return entry, detected
