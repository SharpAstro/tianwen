"""How much of a faint star's light a denoiser keeps, read on whole stacks.

The scorers beside this one read peaks from eight times the noise upward, on tiles. The stars that a denoiser is most likely to take for noise
stand lower than that, and what a user gets is a whole stack, denoised as the program does it (its stars taken out first, and put back).

It takes two stacks of one night, A and B, made of different photos, so that their noise has nothing in common. B only says where the stars are.
Their light is read in A, before and after the denoiser, by one and the same weighted sum: a round middle less the ring around it. Then

    kept = the light of all stars of a class after the denoiser / the same before it

- Taking noise away does not move it. The places are chosen in B, so A's own noise adds up to nothing over many of them.
- A star that was dimmed does move it, by what it lost.
- A point of B that is noise adds nothing to either sum.

The classes go by how far a star stands over B's noise. Beside each picture stand what is left of the noise from pixel to pixel ("grain") and of
the noise that a star of this width has to stand out from, and a plain blur of A that leaves as little grain: what a denoiser has to beat.

    python faint_light.py A.fits B.fits denoised=A_denoised.fits enhanced=A_denoised-starless.fits+A_stars.fits --json out.json

A picture may be the sum of several plates (file+file), all on A's grid. A and B need a plate solution each (tianwen stack writes one).
"""
import argparse
import json

import numpy as np
from astropy.io import fits
from astropy.wcs import WCS
from scipy import ndimage as nd
from scipy.spatial import cKDTree

CLASSES = [(4, 6), (6, 9), (9, 14), (14, 25), (25, 60)]   # how far a star stands over B's noise, in sigmas
RING = (4, 7)            # px: the ring a star's light is read against
BORDER = 24              # px: no star is read this close to a place without data
BRIGHT = [(200, 12), (2000, 40)]   # around a star this many sigmas high, no other is read within so many px
BLOCK = 300              # px: the errors come from leaving out one block of this size after the other
BLURS = (.3, .35, .4, .45, .5, .55, .6, .7, .8, 1.)


def load(paths):
    """The planes of a FITS image, or the sum of several written as a+b, with the first one's header."""
    planes, header = None, None
    for path in paths.split("+"):
        with fits.open(path) as hdus:
            hdu = next(h for h in hdus if h.data is not None)
            data = np.asarray(hdu.data, np.float32)
            planes, header = (data.copy(), hdu.header) if planes is None else (planes + data, header)
    return (planes if planes.ndim == 3 else planes[None]), header


def ring_kernel(inner, outer):
    y, x = np.mgrid[-outer:outer + 1, -outer:outer + 1]
    inside = (np.hypot(x, y) >= inner) & (np.hypot(x, y) <= outer)
    return (inside / inside.sum()).astype(np.float32)


def light(plane, width):
    """At every pixel: the light within a round weight of that width (sigma, px), less the mean of the ring. The weights add up to nothing."""
    return nd.gaussian_filter(plane, width, truncate=4) - nd.convolve(plane, ring_kernel(*RING), mode="nearest")


def noise_of(values):
    """Sigma from the lower side alone, for the stars are all on the upper one."""
    low, middle = np.percentile(values, [15.87, 50])
    return float(middle - low)


def spread(values):
    return float(1.4826 * np.median(np.abs(values - np.median(values))))


def peaks(plane, least, ok):
    return np.argwhere((plane == nd.maximum_filter(plane, 5)) & (plane > least) & ok)


def has_data(planes):
    return nd.binary_erosion(np.isfinite(planes).all(0) & (np.abs(planes).sum(0) > 0), iterations=BORDER)


def star_width(plane, ok):
    """How wide a star is (sigma, px), from those that stand out clearly and are far from burnt out."""
    found = light(plane, 1.2)
    clear = peaks(found, 80 * noise_of(found[ok]), ok & (plane < .5 * np.nanmax(plane[ok])))[:4000]
    y, x = np.mgrid[-3:4, -3:4]
    widths = []
    for r, c in clear:
        cut = np.clip(plane[r - 3:r + 4, c - 3:c + 4] - np.median(plane[r - 7:r + 8, c - 7:c + 8]), 0, None)
        widths.append(np.sqrt((cut * (x ** 2 + y ** 2)).sum() / cut.sum() / 2))
    return float(np.clip(np.median(widths) if len(widths) > 30 else 1.2, .7, 2.5))


def lay_on(stars_b, stars_a, header_b, header_a):
    """A function from places in B to places in A: by the two plate solutions, then put right on the stars that both show. And how well it fits, px."""
    a, b = WCS(header_a, naxis=2), WCS(header_b, naxis=2)

    def solved(q):
        world = b.all_pix2world(q[:, 1], q[:, 0], 0)
        return np.stack(a.all_world2pix(*world, 0), 1)[:, ::-1]

    def with_one(q):
        return np.c_[q, np.ones(len(q))]

    near, fit = solved(stars_b), np.eye(3)[:, :2]
    tree = cKDTree(stars_a)
    for reach in (6, 3, 1.5, 1.5):
        distance, which = tree.query(with_one(near) @ fit, distance_upper_bound=reach)
        both = np.isfinite(distance)
        if both.sum() < 20:
            raise SystemExit(f"only {both.sum()} stars of B lie within {reach} px of one of A: do the two stacks show the same field, and are both solved?")
        fit = np.linalg.lstsq(with_one(near[both]), stars_a[which[both]], rcond=None)[0]
    off = with_one(near[both]) @ fit - stars_a[which[both]]
    return (lambda q: with_one(solved(q)) @ fit), float(np.sqrt(np.mean(off ** 2)))


def kept(after, before, block):
    """The ratio of two sums and its error, by leaving out one block of the sky after the other."""
    _, at = np.unique(block, return_inverse=True)
    without = (after.sum() - np.bincount(at, after)) / (before.sum() - np.bincount(at, before))
    n = len(without)
    return float(after.sum() / before.sum()), float(np.sqrt((n - 1) / n * ((without - without.mean()) ** 2).sum()))


def measure(a, header_a, b, header_b, pictures, seed=1):
    """pictures: name -> planes on A's grid. Everything is read on the mean of the planes, and at a star's own width on each plane too."""
    ok_a, ok_b = has_data(a), has_data(b)
    mean_a, mean_b = np.nan_to_num(a.mean(0)), np.nan_to_num(b.mean(0))
    width = star_width(mean_b, ok_b)
    map_a, map_b = light(mean_a, width), light(mean_b, width)
    sigma_a, sigma_b = noise_of(map_a[ok_a]), noise_of(map_b[ok_b])
    to_a, fits_to = lay_on(peaks(map_b, 40 * sigma_b, ok_b), peaks(map_a, 40 * sigma_a, ok_a), header_b, header_a)

    stars = peaks(map_b, CLASSES[0][0] * sigma_b, ok_b)
    height = map_b[stars[:, 0], stars[:, 1]] / sigma_b
    alone = np.ones(len(stars), bool)
    for high, reach in BRIGHT:
        if (height > high).any():
            alone &= (cKDTree(stars[height > high]).query(stars)[0] > reach) | (height > high)
    # Places where B shows nothing say what noise is left.
    empty = np.argwhere(ok_b & (nd.maximum_filter(map_b, 9) < 3 * sigma_b))
    empty = empty[np.random.default_rng(seed).permutation(len(empty))[:60000]]

    def within_a(q):
        return nd.map_coordinates(ok_a.astype(np.float32), q.T, order=0, cval=0) > 0

    def read(plane, q):
        return nd.map_coordinates(plane, q.T, order=1)

    places, height = to_a(stars[alone]), height[alone]
    seen = within_a(places)
    places, height = places[seen], height[seen]
    empty = to_a(empty)
    empty = empty[within_a(empty)].round()
    block = (places[:, 0] // BLOCK).astype(int) * 1000 + (places[:, 1] // BLOCK).astype(int)

    def grain(plane):
        return spread(read(plane - nd.gaussian_filter(plane, 1), empty))

    def noise(plane):
        return float(np.std(np.clip(read(light(plane, width), empty), -4 * sigma_a, 4 * sigma_a)))

    pictures = {name: np.nan_to_num(planes) for name, planes in pictures.items()}
    if pictures:
        least = min(grain(p.mean(0)) for p in pictures.values())
        blurred = {f"blur {s:g} px": np.stack([nd.gaussian_filter(p, s) for p in np.nan_to_num(a)]) for s in BLURS}
        name = min(blurred, key=lambda n: abs(grain(blurred[n].mean(0)) - least))
        pictures[name] = blurred[name]

    # A star's middle, its whole width, and its light well beyond that; then its own width in each colour.
    ways = {"core": (.5, None), "star": (width, None), "wide": (2.2, None)}
    if a.shape[0] == 3:
        ways |= {colour: (width, i) for i, colour in enumerate(("red", "green", "blue"))}

    def lights(planes):
        return {way: read(light(planes.mean(0) if plane is None else planes[plane], w), places) for way, (w, plane) in ways.items()}

    before, grain_a, noise_a = lights(np.nan_to_num(a)), grain(mean_a), noise(mean_a)
    classes = [(height >= low) & (height < high) for low, high in CLASSES]
    result = {"star_width_px": width, "a_lies_on_b_px": fits_to, "stars": [int(c.sum()) for c in classes], "empty_places": len(empty),
              "a_over_its_noise": [float(before["star"][c].mean() / noise_a) if c.any() else None for c in classes], "pictures": {}}
    for name, planes in pictures.items():
        after = lights(planes)
        result["pictures"][name] = {
            "grain_left": grain(planes.mean(0)) / grain_a, "noise_left": noise(planes.mean(0)) / noise_a,
            "kept": {way: [kept(after[way][c], before[way][c], block[c]) if c.sum() >= 50 else None for c in classes] for way in ways}}
    return result


def table(result):
    def row(name, cells):
        return f"{name:30s}" + "".join(f"{c:>17s}" for c in cells)

    lines = [f"a star is {result['star_width_px']:.2f} px wide (sigma); A lies on B to {result['a_lies_on_b_px']:.2f} px",
             row("over B's noise", [f"{low}-{high}" for low, high in CLASSES]), row("stars", [str(n) for n in result["stars"]]),
             row("over A's noise, mean", ["-" if v is None else f"{v:.1f}" for v in result["a_over_its_noise"]])]
    for name, picture in result["pictures"].items():
        lines.append(f"{name}: grain left {picture['grain_left']:.2f}, noise left at a star's width {picture['noise_left']:.2f}")
        lines += [row(f"  kept, {way}", ["-" if c is None else f"{c[0]:.3f} +- {c[1]:.3f}" for c in cells]) for way, cells in picture["kept"].items()]
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("a")
    parser.add_argument("b")
    parser.add_argument("pictures", nargs="+", help="name=file, or name=file+file for a sum of plates")
    parser.add_argument("--json", help="write every number here too")
    args = parser.parse_args()
    a, header_a = load(args.a)
    b, header_b = load(args.b)
    pictures = {}
    for name, _, paths in (p.partition("=") for p in args.pictures):
        pictures[name] = load(paths)[0]
        if pictures[name].shape != a.shape:
            raise SystemExit(f"{name} is {pictures[name].shape} and A is {a.shape}: a picture has to lie on A's grid")
    result = measure(a, header_a, b, header_b, pictures)
    print(table(result))
    if args.json:
        with open(args.json, "w", encoding="utf-8", newline="\n") as out:
            json.dump(result, out, indent=1)


if __name__ == "__main__":
    main()
