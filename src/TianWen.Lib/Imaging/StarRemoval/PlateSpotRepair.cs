using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// A starless plate repaired at every star its builder subtracted and every source it left, and nowhere else (#2288): the
/// training truth that keeps the real sky. <see cref="SyntheticBackground"/> keeps a plate only from <see cref="SyntheticBackground.KeepFromFwhm"/> PSF widths up
/// and redraws every finer scale as a texture; on a galaxy's disc that texture does not follow the real structure (M83 at
/// 135 mm: correlation +0.14, and a quarter of the disc's bright pixels below half the plate's light), so the truth turns a
/// real galaxy into camouflage. R2d redrew the fine scales because a plate keeps faint stars its builder missed (R2c: about
/// 29 a 256 px tile; R25's plates still keep 27.9). This repair removes those instead, spot by spot, and keeps every other
/// pixel of the plate as it is.
/// </summary>
/// <remarks>
/// <para><b>The spots.</b> A disc round every star the builder subtracted, as wide as its light reaches (<see cref="ReachPx"/>:
/// where a tenth of its profile, the share a subtraction commonly misses, falls under half the noise; never under
/// <see cref="SpotRadiusFwhm"/> PSF widths nor over <see cref="MaxRadiusFwhm"/>), at least <see cref="SaturatedRadiusScale"/>
/// times the least for a saturated star; and round every point source the plate still holds (<see cref="PlateSources"/>, the eval's
/// own finder, at <see cref="PlateSources.DefaultThresholdSigma"/>, or lower: an export that draws faint stars from a
/// floor under it (<see cref="LuminosityFunction"/>) clears the plate's own down to that floor, so no real star between
/// the floor and the threshold stays in the truth beside a drawn one of its brightness that is taken).</para>
/// <para><b>Never inside a catalogued galaxy; a knot whole or not at all.</b> A point source on a galaxy's disc is as likely
/// its knot as a star, and a nucleus the builder took for a saturated star is the galaxy's (#2868): a spot whose centre lies
/// inside a catalogued galaxy's ellipse is left as the plate has it, and no pixel inside one is filled for a neighbour's spot
/// either. A galaxy whose ellipse covers more than half the frame (<see cref="MaxProtectingFrameShare"/>) protects nothing
/// (<see cref="Protecting"/>): the frame lies inside it, its points are its resolved stars, and the whole frame is repaired
/// as field (the Large Magellanic Cloud, ESO 56-115, and the Small Magellanic Cloud, NGC 292). A knot the builder kept (wider than a star) that the plate's own finder still sees is a star left as the eval
/// counts it, and is filled whole, out to twice its width (<see cref="KnotRadiusPx"/>); one the finder does not see is the
/// plate's structure, to its own width, and no neighbour's spot fills part of it: one that did left a bright side beside a
/// filled one (Cen A 2023-04-02, 2026-12-20). A knot that the star catalogue has no star for (<see cref="IsNoStar"/>) stays whether the
/// finder sees it or not, as far as its light reaches: a small galaxy or a knot of nebula, which the builder kept because it is no star
/// (#2933). Past its own width it gives way to a neighbouring subtracted star's core (<see cref="CoreRadiusFwhm"/> round its centre):
/// what the builder dug or left there is filled, where the source's reach alone would have kept that hole or leftover in the truth.</para>
/// <para><b>The fill.</b> Each spot pixel takes the plate's own light round it: a normalised convolution over the pixels
/// that are neither spots nor a source's core (a first pass finds the kept sources, <see cref="GrainSourceSigma"/>, so a
/// kept knot on a spot's edge does not glow into the fill), at <see cref="EstimateSigmaPx"/>, where at least
/// <see cref="HarmonicWeight"/> of its weight is clean;
/// deeper inside a spot, the smoothest surface through that edge (a harmonic fill: each pixel the mean of its four
/// neighbours), so the level continues the spot's own edge. A wider average does not: on the Lagoon's bright core it took in
/// the darker sky round the core and filled two saturated stars' spots as dark blobs; and the edge carried inward layer by
/// layer alone left each spot a flat facet of its edge's level, which joined spots showed as stained glass (2026-12-20). On
/// the level goes the plate's own grain, borrowed from plain sky nearby: one offset per spot, so the
/// grain keeps the master's spatial correlation (a drizzled stack's is not white), and never more than
/// <see cref="MaxGrainSigma"/> pixel sigmas, so a source that lands in a dig the builder did not flag prints no hole. Plain
/// sky is a clean pixel with no source near it (<see cref="GrainSourceSigma"/>, <see cref="GrainGuardPx"/>): grain borrowed
/// from beside a kept knot or a small galaxy's core was that source high-passed, a bright side and a dark side, and printed
/// pairs of them into the fills on Cen A 2023-04-02 (2026-12-20). A source is judged against the grain where it stands
/// (<see cref="LocalGrainSigmaPx"/>), a bright nebula's shot noise as much as the sky's: against the sky's alone the Lagoon's
/// core was all source and its fills flat discs. A pixel no plain-sky offset serves takes white noise at the grain there.</para>
/// </remarks>
public static class PlateSpotRepair
{
    /// <summary>A spot's radius, in PSF widths (FWHM): about all of a faint star's light.</summary>
    public const double SpotRadiusFwhm = 2.0;

    /// <summary>A subtracted star's core, in PSF widths round its centre: filled even where a source that is no star reaches over it
    /// with its light, though never inside that source's own width.</summary>
    public const double CoreRadiusFwhm = 1.0;

    /// <summary>How much wider a saturated star's spot is than a plain one's, at least.</summary>
    public const double SaturatedRadiusScale = 2.5;

    /// <summary>The widest spot, in PSF widths: the brightest stars' fitted peaks are extrapolated, and a wider spot would
    /// take the nebula round them.</summary>
    public const double MaxRadiusFwhm = 8.0;

    /// <summary>The share of a star's light a subtraction commonly misses: its spot reaches as far as this share of its
    /// profile stands above <see cref="ReachSigma"/>.</summary>
    public const double ResidualShare = 0.1;

    /// <summary>What a missed share must fall under to leave no residue, in the sky's noise at the star.</summary>
    public const double ReachSigma = 0.5;

    /// <summary>The Moffat beta the reach is taken with: about the field's (2.5 to 3.5 on the masters measured).</summary>
    public const double ReachBeta = 3.0;

    /// <summary>A hole or light left over a star's core this many sigma over root n (<see cref="FittedStar.HoleDepth"/>,
    /// <see cref="FittedStar.CoreBias"/>) makes it a spot: the builder's own line for a hole.</summary>
    public const float TroubleSigma = 3f;

    /// <summary>The light round a spot, the normalised convolution's Gaussian sigma in pixels.</summary>
    public const float EstimateSigmaPx = 2f;

    /// <summary>The least share of clean weight the estimate takes a pixel's light from.</summary>
    public const float MinWeight = 0.1f;

    /// <summary>A spot pixel with less clean weight than this near it is filled by the harmonic fill, not the estimate.</summary>
    public const float HarmonicWeight = 0.5f;

    /// <summary>The over-relaxation of the harmonic fill's sweeps.</summary>
    public const double Relaxation = 1.9;

    /// <summary>The most sweeps the harmonic fill takes; it stops sooner once no pixel moves more than
    /// <see cref="SweepTolerance"/> of the channel's pixel sigma.</summary>
    public const int MaxSweeps = 400;

    /// <summary>The largest change in a sweep, in the channel's pixel sigmas, at which the harmonic fill has converged.</summary>
    public const double SweepTolerance = 0.01;

    /// <summary>The Gaussian sigma, in pixels, of the weights a layer's pixel takes its filled neighbours' light with (the
    /// neighbours within <see cref="LayerReachPx"/>).</summary>
    public const double LayerSigmaPx = 1.5;

    /// <summary>How far a layer's pixel looks for filled neighbours, in pixels each way.</summary>
    public const int LayerReachPx = 2;

    /// <summary>The largest borrowed grain, in the channel's pixel sigmas.</summary>
    public const double MaxGrainSigma = 6.0;

    /// <summary>The directions a spot's grain is borrowed from, tried in turn.</summary>
    public const int Directions = 16;

    /// <summary>A clean pixel whose fine detail (the plate less its light near it) passes this many of the spread there
    /// (the grain and the light's fine texture, <see cref="LocalGrainSigmaPx"/>), in any channel, holds a source, not grain: real grain passes 4 sigmas at about 6 in
    /// 100,000 pixels.</summary>
    public const double GrainSourceSigma = 4.0;

    /// <summary>The reach, in pixels (a Gaussian's sigma), of the grain measured round each pixel: the mean absolute departure
    /// from its four neighbours over the clean pixels near it, as a sigma, and never under the channel's sky sigma. A bright nebula's grain is
    /// its shot noise, several times the sky's: measured against the sky's alone, nearly every pixel of the Lagoon's core
    /// passed for a source, and its fills took their level from far off and white grain at the sky's sigma, flat beige discs
    /// (152,000 white-grain pixels in one master, #2288, 2026-12-20). Where too little is clean this near, it is measured at
    /// four times the reach.</summary>
    public const double LocalGrainSigmaPx = 6.0;

    /// <summary>The side, in pixels, of the window whose median departure from the light fitted near it is the spread a
    /// source must stand out of (<see cref="SpreadNear"/>): wide enough that a bright star's leftover ring is a small share
    /// of it, so a median does not take it for spread, while a nebula's texture, which fills it, is.</summary>
    public const int SpreadWindowPx = 48;

    /// <summary>The step, in pixels, of the blocks the spread is measured round and read between.</summary>
    public const int SpreadBlockPx = 16;

    /// <summary>The largest share of the frame a catalogued galaxy's ellipse may cover and still protect what lies inside it
    /// (<see cref="Protecting"/>): a small galaxy's core is kept whole, a galaxy the frame lies inside is repaired as field.</summary>
    public const double MaxProtectingFrameShare = 0.5;

    /// <summary>The reach, in pixels (a Gaussian's sigma), of the light whose curvature a fill carries in from round its spot.
    /// The smoothest surface through a spot's edge cannot rise to a dome's top: on a bright nebula every fill sat 0.8 to 1.5
    /// of the nebula's own grain below it, a dark disc under each star (#2288, 2026-12-20), what a model learns as a dig.
    /// The curvature (the Laplacian of the light near the spot, over the clean pixels at this reach) is carried into the spot
    /// as the level is, and the fill is solved with it, so a dome's fill rises with the dome and flat sky's gains nothing.</summary>
    public const float CurvatureSigmaPx = 4f;

    /// <summary>The share of its Gaussian weight a pixel's light must have kept round it for its curvature to be read there:
    /// beside a hole a fit's curvature is the hole's, so the curvature is measured off the holes and carried in.</summary>
    public const float CurvatureWeight = 0.9f;

    /// <summary>How far round such a pixel no grain is borrowed, in pixels each way: twice <see cref="EstimateSigmaPx"/>, so a
    /// source's dark skirt (its light near it raised by the source) is left out with its core.</summary>
    public const int GrainGuardPx = 4;

    /// <summary>What one plate's repair did.</summary>
    /// <param name="Plate">The repaired plate (the caller owns it).</param>
    /// <param name="Flagged">The builder's stars (every one it subtracted, and any other it left trouble at) whose spots were
    /// filled.</param>
    /// <param name="FlaggedProtected">The builder's stars of that kind left alone inside a catalogued galaxy.</param>
    /// <param name="Leftovers">The plate's own point sources whose spots were filled.</param>
    /// <param name="LeftoversProtected">The plate's own point sources left alone inside a catalogued galaxy.</param>
    /// <param name="NoStars">The plate's own point sources left alone because the star catalogue has no star there (<see cref="IsNoStar"/>).</param>
    /// <param name="Spots">The connected spots filled.</param>
    /// <param name="SpotPixels">The pixels filled.</param>
    /// <param name="SpotShare">The share of the frame's pixels filled.</param>
    /// <param name="WhitePixels">The filled pixels no clean offset served, which took white noise.</param>
    /// <param name="Unfilled">The spot pixels with no clean light near enough even at the widest sigma, left as they were.</param>
    /// <param name="Filled">Which pixels were filled, row by row (<see cref="FilledShare"/> reads it).</param>
    /// <param name="Width">The frame's width, for <see cref="Filled"/>.</param>
    public sealed record Outcome(Image Plate, int Flagged, int FlaggedProtected, int Leftovers, int LeftoversProtected, int NoStars, int Spots,
        long SpotPixels, double SpotShare, long WhitePixels, long Unfilled, bool[] Filled, int Width)
    {
        /// <summary>The share of the square cell at (<paramref name="x0"/>, <paramref name="y0"/>) of side <paramref name="size"/>
        /// that was filled; the part outside the frame counts as not filled.</summary>
        public double FilledShare(int x0, int y0, int size)
        {
            var height = Filled.Length / Width;
            var count = 0L;
            for (var y = Math.Max(0, y0); y < Math.Min(height, y0 + size); y++)
            {
                var row = y * Width;
                for (var x = Math.Max(0, x0); x < Math.Min(Width, x0 + size); x++)
                {
                    if (Filled[row + x])
                    {
                        count++;
                    }
                }
            }
            return size > 0 ? (double)count / ((long)size * size) : 0;
        }
    }

    /// <summary>
    /// How far a subtracted star's spot reaches, in pixels: where <see cref="ResidualShare"/> of its Moffat profile (peak
    /// <see cref="FittedStar.Amplitude"/>, width the field's <paramref name="fwhm"/> times its own
    /// <see cref="FittedStar.WidthScale"/>, beta <see cref="ReachBeta"/>) falls to <see cref="ReachSigma"/> of
    /// <see cref="FittedStar.LocalSigma"/>; never under <see cref="SpotRadiusFwhm"/> PSF widths (times
    /// <see cref="SaturatedRadiusScale"/> for a saturated star) nor over <see cref="MaxRadiusFwhm"/>.
    /// </summary>
    public static double ReachPx(in FittedStar star, double fwhm)
    {
        var scale = float.IsFinite(star.WidthScale) && star.WidthScale > 0 ? Math.Clamp(star.WidthScale, 0.5, 3.0) : 1.0;
        var width = fwhm * scale;
        var least = SpotRadiusFwhm * width * (star.Saturated ? SaturatedRadiusScale : 1.0);
        var most = Math.Max(least, MaxRadiusFwhm * width);
        if (!(star.LocalSigma > 0) || !float.IsFinite(star.Amplitude) || star.Amplitude <= 0)
        {
            return least;
        }
        var alpha = width / (2 * Math.Sqrt(Math.Pow(2, 1 / ReachBeta) - 1));
        var over = ResidualShare * star.Amplitude / (ReachSigma * star.LocalSigma);
        var reach = over > 1 ? alpha * Math.Sqrt(Math.Pow(over, 1 / ReachBeta) - 1) : 0;
        return Math.Clamp(reach, least, most);
    }

    /// <summary>Whether the builder left trouble at <paramref name="star"/>: inpainted, saturated, a hole under its core or light
    /// left over it.</summary>
    public static bool IsTrouble(in FittedStar star)
        => star.Inpainted || star.Saturated || star.HoleDepth < -TroubleSigma || Math.Abs(star.CoreBias) > TroubleSigma;

    /// <summary>Whether the builder kept <paramref name="star"/> for what it is: the star catalogue goes deeper than it is bright and has no star
    /// there, so it is a small galaxy or a knot of nebula, however much it looks like a star (<see cref="CatalogueWord.NoStar"/>).</summary>
    public static bool IsNoStar(in FittedStar star) => star is { Outcome: StarFitOutcome.Knot, Catalogue: CatalogueWord.NoStar };

    /// <summary>How far round such a source (<see cref="IsNoStar"/>) the plate is kept as it is, in pixels: as far as its light reaches, by the rule for a
    /// star's (<see cref="ReachPx"/>), and never under its own width.</summary>
    public static double KeptRadiusPx(in FittedStar knot, double fwhm) => Math.Max(KnotRadiusPx(knot, fwhm), ReachPx(knot, fwhm));

    /// <summary>
    /// Repairs <paramref name="plate"/> (any scale; the fill is linear in it) at the spots its builder's list
    /// <paramref name="builderStars"/> and its own point sources give, outside <paramref name="galaxies"/>.
    /// </summary>
    /// <param name="plate">The starless plate.</param>
    /// <param name="absent">The frame's absent pixels (a canvas ring), never a spot and never a source of grain.</param>
    /// <param name="fwhm">The frame's PSF width in pixels.</param>
    /// <param name="builderStars">The builder's list (<see cref="StarlessCatalogue"/>).</param>
    /// <param name="galaxies">The catalogued galaxies on the frame (<see cref="CatalogueScene.Galaxies"/>); empty for none.</param>
    /// <param name="seed">Where each spot's search for clean grain starts.</param>
    /// <param name="sourceSigma">The significance the plate's own point sources are found at, in the finder's noise.</param>
    public static Outcome Repair(Image plate, BitMatrix? absent, double fwhm, IReadOnlyList<FittedStar> builderStars,
        IReadOnlyList<GalaxyNuclei.Ellipse> galaxies, int seed, float sourceSigma = PlateSources.DefaultThresholdSigma)
    {
        ArgumentNullException.ThrowIfNull(plate);
        ArgumentNullException.ThrowIfNull(builderStars);
        ArgumentNullException.ThrowIfNull(galaxies);
        var w = plate.Width;
        var h = plate.Height;
        var n = w * h;
        galaxies = Protecting(galaxies, w, h);
        var channels = plate.ChannelCount;

        // Clean: in the frame, not absent, finite in every channel. A spot is never on an unclean pixel.
        var clean = new bool[n];
        Array.Fill(clean, true);
        if (absent is { } ring)
        {
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    clean[(y * w) + x] = !ring[y, x];
                }
            }
        }
        for (var c = 0; c < channels; c++)
        {
            var p = plate.GetChannelSpan(c);
            for (var i = 0; i < n; i++)
            {
                clean[i] &= float.IsFinite(p[i]);
            }
        }

        // A knot the builder kept (a source wider than a star): one the plate's own finder sees is filled whole, as the eval
        // counts it a star left; one it does not see is the plate's structure, never part of a neighbour's spot, which would
        // fill part of it and leave the rest, a bright side and a filled side. No pixel of a catalogued galaxy is a spot either.
        // One that the star catalogue has no star for is the plate's structure though the finder sees it (#2933).
        var knots = new List<(double X, double Y, double Radius, double Kept, bool IsNoStar)>();
        foreach (var star in builderStars)
        {
            if (star.Outcome == StarFitOutcome.Knot)
            {
                var own = KnotRadiusPx(star, fwhm);
                var isNoStar = IsNoStar(star);
                knots.Add((star.X, star.Y, own, isNoStar ? KeptRadiusPx(star, fwhm) : own, isNoStar));
            }
        }

        var seen = new bool[knots.Count];
        var spot = new bool[n];
        var cores = new bool[n];
        var radius = SpotRadiusFwhm * fwhm;
        var (flagged, flaggedProtected) = (0, 0);
        foreach (var star in builderStars)
        {
            // Every star the builder subtracted (a subtraction misses some of every star's light), and any other it left
            // trouble at; a knot, a too-narrow source or a failed fit is the plate's structure and stays.
            var trouble = IsTrouble(star);
            if ((star.Outcome != StarFitOutcome.Subtracted && !trouble) || IsNoStar(star))
            {
                continue;
            }
            if (InsideAny(galaxies, star.X, star.Y))
            {
                flaggedProtected++;
                continue;
            }
            flagged++;
            Disc(spot, clean, w, h, star.X, star.Y, ReachPx(star, fwhm));
            Disc(cores, clean, w, h, star.X, star.Y, CoreRadiusFwhm * fwhm);
        }
        var (leftovers, leftoversProtected, noStars) = (0, 0, 0);
        foreach (var (x, y, _) in PlateSources.Find(GalaxyNuclei.Luminance(plate), w, h, absent, fwhm, sourceSigma))
        {
            if (InsideAny(galaxies, x, y))
            {
                leftoversProtected++;
                continue;
            }
            var reach = radius;
            var onNoStar = false;
            for (var k = 0; k < knots.Count; k++)
            {
                var (kx, ky, kr, _, isNoStar) = knots[k];
                if (((x - kx) * (x - kx)) + ((y - ky) * (y - ky)) <= kr * kr)
                {
                    seen[k] = true;
                    onNoStar |= isNoStar;
                    reach = Math.Max(reach, SpotRadiusFwhm * kr);
                }
            }
            if (onNoStar)
            {
                noStars++;
                continue;
            }
            leftovers++;
            Disc(spot, clean, w, h, x, y, reach);
        }

        Protect(spot, cores, w, h, galaxies, [.. knots.Where((knot, k) => knot.IsNoStar || !seen[k]).Select(static knot => (knot.X, knot.Y, knot.Radius, knot.Kept))]);

        // The clean, non-spot pixels. A first estimate of each channel's light near each pixel over them finds the sources they
        // still hold (a kept knot, a small galaxy's core, a star under the finder's line): a pixel whose fine detail passes
        // GrainSourceSigma. Those are left out of the second, which every fill takes its level and its grain from: a source on
        // a spot's edge would have raised the level round it and printed itself into the grain.
        var keep = new float[n];
        for (var i = 0; i < n; i++)
        {
            keep[i] = clean[i] && !spot[i] ? 1f : 0f;
        }
        var sigmas = new double[channels];
        for (var c = 0; c < channels; c++)
        {
            sigmas[c] = GalaxyNuclei.PixelSigma(plate.GetChannelSpan(c), w, h);
        }
        var (_, first) = LightNear(plate, keep, w, h);
        var grains = GrainNear(plate, keep, first, sigmas, w, h);
        var loud = Loud(plate, keep, first, SpreadNear(plate, keep, first, grains, w, h));
        var sourceCore = Dilate(loud, w, h, 1);
        var sourceNear = Dilate(loud, w, h, GrainGuardPx);
        for (var i = 0; i < n; i++)
        {
            if (sourceCore[i])
            {
                keep[i] = 0f;
            }
        }
        var (weight, fines) = LightNear(plate, keep, w, h);
        var (broadWeight, broad) = LightNear(plate, keep, w, h, CurvatureSigmaPx);
        var grainSource = new bool[n];
        for (var i = 0; i < n; i++)
        {
            var finite = keep[i] > 0f && !sourceNear[i];
            for (var c = 0; finite && c < channels; c++)
            {
                finite = float.IsFinite(fines[c][i]);
            }
            grainSource[i] = finite;
        }

        var (spots, offsets) = SpotsAndTheirGrain(spot, grainSource, w, h, fwhm, seed);
        var random = new Random(seed ^ 0x3c6ef372);
        var planes = new float[channels][,];
        var (spotPixels, whitePixels, unfilled) = (0L, 0L, 0L);
        var filledMask = new bool[n];
        for (var c = 0; c < channels; c++)
        {
            var p = plate.GetChannelSpan(c).ToArray();
            var fine = fines[c];
            var pixelSigma = sigmas[c];
            var grainHere = grains[c];
            var level = FillInward(fine, spot, clean, weight, w, h, pixelSigma);
            var curved = CurvatureIn(broad[c], broadWeight, spot, clean, w, h, pixelSigma);
            for (var i = 0; i < n; i++)
            {
                if (spot[i] && float.IsFinite(level[i]) && float.IsFinite(curved[i]))
                {
                    level[i] += curved[i];
                }
            }

            var outPlane = new float[h, w];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    outPlane[y, x] = p[(y * w) + x];
                }
            }
            for (var s = 0; s < spots.Count; s++)
            {
                foreach (var i in spots[s])
                {
                    if (!float.IsFinite(level[i]))
                    {
                        if (c == 0)
                        {
                            unfilled++;
                        }
                        continue;
                    }
                    var (x, y) = (i % w, i / w);
                    var grain = float.NaN;
                    foreach (var (dx, dy) in offsets[s])
                    {
                        var (sx, sy) = (x + dx, y + dy);
                        if (sx < 0 || sy < 0 || sx >= w || sy >= h)
                        {
                            continue;
                        }
                        var j = (sy * w) + sx;
                        if (grainSource[j])
                        {
                            // The grain where it is taken, brought to the grain where it goes: a stack's thinly covered edge
                            // is noisier than its middle, and a fill must not carry that in (M83 2023-05-15: a spot took
                            // grain 88 px off, where 7 frames covered the stack against 21, and was 1.7 times the sky).
                            var maxGrain = (float)(MaxGrainSigma * grainHere[i]);
                            var toHere = grainHere[j] > 0f ? grainHere[i] / grainHere[j] : 1f;
                            grain = Math.Clamp((p[j] - fine[j]) * toHere, -maxGrain, maxGrain);
                            break;
                        }
                    }
                    if (!float.IsFinite(grain))
                    {
                        grain = (float)(grainHere[i] * Gaussian(random));
                        if (c == 0)
                        {
                            whitePixels++;
                        }
                    }
                    outPlane[y, x] = level[i] + grain;
                    if (c == 0)
                    {
                        spotPixels++;
                        filledMask[i] = true;
                    }
                }
            }
            planes[c] = outPlane;
        }

        var max = float.NegativeInfinity;
        var min = float.PositiveInfinity;
        foreach (var plane in planes)
        {
            foreach (var v in plane)
            {
                if (float.IsFinite(v))
                {
                    max = MathF.Max(max, v);
                    min = MathF.Min(min, v);
                }
            }
        }
        var repaired = float.IsFinite(max)
            ? new Image(planes, BitDepth.Float32, max, min, plate.Pedestal, plate.ImageMeta)
            : new Image(planes, BitDepth.Float32, plate.MaxValue, plate.MinValue, plate.Pedestal, plate.ImageMeta);
        return new Outcome(repaired, flagged, flaggedProtected, leftovers, leftoversProtected, noStars, spots.Count, spotPixels,
            (double)spotPixels / n, whitePixels, unfilled, filledMask, w);
    }

    /// <summary>How far round a knot the builder kept nothing is filled, in pixels: its own width (the field's
    /// <paramref name="fwhm"/> times its <see cref="FittedStar.WidthScale"/>, as <see cref="ReachPx"/> reads it), at least one
    /// PSF width.</summary>
    public static double KnotRadiusPx(in FittedStar knot, double fwhm)
    {
        var scale = float.IsFinite(knot.WidthScale) && knot.WidthScale > 0 ? Math.Clamp(knot.WidthScale, 0.5, 3.0) : 1.0;
        return fwhm * Math.Max(1.0, scale);
    }

    /// <summary>
    /// The catalogued galaxies that protect what lies inside them: those whose ellipse is no larger than
    /// <see cref="MaxProtectingFrameShare"/> of the frame. A galaxy the frame lies inside is the field itself, its points
    /// are its resolved stars, and protecting them left a whole frame unrepaired: the Large Magellanic Cloud's ellipse
    /// (ESO 56-115, 3,239 by 2,757 px on a 135 mm frame) kept every subtracted star and leftover of its frame, and the
    /// screen flagged 37 of its 40 cells (2026-12-21).
    /// </summary>
    public static IReadOnlyList<GalaxyNuclei.Ellipse> Protecting(IReadOnlyList<GalaxyNuclei.Ellipse> galaxies, int w, int h)
        => [.. galaxies.Where(galaxy => Math.PI * galaxy.SemiMajorPx * galaxy.SemiMinorPx <= MaxProtectingFrameShare * w * h)];

    // No pixel of a catalogued galaxy, and none within what a protected knot keeps, is a spot; past the knot's own width a
    // subtracted star's core (cores) stays one.
    private static void Protect(bool[] spot, bool[] cores, int w, int h, IReadOnlyList<GalaxyNuclei.Ellipse> galaxies,
        List<(double X, double Y, double Own, double Kept)> knots)
    {
        foreach (var galaxy in galaxies)
        {
            var reach = Math.Max(galaxy.SemiMajorPx, galaxy.SemiMinorPx);
            for (var y = Math.Max(0, (int)Math.Floor(galaxy.Y - reach)); y <= Math.Min(h - 1, (int)Math.Ceiling(galaxy.Y + reach)); y++)
            {
                for (var x = Math.Max(0, (int)Math.Floor(galaxy.X - reach)); x <= Math.Min(w - 1, (int)Math.Ceiling(galaxy.X + reach)); x++)
                {
                    if (GalaxyNuclei.Inside(galaxy, x, y))
                    {
                        spot[(y * w) + x] = false;
                    }
                }
            }
        }
        foreach (var (kx, ky, own, r) in knots)
        {
            for (var y = Math.Max(0, (int)Math.Floor(ky - r)); y <= Math.Min(h - 1, (int)Math.Ceiling(ky + r)); y++)
            {
                for (var x = Math.Max(0, (int)Math.Floor(kx - r)); x <= Math.Min(w - 1, (int)Math.Ceiling(kx + r)); x++)
                {
                    var d2 = ((x - kx) * (x - kx)) + ((y - ky) * (y - ky));
                    if (d2 <= r * r && (d2 <= own * own || !cores[(y * w) + x]))
                    {
                        spot[(y * w) + x] = false;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Each channel's light near each pixel, over the pixels <paramref name="keep"/> holds alone, and the weight kept (the
    /// Gaussian share at <paramref name="sigmaPx"/>; the light is NaN under <see cref="MinWeight"/>). The light is a local
    /// plane fitted to the kept pixels round the pixel (a level and a slope, Gaussian weights at <paramref name="sigmaPx"/>),
    /// read at the pixel: exact on a slope however one-sided the kept pixels are. A plain weighted mean was not: beside a spot
    /// it saw one side only and read the slope's lower or upper light, so every fill on a gradient was tilted the wrong way,
    /// a nebula's slope at 6.7 noise sigmas a pixel by 13 sigmas at the spot's edge, a dark side and a bright rim (the
    /// Lagoon's dark ovals, #2288, 2026-12-20). Where the kept pixels do not pin a slope (a line of them, or too few) it is
    /// the weighted mean.
    /// </summary>
    private static (float[] Weight, float[][] Fines) LightNear(Image plate, float[] keep, int w, int h, float sigmaPx = EstimateSigmaPx)
    {
        var n = w * h;
        var radius = (int)Math.Ceiling(3 * sigmaPx);
        var (g, dg, ddg) = (new double[(2 * radius) + 1], new double[(2 * radius) + 1], new double[(2 * radius) + 1]);
        for (var d = -radius; d <= radius; d++)
        {
            g[d + radius] = Math.Exp(-(d * d) / (2.0 * sigmaPx * sigmaPx));
            dg[d + radius] = d * g[d + radius];
            ddg[d + radius] = d * d * g[d + radius];
        }
        var k = Array.ConvertAll(keep, static v => (double)v);
        var m0 = Correlate(k, w, h, g, g, radius);
        var mx = Correlate(k, w, h, dg, g, radius);
        var my = Correlate(k, w, h, g, dg, radius);
        var mxx = Correlate(k, w, h, ddg, g, radius);
        var mxy = Correlate(k, w, h, dg, dg, radius);
        var myy = Correlate(k, w, h, g, ddg, radius);
        var total = 0.0;
        foreach (var v in g)
        {
            total += v;
        }
        total *= total;
        var weight = new float[n];
        for (var i = 0; i < n; i++)
        {
            weight[i] = (float)(m0[i] / total);
        }
        var fines = new float[plate.ChannelCount][];
        for (var c = 0; c < fines.Length; c++)
        {
            var p = plate.GetChannelSpan(c);
            var kp = new double[n];
            for (var i = 0; i < n; i++)
            {
                kp[i] = keep[i] > 0f ? p[i] : 0.0;
            }
            var v0 = Correlate(kp, w, h, g, g, radius);
            var vx = Correlate(kp, w, h, dg, g, radius);
            var vy = Correlate(kp, w, h, g, dg, radius);
            var fine = new float[n];
            for (var i = 0; i < n; i++)
            {
                if (weight[i] < MinWeight)
                {
                    fine[i] = float.NaN;
                    continue;
                }
                // The plane a + b dx + c dy through the kept pixels, by weighted least squares: a is the light at the pixel.
                var (a00, a01, a02, a11, a12, a22) = (m0[i], mx[i], my[i], mxx[i], mxy[i], myy[i]);
                var c00 = (a11 * a22) - (a12 * a12);
                var c01 = (a02 * a12) - (a01 * a22);
                var c02 = (a01 * a12) - (a02 * a11);
                var det = (a00 * c00) + (a01 * c01) + (a02 * c02);
                fine[i] = det > 1e-6 * a00 * a11 * a22 && a11 > 0 && a22 > 0
                    ? (float)(((c00 * v0[i]) + (c01 * vx[i]) + (c02 * vy[i])) / det)
                    : (float)(v0[i] / a00);
            }
            fines[c] = fine;
        }
        return (weight, fines);
    }

    // A separable correlation: out[y, x] = sum over (dx, dy) of kernelX[dx] kernelY[dy] in[y + dy, x + dx], nought past the frame
    // (the kept weight is correlated the same way, so a frame's edge is missing light, not dark light). Rows run in parallel.
    private static double[] Correlate(double[] input, int w, int h, double[] kernelX, double[] kernelY, int radius)
    {
        var rows = new double[input.Length];
        ParallelFor.Run(h, y =>
        {
            var row = y * w;
            for (var x = 0; x < w; x++)
            {
                var sum = 0.0;
                var from = Math.Max(-radius, -x);
                var to = Math.Min(radius, w - 1 - x);
                for (var d = from; d <= to; d++)
                {
                    sum += kernelX[d + radius] * input[row + x + d];
                }
                rows[row + x] = sum;
            }
        });
        var output = new double[input.Length];
        ParallelFor.Run(h, y =>
        {
            var from = Math.Max(-radius, -y);
            var to = Math.Min(radius, h - 1 - y);
            for (var x = 0; x < w; x++)
            {
                var sum = 0.0;
                for (var d = from; d <= to; d++)
                {
                    sum += kernelY[d + radius] * rows[((y + d) * w) + x];
                }
                output[(y * w) + x] = sum;
            }
        });
        return output;
    }

    /// <summary>
    /// Each channel's spread round each pixel, what a source must stand out of: the median absolute departure of the kept
    /// pixels from the light fitted near them, over a window <see cref="SpreadWindowPx"/> on a side round each block of
    /// <see cref="SpreadBlockPx"/> (read between blocks bilinearly), as a Gaussian's sigma, never under the grain there
    /// (<paramref name="grains"/>). It holds the light's fine texture as well as its grain, which is what it is for: on a bright
    /// nebula, judged against the grain alone, its texture passed for sources nearly everywhere, no clean pixel was left near
    /// a spot to take its level or its grain from, and the fills came out flat discs (the Lagoon 2025-05-25, 2026-12-20).
    /// A median over a wide window, because a mean is raised by the very sources it is to judge: a cluster of faint stars or
    /// a bright star's leftovers would lift the spread round them until none of them stood out. Texture fills the window;
    /// sources are a small share of it.
    /// </summary>
    private static float[][] SpreadNear(Image plate, float[] keep, float[][] fines, float[][] grains, int w, int h)
    {
        var n = keep.Length;
        var (bw, bh) = (((w - 1) / SpreadBlockPx) + 1, ((h - 1) / SpreadBlockPx) + 1);
        var half = SpreadWindowPx / 2;
        var spreads = new float[fines.Length][];
        for (var c = 0; c < fines.Length; c++)
        {
            var p = plate.GetChannelArray(c);
            var fine = fines[c];
            var grid = new float[bw * bh];
            ParallelFor.Run(bh, by =>
            {
                var buffer = new float[SpreadWindowPx * SpreadWindowPx];
                for (var bx = 0; bx < bw; bx++)
                {
                    var (cx, cy) = ((bx * SpreadBlockPx) + (SpreadBlockPx / 2), (by * SpreadBlockPx) + (SpreadBlockPx / 2));
                    var count = 0;
                    for (var y = Math.Max(0, cy - half); y < Math.Min(h, cy + half); y++)
                    {
                        for (var x = Math.Max(0, cx - half); x < Math.Min(w, cx + half); x++)
                        {
                            var i = (y * w) + x;
                            if (keep[i] > 0f && float.IsFinite(fine[i]) && float.IsFinite(p[y, x]))
                            {
                                buffer[count++] = Math.Abs(p[y, x] - fine[i]);
                            }
                        }
                    }
                    grid[(by * bw) + bx] = count >= buffer.Length / 8
                        ? 1.4826f * StatisticsHelper.NthSmallest(buffer.AsSpan(0, count), count / 2)
                        : float.NaN;
                }
            });
            FillUnmeasured(grid, bw, bh);
            var grain = grains[c];
            var spread = new float[n];
            for (var y = 0; y < h; y++)
            {
                var gy = Math.Clamp((y - (SpreadBlockPx / 2f)) / SpreadBlockPx, 0f, bh - 1f);
                var (y0, fy) = ((int)gy, gy - (int)gy);
                var y1 = Math.Min(y0 + 1, bh - 1);
                for (var x = 0; x < w; x++)
                {
                    var gx = Math.Clamp((x - (SpreadBlockPx / 2f)) / SpreadBlockPx, 0f, bw - 1f);
                    var (x0, fx) = ((int)gx, gx - (int)gx);
                    var x1 = Math.Min(x0 + 1, bw - 1);
                    var top = grid[(y0 * bw) + x0] + (fx * (grid[(y0 * bw) + x1] - grid[(y0 * bw) + x0]));
                    var bottom = grid[(y1 * bw) + x0] + (fx * (grid[(y1 * bw) + x1] - grid[(y1 * bw) + x0]));
                    var i = (y * w) + x;
                    var read = top + (fy * (bottom - top));
                    spread[i] = float.IsFinite(read) ? Math.Max(grain[i], read) : grain[i];
                }
            }
            spreads[c] = spread;
        }
        return spreads;
    }

    // A block too few of whose window's pixels were kept takes the mean of its measured neighbours, ring by ring; past
    // that, the median of the measured blocks. NaN stays only where nothing was measured.
    private static void FillUnmeasured(float[] grid, int bw, int bh)
    {
        for (var pass = 0; pass < 16 && Array.Exists(grid, static v => float.IsNaN(v)); pass++)
        {
            float[] next = [.. grid];
            for (var by = 0; by < bh; by++)
            {
                for (var bx = 0; bx < bw; bx++)
                {
                    if (!float.IsNaN(grid[(by * bw) + bx]))
                    {
                        continue;
                    }
                    var (sum, count) = (0f, 0);
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            var (x, y) = (bx + dx, by + dy);
                            if (x >= 0 && y >= 0 && x < bw && y < bh && float.IsFinite(grid[(y * bw) + x]))
                            {
                                (sum, count) = (sum + grid[(y * bw) + x], count + 1);
                            }
                        }
                    }
                    if (count > 0)
                    {
                        next[(by * bw) + bx] = sum / count;
                    }
                }
            }
            Array.Copy(next, grid, grid.Length);
        }
        var measured = Array.FindAll(grid, float.IsFinite);
        if (measured.Length > 0)
        {
            var median = StatisticsHelper.NthSmallest(measured.AsSpan(), measured.Length / 2);
            for (var i = 0; i < grid.Length; i++)
            {
                if (float.IsNaN(grid[i]))
                {
                    grid[i] = median;
                }
            }
        }
    }

    /// <summary>
    /// Each channel's grain round each pixel (<see cref="LocalGrainSigmaPx"/>), the grain a fill draws and clamps what it
    /// borrows at: the mean absolute departure of a kept pixel from the mean of its four kept neighbours, over the kept pixels
    /// near it, made a sigma. A slope cancels in it and a star's wing beside a spot barely moves it; measured as the spread
    /// about the fitted light, the wing's curve read as grain and a fill printed it, 40 % louder than the sky round it (M83
    /// 2023-05-15, 2026-12-20). A stack's grain is correlated between neighbours (a drizzle's most of all), so a neighbour
    /// departure reads it low (by 1.1 to 1.4 on four sessions' truths); each channel's grain is raised by the plate's own
    /// ratio of the departure from the fitted light to the neighbour departure (<see cref="CorrelationOf"/>). Never under the
    /// channel's sky sigma raised the same way.
    /// </summary>
    private static float[][] GrainNear(Image plate, float[] keep, float[][] fines, double[] sigmas, int w, int h)
    {
        var n = keep.Length;
        var grains = new float[plate.ChannelCount][];
        for (var c = 0; c < grains.Length; c++)
        {
            var p = plate.GetChannelSpan(c);
            var (absolute, counted) = (new float[n], new float[n]);
            for (var y = 1; y < h - 1; y++)
            {
                for (var x = 1; x < w - 1; x++)
                {
                    var i = (y * w) + x;
                    if (keep[i] > 0f && keep[i - 1] > 0f && keep[i + 1] > 0f && keep[i - w] > 0f && keep[i + w] > 0f)
                    {
                        var r = p[i] - ((p[i - 1] + p[i + 1] + p[i - w] + p[i + w]) / 4f);
                        if (float.IsFinite(r))
                        {
                            (absolute[i], counted[i]) = (Math.Abs(r), 1f);
                        }
                    }
                }
            }
            var correlation = CorrelationOf(p, keep, fines[c], w, h);
            grains[c] = LocalMean(absolute, counted, correlation * MathF.Sqrt(MathF.PI / 2f) / MathF.Sqrt(1.25f), (float)(correlation * sigmas[c]), w, h);
        }
        return grains;
    }

    /// <summary>
    /// How much a neighbour departure reads a channel's grain low: the median absolute departure of the kept pixels from the
    /// light fitted near them over that of their four-neighbour departure (made the same sigma), every fourth row, clamped
    /// to 1 to 2. Plain white grain gives about 0.97, so 1.
    /// </summary>
    private static float CorrelationOf(ReadOnlySpan<float> p, float[] keep, float[] fine, int w, int h)
    {
        var (fromFit, fromNeighbours) = (new List<float>(), new List<float>());
        for (var y = 1; y < h - 1; y += 4)
        {
            for (var x = 1; x < w - 1; x++)
            {
                var i = (y * w) + x;
                if (keep[i] > 0f && keep[i - 1] > 0f && keep[i + 1] > 0f && keep[i - w] > 0f && keep[i + w] > 0f && float.IsFinite(fine[i]))
                {
                    var r = p[i] - ((p[i - 1] + p[i + 1] + p[i - w] + p[i + w]) / 4f);
                    if (float.IsFinite(r) && float.IsFinite(p[i]))
                    {
                        fromFit.Add(Math.Abs(p[i] - fine[i]));
                        fromNeighbours.Add(Math.Abs(r));
                    }
                }
            }
        }
        if (fromFit.Count < 100)
        {
            return 1f;
        }
        var fit = StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(fromFit), fromFit.Count / 2);
        var neighbours = StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(fromNeighbours), fromNeighbours.Count / 2) / MathF.Sqrt(1.25f);
        return neighbours > 0f ? Math.Clamp(fit / neighbours, 1f, 2f) : 1f;
    }

    // The Gaussian-weighted mean of the counted values round each pixel (LocalGrainSigmaPx, then four times that where too
    // little is counted), times the scale, never under the floor.
    private static float[] LocalMean(float[] values, float[] counted, float scale, float floor, int w, int h)
    {
        var n = values.Length;
        var near = (Sum: Image.SeparableGaussianBlur(values, w, h, (float)LocalGrainSigmaPx), Weight: Image.SeparableGaussianBlur(counted, w, h, (float)LocalGrainSigmaPx));
        var far = (Sum: Image.SeparableGaussianBlur(values, w, h, (float)(4 * LocalGrainSigmaPx)), Weight: Image.SeparableGaussianBlur(counted, w, h, (float)(4 * LocalGrainSigmaPx)));
        var result = new float[n];
        for (var i = 0; i < n; i++)
        {
            var mean = near.Weight[i] >= MinWeight ? near.Sum[i] / near.Weight[i]
                : far.Weight[i] >= MinWeight ? far.Sum[i] / far.Weight[i] : 0f;
            result[i] = Math.Max(floor, mean * scale);
        }
        return result;
    }

    /// <summary>
    /// The kept pixels that hold a source, not grain: fine detail (the plate less its light near it) past
    /// <see cref="GrainSourceSigma"/> times the spread there (<see cref="SpreadNear"/>) in any channel. A kept source (a knot, a small galaxy's core, a star under
    /// the finder's line) borrowed as grain printed a high-passed copy of itself into the fill, a bright side and a dark side,
    /// and on a spot's edge it raised the level round it (#2288, Cen A 2023-04-02).
    /// </summary>
    private static bool[] Loud(Image plate, float[] keep, float[][] fines, float[][] grains)
    {
        var n = keep.Length;
        var loud = new bool[n];
        for (var c = 0; c < fines.Length; c++)
        {
            var p = plate.GetChannelSpan(c);
            var fine = fines[c];
            var grain = grains[c];
            for (var i = 0; i < n; i++)
            {
                if (keep[i] > 0f && float.IsFinite(fine[i]) && Math.Abs(p[i] - fine[i]) > GrainSourceSigma * grain[i])
                {
                    loud[i] = true;
                }
            }
        }
        return loud;
    }

    // A square dilation of radius r, rows then columns, by running counts.
    private static bool[] Dilate(bool[] mask, int w, int h, int r)
    {
        var rows = new bool[mask.Length];
        for (var y = 0; y < h; y++)
        {
            var row = y * w;
            var count = 0;
            for (var x = 0; x < Math.Min(r, w); x++)
            {
                count += mask[row + x] ? 1 : 0;
            }
            for (var x = 0; x < w; x++)
            {
                if (x + r < w && mask[row + x + r])
                {
                    count++;
                }
                if (x - r - 1 >= 0 && mask[row + x - r - 1])
                {
                    count--;
                }
                rows[row + x] = count > 0;
            }
        }
        var result = new bool[mask.Length];
        for (var x = 0; x < w; x++)
        {
            var count = 0;
            for (var y = 0; y < Math.Min(r, h); y++)
            {
                count += rows[(y * w) + x] ? 1 : 0;
            }
            for (var y = 0; y < h; y++)
            {
                if (y + r < h && rows[((y + r) * w) + x])
                {
                    count++;
                }
                if (y - r - 1 >= 0 && rows[((y - r - 1) * w) + x])
                {
                    count--;
                }
                result[(y * w) + x] = count > 0;
            }
        }
        return result;
    }

    private static bool InsideAny(IReadOnlyList<GalaxyNuclei.Ellipse> galaxies, double x, double y)
    {
        foreach (var galaxy in galaxies)
        {
            if (GalaxyNuclei.Inside(galaxy, x, y))
            {
                return true;
            }
        }
        return false;
    }

    private static void Disc(bool[] spot, bool[] clean, int w, int h, double cx, double cy, double radius)
    {
        var r2 = radius * radius;
        var (x0, x1) = (Math.Max(0, (int)Math.Floor(cx - radius)), Math.Min(w - 1, (int)Math.Ceiling(cx + radius)));
        var (y0, y1) = (Math.Max(0, (int)Math.Floor(cy - radius)), Math.Min(h - 1, (int)Math.Ceiling(cy + radius)));
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var i = (y * w) + x;
                if (clean[i] && ((x - cx) * (x - cx)) + ((y - cy) * (y - cy)) <= r2)
                {
                    spot[i] = true;
                }
            }
        }
    }

    /// <summary>
    /// The level of every spot pixel: <paramref name="fine"/> where at least <see cref="HarmonicWeight"/> of its weight is
    /// clean, and inside a spot the harmonic surface through that edge: started layer by layer from the defined pixels within
    /// <see cref="LayerReachPx"/> (Gaussian weights of <see cref="LayerSigmaPx"/>), then relaxed (<see cref="Relaxation"/>)
    /// until it holds. NaN where nothing reaches (a spot walled in by absent pixels). A pixel that is not a spot keeps
    /// <paramref name="fine"/>.
    /// </summary>
    private static float[] FillInward(float[] fine, bool[] spot, bool[] clean, float[] weight, int w, int h, double pixelSigma)
    {
        float[] level = [.. fine];
        var pending = new List<int>();
        for (var i = 0; i < level.Length; i++)
        {
            if (!clean[i])
            {
                level[i] = float.NaN;
            }
            else if (spot[i] && (!float.IsFinite(level[i]) || weight[i] < HarmonicWeight))
            {
                level[i] = float.NaN;
                pending.Add(i);
            }
        }
        var inner = pending.ToArray();
        var reach = LayerReachPx;
        var weights = new double[((2 * reach) + 1) * ((2 * reach) + 1)];
        for (var dy = -reach; dy <= reach; dy++)
        {
            for (var dx = -reach; dx <= reach; dx++)
            {
                weights[((dy + reach) * ((2 * reach) + 1)) + dx + reach] = Math.Exp(-((dx * dx) + (dy * dy)) / (2 * LayerSigmaPx * LayerSigmaPx));
            }
        }
        var layer = new List<(int I, float V)>();
        var still = new List<int>();
        while (pending.Count > 0)
        {
            layer.Clear();
            still.Clear();
            foreach (var i in pending)
            {
                var (x, y) = (i % w, i / w);
                var (sum, total) = (0.0, 0.0);
                for (var dy = -reach; dy <= reach; dy++)
                {
                    var yy = y + dy;
                    if (yy < 0 || yy >= h)
                    {
                        continue;
                    }
                    for (var dx = -reach; dx <= reach; dx++)
                    {
                        var xx = x + dx;
                        if (xx < 0 || xx >= w)
                        {
                            continue;
                        }
                        var v = level[(yy * w) + xx];
                        if (float.IsFinite(v))
                        {
                            var k = weights[((dy + reach) * ((2 * reach) + 1)) + dx + reach];
                            sum += k * v;
                            total += k;
                        }
                    }
                }
                if (total > 0)
                {
                    layer.Add((i, (float)(sum / total)));
                }
                else
                {
                    still.Add(i);
                }
            }
            if (layer.Count == 0)
            {
                break;
            }
            foreach (var (i, v) in layer)
            {
                level[i] = v;
            }
            (pending, still) = (still, pending);
        }

        // The harmonic surface: each inner pixel the mean of its defined four neighbours, swept in place with over-relaxation
        // from the layered start, which is already near it.
        var tolerance = SweepTolerance * Math.Max(pixelSigma, 1e-12);
        for (var sweep = 0; sweep < MaxSweeps; sweep++)
        {
            var moved = 0.0;
            foreach (var i in inner)
            {
                if (!float.IsFinite(level[i]))
                {
                    continue;
                }
                var (x, y) = (i % w, i / w);
                var (sum, count) = (0.0, 0);
                Add(x > 0, i - 1);
                Add(x < w - 1, i + 1);
                Add(y > 0, i - w);
                Add(y < h - 1, i + w);
                if (count == 0)
                {
                    continue;
                }
                var change = Relaxation * ((sum / count) - level[i]);
                level[i] += (float)change;
                moved = Math.Max(moved, Math.Abs(change));

                void Add(bool inFrame, int j)
                {
                    if (inFrame && float.IsFinite(level[j]))
                    {
                        sum += level[j];
                        count++;
                    }
                }
            }
            if (moved < tolerance)
            {
                break;
            }
        }
        return level;
    }

    /// <summary>
    /// What a spot's fill gains from the curvature round it (<see cref="CurvatureSigmaPx"/>): the Laplacian of
    /// <paramref name="broad"/> (the light near each pixel over the clean ones) wherever its five points are defined off the
    /// spots, carried into the spots as a level is (<see cref="FillInward"/>), then the surface with that Laplacian and nought
    /// at the spot's edge, swept as the harmonic one is. On a dome it rises to the top the smoothest surface misses; on flat or
    /// evenly sloping light it is nought. NaN where nothing reaches.
    /// </summary>
    private static float[] CurvatureIn(float[] broad, float[] broadWeight, bool[] spot, bool[] clean, int w, int h, double pixelSigma)
    {
        var n = broad.Length;
        var laplacian = new float[n];
        Array.Fill(laplacian, float.NaN);
        for (var y = 1; y < h - 1; y++)
        {
            for (var x = 1; x < w - 1; x++)
            {
                var i = (y * w) + x;
                // Only where the light near it sees all round (CurvatureWeight): beside a hole a fit's curvature is the hole's.
                if (spot[i] || !clean[i] || broadWeight[i] < CurvatureWeight || broadWeight[i - 1] < CurvatureWeight
                    || broadWeight[i + 1] < CurvatureWeight || broadWeight[i - w] < CurvatureWeight || broadWeight[i + w] < CurvatureWeight)
                {
                    continue;
                }
                var (l, r, u, d, m) = (broad[i - 1], broad[i + 1], broad[i - w], broad[i + w], broad[i]);
                if (float.IsFinite(l) && float.IsFinite(r) && float.IsFinite(u) && float.IsFinite(d) && float.IsFinite(m))
                {
                    laplacian[i] = l + r + u + d - (4 * m);
                }
            }
        }
        // Carried in over the spots and the band round them where it was not measured, from where it was.
        var unmeasured = new bool[n];
        for (var i = 0; i < n; i++)
        {
            unmeasured[i] = spot[i] || (clean[i] && !float.IsFinite(laplacian[i]));
        }
        var carried = FillInward(laplacian, unmeasured, clean, new float[n], w, h, 0.01 * pixelSigma);

        // The correction: nought off the spots, and inside them the surface whose Laplacian is the carried one.
        var correction = new float[n];
        var inside = new List<int>();
        for (var i = 0; i < n; i++)
        {
            if (spot[i] && float.IsFinite(carried[i]))
            {
                inside.Add(i);
            }
            else if (spot[i])
            {
                correction[i] = float.NaN;
            }
        }
        var tolerance = SweepTolerance * Math.Max(pixelSigma, 1e-12);
        for (var sweep = 0; sweep < MaxSweeps; sweep++)
        {
            var moved = 0.0;
            foreach (var i in inside)
            {
                var (x, y) = (i % w, i / w);
                var (sum, count) = (0.0, 0);
                Add(x > 0, i - 1);
                Add(x < w - 1, i + 1);
                Add(y > 0, i - w);
                Add(y < h - 1, i + w);
                if (count < 4)
                {
                    continue;
                }
                var change = Relaxation * (((sum - carried[i]) / 4) - correction[i]);
                correction[i] += (float)change;
                moved = Math.Max(moved, Math.Abs(change));

                void Add(bool inFrame, int j)
                {
                    if (inFrame && float.IsFinite(correction[j]))
                    {
                        sum += correction[j];
                        count++;
                    }
                }
            }
            if (moved < tolerance)
            {
                break;
            }
        }
        return correction;
    }

    /// <summary>
    /// The connected spots (4-neighbours), each its pixel indices, and for each the offsets its grain is borrowed from, best
    /// first: the <see cref="Directions"/> directions at two distances past the spot's own extent, ordered by how many of the
    /// spot's pixels each lands on clean sky, the search starting at a direction drawn from <paramref name="seed"/>.
    /// </summary>
    private static (List<int[]> Spots, List<(int Dx, int Dy)[]> Offsets) SpotsAndTheirGrain(bool[] spot, bool[] grainSource, int w, int h,
        double fwhm, int seed)
    {
        var random = new Random(seed);
        var seen = new bool[spot.Length];
        var spots = new List<int[]>();
        var offsets = new List<(int Dx, int Dy)[]>();
        var stack = new Stack<int>();
        var pixels = new List<int>();
        var margin = (int)Math.Ceiling(2.0 * fwhm) + 2;
        for (var start = 0; start < spot.Length; start++)
        {
            if (!spot[start] || seen[start])
            {
                continue;
            }
            pixels.Clear();
            seen[start] = true;
            stack.Push(start);
            var (minX, minY, maxX, maxY) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
            while (stack.Count > 0)
            {
                var i = stack.Pop();
                pixels.Add(i);
                var (x, y) = (i % w, i / w);
                (minX, minY, maxX, maxY) = (Math.Min(minX, x), Math.Min(minY, y), Math.Max(maxX, x), Math.Max(maxY, y));
                Visit(x > 0, i - 1);
                Visit(x < w - 1, i + 1);
                Visit(y > 0, i - w);
                Visit(y < h - 1, i + w);
            }
            var extent = Math.Max(maxX - minX, maxY - minY) + 1;
            var first = random.Next(Directions);
            var candidates = new List<(int Dx, int Dy, int Clean)>(2 * Directions);
            foreach (var distance in (ReadOnlySpan<int>)[extent + margin, (2 * extent) + margin])
            {
                for (var k = 0; k < Directions; k++)
                {
                    var angle = 2.0 * Math.PI * ((first + k) % Directions) / Directions;
                    var (dx, dy) = ((int)Math.Round(distance * Math.Cos(angle)), (int)Math.Round(distance * Math.Sin(angle)));
                    var cleanCount = 0;
                    foreach (var i in pixels)
                    {
                        var (sx, sy) = ((i % w) + dx, (i / w) + dy);
                        if (sx >= 0 && sy >= 0 && sx < w && sy < h && grainSource[(sy * w) + sx])
                        {
                            cleanCount++;
                        }
                    }
                    if (cleanCount > 0)
                    {
                        candidates.Add((dx, dy, cleanCount));
                    }
                }
            }
            // Stable: among equally clean offsets the nearer and the earlier-drawn direction comes first.
            var ordered = new (int Dx, int Dy)[candidates.Count];
            var order = new int[candidates.Count];
            for (var k = 0; k < order.Length; k++)
            {
                order[k] = k;
            }
            Array.Sort(order, (a, b) => candidates[b].Clean != candidates[a].Clean ? candidates[b].Clean.CompareTo(candidates[a].Clean) : a.CompareTo(b));
            for (var k = 0; k < order.Length; k++)
            {
                ordered[k] = (candidates[order[k]].Dx, candidates[order[k]].Dy);
            }
            spots.Add([.. pixels]);
            offsets.Add(ordered);
        }
        return (spots, offsets);

        void Visit(bool inFrame, int j)
        {
            if (inFrame && spot[j] && !seen[j])
            {
                seen[j] = true;
                stack.Push(j);
            }
        }
    }

    private static double Gaussian(Random random)
    {
        var u1 = 1.0 - random.NextDouble();
        var u2 = random.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}
