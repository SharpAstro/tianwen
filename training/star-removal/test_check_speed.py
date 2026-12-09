"""Pins check_speed.py (#2688): the strip median is the whole-plane median to the bit, and the source cache detects again for a
new detector, new arguments or new content, and only then. No GPU, no owner data, no tianwen: the detector is a stand-in
that writes the files `tianwen image sources --maps --csv` writes. Run with `python -I test_check_speed.py`; exit 0 is a pass."""
import json
import shutil
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))        # -I leaves the script's folder off sys.path
import numpy as np
from astropy.io import fits
from scipy.ndimage import median_filter

import check_speed as cs


def strip_median_is_the_whole_plane_median():
    rng = np.random.default_rng(5)
    checked = 0
    for height, width in ((2000, 300), (1537, 211), (130, 90), (25, 40), (3, 7)):
        plane = rng.standard_normal((height, width)) * rng.uniform(0.5, 5.0)
        plane[rng.random((height, width)) < 0.01] = 40.0          # star-like outliers, as a plate's remains
        for size in (25, 7):
            whole = median_filter(plane, size=size)
            for workers in (1, 2, 3, 8):
                strips = cs.strip_median(plane, size, workers)
                assert strips.dtype == whole.dtype and strips.shape == whole.shape
                assert np.array_equal(strips.view(np.uint64), whole.view(np.uint64)), (height, width, size, workers)
                checked += 1
    print(f'strip median: {checked} planes, sizes and worker counts, every value the whole-plane median to the bit')


class FakeDetector:
    """Stands in for subprocess.run: writes what `image sources <plane> --maps --csv -o <dir>` writes, and counts the calls."""

    def __init__(self):
        self.calls = []

    def __call__(self, argv, **_):
        plane = Path(argv[3])
        out = Path(argv[argv.index('-o') + 1])
        self.calls.append(argv)
        data = fits.getdata(plane).astype(np.float32)
        fits.PrimaryHDU(np.full_like(data, float(np.median(data)))).writeto(out / f'{plane.stem}.background.fits')
        fits.PrimaryHDU(np.full_like(data, float(np.std(data)) + 1.0)).writeto(out / f'{plane.stem}.rms.fits')
        (out / f'{plane.stem}.sources.csv').write_text('x,y,peak_snr,compact\n10,10,50,1\n')


def source_cache_detects_again_only_for_a_new_detector_new_arguments_or_new_content(root):
    detector = root / 'bin'
    detector.mkdir()
    (detector / 'tianwen.exe').write_bytes(b'apphost')
    (detector / 'TianWen.Lib.dll').write_bytes(b'detector build 1')
    cli = str(detector / 'tianwen.exe')
    data = np.random.default_rng(3).standard_normal((3, 40, 50))
    inp = root / 'andromeda.fits'
    fits.PrimaryHDU(data.astype(np.float32)).writeto(inp)
    data = fits.getdata(inp).astype(np.float64)
    fake = FakeDetector()
    cs.subprocess.run = fake
    cache_root = root / 'cache'

    def run(cache, path, tag):
        entry, detected = cache.planes(path, data, root / tag / 'check2')
        for c in range(3):
            for suffix in ('fits', 'background.fits', 'rms.fits'):
                assert (root / tag / 'check2' / f'{Path(path).stem}_c{c}.{suffix}').exists(), (tag, c, suffix)
        assert (root / tag / 'check2' / f'{Path(path).stem}_c1.sources.csv').exists()
        return entry, detected

    first, detected = run(cs.SourceCache(cache_root, cli), inp, 'model-a')
    assert detected and len(fake.calls) == 3, 'a new input is detected, one plane at a time'
    assert fake.calls[0][4:] == ['--maps', '--csv', '--sigma', '5', '-o', str(fake.calls[0][9]), '--top', '0']
    again, detected = run(cs.SourceCache(cache_root, cli), inp, 'model-b')
    assert not detected and again == first and len(fake.calls) == 3, 'the same input, detector and arguments: from the cache'
    print(f'source cache: an unchanged detector hits ({again.name}), no detection run')

    copy = root / 'rgb-copy' / 'andromeda-again.fits'
    copy.parent.mkdir()
    shutil.copyfile(inp, copy)
    same, detected = run(cs.SourceCache(cache_root, cli), copy, 'model-c')
    assert not detected and same == first, "the same content under another name and folder is the same input"

    (detector / 'TianWen.Lib.dll').write_bytes(b'detector build 2')
    rebuilt, detected = run(cs.SourceCache(cache_root, cli), inp, 'model-d')
    assert detected and rebuilt != first and len(fake.calls) == 6, 'a changed detector assembly misses and detects again'
    print(f'source cache: a changed detector misses ({first.name} -> {rebuilt.name}) and detects again')
    (detector / 'TianWen.Lib.dll').write_bytes(b'detector build 1')
    back, detected = run(cs.SourceCache(cache_root, cli), inp, 'model-e')
    assert not detected and back == first, 'the first build back is the first entry back'

    other, detected = run(cs.SourceCache(cache_root, cli, args=('--maps', '--csv', '--sigma', '4', '-o', cs.OUT, '--top', '0')), inp, 'model-f')
    assert detected and other not in (first, rebuilt), 'other arguments miss'
    print(f'source cache: other arguments miss ({other.name}) and detect again')

    changed = root / 'tarantula.fits'
    fits.PrimaryHDU((data + 1.0).astype(np.float32)).writeto(changed)
    new, detected = run(cs.SourceCache(cache_root, cli), changed, 'model-g')
    assert detected and new not in (first, rebuilt, other), 'other content misses'
    key = json.loads((first / 'key.json').read_text())
    assert key['input_sha256'] == cs.file_digest(inp) and key['args'][5] == cs.OUT
    assert not list(cache_root.glob('*.part-*')), 'no half-made entry left'
    print('source cache: new content misses; every entry says its input, detector and arguments')


def an_extensionless_detector_is_digested_and_a_failed_detection_leaves_no_part_folder(root):
    bare = root / 'aot'
    bare.mkdir()
    (bare / 'tianwen').write_bytes(b'elf build 1')
    cli = str(bare / 'tianwen')
    first = cs.detector_digest(cli)
    (bare / 'tianwen').write_bytes(b'elf build 2')
    assert cs.detector_digest(cli) != first, 'the executable itself is in the key, whatever its extension'

    def fail(argv, **_):
        raise cs.subprocess.CalledProcessError(1, argv)

    data = np.random.default_rng(4).standard_normal((3, 20, 20)).astype(np.float32)
    inp = root / 'm.fits'
    fits.PrimaryHDU(data).writeto(inp)
    cs.subprocess.run = fail
    cache_root = root / 'failcache'
    try:
        cs.SourceCache(cache_root, cli).planes(inp, data, root / 'w')
        raise AssertionError('a failed detection must raise')
    except cs.subprocess.CalledProcessError:
        pass
    assert not list(cache_root.glob('*')), 'a failed detection leaves neither a part folder nor an entry'
    print('extensionless detector keyed; failed detection leaves nothing behind')


strip_median_is_the_whole_plane_median()
with tempfile.TemporaryDirectory() as tmp:
    source_cache_detects_again_only_for_a_new_detector_new_arguments_or_new_content(Path(tmp))
with tempfile.TemporaryDirectory() as tmp:
    an_extensionless_detector_is_digested_and_a_failed_detection_leaves_no_part_folder(Path(tmp))
print('pass')
