using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Sources;

namespace TianWen.Lib.Imaging.StarRemoval.Scoring;

/// <summary>One of the input's compact stars as the check reads it: the table's centroid and peak over the noise.</summary>
public readonly record struct CheckStar(double X, double Y, double PeakSnr);

/// <summary>
/// What the star check reads off the INPUT master (#2693): its three planes, each plane's background and noise maps from
/// the source detector <c>tianwen image sources</c> runs (5 sigma, the map's default mesh), and the compact sources found
/// on green, at least 30 px inside every edge. The positions and peaks are the values the detector's table writes
/// (<see cref="SourceDetectionWriter.PositionText"/>, <see cref="SourceDetectionWriter.PeakSnrText"/>), which is what the
/// scorecard's Python read from it, so the check sees the same stars to the last digit.
/// </summary>
public sealed class StarCheckInput
{
    /// <summary>The detection the check's rows were defined on: <c>image sources --sigma 5</c>.</summary>
    public const float DetectionSigma = 5f;

    /// <summary>How far inside every edge a star must stand (the check's 49 px windows fit).</summary>
    public const double EdgeMargin = 30.0;

    private readonly BackgroundMap[] _maps;
    private readonly SegmentationMap[] _segments;

    private StarCheckInput(string name, int width, int height, float[][] data, float[][] background, float[][] rms,
        ImmutableArray<CheckStar> stars, BackgroundMap[] maps, SegmentationMap[] segments)
    {
        Name = name;
        Width = width;
        Height = height;
        Data = data;
        Background = background;
        Rms = rms;
        Stars = stars;
        _maps = maps;
        _segments = segments;
    }

    /// <summary>The input's file name, as the first line says it.</summary>
    public string Name { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>The input's three planes, row-major.</summary>
    public float[][] Data { get; }

    /// <summary>Each plane's background, interpolated to every pixel.</summary>
    public float[][] Background { get; }

    /// <summary>Each plane's noise, interpolated to every pixel.</summary>
    public float[][] Rms { get; }

    /// <summary>The compact sources on green, in the detector's order, inside the edge margin.</summary>
    public ImmutableArray<CheckStar> Stars { get; }

    /// <summary>
    /// Detects on each of <paramref name="master"/>'s three planes (a mono master is three copies of its plane, detected
    /// once). <paramref name="name"/> is the file name the first line names.
    /// </summary>
    public static StarCheckInput Detect(Image master, string name)
    {
        var (width, height) = (master.Width, master.Height);
        var data = new float[3][];
        var background = new float[3][];
        var rms = new float[3][];
        var maps = new BackgroundMap[3];
        var segments = new SegmentationMap[3];
        var options = new SourceDetectionOptions(ThresholdSigma: DetectionSigma);
        for (var c = 0; c < 3; c++)
        {
            data[c] = master.GetChannelSpan(master.ChannelCount == 1 ? 0 : c).ToArray();
            if (master.ChannelCount == 1 && c > 0)
            {
                (background[c], rms[c], maps[c], segments[c]) = (background[0], rms[0], maps[0], segments[0]);
                continue;
            }
            maps[c] = BackgroundMap.Estimate(data[c], width, height, BackgroundMapOptions.Default);
            segments[c] = SourceSegmentation.Detect(data[c], width, height, maps[c], options);
            background[c] = new float[width * height];
            rms[c] = new float[width * height];
            maps[c].FillBackground(background[c]);
            maps[c].FillRms(rms[c]);
        }

        var stars = ImmutableArray.CreateBuilder<CheckStar>();
        foreach (var s in segments[1].Segments)
        {
            if (!s.IsCompact)
            {
                continue;
            }
            var x = double.Parse(SourceDetectionWriter.PositionText(s.XCentroid), CultureInfo.InvariantCulture);
            var y = double.Parse(SourceDetectionWriter.PositionText(s.YCentroid), CultureInfo.InvariantCulture);
            var snr = double.Parse(SourceDetectionWriter.PeakSnrText(s, maps[1]), CultureInfo.InvariantCulture);
            if (x > EdgeMargin && x < width - EdgeMargin && y > EdgeMargin && y < height - EdgeMargin)
            {
                stars.Add(new CheckStar(x, y, snr));
            }
        }
        return new StarCheckInput(name, width, height, data, background, rms, stars.ToImmutable(), maps, segments);
    }

    /// <summary>
    /// Writes each plane's background and noise maps and its source table into <paramref name="directory"/> under the
    /// names <c>image sources</c> gave them for the plane <c>&lt;stem&gt;_c&lt;n&gt;.fits</c>, which the Gaia checks read
    /// (<c>gaia_remover_check.py</c>, <c>gaia_compact.py</c>). Returns the paths written.
    /// </summary>
    public async Task<IReadOnlyList<string>> WriteMapsAsync(string directory, string stem, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(directory);
        var written = new List<string>();
        for (var c = 0; c < 3; c++)
        {
            var plane = Path.Combine(directory, $"{stem}_c{c}.fits");
            var bg = SourceDetectionWriter.SidecarPath(plane, SourceDetectionWriter.BackgroundSuffix, directory);
            var noise = SourceDetectionWriter.SidecarPath(plane, SourceDetectionWriter.RmsSuffix, directory);
            var table = SourceDetectionWriter.SidecarPath(plane, SourceDetectionWriter.TableSuffix, directory);
            SourceDetectionWriter.WriteMap(bg, SourceDetectionWriter.BackgroundToImage(_maps[c]), SourceDetectionWriter.BackgroundMapKind, null);
            SourceDetectionWriter.WriteMap(noise, SourceDetectionWriter.RmsToImage(_maps[c]), SourceDetectionWriter.RmsMapKind, null);
            await SourceDetectionWriter.WriteTableAsync(table, _segments[c], _maps[c], null, cancellationToken);
            written.AddRange([bg, noise, table]);
        }
        return written;
    }
}

/// <summary>
/// A star remover's plate of a whole real master, judged against the INPUT's own background, never against a ring the
/// remover also touched (#2693; the scorecard's <c>remover_check2.py</c>, whose arithmetic this keeps to the bit, so its
/// lines are the ones the guards' bars were set against). Per star, per channel, the plate less its own level just outside
/// the star (the 16-24 px annulus's median, other sources' cores masked), in the noise map's sigma, averaged inside 6 px:
/// dug under -0.5, light left over +0.5, else flat; the old ring-relative verdict beside it; the background SMOOTH-BRIGHT
/// where the input's background stands 1.5 sigma over the frame's sky; CROWDED where 3 or more sources lie within 15 px.
/// Then the flux the remover took from isolated stars, the field light it took per 128 px cell, and per cell the plate's
/// blotch-scale structure (a 3 px mean less a 25 px median, its MAD) and its level against the input's background.
/// </summary>
public static class StarlessStarCheck
{
    private const int Half = 24;
    private const int Cell = 128;
    private static readonly (double Lo, double Hi)[] Bands = [(20, 100), (100, 1000), (1000, 1e12)];

    /// <summary>The check's first line: the input, its star count and the frame's sky (the median of green's background).</summary>
    public static string Header(StarCheckInput input)
        => $"{input.Name}: {input.Stars.Length} stars (compact, 5 sigma, green), frame sky {PythonFormat.General(SkyLevel(input), 4)}";

    /// <summary>The frame's sky: numpy's median of green's background map.</summary>
    public static double SkyLevel(StarCheckInput input)
    {
        var values = new double[input.Background[1].Length];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = input.Background[1][i];
        }
        return NumpyParity.MedianInPlace(values);
    }

    /// <summary>The lines of one plate (a blank line, then the label and its rows), in <c>remover_check2.py</c>'s wording.</summary>
    public static IReadOnlyList<string> Lines(StarCheckInput input, string label, Image plate, int workers = 0)
    {
        var (width, height) = (input.Width, input.Height);
        if (plate.Width != width || plate.Height != height)
        {
            throw new ArgumentException($"The plate is {plate.Width}x{plate.Height}, the input {width}x{height}.", nameof(plate));
        }
        var st = new float[3][];
        for (var c = 0; c < 3; c++)
        {
            st[c] = plate.GetChannelSpan(plate.ChannelCount == 1 ? 0 : c).ToArray();
        }
        var stars = input.Stars;
        var skyLevel = SkyLevel(input);
        var crowd = Neighbours(stars, 15.0, minusSelf: true);
        var lines = new List<string> { string.Empty, $"  {label}" };

        // Per star: the verdicts and the colour of the inner disc.
        var verdict = new List<char>();
        var old = new List<char>();
        var smooth = new List<bool>();
        var colour = new List<double[]>();
        var used = new List<int>();
        var keep = new bool[(2 * Half) + 1, (2 * Half) + 1];
        var selected = new List<double>();
        var near = Grid(stars, NearReach);
        for (var k = 0; k < stars.Length; k++)
        {
            var (x, y, _) = stars[k];
            var ix = RoundHalfEven(x);
            var iy = RoundHalfEven(y);
            // The annulus, with every nearby source's 5 px core masked (the star itself among them).
            var count = 0;
            for (var dy = -Half; dy <= Half; dy++)
            {
                for (var dx = -Half; dx <= Half; dx++)
                {
                    var r2 = (dx * dx) + (dy * dy);
                    keep[dy + Half, dx + Half] = r2 >= 16 * 16 && r2 < 24 * 24;
                }
            }
            foreach (var j in Around(near, stars[k], NearReach))
            {
                var o = stars[j];
                if (Math.Abs(o.X - x) < NearReach && Math.Abs(o.Y - y) < NearReach)
                {
                    var ox = o.X - ix;
                    var oy = o.Y - iy;
                    for (var dy = -Half; dy <= Half; dy++)
                    {
                        for (var dx = -Half; dx <= Half; dx++)
                        {
                            if (keep[dy + Half, dx + Half] && Hypot(dx - ox, dy - oy) < 5)
                            {
                                keep[dy + Half, dx + Half] = false;
                            }
                        }
                    }
                }
            }
            foreach (var kept in keep)
            {
                count += kept ? 1 : 0;
            }
            if (count < 40)
            {
                continue;
            }
            var reference = new double[3];
            var sig = new double[3];
            var inner = new double[3];
            for (var c = 0; c < 3; c++)
            {
                selected.Clear();
                for (var dy = -Half; dy <= Half; dy++)
                {
                    for (var dx = -Half; dx <= Half; dx++)
                    {
                        if (keep[dy + Half, dx + Half])
                        {
                            selected.Add(st[c][((iy + dy) * width) + ix + dx]);
                        }
                    }
                }
                reference[c] = NumpyParity.MedianInPlace(selected.ToArray());
                sig[c] = input.Rms[c][(iy * width) + ix];
                selected.Clear();
                Disc(st[c], width, ix, iy, static r2 => r2 < 36, selected);
                inner[c] = (NumpyParity.Mean(selected.ToArray()) - reference[c]) / sig[c];
            }
            verdict.Add(Verdict(inner, 0.5));

            // The old ring check: green's 3x3 core against its own 6-10 px ring, in sigma.
            selected.Clear();
            Disc(st[1], width, ix, iy, static (r2, dx, dy) => Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1, selected, sig[1]);
            var core = NumpyParity.Mean(selected.ToArray());
            selected.Clear();
            Disc(st[1], width, ix, iy, static (r2, dx, dy) => r2 >= 36 && r2 <= 100, selected, sig[1]);
            var o3 = core - NumpyParity.MedianInPlace(selected.ToArray());
            old.Add(o3 < -1 ? 'd' : o3 > 1 ? 'l' : 'f');
            smooth.Add((input.Background[1][(iy * width) + ix] - skyLevel) / sig[1] > 1.5);
            colour.Add(inner);
            used.Add(k);
        }

        foreach (var (name, wantSmooth) in new[] { ("dark sky", false), ("smooth-bright background", true) })
        {
            foreach (var (lo, hi) in Bands)
            {
                var sel = new List<int>();
                for (var j = 0; j < used.Count; j++)
                {
                    var snr = stars[used[j]].PeakSnr;
                    if (smooth[j] == wantSmooth && snr >= lo && snr < hi)
                    {
                        sel.Add(j);
                    }
                }
                if (sel.Count < 5)
                {
                    continue;
                }
                var dugColour = new double[3];
                var dug = sel.FindAll(j => verdict[j] == 'd');
                for (var c = 0; c < 3; c++)
                {
                    if (dug.Count == 0)
                    {
                        dugColour[c] = double.NaN;
                        continue;
                    }
                    var values = new double[dug.Count];
                    for (var i = 0; i < values.Length; i++)
                    {
                        values[i] = colour[dug[i]][c];
                    }
                    dugColour[c] = NumpyParity.MedianInPlace(values);
                }
                var hiText = hi < 1e11 ? hi.ToString(CultureInfo.InvariantCulture) : "max";
                lines.Add($"    {name,-25} SNR {lo.ToString(CultureInfo.InvariantCulture),4}-{hiText,-5} n {sel.Count,5}: " +
                          $"flat {Share(sel, verdict, 'f')} %, dug {Share(sel, verdict, 'd')} %, left {Share(sel, verdict, 'l')} % " +
                          $"(old ring check: flat {Share(sel, old, 'f')} %); dug ones R/G/B " +
                          $"{PythonFormat.Fixed(dugColour[0], 2, plus: true)}/{PythonFormat.Fixed(dugColour[1], 2, plus: true)}/{PythonFormat.Fixed(dugColour[2], 2, plus: true)}");
            }
        }

        var crowded = new List<int>();
        for (var j = 0; j < used.Count; j++)
        {
            if (crowd[used[j]] >= 3)
            {
                crowded.Add(j);
            }
        }
        if (crowded.Count >= 5)
        {
            lines.Add($"    crowded (3+ within 15 px)  n {crowded.Count,5}: flat {Share(crowded, verdict, 'f')} %, " +
                      $"dug {Share(crowded, verdict, 'd')} %, left {Share(crowded, verdict, 'l')} %");
        }

        lines.AddRange(FluxLines(input, st, Neighbours(stars, 20.0, minusSelf: false)));
        lines.Add(FieldLine(input, st, skyLevel));
        lines.Add(BlotchLine(input, st, workers));
        return lines;
    }

    // The flux the remover took from each ISOLATED star of SNR 100 or more (no other source within 20 px): inside 10 px,
    // input less plate over input less its own 16-24 px annulus median, per colour; its percentiles by band.
    private static IEnumerable<string> FluxLines(StarCheckInput input, float[][] st, int[] within20)
    {
        var width = input.Width;
        var stars = input.Stars;
        var fractions = new List<double[]>();
        var annulus = new List<double>();
        var star = new List<double>();
        var took = new List<double>();
        for (var k = 0; k < stars.Length; k++)
        {
            var (x, y, snr) = stars[k];
            if (within20[k] != 1 || snr < 100)
            {
                continue;
            }
            var ix = RoundHalfEven(x);
            var iy = RoundHalfEven(y);
            var row = new double[4];
            row[0] = snr;
            var positive = true;
            for (var c = 0; c < 3; c++)
            {
                annulus.Clear();
                Disc(input.Data[c], width, ix, iy, static r2 => r2 >= 256 && r2 < 576, annulus);
                var background = NumpyParity.MedianInPlace(annulus.ToArray());
                star.Clear();
                took.Clear();
                for (var dy = -Half; dy <= Half; dy++)
                {
                    for (var dx = -Half; dx <= Half; dx++)
                    {
                        if ((dx * dx) + (dy * dy) < 100)
                        {
                            var at = ((iy + dy) * width) + ix + dx;
                            double vIn = input.Data[c][at];
                            star.Add(vIn - background);
                            took.Add(vIn - st[c][at]);
                        }
                    }
                }
                var starSum = NumpyParity.Sum(star.ToArray());
                row[c + 1] = NumpyParity.Sum(took.ToArray()) / starSum;
                positive &= starSum > 0;
            }
            if (positive)
            {
                fractions.Add(row);
            }
        }
        foreach (var (lo, hi) in new[] { (100.0, 1000.0), (1000.0, 1e12) })
        {
            var f = fractions.FindAll(r => r[0] >= lo && r[0] < hi);
            if (f.Count < 5)
            {
                continue;
            }
            double Q(int column, double q)
            {
                var values = new double[f.Count];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = f[i][column];
                }
                return NumpyParity.PercentileInPlace(values, q);
            }
            var hiText = hi < 1e11 ? hi.ToString(CultureInfo.InvariantCulture) : "max";
            yield return $"    flux taken / star flux, isolated SNR {lo.ToString(CultureInfo.InvariantCulture)}-{hiText} (n {f.Count}): median R/G/B " +
                         $"{PythonFormat.Fixed(Q(1, 50), 2)}/{PythonFormat.Fixed(Q(2, 50), 2)}/{PythonFormat.Fixed(Q(3, 50), 2)}, " +
                         $"G p10-p90 {PythonFormat.Fixed(Q(2, 10), 2)}-{PythonFormat.Fixed(Q(2, 90), 2)}";
        }
    }

    // Per 128 px cell, the share of the input's green light above the frame's sky that the plate took, the densest tenth of
    // cells (by source count) against the sparsest half, and the whole frame's.
    private static string FieldLine(StarCheckInput input, float[][] st, double skyLevel)
    {
        var (width, height) = (input.Width, input.Height);
        var g = input.Data[1];
        var shares = new List<(double Sources, double Share)>();
        var above = new double[Cell * Cell];
        var took = new double[Cell * Cell];
        for (var y0 = 0; y0 < height - Cell; y0 += Cell)
        {
            for (var x0 = 0; x0 < width - Cell; x0 += Cell)
            {
                var i = 0;
                for (var y = y0; y < y0 + Cell; y++)
                {
                    for (var x = x0; x < x0 + Cell; x++, i++)
                    {
                        double v = g[(y * width) + x];
                        above[i] = v - skyLevel;
                        took[i] = v - st[1][(y * width) + x];
                    }
                }
                var a = NumpyParity.Sum(above);
                if (a > 0)
                {
                    shares.Add((SourcesIn(input.Stars, x0, y0), NumpyParity.Sum(took) / a));
                }
            }
        }
        var (dense, sparse) = Split(shares.ConvertAll(static s => s.Sources));
        var whole = new double[g.Length];
        var wholeTook = new double[g.Length];
        for (var i = 0; i < g.Length; i++)
        {
            double v = g[i];
            whole[i] = v - skyLevel;
            wholeTook[i] = v - st[1][i];
        }
        return "    field light taken (green, above the frame sky): densest tenth of cells " +
               $"{PythonFormat.Fixed(MedianOf(shares, dense, static s => s.Share) * 100, 0)} %, " +
               $"sparsest half {PythonFormat.Fixed(MedianOf(shares, sparse, static s => s.Share) * 100, 0)} %, " +
               $"whole frame {PythonFormat.Fixed(NumpyParity.NanSum(wholeTook) / NumpyParity.NanSum(whole) * 100, 0)} %";
    }

    // Per 128 px cell, the plate's green band-pass at blotch scale (a 3 px mean less a 25 px median of the plate, the
    // canvas ring filled with the plate's median first) as a MAD over the noise map, and the plate's level against the
    // input's background over the noise; a cell the ring reaches is left out.
    private static string BlotchLine(StarCheckInput input, float[][] st, int workers)
    {
        var (width, height) = (input.Width, input.Height);
        var g = st[1];
        var asDouble = new double[g.Length];
        for (var i = 0; i < g.Length; i++)
        {
            asDouble[i] = g[i];
        }
        var fill = NumpyParity.NanMedian(asDouble);
        var filled = new double[g.Length];
        for (var i = 0; i < g.Length; i++)
        {
            filled[i] = double.IsFinite(asDouble[i]) ? asDouble[i] : fill;
        }
        var mean = NumpyParity.UniformFilter(filled, width, height, 3);
        var median = NumpyParity.MedianFilter(filled, width, height, 25, workers);
        var cells = new List<(double Sources, double Blotch, double Haze)>();
        var band = new double[Cell * Cell];
        var noise = new double[Cell * Cell];
        var level = new double[Cell * Cell];
        for (var y0 = 0; y0 < height - Cell; y0 += Cell)
        {
            for (var x0 = 0; x0 < width - Cell; x0 += Cell)
            {
                var finite = true;
                var i = 0;
                for (var y = y0; y < y0 + Cell; y++)
                {
                    for (var x = x0; x < x0 + Cell; x++, i++)
                    {
                        var at = (y * width) + x;
                        band[i] = mean[at] - median[at];
                        noise[i] = input.Rms[1][at];
                        level[i] = asDouble[at] - input.Background[1][at];
                        finite &= double.IsFinite(band[i]) && double.IsFinite(asDouble[at]);
                    }
                }
                var cellNoise = NumpyParity.Median(noise);
                if (!finite)
                {
                    continue;
                }
                var bandMedian = NumpyParity.Median(band);
                var deviation = new double[band.Length];
                for (var j = 0; j < band.Length; j++)
                {
                    deviation[j] = Math.Abs(band[j] - bandMedian);
                }
                var blotch = 1.4826 * NumpyParity.MedianInPlace(deviation) / cellNoise;
                var haze = NumpyParity.Median(level) / cellNoise;
                cells.Add((SourcesIn(input.Stars, x0, y0), blotch, haze));
            }
        }
        var (dense, sparse) = Split(cells.ConvertAll(static c => c.Sources));
        return "    blotch-scale structure over the noise: densest tenth of cells " +
               $"{PythonFormat.Fixed(MedianOf(cells, dense, static c => c.Blotch), 2)}, sparsest half {PythonFormat.Fixed(MedianOf(cells, sparse, static c => c.Blotch), 2)}; " +
               $"level against the input background: densest {PythonFormat.Fixed(MedianOf(cells, dense, static c => c.Haze), 2, plus: true)}, " +
               $"sparsest {PythonFormat.Fixed(MedianOf(cells, sparse, static c => c.Haze), 2, plus: true)} sigma";
    }

    // The cells at or over the 90th percentile of the source count, and at or under its median.
    private static (bool[] Dense, bool[] Sparse) Split(List<double> sources)
    {
        var values = sources.ToArray();
        var p90 = NumpyParity.Percentile(values, 90);
        var p50 = NumpyParity.Percentile(values, 50);
        var dense = new bool[values.Length];
        var sparse = new bool[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            dense[i] = values[i] >= p90;
            sparse[i] = values[i] <= p50;
        }
        return (dense, sparse);
    }

    private static double MedianOf<T>(List<T> rows, bool[] which, Func<T, double> value)
    {
        var picked = new List<double>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (which[i])
            {
                picked.Add(value(rows[i]));
            }
        }
        return NumpyParity.MedianInPlace(picked.ToArray());
    }

    private static double SourcesIn(ImmutableArray<CheckStar> stars, int x0, int y0)
    {
        var n = 0;
        foreach (var s in stars)
        {
            if (s.X >= x0 && s.X < x0 + Cell && s.Y >= y0 && s.Y < y0 + Cell)
            {
                n++;
            }
        }
        return n;
    }

    // The share of the rows whose verdict is the one asked, in per cent, as the line prints it (5.1f).
    private static string Share(List<int> rows, List<char> verdicts, char wanted)
    {
        var n = 0;
        foreach (var j in rows)
        {
            n += verdicts[j] == wanted ? 1 : 0;
        }
        return PythonFormat.Fixed((double)n / rows.Count * 100, 1, 5);
    }

    // dug when any channel's mean is under -limit, left when any is over +limit, else flat; numpy's min and max are NaN
    // when any value is, and a NaN compares false, so a channel without a value reads flat.
    private static char Verdict(double[] inner, double limit)
    {
        foreach (var v in inner)
        {
            if (double.IsNaN(v))
            {
                return 'f';
            }
        }
        var (min, max) = (Math.Min(inner[0], Math.Min(inner[1], inner[2])), Math.Max(inner[0], Math.Max(inner[1], inner[2])));
        return min < -limit ? 'd' : max > limit ? 'l' : 'f';
    }

    // The window's values where the squared integer offset passes, in row-major order (numpy's boolean selection).
    private static void Disc(float[] plane, int width, int ix, int iy, Func<int, bool> where, List<double> into)
    {
        for (var dy = -Half; dy <= Half; dy++)
        {
            for (var dx = -Half; dx <= Half; dx++)
            {
                if (where((dx * dx) + (dy * dy)))
                {
                    into.Add(plane[((iy + dy) * width) + ix + dx]);
                }
            }
        }
    }

    // The same, each value over a divisor first (green over its sigma, the old ring check's plane).
    private static void Disc(float[] plane, int width, int ix, int iy, Func<int, int, int, bool> where, List<double> into, double divisor)
    {
        for (var dy = -Half; dy <= Half; dy++)
        {
            for (var dx = -Half; dx <= Half; dx++)
            {
                if (where((dx * dx) + (dy * dy), dx, dy))
                {
                    into.Add(plane[((iy + dy) * width) + ix + dx] / divisor);
                }
            }
        }
    }

    // The reach within which another source's core is masked out of a star's annulus (|dx| and |dy| under it).
    private const double NearReach = 30.0;

    // How many of the stars lie within radius of each (scipy's cKDTree.query_ball_point: the squared distance against the
    // squared radius, the point itself counted), less one when minusSelf.
    private static int[] Neighbours(ImmutableArray<CheckStar> stars, double radius, bool minusSelf)
    {
        var r2 = radius * radius;
        var grid = Grid(stars, radius);
        var counts = new int[stars.Length];
        for (var i = 0; i < stars.Length; i++)
        {
            var n = 0;
            foreach (var j in Around(grid, stars[i], radius))
            {
                var dx = stars[j].X - stars[i].X;
                var dy = stars[j].Y - stars[i].Y;
                if ((dx * dx) + (dy * dy) <= r2)
                {
                    n++;
                }
            }
            counts[i] = minusSelf ? n - 1 : n;
        }
        return counts;
    }

    // The stars by square cells of the given side, so the ones within that reach of a point are in its cell's 3 x 3 block.
    private static Dictionary<(long, long), List<int>> Grid(ImmutableArray<CheckStar> stars, double side)
    {
        var grid = new Dictionary<(long, long), List<int>>();
        for (var i = 0; i < stars.Length; i++)
        {
            var key = ((long)Math.Floor(stars[i].X / side), (long)Math.Floor(stars[i].Y / side));
            if (!grid.TryGetValue(key, out var list))
            {
                grid[key] = list = [];
            }
            list.Add(i);
        }
        return grid;
    }

    private static IEnumerable<int> Around(Dictionary<(long, long), List<int>> grid, CheckStar at, double side)
    {
        var (cx, cy) = ((long)Math.Floor(at.X / side), (long)Math.Floor(at.Y / side));
        for (var gy = cy - 1; gy <= cy + 1; gy++)
        {
            for (var gx = cx - 1; gx <= cx + 1; gx++)
            {
                if (grid.TryGetValue((gx, gy), out var list))
                {
                    foreach (var j in list)
                    {
                        yield return j;
                    }
                }
            }
        }
    }

    // Python's round() of a float: half to even on the exact value.
    private static int RoundHalfEven(double value) => (int)Math.Round(value, MidpointRounding.ToEven);

    // C's hypot, which numpy's calls: the square root of the sum of squares, without overflow.
    private static double Hypot(double a, double b) => double.Hypot(a, b);
}
