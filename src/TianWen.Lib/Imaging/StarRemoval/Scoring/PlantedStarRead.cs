using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace TianWen.Lib.Imaging.StarRemoval.Scoring;

/// <summary>One frame as <c>plant_read.py</c> loaded it: float64, NaN read as 0 and an infinity as the largest double, one plane.</summary>
internal sealed class PlantFrame(double[] data, int width, int height)
{
    public double[] Data { get; } = data;

    public int Width { get; } = width;

    public int Height { get; } = height;

    /// <summary>
    /// <c>np.nan_to_num</c> of the image in double, then three planes or more as numpy's axis-0 mean of the first three
    /// (<c>((p0 + p1) + p2) / 3</c>), fewer as the mean of what there is, one plane as it is.
    /// </summary>
    public static PlantFrame From(Image image)
    {
        var (width, height) = (image.Width, image.Height);
        var planes = Math.Min(image.ChannelCount, 3);
        var data = new double[width * height];
        for (var c = 0; c < planes; c++)
        {
            var plane = image.GetChannel(c).Data;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var v = NanToNum(plane[y, x]);
                    var i = (y * width) + x;
                    data[i] = c == 0 ? v : data[i] + v;
                }
            }
        }
        if (planes > 1)
        {
            for (var i = 0; i < data.Length; i++)
            {
                data[i] /= planes;
            }
        }
        return new PlantFrame(data, width, height);
    }

    private static double NanToNum(double v) => double.IsNaN(v) ? 0.0 : double.IsPositiveInfinity(v) ? double.MaxValue : double.IsNegativeInfinity(v) ? -double.MaxValue : v;
}

/// <summary>The planted frame, plant list and plate of one seed.</summary>
internal sealed record PlantSeedInput(int Seed, PlantFrame Planted, PlantFrame Plate, IReadOnlyList<Plant> Plants);

/// <summary>
/// The planted-star test's read (#2742, was <c>plant_read.py</c>): how much of each planted star a remover took, by where it
/// was planted. T is the planted light (planted master less master); what the remover took is T less the change of its plate;
/// per plant the taken light in a 2 px disc less its ring median 5 to 9 px out, over T's own. Printed in the script's wording.
/// </summary>
public static class PlantedStarRead
{
    private const int Half = 9;
    private const int Box = (2 * Half) + 1;

    private static readonly int[] DiscIndex = MaskIndex(static r2 => r2 <= 4);
    private static readonly int[] RingIndex = MaskIndex(static r2 => r2 >= 25 && r2 <= 81);

    private static int[] MaskIndex(Func<int, bool> keep)
    {
        var list = new List<int>();
        for (var y = -Half; y <= Half; y++)
        {
            for (var x = -Half; x <= Half; x++)
            {
                if (keep((x * x) + (y * y)))
                {
                    list.Add(((y + Half) * Box) + x + Half);
                }
            }
        }
        return [.. list];
    }

    /// <summary>Reads every file of <paramref name="set"/> and returns the block's lines.</summary>
    /// <exception cref="InvalidDataException">A file is unreadable, a list does not parse, or a plant cannot be read.</exception>
    public static string[] Run(PlantSet set)
    {
        var lists = set.Seeds.Select(static s => Plant.ReadList(s.Plants)).ToArray();
        var master = LoadFrame(set.Master);
        var masterPlate = LoadFrame(set.MasterPlate);
        var seeds = new List<PlantSeedInput>();
        for (var i = 0; i < set.Seeds.Count; i++)
        {
            var s = set.Seeds[i];
            seeds.Add(new PlantSeedInput(s.Seed, LoadFrame(s.Planted), LoadFrame(s.Plate), lists[i]));
        }
        return Block(set.Label, master, masterPlate, seeds);
    }

    /// <summary>The read block, then the bins block, as the verb prints them.</summary>
    internal static string[] Block(string label, PlantFrame master, PlantFrame masterPlate, IReadOnlyList<PlantSeedInput> seeds)
    {
        var rows = ReadRows(master, masterPlate, seeds);
        return [.. Format(label, rows), .. BinsLines(label, master, rows)];
    }

    private static PlantFrame LoadFrame(string path)
        => Image.TryReadFitsFile(path, out var image) ? PlantFrame.From(image) : throw new InvalidDataException($"Failed to read FITS file: {path}");

    /// <summary>The block <c>plant_read.py</c> printed, line for line.</summary>
    internal static string[] Lines(string label, PlantFrame master, PlantFrame masterPlate, IReadOnlyList<PlantSeedInput> seeds)
        => Format(label, ReadRows(master, masterPlate, seeds));

    private static List<Row> ReadRows(PlantFrame master, PlantFrame masterPlate, IReadOnlyList<PlantSeedInput> seeds)
    {
        var noise = SkyNoise(master);
        if (noise == 0)
        {
            throw new InvalidDataException("The master's sky noise is zero.");
        }
        var rows = new List<Row>();
        foreach (var seed in seeds)
        {
            foreach (var frame in new[] { seed.Planted, seed.Plate, masterPlate })
            {
                if (frame.Width != master.Width || frame.Height != master.Height)
                {
                    throw new InvalidDataException($"Seed {seed.Seed}: a frame is {frame.Width} x {frame.Height}, the master {master.Width} x {master.Height}.");
                }
            }
            var width = master.Width;
            var t = new double[Box * Box];
            var took = new double[Box * Box];
            var planted = new double[Box * Box];
            for (var p = 0; p < seed.Plants.Count; p++)
            {
                var plant = seed.Plants[p];
                var name = $"seed {seed.Seed}, plant {p + 1} (x {plant.X}, y {plant.Y})";
                if (plant.X - Half < 0 || plant.Y - Half < 0 || plant.X + Half >= master.Width || plant.Y + Half >= master.Height)
                {
                    throw new InvalidDataException($"The {name} has its {Box} x {Box} box outside the {master.Width} x {master.Height} frame.");
                }
                if (plant.LocalNoise == 0)
                {
                    throw new InvalidDataException($"The {name} has a local noise of zero.");
                }
                for (var by = 0; by < Box; by++)
                {
                    for (var bx = 0; bx < Box; bx++)
                    {
                        var i = ((plant.Y - Half + by) * width) + plant.X - Half + bx;
                        var k = (by * Box) + bx;
                        planted[k] = seed.Planted.Data[i];
                        t[k] = planted[k] - master.Data[i];
                        took[k] = t[k] - (seed.Plate.Data[i] - masterPlate.Data[i]);
                    }
                }
                var tLight = RowLight(t);
                if (tLight == 0)
                {
                    throw new InvalidDataException($"The {name} has no planted light (planted less master is zero in its disc).");
                }
                rows.Add(new Row(plant.Kind == "bright", plant.Kind == "dark", plant.Light, plant.Light / plant.LocalNoise, plant.Level,
                    RowLight(took) / tLight, seed.Seed, RowLight(planted) / noise, plant.LocalNoise, plant.X, plant.Y));
            }
        }
        return rows;
    }

    /// <summary><c>1.4826 * median(|diff(m[::3], axis=1)|) / sqrt(2)</c>.</summary>
    internal static double SkyNoise(PlantFrame m)
    {
        var rows = (m.Height + 2) / 3;
        var diffs = new double[rows * Math.Max(m.Width - 1, 0)];
        var n = 0;
        for (var y = 0; y < m.Height; y += 3)
        {
            for (var x = 1; x < m.Width; x++)
            {
                diffs[n++] = Math.Abs(m.Data[(y * m.Width) + x] - m.Data[(y * m.Width) + x - 1]);
            }
        }
        return 1.4826 * NumpyParity.MedianInPlace(diffs.AsSpan(0, n)) / Math.Sqrt(2);
    }

    private static double RowLight(double[] box)
    {
        var ring = new double[RingIndex.Length];
        for (var i = 0; i < ring.Length; i++)
        {
            ring[i] = box[RingIndex[i]];
        }
        var median = NumpyParity.MedianInPlace(ring);
        var disc = new double[DiscIndex.Length];
        for (var i = 0; i < disc.Length; i++)
        {
            disc[i] = box[DiscIndex[i]] - median;
        }
        return NumpyParity.Sum(disc);
    }

    internal readonly record struct Row(bool Bright, bool Dark, double Light, double Local, double Level, double Taken, int Seed, double Appears, double Texture, int X, int Y)
    {
        public double Ground { get; init; }
    }

    private static string I3(int v) => v.ToString(CultureInfo.InvariantCulture).PadLeft(3);

    private static string Part(IEnumerable<Row> all, Func<Row, bool> sel)
    {
        var rows = all.Where(sel).ToArray();
        if (rows.Length < 5)
        {
            return $"n {I3(rows.Length)} taken    - left     -  ";
        }
        var median = NumpyParity.Median(rows.Select(static r => r.Taken).ToArray());
        var left = ((double)rows.Count(static r => r.Taken < 0.5) / rows.Length) * 100;
        return $"n {I3(rows.Length)} taken {PythonFormat.Fixed(median, 2, 5)} left {PythonFormat.Fixed(left, 1, 5)} %";
    }

    private static string Left(IEnumerable<Row> all, Func<Row, bool> sel)
    {
        var rows = all.Where(sel).ToArray();
        return rows.Length < 5 ? "-" : PythonFormat.Fixed(((double)rows.Count(static r => r.Taken < 0.5) / rows.Length) * 100, 1) + " %";
    }

    private static string[] Format(string label, List<Row> rows)
    {
        var lines = new List<string>();
        var seeds = rows.Select(static r => r.Seed).Distinct().Order().ToArray();
        lines.Add($"{label}: {rows.Count} plants over seeds [{string.Join(", ", seeds)}]");
        string Both(Func<Row, bool> extra) => $"bright {Part(rows, r => r.Bright && extra(r))} | dark {Part(rows, r => r.Dark && extra(r))}";
        lines.Add("  all                         " + Both(static _ => true));
        foreach (var s in seeds)
        {
            lines.Add($"  seed {s}                      " + Both(r => r.Seed == s));
        }
        lines.Add("  by the light planted, sky sigma:");
        foreach (var (lo, hi) in new[] { (7, 20), (20, 50), (50, 150) })
        {
            lines.Add($"    {I3(lo)} to {I3(hi)}                " + Both(r => r.Light >= lo && r.Light < hi));
        }
        lines.Add("  by the light planted in the spot's LOCAL noise:");
        foreach (var (lo, hi) in new[] { (2, 7), (7, 20), (20, 50), (50, 150) })
        {
            lines.Add($"    {I3(lo)} to {I3(hi)}                " + Both(r => r.Local >= lo && r.Local < hi));
        }
        lines.Add("  bright plants of 20 to 150 sky sigma by the nebula's level under them, sky sigma:");
        foreach (var (lo, hi) in new[] { (20, 40), (40, 80), (80, 1_000_000_000) })
        {
            var to = hi > 100_000_000 ? "more" : hi.ToString(CultureInfo.InvariantCulture).PadLeft(4);
            lines.Add($"    {I3(lo)} to {to}              " + Part(rows, r => r.Bright && r.Level >= lo && r.Level < hi && r.Light >= 20));
        }
        lines.Add("  dark plants by the light as it APPEARS on the planted master (as a real star is selected):");
        foreach (var (lo, hi) in new[] { (7, 20), (20, 50), (50, 150) })
        {
            lines.Add($"    {I3(lo)} to {I3(hi)}                " + Part(rows, r => r.Dark && r.Appears >= lo && r.Appears < hi));
        }
        bool InRange(Row r) => r.Light >= 20 && r.Light < 150;
        lines.Add($"planted {label} bright n {rows.Count(r => InRange(r) && r.Bright)} left {Left(rows, r => InRange(r) && r.Bright)} | dark n {rows.Count(r => InRange(r) && r.Dark)} left {Left(rows, r => InRange(r) && r.Dark)}");
        return [.. lines];
    }

    private static readonly (double Lo, double Hi, string Edge)[] GroundBins = [(0, 0.15, "0.15"), (0.15, 0.30, "0.3"), (0.30, 0.45, "0.45"), (0.45, 9, "more")];
    private static readonly (double Lo, double Hi)[] TextureBins = [(0, 1.5), (1.5, 3.0), (3.0, 1e9)];

    /// <summary>
    /// The ground in the net's units (was <c>r16t_plant_bins.py</c>): every finite non-zero pixel of the master sets the 1e-5
    /// quantile black point and the MTF to a 0.25 median (an exact zero anywhere is dropped, not only the canvas ring), the
    /// stretched master is low-passed at 4 px and read at each plant. Returns the plants' rows with <c>Ground</c> filled.
    /// </summary>
    private static (double BlackPoint, double Beta, List<Row> Rows) WithGround(PlantFrame master, List<Row> rows)
    {
        var kept = new List<double>(master.Data.Length);
        foreach (var d in master.Data)
        {
            if (double.IsFinite(d) && d != 0)
            {
                kept.Add(d);
            }
        }
        if (kept.Count == 0)
        {
            throw new InvalidDataException("The master has no finite non-zero pixel, so it has no ground.");
        }
        var v = kept.ToArray();
        var bp = NumpyParity.Quantile(v, 1e-5);
        for (var i = 0; i < v.Length; i++)
        {
            v[i] -= bp;
        }
        var md = NumpyParity.MedianInPlace(v);
        var beta = md * (0.25 - 1) / ((0.25 * ((2 * md) - 1)) - md);
        var stretched = new double[master.Data.Length];
        for (var i = 0; i < stretched.Length; i++)
        {
            var x = Math.Clamp(master.Data[i] - bp, 0, 1);
            stretched[i] = (beta - 1) * x / ((((2 * beta) - 1) * x) - beta);
        }
        var ground = NumpyParity.GaussianFilter(stretched, master.Width, master.Height, 4.0);
        return (bp, beta, [.. rows.Select(r => r with { Ground = ground[(r.Y * master.Width) + r.X] })]);
    }

    private static string BinPart(IEnumerable<Row> all, Func<Row, bool> sel)
    {
        var rows = all.Where(sel).ToArray();
        if (rows.Length < 5)
        {
            return $"n {I3(rows.Length)} left     -  ";
        }
        return $"n {I3(rows.Length)} left {PythonFormat.Fixed(((double)rows.Count(static r => r.Taken < 0.5) / rows.Length) * 100, 1, 5)} %";
    }

    /// <summary>The block <c>r16t_plant_bins.py</c> printed: the plants of 20 to 150 sky sigma by the ground under them and by the spot's texture.</summary>
    internal static string[] BinsLines(string label, PlantFrame master, List<Row> rows)
    {
        var (bp, beta, grounded) = WithGround(master, rows);
        var lines = new List<string>
        {
            $"{label}: {grounded.Count} plants; ground in the net's units (black point {PythonFormat.General(bp, 4)}, MTF {PythonFormat.Fixed(beta, 4)} to a 0.25 median, 4 px low-pass)",
            "  plants of 20 to 150 sky sigma by the ground under them:",
        };
        var inRange = grounded.Where(static r => r.Light >= 20 && r.Light < 150).ToArray();
        string Both(IEnumerable<Row> g) => $"bright {BinPart(g, static r => r.Bright)} | dark {BinPart(g, static r => r.Dark)}";
        foreach (var (lo, hi, _) in GroundBins)
        {
            var g = inRange.Where(r => r.Ground >= lo && r.Ground < hi).ToArray();
            lines.Add($"    {PythonFormat.Fixed(lo, 2, 4)} to {(hi > 1 ? "more" : PythonFormat.Fixed(hi, 2, 4))}        {Both(g)}");
        }
        lines.Add("  plants of 20 to 150 sky sigma by the spot's texture (local noise over the sky's):");
        foreach (var (lo, hi) in TextureBins)
        {
            var g = inRange.Where(r => r.Texture >= lo && r.Texture < hi).ToArray();
            lines.Add($"    {PythonFormat.Fixed(lo, 1, 4)} to {(hi > 1e8 ? "more" : PythonFormat.Fixed(hi, 1, 4))}         {Both(g)}");
        }
        var bright = inRange.Where(static r => r.Bright).ToArray();
        lines.Add($"ground-binned {label} bright n {bright.Length}: " + string.Join("; ",
            GroundBins.Select(b => $"{PythonFormat.Fixed(b.Lo, 2)}-{b.Edge} {BinPart(bright, r => r.Ground >= b.Lo && r.Ground < b.Hi)}")));
        return [.. lines];
    }
}
