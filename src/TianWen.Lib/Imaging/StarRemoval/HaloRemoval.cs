using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.StarRemoval.Giants;
using TianWen.Lib.Imaging.StarRemoval.Halos;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>The halo of one star that was taken off.</summary>
/// <param name="X">The star's place, pixels.</param>
/// <param name="Y">The star's place, pixels.</param>
/// <param name="RadiusPx">How far out its light had fallen to half.</param>
/// <param name="ReachPx">How far out something of it was found.</param>
/// <param name="Height">How high it stood over the sky round it, in units of the picture's noise, all colours together.</param>
public sealed record RemovedHalo(double X, double Y, double RadiusPx, double ReachPx, double Height)
{
    /// <summary>What was taken off, in words for a person.</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture, $"at {X:0}, {Y:0}: {2 * RadiusPx:0} px wide, {Height:0.0} times the noise high");
}

/// <summary>
/// Takes the discs round the bright stars off the two pictures that a star removal gives (#1659): light that a filter, a window before the sensor or the lens throws about a star,
/// flat and with an edge. It works on the finished pictures of any remover, whichever of the two the disc went into.
/// </summary>
/// <remarks>
/// <para><b>What is a halo and what is nebula</b> is for its shape to say (<see cref="HaloEdge"/>): a disc is as high at its rim as in its middle, steps down on all sides and ends. A
/// nebula round its star rises towards it, a cloud ends on one side, a thread runs through. A soft glow without an edge is left, for nothing tells it from such a nebula.</para>
/// <para><b>Never more than a star can throw</b>: a disc that holds more than half of its star's light is not the star's, and stays, as a planetary nebula round its faint star
/// does. Never darker than the sky beyond, or than the star's own glow.</para>
/// <para><b>The brightest star comes first</b>, and one near it is asked in the pictures without that one's halo, which may have hidden its own.</para>
/// <para>The light is gone from both pictures, so it does not come back when they are put together.</para>
/// </remarks>
public static class HaloRemoval
{
    // The part of a star's light a halo has to hold for the star to be looked at at all, and the radius it is spread over then.
    private const double PartOfItsStar = 0.5, UsualPx = 24;

    // The side of the blocks a star is looked for in, and how far round its brightest pixel its light is added up.
    private const int BlockPx = 12, StarPx = 6;

    /// <summary>
    /// Both pictures without the halos, and what was taken off, the brightest star's first. Where there is none both are handed back as they are, the same instances.
    /// </summary>
    /// <param name="starless">The picture without its stars, linear. Pixels without data are not finite, or 0 in every colour, and stay so, in both pictures.</param>
    /// <param name="stars">The stars that were taken out of it.</param>
    /// <param name="cancellationToken">Ends the work.</param>
    public static (Image Starless, Image Stars, ImmutableArray<RemovedHalo> Halos) Apply(Image starless, Image stars, CancellationToken cancellationToken = default)
    {
        var (channels, width, height) = starless.Shape;
        if (stars.Shape != starless.Shape)
        {
            throw new ArgumentException($"The stars' picture is {stars.Width} x {stars.Height} x {stars.ChannelCount}, the starless one {width} x {height} x {channels}.", nameof(stars));
        }

        var noise = new double[channels];
        for (var c = 0; c < channels; c++)
        {
            noise[c] = NoiseOf(starless.GetChannelSpan(c), width, height);
            if (noise[c] <= 0)
            {
                return (starless, stars, []);
            }
        }

        // The question whether there is a disc at all is asked of the pictures as they came, of many stars side by side; hardly any star has one.
        var bright = BrightStars(stars, noise);
        var pair = new Pair(starless, stars, noise);
        var showsOne = new bool[bright.Count];
        Parallel.For(0, bright.Count, new ParallelOptions { CancellationToken = cancellationToken }, () => new HaloSurroundings(channels), (i, _, around) =>
        {
            pair.Read(bright[i].X, bright[i].Y, around);
            showsOne[i] = around.ShowADisc();
            return around;
        }, static _ => { });

        // The brightest first. Where one was taken off within a star's board, that star is asked anew.
        var (taken, changed) = (ImmutableArray.CreateBuilder<RemovedHalo>(), new List<(int X, int Y, double Px)>());
        var surroundings = new HaloSurroundings(channels);
        for (var i = 0; i < bright.Count; i++)
        {
            var (x, y, light) = bright[i];
            if (!showsOne[i] && !changed.Exists(halo => Math.Pow(halo.X - x, 2) + Math.Pow(halo.Y - y, 2) < Math.Pow(halo.Px + HaloBoard.ReachPx, 2)))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            pair.Read(x, y, surroundings);
            if (surroundings.Find(light) is not { } found)
            {
                continue;
            }

            surroundings.TakeOff(found);
            pair.Change(x, y, surroundings);
            changed.Add((x + found.X, y + found.Y, found.Halo.ReachPx));
            taken.Add(new RemovedHalo(x, y, found.Halo.RadiusPx, found.Halo.ReachPx, found.Halo.Edge.Height));
        }

        var (withoutStars, itsStars) = pair.Finished();
        return (withoutStars, itsStars, taken.ToImmutable());
    }

    /// <summary>What was taken off a picture, in words for a person.</summary>
    public static string Describe(ImmutableArray<RemovedHalo> halos) => halos switch
    {
        [] => "no halo with an edge round its bright stars",
        [var only] => $"a halo taken off {only.Describe()}",
        [var first, ..] => $"{halos.Length} halos taken off, the brightest star's {first.Describe()}",
    };

    // The noise of a plane, from neighbouring pixels.
    private static double NoiseOf(ReadOnlySpan<float> plane, int width, int height)
    {
        const int most = 200_000;
        var step = Math.Max(1, (int)Math.Sqrt((double)width * height / most));
        var differences = new List<float>(most + width);
        for (var y = 0; y < height; y += step)
        {
            for (var x = 1; x < width; x += step)
            {
                var (one, other) = (plane[(y * width) + x], plane[(y * width) + x - 1]);
                if (float.IsFinite(one) && float.IsFinite(other) && one != 0 && other != 0)
                {
                    differences.Add(Math.Abs(one - other));
                }
            }
        }

        return differences.Count < 100 ? 0 : GiantMath.MadToSigma * GiantMath.Median(differences) / Math.Sqrt(2);
    }

    // The stars bright enough to have a halo that would be seen, the brightest first, with their light in units of the starless picture's noise.
    private static List<(int X, int Y, double Light)> BrightStars(Image stars, double[] noise)
    {
        var (channels, width, height) = stars.Shape;
        // What a halo of the usual size at the least height that counts holds, the colours added up.
        var fewest = HaloEdge.LeastStep * Math.Sqrt(channels) * Math.PI * UsualPx * UsualPx / PartOfItsStar;
        var rows = new List<(int X, int Y, double Light)>[height / BlockPx];
        Parallel.For(0, rows.Length, row =>
        {
            var own = rows[row] = [];
            for (var column = 0; column < width / BlockPx; column++)
            {
                var (atX, atY, most) = (0, 0, 0.0);
                for (var y = row * BlockPx; y < (row + 1) * BlockPx; y++)
                {
                    for (var x = column * BlockPx; x < (column + 1) * BlockPx; x++)
                    {
                        var value = At(x, y);
                        if (value > most)
                        {
                            (atX, atY, most) = (x, y, value);
                        }
                    }
                }

                if (most <= 0 || atX < StarPx || atY < StarPx || atX >= width - StarPx || atY >= height - StarPx)
                {
                    continue;
                }

                // The brightest of its neighbourhood, its light, and the middle of it: the brightest pixel of a burnt-out star is any of many.
                var (light, all, sumX, sumY, highest) = (0.0, 0.0, 0.0, 0.0, true);
                for (var y = atY - StarPx; y <= atY + StarPx && highest; y++)
                {
                    for (var x = atX - StarPx; x <= atX + StarPx; x++)
                    {
                        var value = At(x, y);
                        highest &= value < most || (value == most && (y, x).CompareTo((atY, atX)) >= 0);
                        var counts = Math.Min(value, most / 2);
                        (light, all, sumX, sumY) = (light + value, all + counts, sumX + (counts * x), sumY + (counts * y));
                    }
                }

                if (highest && light >= fewest)
                {
                    own.Add(((int)Math.Round(sumX / all), (int)Math.Round(sumY / all), light));
                }
            }
        });

        return [.. rows.SelectMany(static own => own).OrderByDescending(static star => star.Light).ThenBy(static star => star.Y).ThenBy(static star => star.X)];

        double At(int x, int y)
        {
            var sum = 0.0;
            for (var c = 0; c < channels; c++)
            {
                sum += Math.Max(stars.GetChannelSpan(c)[(y * width) + x] / noise[c], 0);
            }

            return double.IsFinite(sum) ? sum : 0;
        }
    }

    // The two pictures as they go: read as they came until something is taken off, so a pair without a halo costs no copy.
    private sealed class Pair(Image starless, Image stars, double[] noise)
    {
        private readonly int _width = starless.Width, _height = starless.Height;
        private float[][,]? _starless, _stars;

        /// <summary>
        /// Both pictures round a place, in noises; not a number, in both, where there is no data: beyond the border, where a colour is not finite, and where the starless picture is 0
        /// in every colour.
        /// </summary>
        public void Read(int x, int y, HaloSurroundings to)
        {
            for (var c = 0; c < noise.Length; c++)
            {
                to.Starless(c).Fill(float.NaN);
                to.Stars(c).Fill(float.NaN);
            }

            Span<bool> some = stackalloc bool[HaloBoard.Side];
            Span<bool> all = stackalloc bool[HaloBoard.Side];
            // The part of the window that lies in the picture.
            var (left, right) = (Math.Max(HaloBoard.Half - x, 0), Math.Min(_width - x + HaloBoard.Half, HaloBoard.Side));
            var (top, bottom) = (Math.Max(HaloBoard.Half - y, 0), Math.Min(_height - y + HaloBoard.Half, HaloBoard.Side));
            for (var row = top; row < bottom; row++)
            {
                var from = ((y + row - HaloBoard.Half) * _width) + x - HaloBoard.Half;
                some.Clear();
                all.Fill(true);
                for (var c = 0; c < noise.Length; c++)
                {
                    var sky = PlaneOf(_starless, starless, c);
                    var light = PlaneOf(_stars, stars, c);
                    for (var column = left; column < right; column++)
                    {
                        some[column] |= sky[from + column] != 0;
                        all[column] &= float.IsFinite(sky[from + column]) && float.IsFinite(light[from + column]);
                    }
                }

                for (var c = 0; c < noise.Length; c++)
                {
                    var sky = PlaneOf(_starless, starless, c);
                    var light = PlaneOf(_stars, stars, c);
                    var skyThere = to.Starless(c).Slice(row * HaloBoard.Side, HaloBoard.Side);
                    var lightThere = to.Stars(c).Slice(row * HaloBoard.Side, HaloBoard.Side);
                    for (var column = left; column < right; column++)
                    {
                        if (some[column] && all[column])
                        {
                            skyThere[column] = (float)(sky[from + column] / noise[c]);
                            lightThere[column] = (float)(light[from + column] / noise[c]);
                        }
                    }
                }
            }
        }

        /// <summary>Changes both pictures round a place by what was taken off there. Every other pixel stays as it is, to the bit.</summary>
        public void Change(int x, int y, HaloSurroundings by)
        {
            _starless ??= CopyOf(starless);
            _stars ??= CopyOf(stars);
            for (var c = 0; c < noise.Length; c++)
            {
                Add(_starless[c], by.StarlessChange(c), x, y, noise[c]);
                Add(_stars[c], by.StarsChange(c), x, y, noise[c], neverUnderZero: true);
            }
        }

        /// <summary>The two pictures as they are now.</summary>
        public (Image Starless, Image Stars) Finished() => (Finished(_starless, starless), Finished(_stars, stars));

        private static Image Finished(float[][,]? planes, Image was)
        {
            if (planes is null)
            {
                return was;
            }

            var (most, least) = (float.NegativeInfinity, float.PositiveInfinity);
            foreach (var plane in planes)
            {
                foreach (var value in MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length))
                {
                    if (float.IsFinite(value))
                    {
                        (most, least) = (Math.Max(most, value), Math.Min(least, value));
                    }
                }
            }

            return new Image(planes, BitDepth.Float32, most, least, was.Pedestal, was.ImageMeta, was.SamplesAreUnitReferred);
        }

        private static ReadOnlySpan<float> PlaneOf(float[][,]? own, Image image, int channel)
            => own is { } planes ? MemoryMarshal.CreateReadOnlySpan(ref planes[channel][0, 0], planes[channel].Length) : image.GetChannelSpan(channel);

        // Only a pixel with data has a change, and it lies in the picture.
        private static void Add(float[,] plane, ReadOnlySpan<float> change, int x, int y, double noise, bool neverUnderZero = false)
        {
            for (var at = 0; at < change.Length; at++)
            {
                if (change[at] != 0)
                {
                    ref var value = ref plane[y + (at / HaloBoard.Side) - HaloBoard.Half, x + (at % HaloBoard.Side) - HaloBoard.Half];
                    var now = value + (float)(noise * change[at]);
                    // The change is held to what the pixel has, in noises; in the picture's own units the rounding may still end a hair under zero.
                    value = neverUnderZero && value >= 0 ? Math.Max(now, 0) : now;
                }
            }
        }

        private static float[][,] CopyOf(Image image)
        {
            var planes = Image.CreateChannelData(image.ChannelCount, image.Height, image.Width);
            for (var c = 0; c < planes.Length; c++)
            {
                image.GetChannelSpan(c).CopyTo(MemoryMarshal.CreateSpan(ref planes[c][0, 0], planes[c].Length));
            }

            return planes;
        }
    }
}
