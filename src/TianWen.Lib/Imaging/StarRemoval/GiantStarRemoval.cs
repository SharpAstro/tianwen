using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Threading;
using TianWen.Lib.Imaging.StarRemoval.Giants;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>One giant star taken out of a photo.</summary>
/// <param name="X">Its place on the photo, pixels.</param>
/// <param name="Y">Its place on the photo, pixels.</param>
/// <param name="Glare">Its light <see cref="GiantStarFinder.GlarePx"/> px out, in units of the sky's noise.</param>
/// <param name="BurntPx">The radius of its burnt middle.</param>
/// <param name="FilledPx">Nearer than this nothing could be measured, and the plate holds the ground round it.</param>
/// <param name="ReflectionPx">The radius of the reflection taken out with it; 0 for none.</param>
/// <param name="Spikes">The directions of the spider's arms taken out with it, degrees from right over down.</param>
/// <param name="HasNebula">Whether it lights a nebula of its own, which stays.</param>
public sealed record RemovedGiant(double X, double Y, double Glare, double BurntPx, double FilledPx, double ReflectionPx, ImmutableArray<double> Spikes,
    bool HasNebula = false)
{
    /// <summary>What was taken out, in words for a person.</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture, $"at {X:0}, {Y:0}: ")
        + (HasNebula ? "its nebula left standing, " : string.Empty)
        + (ReflectionPx > 0 ? string.Create(CultureInfo.InvariantCulture, $"a reflection {2 * ReflectionPx:0} px wide, ") : string.Empty)
        + (Spikes.Length > 0 ? $"{Spikes.Length} spikes, " : string.Empty)
        + string.Create(CultureInfo.InvariantCulture, $"its middle filled to {FilledPx:0} px");

    /// <summary>Whether a place on the photo is in its filled middle.</summary>
    public bool Filled(double x, double y) => ((x - X) * (x - X)) + ((y - Y) * (y - Y)) <= FilledPx * FilledPx;
}

/// <summary>
/// Takes the giant stars out of a linear photo by measurement alone, before a star remover sees it. A giant (Antares, Alnitak)
/// fills hundreds of pixels with light that is hundreds of times the sky's noise, with rays, spikes and a reflection of its own;
/// a network that has learnt what a star looks like leaves a stump of it. All of that can be read off the photo, because the one
/// star is so bright; the crowd of small stars cannot, and is the remover's. The design and its measurements:
/// docs/plans/star-remover-training.md, "Giant stars by measurement".
/// </summary>
public static class GiantStarRemoval
{
    /// <summary>
    /// <paramref name="input"/> without its giant stars, and what was taken: those without a nebula of their own first, then those with
    /// one, the strongest of each first. A photo without a giant is handed back as it is, the same instance.
    /// </summary>
    /// <param name="input">A linear photo, one plane per colour. Pixels without data are not finite or exactly 0, and stay so.</param>
    /// <param name="catalogue">What the catalogue says is on the photo: with a plate solution only a catalogued star is taken for a
    /// giant, so a globular cluster or a comet is not. Null or unsolved where that is not known; the shape alone then decides.</param>
    /// <param name="progress">Takes the share of the giants done, 0 to 1, after each; nothing for a photo without one.</param>
    /// <param name="cancellationToken">Ends the measurement.</param>
    public static (Image Plate, ImmutableArray<RemovedGiant> Giants) Apply(Image input, CatalogueScene? catalogue, IProgress<float>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var (channels, width, height) = input.Shape;
        var planes = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = input.GetChannelSpan(c).ToArray();
        }
        var stars = GiantStarFinder.BrightStars(planes, width, height);
        var (alone, inNebulae) = GiantStarFinder.GiantsByNebula(stars, GiantStarFinder.StarHalfPx(planes, width, height), catalogue);
        var (found, done) = (alone.Count + inNebulae.Count, 0);
        var taken = ImmutableArray.CreateBuilder<RemovedGiant>(found);
        // What the telescope gives every star alike is read off the giants without a nebula, so those come first. One with a nebula stays
        // where there are too few of them to say.
        var glows = new List<GiantGlow>();
        // The lines the photo's spider draws, off the strongest giant that shows them.
        (double One, double Other)[] spider = [];
        foreach (var giant in alone)
        {
            Take(giant, shared: null);
        }
        var halfDiagonalPx = .5 * Math.Sqrt(((double)width * width) + ((double)height * height));
        foreach (var giant in inNebulae)
        {
            if (SharedGlow.From(glows, giant.X, giant.Y, halfDiagonalPx) is { } shared)
            {
                Take(giant, shared);
            }
            else
            {
                // Left standing, and done with all the same.
                Done();
            }
        }
        if (taken.Count == 0)
        {
            return (input, []);
        }

        void Take(GiantCandidate giant, SharedGlow? shared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Once a giant is out, its glow is nobody's any more.
            stars.Remove(giant);
            if (TakeOut(planes, width, height, giant, stars, shared, spider, cancellationToken) is var (removed, glow, lines))
            {
                taken.Add(removed);
                if (spider.Length == 0 && shared is null && SpiderSpikes.IsCross(lines))
                {
                    spider = lines;
                }
                if (inNebulae.Count > 0 && shared is null)
                {
                    glows.Add(glow());
                }
            }
            else
            {
                // Too much of what lies round it is hidden: it stays, and its glow with it.
                stars.Add(giant);
            }
            Done();
        }

        void Done() => progress?.Report((float)++done / found);

        var plate = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            plate[c] = new float[height, width];
            var original = input.GetChannelSpan(c);
            for (var i = 0; i < original.Length; i++)
            {
                // A pixel without data is what it was.
                plate[c][i / width, i % width] = float.IsFinite(original[i]) ? planes[c][i] : original[i];
            }
        }
        var (min, max) = Image.ObservedRange(plate);
        return (new Image(plate, BitDepth.Float32, max, min, input.Pedestal, input.ImageMeta), taken.DrainToImmutable());
    }

    // One giant out of the planes: a window about it is measured and written back. Null where its light cannot be told from its nebula.
    private static (RemovedGiant Giant, Func<GiantGlow> Glow, (double One, double Other)[] Lines)? TakeOut(float[][] planes, int width, int height,
        GiantCandidate giant, List<GiantCandidate> others, SharedGlow? shared, (double One, double Other)[] spider, CancellationToken cancellationToken)
    {
        const int half = GiantStarMeasurement.WholeHalf;
        const int side = (2 * half) + 1;
        var (x0, y0) = ((int)Math.Round(giant.X) - half, (int)Math.Round(giant.Y) - half);
        var window = new float[planes.Length][];
        for (var c = 0; c < window.Length; c++)
        {
            window[c] = new float[side * side];
        }
        void EachRow(Action<int, int, int, int> row)
        {
            var (from, to) = (Math.Max(0, -x0), Math.Min(side, width - x0));
            for (var y = Math.Max(0, -y0); y < Math.Min(side, height - y0); y++)
            {
                for (var c = 0; c < window.Length; c++)
                {
                    row(c, ((y + y0) * width) + x0 + from, (y * side) + from, to - from);
                }
            }
        }
        EachRow((c, photo, own, count) => planes[c].AsSpan(photo, count).CopyTo(window[c].AsSpan(own)));
        var measured = new GiantStarMeasurement(window, OtherGlow(giant, others, x0, y0, side), shared, spider, cancellationToken);
        if (measured.Plate() is not { } plate)
        {
            return null;
        }
        EachRow((c, photo, own, count) => plate[c].AsSpan(own, count).CopyTo(planes[c].AsSpan(photo)));
        return (new RemovedGiant(x0 + measured.Place.X, y0 + measured.Place.Y, giant.Glare, measured.BurntPx, measured.FillPx,
            measured.Reflection?.RadiusPx ?? 0, [.. measured.SpikeDirections], HasNebula: shared is not null), () => measured.Glow(x0, y0), measured.SpikeLines);
    }

    // Where on a giant's window another bright star's glow stands out, of the sky and of the giant's own light.
    internal static bool[] OtherGlow(GiantCandidate giant, List<GiantCandidate> others, int x0, int y0, int side)
    {
        const double least = .5;
        var glow = new bool[side * side];
        foreach (var star in others)
        {
            var other = star.InTheLightOf(giant);
            var (ox, oy, reach) = (other.X - x0, other.Y - y0, other.ReachOf(least));
            for (var y = Math.Max(0, (int)(oy - reach)); y <= Math.Min(side - 1, (int)(oy + reach) + 1); y++)
            {
                for (var x = Math.Max(0, (int)(ox - reach)); x <= Math.Min(side - 1, (int)(ox + reach) + 1); x++)
                {
                    glow[(y * side) + x] |= other.StandsOutOf(giant, x + x0, y + y0, least);
                }
            }
        }
        return glow;
    }
}
