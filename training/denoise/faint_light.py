"""How much of a faint star's light a denoiser keeps, read on whole stacks.

The scorers beside this one read peaks from eight times the noise upward, on tiles. The stars that a denoiser is most likely to take for noise
stand lower than that, and what a user gets is a whole stack, denoised as the program does it (its stars taken out first, and put back).

It takes two stacks of one night, A and B, made of different photos, so that their noise has nothing in common. B only says where the stars are.
Their light is read in A, before and after the denoiser, by one and the same weighted sum: a round middle less the ring around it. Then

    kept = the light of all stars of a class after the denoiser / the same before it

- Taking noise away does not move it. The places are chosen in B, so A's own noise adds up to nothing over many of them.
- A star that was dimmed does move it, by what it lost.
- A point of B that is noise adds nothing to either sum.

Less than all of it is no fault yet. Where a star stands little over the noise, a picture that shows what is likely shows less than the star has, for some of
such places hold none. So two more things are read, and both are known without a truth, since B's noise has nothing to do with A's:

    real = the light B has where a picture shows stars of a class / the light the picture shows there

    the best guess = what B has on average where A shows so much light, taken for every star's own light in A

A denoiser that shows what is likely is 1 by the first, and keeps about as much as the second. One that dims stars it could have known keeps less than the best
guess, and one that takes noise for stars shows light that is not real. A itself keeps everything, and its faintest stars are half noise.

The classes go by how far a star stands over B's noise (for "real", how far the picture shows it over A's). In the faintest, from three to four times, many or
most of the places are B's noise and no star. They add nothing to the sums there either, and only make them less certain. Beside each picture stand what is left of the noise
from pixel to pixel ("grain") and of the noise that a star of this width has to stand out from, and a plain blur of A: what a denoiser has to beat. It is the one,
of a ladder of widths up to 2.5 px, whose grain comes nearest the least that a picture leaves. Where even the widest leaves more, the output says so.

    python faint_light.py A_starless.fits+A_stars.fits B.fits enhanced=A_denoised-starless.fits+A_stars.fits --json out.json

A is the picture as the denoiser was given it. That is not always the stack: tianwen's enhance first multiplies a broadband stack's white balance into its
planes, which dims a red star without any denoiser, so its own plates put back together are A. B needs no such care, for each of its planes is brought to the
brightness of A's. A picture may be the sum of several plates (file+file), all on A's grid. A and B need a plate solution each (tianwen stack writes one).
"""
import argparse
import json

import numpy as np
from astropy.io import fits
from astropy.wcs import WCS
from scipy import ndimage as nd
from scipy.signal import oaconvolve
from scipy.spatial import cKDTree

CLASSES = [(3, 4), (4, 6), (6, 9), (9, 14), (14, 25), (25, 60)]   # how far a star stands over B's noise, in sigmas
RING = (4, 7)            # px: the ring a star's light is read against
BORDER = 24              # px: no star is read this close to a place without data
BRIGHT = [(200, 12), (2000, 40)]   # around a star this many sigmas high, no other is read within so many px
BLOCK = 300              # px: the errors come from leaving out one block of this size after the other
BLURS = (.3, .35, .4, .45, .5, .55, .6, .7, .8, 1., 1.25, 1.5, 2., 2.5)
ANYWHERE = 1500000       # places all over the picture that the best guess is learned from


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
    return inside / inside.sum()


def light(plane, width):
    """At every pixel: the light within a round weight of that width (sigma, px), less the mean of the ring. The weights add up to nothing."""
    return (nd.gaussian_filter(plane, width, truncate=4) - oaconvolve(plane.astype(np.float64), ring_kernel(*RING), mode="same")).astype(np.float32)


def noise_of(values):
    """Sigma from the lower side alone, for the stars are all on the upper one."""
    low, middle = np.percentile(values, [15.87, 50])
    return float(middle - low)


def spread(values):
    return float(1.4826 * np.median(np.abs(values - np.median(values))))


def peaks(plane, least, ok):
    return np.argwhere((plane == nd.maximum_filter(plane, 5)) & (plane > least) & ok)


def away_from_bright(stars, height):
    """Which stars are not in the glow of a much brighter one. Height in sigmas."""
    alone = np.ones(len(stars), bool)
    for high, reach in BRIGHT:
        if (height > high).any():
            alone &= (cKDTree(stars[height > high]).query(stars)[0] > reach) | (height > high)
    return alone


def best_guess(shown, there, sigma):
    """What B has on average where A shows so much light, as a function of that light: all of it for a bright star, next to nothing where A shows no more than its
    noise does. No other function of a place's own light in A comes nearer to what is there."""
    steps = sigma * np.r_[np.arange(-3, 8, .25), np.arange(8, 14, .5), np.arange(14, 25), np.arange(25, 61, 5)]
    at = np.digitize(shown, steps)
    many = np.bincount(at) >= 30
    n = np.bincount(at)[many]
    light_in, light_there = np.bincount(at, shown)[many] / n, np.bincount(at, there)[many] / n
    return lambda values: np.interp(values, light_in, light_there)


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


def as_bright_as(a, header_a, ok_a, b, header_b, ok_b):
    """B with each plane as bright as A's, by the stars both show clearly: the two may differ by a white balance, and were not taken through the same air."""
    maps = [light(p.mean(0), 1.2) for p in (a, b)]
    clear_a, clear_b = (peaks(m, 40 * noise_of(m[ok]), ok) for m, ok in zip(maps, (ok_a, ok_b)))
    places = lay_on(clear_a, clear_b, header_a, header_b)[0](clear_a)
    seen = nd.map_coordinates(ok_b.astype(np.float32), places.T, order=0, cval=0) > 0
    clear_a, places = clear_a[seen], places[seen]
    ratios = []
    for plane_a, plane_b in zip(a, b):
        there = nd.map_coordinates(light(plane_b, 1.2), places.T, order=3)
        ratios.append(light(plane_a, 1.2)[clear_a[:, 0], clear_a[:, 1]].sum() / there.sum())
    return b * np.array(ratios, np.float32)[:, None, None]


def kept(after, before, block):
    """The ratio of two sums and its error, by leaving out one block of the sky after the other."""
    _, at = np.unique(block, return_inverse=True)
    without = (after.sum() - np.bincount(at, after)) / (before.sum() - np.bincount(at, before))
    n = len(without)
    return float(after.sum() / before.sum()), float(np.sqrt((n - 1) / n * ((without - without.mean()) ** 2).sum()))


def measure(a, header_a, b, header_b, pictures, seed=1):
    """pictures: name -> planes on A's grid. Everything is read on the mean of the planes, and at a star's own width on each plane too."""
    ok_a, ok_b = has_data(a), has_data(b)
    a = np.nan_to_num(a)
    b = as_bright_as(a, header_a, ok_a, np.nan_to_num(b), header_b, ok_b)
    mean_a, mean_b = a.mean(0), b.mean(0)
    width = star_width(mean_b, ok_b)
    map_a, map_b = light(mean_a, width), light(mean_b, width)
    sigma_a, sigma_b = noise_of(map_a[ok_a]), noise_of(map_b[ok_b])
    clear_a, clear_b = peaks(map_a, 40 * sigma_a, ok_a), peaks(map_b, 40 * sigma_b, ok_b)
    to_a, fits_to = lay_on(clear_b, clear_a, header_b, header_a)
    to_b, _ = lay_on(clear_a, clear_b, header_a, header_b)
    random = np.random.default_rng(seed)

    stars = peaks(map_b, CLASSES[0][0] * sigma_b, ok_b)
    height = map_b[stars[:, 0], stars[:, 1]] / sigma_b
    alone = away_from_bright(stars, height)
    # Places where B shows nothing say what noise is left.
    empty = np.argwhere(ok_b & (nd.maximum_filter(map_b, 9) < 3 * sigma_b))
    empty = empty[random.permutation(len(empty))[:60000]]

    def within(ok, q):
        return nd.map_coordinates(ok.astype(np.float32), q.T, order=0, cval=0) > 0

    def read(plane, q):
        return nd.map_coordinates(plane, q.T, order=1)

    def block_of(q):
        return (q[:, 0] // BLOCK).astype(int) * 1000 + (q[:, 1] // BLOCK).astype(int)

    places, height = to_a(stars[alone]), height[alone]
    seen = within(ok_a, places)
    places, height = places[seen], height[seen]
    empty = to_a(empty)
    empty = empty[within(ok_a, empty)].round()
    block = block_of(places)

    # B's light at places of A, read between its pixels by a curve and not a straight line, which would cut the tops off the stars.
    curve_b = nd.spline_filter(map_b.astype(np.float64))

    def in_b(q):
        return nd.map_coordinates(curve_b, to_b(q).T, order=3, prefilter=False)

    def shown(plane):
        """The stars a picture shows itself, class by class: how many, and how much of their light is real."""
        own = light(plane, width)
        tops = peaks(own, CLASSES[0][0] * sigma_a, ok_a)
        tops = tops[within(ok_b, to_b(tops))]
        lights = own[tops[:, 0], tops[:, 1]]
        far = away_from_bright(tops, lights / sigma_a)
        tops, lights = tops[far], lights[far]
        there, blocks = in_b(tops), block_of(tops)
        picked = [(lights >= low * sigma_a) & (lights < high * sigma_a) for low, high in CLASSES]
        return {"shown": [int(c.sum()) for c in picked], "real": [kept(there[c], lights[c], blocks[c]) if c.sum() >= 50 else None for c in picked]}

    def grain(plane):
        return spread(read(plane - nd.gaussian_filter(plane, 1), empty))

    def noise(plane):
        return float(np.std(np.clip(read(light(plane, width), empty), -4 * sigma_a, 4 * sigma_a)))

    pictures = {name: np.nan_to_num(planes) for name, planes in pictures.items()}
    if pictures:
        least = min(grain(p.mean(0)) for p in pictures.values())
        blurred = {f"blur {s:g} px": np.stack([nd.gaussian_filter(p, s) for p in a]) for s in BLURS}
        name = min(blurred, key=lambda n: abs(grain(blurred[n].mean(0)) - least))
        pictures[name] = blurred[name]
        ran_out = grain(blurred[f"blur {BLURS[-1]:g} px"].mean(0)) > least

    # What could be made of A at best, from places all over it.
    anywhere = np.argwhere(ok_a)
    anywhere = anywhere[random.permutation(len(anywhere))[:ANYWHERE]]
    anywhere = anywhere[within(ok_b, to_b(anywhere))]
    guess = best_guess(map_a[anywhere[:, 0], anywhere[:, 1]], in_b(anywhere), sigma_a)
    own = nd.map_coordinates(map_a.astype(np.float64), places.T, order=3)
    nothing = map_a[empty[:, 0].astype(int), empty[:, 1].astype(int)]

    # A star's middle, its whole width, and its light well beyond that; then its own width in each colour.
    ways = {"core": (.5, None), "star": (width, None), "wide": (2.2, None)}
    if a.shape[0] == 3:
        ways |= {colour: (width, i) for i, colour in enumerate(("red", "green", "blue"))}

    def lights(planes):
        return {way: read(light(planes.mean(0) if plane is None else planes[plane], w), places) for way, (w, plane) in ways.items()}

    before, grain_a, noise_a = lights(a), grain(mean_a), noise(mean_a)
    classes = [(height >= low) & (height < high) for low, high in CLASSES]
    result = {"star_width_px": width, "a_lies_on_b_px": fits_to, "stars": [int(c.sum()) for c in classes], "empty_places": len(empty),
              "a_over_its_noise": [float(before["star"][c].mean() / noise_a) if c.any() else None for c in classes],
              "a_as_it_is": shown(mean_a),
              "best_guess": {"noise_left": float(np.std(guess(np.clip(nothing, -4 * sigma_a, 4 * sigma_a)))) / noise_a,
                             "kept": [kept(guess(own[c]), own[c], block[c]) if c.sum() >= 50 else None for c in classes]},
              "pictures": {}}
    for name, planes in pictures.items():
        after = lights(planes)
        result["pictures"][name] = {
            "grain_left": grain(planes.mean(0)) / grain_a, "noise_left": noise(planes.mean(0)) / noise_a,
            "kept": {way: [kept(after[way][c], before[way][c], block[c]) if c.sum() >= 50 else None for c in classes] for way in ways},
            **shown(planes.mean(0))}
    if pictures:
        result["pictures"][name]["widest_blur_leaves_more_grain"] = bool(ran_out)
    return result


def table(result):
    def row(name, cells):
        return f"{name:30s}" + "".join(f"{c:>17s}" for c in cells)

    lines = [f"a star is {result['star_width_px']:.2f} px wide (sigma); A lies on B to {result['a_lies_on_b_px']:.2f} px",
             row("over B's noise", [f"{low}-{high}" for low, high in CLASSES]), row("stars", [str(n) for n in result["stars"]]),
             row("over A's noise, mean", ["-" if v is None else f"{v:.1f}" for v in result["a_over_its_noise"]])]

    def ratios(name, cells):
        return row(name, ["-" if c is None else f"{c[0]:.3f} +- {c[1]:.3f}" for c in cells])

    def own(picture):
        return [row("  stars it shows", [str(n) for n in picture["shown"]]), ratios("  real, of their light", picture["real"])]

    lines += ["A as it is", *own(result["a_as_it_is"]),
              f"the best guess from a star's own light in A: noise left at a star's width {result['best_guess']['noise_left']:.2f}",
              ratios("  kept, star", result["best_guess"]["kept"])]
    for name, picture in result["pictures"].items():
        lines.append(f"{name}: grain left {picture['grain_left']:.2f}, noise left at a star's width {picture['noise_left']:.2f}")
        if picture.get("widest_blur_leaves_more_grain"):
            lines.append("  the widest blur tried, and it still leaves more grain than the least of the pictures")
        lines += [ratios(f"  kept, {way}", cells) for way, cells in picture["kept"].items()] + own(picture)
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
