using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// On demand (TIANWEN_HALOPROBE_BAKE, TIANWEN_HALOPROBE_SESSIONS; #1241): does a measured star, unsaturated or saturated, render
/// as its source star, ring by ring and channel by channel? Each star is measured on its master, drawn alone on an empty plate at
/// its own sub-pixel place and at another one, and its ring medians at 1 to 8 px over its core are read beside its own.
/// The figure printed is the source over the render, 1.00 where the draw is the star.
/// </summary>
[Collection("Imaging")]
public sealed class MeasuredStarRingProbe(ITestOutputHelper output)
{
    private const int Size = 81, Half = Size / 2, Rings = 9;

    [Fact]
    public async Task AMeasuredStarRendersAsItsSourceRingByRing()
    {
        var bake = Environment.GetEnvironmentVariable("TIANWEN_HALOPROBE_BAKE");
        var sessions = Environment.GetEnvironmentVariable("TIANWEN_HALOPROBE_SESSIONS");
        Assert.SkipWhen(bake is null || sessions is null, "TIANWEN_HALOPROBE_* not set");
        var ct = TestContext.Current.CancellationToken;
        var psfStore = await DatasetPsfStore.ReadAsync(Path.Combine(bake, "stats", DatasetPsfStore.FileName), null, ct);
        var context = new DatasetDegradationExporter.StarsContext(Path.Combine(bake, "starless", "plates"), psfStore);
        foreach (var prefix in sessions.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var sessionId = psfStore.Keys
                .Where(k => k.Contains(prefix, StringComparison.Ordinal) && !k.Contains("|flip=") && File.Exists(RetainedMasterStore.PathFor(bake, k)))
                .Order(StringComparer.Ordinal).First();
            Assert.True(RetainedMasterStore.TryRead(bake, sessionId, out var master));
            Assert.True(Image.TryReadFitsFile(context.PlatePath(sessionId), out var plate));
            var catalogue = await StarlessCatalogue.ReadAsync(context.CataloguePath(sessionId), ct);
            var field = await StarlessFieldProfile.ReadAsync(context.ProfilePath(sessionId), ct);
            Assert.NotNull(field);
            var channels = master.ChannelCount;
            var scale = 1.0 / master.ModelInputDivisor;
            var absent = plate.AbsentPixels();
            var planes = Enumerable.Range(0, channels).Select(c => master.GetChannelSpan(c).ToArray()).ToArray();
            var plates = Enumerable.Range(0, channels).Select(c => plate.GetChannelSpan(c).ToArray()).ToArray();
            var drawn = Enumerable.Range(0, channels)
                .Select(c => new StarProfile(StarProfileFamily.Field, field.Channels[c].Fwhm, field.Channels[c].Beta, 1.0, 0.0, field.Channels[c].Table, field.Channels[c].TableAlpha))
                .ToArray();
            var empty = Enumerable.Range(0, channels).Select(static _ => new float[Size * Size]).ToArray();
            var floors = Enumerable.Repeat(1e-9, channels).ToArray();
            output.WriteLine($"{sessionId}  field FWHM {string.Join(" / ", field.Channels.Select(static f => f.Fwhm.ToString("F2", CultureInfo.InvariantCulture)))}");
            foreach (var (lo, hi) in new[] { (100f, 250f), (250f, 700f), (700f, float.PositiveInfinity) })
            {
                // [own place or another][channel] -> one row of source/render per star
                var ratios = new[] { NewRows(channels), NewRows(channels) };
                var plain = NewRows(channels);
                var rng = new Random(5);
                foreach (var s in catalogue.Where(s => !s.Saturated && s.Significance >= lo && s.Significance < hi && s.Outcome == StarFitOutcome.Subtracted
                    && s.X > Half + 1 && s.Y > Half + 1 && s.X < master.Width - Half - 2 && s.Y < master.Height - Half - 2
                    && s.ChannelAmplitudes.Length == channels && Alone(catalogue, s, channels)).Take(150))
                {
                    if (InjectionPopulation.MeasureBright(planes, plates, absent, master.Width, master.Height, s.X, s.Y, scale, drawn) is not { } m)
                    {
                        continue;
                    }
                    var (ix, iy) = ((int)Math.Round(s.X), (int)Math.Round(s.Y));
                    var source = new double[channels][];
                    for (var c = 0; c < channels; c++)
                    {
                        var stamp = new float[Size * Size];
                        for (var y = 0; y < Size; y++)
                        {
                            for (var x = 0; x < Size; x++)
                            {
                                var i = ((iy - Half + y) * master.Width) + ix - Half + x;
                                stamp[(y * Size) + x] = (float)((planes[c][i] - plates[c][i]) * scale);
                            }
                        }
                        source[c] = Shape(stamp, Half + (s.X - ix), Half + (s.Y - iy));
                    }
                    ImmutableArray<StarProfile> profiles = [.. drawn.Select((p, c) => p with { Outer = m.Halo[c] })];
                    for (var place = 0; place < 2; place++)
                    {
                        var (dx, dy) = place == 0 ? (s.X - ix, s.Y - iy) : (rng.NextDouble() - 0.5, rng.NextDouble() - 0.5);
                        Add(ratios[place], source, new InjectedStar(Half + dx, Half + dy, m.Amplitudes, profiles, Saturated: false, []), empty, floors);
                    }
                    Add(plain, source, new InjectedStar(Half + rng.NextDouble() - 0.5, Half + rng.NextDouble() - 0.5, [.. s.ChannelAmplitudes.Select(a => a * scale)],
                        [.. drawn], Saturated: false, []), empty, floors);
                }
                output.WriteLine($"  unsaturated, significance {lo} to {hi}: {ratios[0][0].Count} stars, source over render at 1 to 8 px");
                for (var c = 0; c < channels; c++)
                {
                    output.WriteLine($"    {"RGB"[c]} own place {Line(ratios[0][c])}   another place {Line(ratios[1][c])}   field profile {Line(plain[c])}");
                }
            }
        }
    }

    /// <summary>
    /// The star put back where it came from: its ring shape in the PHOTO, read as the training tiles are read (centre from the light
    /// within 3 px, sky from the corners of a 21 px box), over the same reading of its measured twin drawn on the starless plate at
    /// the star's own place, and of the twin drawn on the plate at a random other place. The first column says whether the drawing
    /// is right, the second what the place adds.
    /// </summary>
    [Fact]
    public async Task AMeasuredStarPutBackReadsAsThePhoto()
    {
        var bake = Environment.GetEnvironmentVariable("TIANWEN_HALOPROBE_BAKE");
        var sessions = Environment.GetEnvironmentVariable("TIANWEN_HALOPROBE_SESSIONS");
        Assert.SkipWhen(bake is null || sessions is null, "TIANWEN_HALOPROBE_* not set");
        var ct = TestContext.Current.CancellationToken;
        var psfStore = await DatasetPsfStore.ReadAsync(Path.Combine(bake, "stats", DatasetPsfStore.FileName), null, ct);
        var context = new DatasetDegradationExporter.StarsContext(Path.Combine(bake, "starless", "plates"), psfStore);
        foreach (var prefix in sessions.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var sessionId = psfStore.Keys
                .Where(k => k.Contains(prefix, StringComparison.Ordinal) && !k.Contains("|flip=") && File.Exists(RetainedMasterStore.PathFor(bake, k)))
                .Order(StringComparer.Ordinal).First();
            Assert.True(RetainedMasterStore.TryRead(bake, sessionId, out var master));
            Assert.True(Image.TryReadFitsFile(context.PlatePath(sessionId), out var plate));
            var catalogue = await StarlessCatalogue.ReadAsync(context.CataloguePath(sessionId), ct);
            var field = await StarlessFieldProfile.ReadAsync(context.ProfilePath(sessionId), ct);
            Assert.NotNull(field);
            var (channels, width, height) = (master.ChannelCount, master.Width, master.Height);
            var scale = 1.0 / master.ModelInputDivisor;
            var absent = plate.AbsentPixels();
            var planes = Enumerable.Range(0, channels).Select(c => master.GetChannelSpan(c).ToArray()).ToArray();
            var plates = Enumerable.Range(0, channels).Select(c => plate.GetChannelSpan(c).ToArray()).ToArray();
            var drawn = Enumerable.Range(0, channels)
                .Select(c => new StarProfile(StarProfileFamily.Field, field.Channels[c].Fwhm, field.Channels[c].Beta, 1.0, 0.0, field.Channels[c].Table, field.Channels[c].TableAlpha))
                .ToArray();
            var floors = Enumerable.Repeat(1e-9, channels).ToArray();
            float[][] Stamp(float[][] from, int x0, int y0) => [.. from.Select(p =>
            {
                var t = new float[Size * Size];
                for (var y = 0; y < Size; y++)
                {
                    for (var x = 0; x < Size; x++)
                    {
                        t[(y * Size) + x] = (float)(p[((y0 - Half + y) * width) + x0 - Half + x] * scale);
                    }
                }
                return t;
            })];
            output.WriteLine($"{sessionId}");
            foreach (var (lo, hi) in new[] { (100f, 250f), (250f, 700f), (700f, float.PositiveInfinity) })
            {
                var (photos, backs, moves, grounds) = (NewRows(channels), NewRows(channels), NewRows(channels), NewRows(channels));
                var rng = new Random(5);
                foreach (var s in catalogue.Where(s => !s.Saturated && s.Significance >= lo && s.Significance < hi && s.Outcome == StarFitOutcome.Subtracted
                    && s.X > Half + 1 && s.Y > Half + 1 && s.X < width - Half - 2 && s.Y < height - Half - 2
                    && s.ChannelAmplitudes.Length == channels && Alone(catalogue, s, channels)).Take(150))
                {
                    if (InjectionPopulation.MeasureBright(planes, plates, absent, width, height, s.X, s.Y, scale, drawn) is not { } m)
                    {
                        continue;
                    }
                    var (ix, iy) = ((int)Math.Round(s.X), (int)Math.Round(s.Y));
                    var star = new InjectedStar(Half + (s.X - ix), Half + (s.Y - iy), m.Amplitudes, [.. drawn.Select((p, c) => p with { Outer = m.Halo[c] })], Saturated: false, []);
                    if (TileShape(Stamp(planes, ix, iy)) is not { } photo)
                    {
                        continue;
                    }
                    var own = Stamp(plates, ix, iy);
                    if (TileShape(StarInjection.Render(own, Size, Size, null, [star], floors, new Random(1)).Planes) is not { } twin)
                    {
                        continue;
                    }
                    var (ox, oy) = (rng.Next(Half + 1, width - Half - 2), rng.Next(Half + 1, height - Half - 2));
                    if (TileShape(StarInjection.Render(Stamp(plates, ox, oy), Size, Size, null, [star], floors, new Random(1)).Planes) is not { } moved)
                    {
                        continue;
                    }
                    for (var c = 0; c < channels; c++)
                    {
                        photos[c].Add(photo[c]);
                        backs[c].Add(twin[c]);
                        moves[c].Add(moved[c]);
                        grounds[c].Add(PlateRings(own[c], star.X, star.Y, m.Amplitudes[c]));
                    }
                }
                output.WriteLine($"  significance {lo} to {hi}: {photos[0].Count} stars, median photo over median twin at 1 to 8 px");
                for (var c = 0; c < channels; c++)
                {
                    output.WriteLine($"    {"RGB"[c]} put back {OverMedians(photos[c], backs[c])}   elsewhere {OverMedians(photos[c], moves[c])}   photo, % of core {Percent(photos[c])}   plate under it, % of core {Percent(grounds[c])}");
                }
            }
        }
    }

    // No other catalogued star of more than a tenth of its amplitude within 12 px on either axis.
    private static bool Alone(ImmutableArray<FittedStar> catalogue, FittedStar s, int channels)
        => !catalogue.Any(n => n.X != s.X && Math.Abs(n.X - s.X) < 12 && Math.Abs(n.Y - s.Y) < 12
            && n.ChannelAmplitudes.Length == channels && n.ChannelAmplitudes.Max() > 0.1f * s.ChannelAmplitudes.Max());

    // The ratio of the two medians, never the median of the ratios: past 5 px a star's light is under its noise, and a ratio of two
    // independent noisy readings has its median pulled to zero.
    private static string OverMedians(List<double[]> photo, List<double[]> twin)
        => string.Join(" ", Enumerable.Range(1, Rings - 1).Select(k => (MedianAt(photo, k) / MedianAt(twin, k)).ToString("F2", CultureInfo.InvariantCulture).PadLeft(5)));

    private static string Percent(List<double[]> rows)
        => string.Join(" ", Enumerable.Range(1, Rings - 1).Select(k => (100 * MedianAt(rows, k)).ToString("F2", CultureInfo.InvariantCulture).PadLeft(6)));

    private static double MedianAt(List<double[]> rows, int k) => Median([.. rows.Select(r => r[k])]);

    // What the starless plate holds under a star: ring medians at 0 to 8 px less the median of the same 21 px box past 8.5 px, over the star's amplitude.
    private static double[] PlateRings(float[] plate, double cx, double cy, double amplitude)
    {
        const int box = 10;
        var bins = Enumerable.Range(0, Rings).Select(static _ => new List<double>()).ToArray();
        var sky = new List<double>();
        for (var y = Half - box; y <= Half + box; y++)
        {
            for (var x = Half - box; x <= Half + box; x++)
            {
                var r = Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
                if (r > 8.5)
                {
                    sky.Add(plate[(y * Size) + x]);
                }
                if (r < Rings - 0.5)
                {
                    bins[(int)Math.Round(r)].Add(plate[(y * Size) + x]);
                }
            }
        }
        var ground = Median(sky);
        return [.. bins.Select(b => (Median(b) - ground) / amplitude)];
    }

    // sky.py's reading of a star in a training tile: a 21 px box, the centre from the luminance within 3 px, the sky the median past
    // 8.5 px, each ring's median over the mean within 1.2 px. Null where a channel has no core above its sky.
    private static double[][]? TileShape(float[][] stamp)
    {
        const int box = 10;
        var lum = new double[Size * Size];
        foreach (var plane in stamp)
        {
            for (var i = 0; i < lum.Length; i++)
            {
                lum[i] += plane[i] / stamp.Length;
            }
        }
        var all = new List<double>();
        for (var y = -box; y <= box; y++)
        {
            for (var x = -box; x <= box; x++)
            {
                all.Add(lum[((Half + y) * Size) + Half + x]);
            }
        }
        var level = Median(all);
        var (sum, sx, sy) = (0.0, 0.0, 0.0);
        for (var y = -2; y <= 2; y++)
        {
            for (var x = -2; x <= 2; x++)
            {
                var v = Math.Max(0.0, lum[((Half + y) * Size) + Half + x] - level);
                (sum, sx, sy) = (sum + v, sx + (v * x), sy + (v * y));
            }
        }
        if (!(sum > 0))
        {
            return null;
        }
        var (cx, cy) = (sx / sum, sy / sum);
        var shapes = new double[stamp.Length][];
        for (var c = 0; c < stamp.Length; c++)
        {
            var bins = Enumerable.Range(0, Rings).Select(static _ => new List<double>()).ToArray();
            var (sky, core) = (new List<double>(), new List<double>());
            for (var y = -box; y <= box; y++)
            {
                for (var x = -box; x <= box; x++)
                {
                    var r = Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
                    double v = stamp[c][((Half + y) * Size) + Half + x];
                    if (r < 1.2)
                    {
                        core.Add(v);
                    }
                    if (r > 8.5)
                    {
                        sky.Add(v);
                    }
                    if (r < Rings - 0.5)
                    {
                        bins[(int)Math.Round(r)].Add(v);
                    }
                }
            }
            var ground = Median(sky);
            var peak = core.Average() - ground;
            if (!(peak > 0))
            {
                return null;
            }
            shapes[c] = [.. bins.Select(b => (Median(b) - ground) / peak)];
        }
        return shapes;
    }

    private static List<double[]>[] NewRows(int channels) => [.. Enumerable.Range(0, channels).Select(static _ => new List<double[]>())];

    private static void Add(List<double[]>[] rows, double[][] source, InjectedStar star, float[][] empty, double[] floors)
    {
        var render = StarInjection.Render(empty, Size, Size, null, [star], floors, new Random(1));
        for (var c = 0; c < rows.Length; c++)
        {
            var shape = Shape(render.Planes[c], star.X, star.Y);
            rows[c].Add([.. source[c].Zip(shape, static (a, b) => a / b)]);
        }
    }

    private static string Line(List<double[]> rows) => string.Join(" ", Enumerable.Range(1, Rings - 1).Select(k =>
    {
        var v = rows.Select(r => r[k]).Where(double.IsFinite).Order().ToArray();
        return v.Length == 0 ? "  nan" : v[v.Length / 2].ToString("F2", CultureInfo.InvariantCulture).PadLeft(5);
    }));

    // Ring medians at 0 to 8 px less a 13 to 21 px median, over the mean of the pixels within 1.2 px: a star's shape, its brightness out.
    private static double[] Shape(float[] plane, double cx, double cy)
    {
        var bins = Enumerable.Range(0, Rings).Select(static _ => new List<double>()).ToArray();
        var (sky, core) = (new List<double>(), new List<double>());
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var r = Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
                double v = plane[(y * Size) + x];
                if (r < 1.2)
                {
                    core.Add(v);
                }
                if (r is > 13 and < 21)
                {
                    sky.Add(v);
                }
                else if (r < Rings - 0.5)
                {
                    bins[(int)Math.Round(r)].Add(v);
                }
            }
        }
        var level = Median(sky);
        var peak = core.Average() - level;
        return [.. bins.Select(b => (Median(b) - level) / peak)];
    }

    private static double Median(List<double> v)
    {
        v.Sort();
        return v.Count == 0 ? double.NaN : 0.5 * (v[v.Count / 2] + v[(v.Count - 1) / 2]);
    }
}
