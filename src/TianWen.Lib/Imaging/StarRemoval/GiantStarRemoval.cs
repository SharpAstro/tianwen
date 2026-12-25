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
        var planes = PlanesOf(input);
        var stars = GiantStarFinder.BrightStars(planes, width, height);
        var (alone, inNebulae) = GiantStarFinder.GiantsByNebula(stars, GiantStarFinder.StarHalfPx(planes, width, height), catalogue);
        var halfDiagonalPx = .5 * Math.Sqrt(((double)width * width) + ((double)height * height));
        var found = alone.Count + inNebulae.Count;
        // Several giants together may show more of the telescope's light than each of them did by itself. Then all of them are measured once more.
        var (done, rounds) = (0, found >= SharedSpots.FewestGiants ? 2 : 1);
        var (taken, spots, sides) = TakeAll(telescope: null);
        if (rounds > 1 && TelescopeLight.From(spots, sides, halfDiagonalPx) is { } telescope)
        {
            planes = PlanesOf(input);
            (taken, _, _) = TakeAll(telescope);
        }
        else if (rounds > 1)
        {
            progress?.Report(1);
        }
        if (taken.IsEmpty)
        {
            return (input, []);
        }

        (ImmutableArray<RemovedGiant> Taken, List<ImmutableArray<WeighedSpot>> Spots, List<GiantSides> Sides) TakeAll(Func<GiantCandidate, TelescopeLight>? telescope)
        {
            var (standing, taken) = (new List<GiantCandidate>(stars), ImmutableArray.CreateBuilder<RemovedGiant>(found));
            var (spots, sides) = (new List<ImmutableArray<WeighedSpot>>(), new List<GiantSides>());
            // What the telescope gives every star alike is read off the giants without a nebula, so those come first. One with a nebula stays
            // where there are too few of them to say.
            var glows = new List<GiantGlow>();
            // The lines the photo's spider draws, off the strongest giant that shows them.
            (double One, double Other)[] spider = [];
            foreach (var giant in alone)
            {
                Take(giant, shared: null);
            }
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
            return (taken.DrainToImmutable(), spots, sides);

            void Take(GiantCandidate giant, SharedGlow? shared)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Once a giant is out, its glow is nobody's any more.
                standing.Remove(giant);
                if (TakeOut(planes, width, height, giant, standing, shared, spider, telescope?.Invoke(giant), cancellationToken) is var (removed, measured, x0, y0))
                {
                    taken.Add(removed);
                    if (spider.Length == 0 && shared is null && SpiderSpikes.IsCross(measured.SpikeLines))
                    {
                        spider = measured.SpikeLines;
                    }
                    if (inNebulae.Count > 0 && shared is null)
                    {
                        glows.Add(measured.Glow(x0, y0));
                    }
                    if (rounds > 1 && telescope is null)
                    {
                        spots.Add(measured.Spots);
                        if (measured.Sides(x0, y0) is { } own)
                        {
                            sides.Add(own);
                        }
                    }
                }
                else
                {
                    // Too much of what lies round it is hidden: it stays, and its glow with it.
                    standing.Add(giant);
                }
                Done();
            }

            void Done() => progress?.Report((float)++done / (rounds * found));
        }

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
        return (new Image(plate, BitDepth.Float32, max, min, input.Pedestal, input.ImageMeta), taken);
    }

    // The photo's planes to write on.
    private static float[][] PlanesOf(Image photo)
    {
        var planes = new float[photo.ChannelCount][];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = photo.GetChannelSpan(c).ToArray();
        }
        return planes;
    }

    // One giant out of the planes: a window about it, its corner at X0 and Y0, is measured and written back. Null where its light cannot be told from its nebula.
    private static (RemovedGiant Giant, GiantStarMeasurement Measured, int X0, int Y0)? TakeOut(float[][] planes, int width, int height,
        GiantCandidate giant, List<GiantCandidate> others, SharedGlow? shared, (double One, double Other)[] spider, TelescopeLight? telescope, CancellationToken cancellationToken)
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
        var measured = new GiantStarMeasurement(window, OtherStarsOn(giant, others, x0, y0, side), shared, spider, cancellationToken, telescope);
        if (measured.Plate() is not { } plate)
        {
            return null;
        }
        EachRow((c, photo, own, count) => plate[c].AsSpan(own, count).CopyTo(planes[c].AsSpan(photo)));
        return (new RemovedGiant(x0 + measured.Place.X, y0 + measured.Place.Y, giant.Glare, measured.BurntPx, measured.FillPx,
            measured.Reflection?.RadiusPx ?? 0, [.. measured.SpikeDirections], HasNebula: shared is not null), measured, x0, y0);
    }

    // The other bright stars on a giant's window.
    internal static OtherStars OtherStarsOn(GiantCandidate giant, List<GiantCandidate> others, int x0, int y0, int side)
    {
        GiantCandidate On(GiantCandidate star) => star with { X = star.X - x0, Y = star.Y - y0 };
        return new OtherStars(others.ConvertAll(On), On(giant), side);
    }
}
