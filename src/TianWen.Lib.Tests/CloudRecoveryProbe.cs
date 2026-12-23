using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The tables of <c>docs/measurements/cloud-recovery-2026-12.md</c>: how much of a light's starlight a short frame of the same field shows through a
/// clear sky and under cloud (<see cref="Starlight"/>, which ends a pause for cloud), beside the count of stars that ended it before.
/// </summary>
/// <remarks>
/// <para>The short frames are made from real lights: the light's own signal for a share of its time, with the noise such a frame has. Cloud takes from
/// what stands above the sky around it, photosite colour by photosite colour, and brightens that sky.</para>
/// <para>Set <c>TIANWEN_RECOVERY_PROBE</c> to a text file that names the lights, one field to a line:
/// <c>name|electrons per ADU|read noise in electrons|light|a later light of the same field</c>, the last of them left empty where there is none. The files
/// are read and never written. <c>TIANWEN_RECOVERY_PROBE_OUT</c> names a file to keep the tables in. A plain <c>dotnet test</c> skips it.</para>
/// </remarks>
public sealed class CloudRecoveryProbe(ITestOutputHelper output)
{
    /// <summary>The magnitudes a cloud takes, and how much brighter the sky is under it, as over a town.</summary>
    private static readonly (double Magnitudes, double Glow)[] Clouds = [(0.0, 1.0), (0.5, 1.2), (1.0, 1.5), (1.5, 1.75), (2.0, 2.0), (3.0, 2.5)];

    private sealed record Field(string Name, double ElectronsPerAdu, double ReadNoise, string Light, string Later);

    [Fact(Timeout = 1_700_000)]
    public async Task HowMuchOfAFieldsStarlightAShortFrameShows()
    {
        var list = Environment.GetEnvironmentVariable("TIANWEN_RECOVERY_PROBE");
        Assert.SkipWhen(string.IsNullOrEmpty(list), "set TIANWEN_RECOVERY_PROBE to a list of lights to run this measurement");

        var ct = TestContext.Current.CancellationToken;
        var fields = (await File.ReadAllLinesAsync(list ?? string.Empty, ct)).Where(static line => line.Length > 0).Select(static line => line.Split('|', 5))
            .Select(static parts => new Field(parts[0], double.Parse(parts[1], CultureInfo.InvariantCulture), double.Parse(parts[2], CultureInfo.InvariantCulture), parts[3], parts[4]))
            .ToArray();
        var rows = new (string Light, string Longer, string Later)[fields.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, fields.Length), new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (at, token) => rows[at] = await RowsAsync(fields[at], token));

        var tables = new StringBuilder();
        var under = string.Join(" | ", Clouds.Select(static cloud => cloud.Magnitudes == 0 ? "clear" : string.Create(CultureInfo.InvariantCulture, $"{cloud.Magnitudes:0.0} mag")));
        var truth = string.Join(" | ", Clouds.Select(static cloud => string.Create(CultureInfo.InvariantCulture, $"{Through(cloud.Magnitudes):0.00}")));
        var rule = string.Concat(Enumerable.Repeat("---|", 4 + Clouds.Length));
        tables.Append(CultureInfo.InvariantCulture, $"\n### The share of the starlight, by the light it is compared with\n\n| field | light | stars | test frame | {under} | stars of a 5 s frame: clear | 1.0 mag | 3.0 mag |\n|{rule}---|---|---|\n");
        tables.Append(CultureInfo.InvariantCulture, $"| *what gets through* | | | | {truth} | | | |\n");
        tables.AppendJoin("", rows.Select(static row => row.Light));
        tables.Append(CultureInfo.InvariantCulture, $"\n### Against a light eight times as long, its brightest stars saturated\n\n| field | light | saturated stars | test frame | {under} |\n|{rule}\n");
        tables.AppendJoin("", rows.Select(static row => row.Longer));
        tables.Append("\n### Two real lights of one field\n\n| field | apart | share of the starlight | number of stars |\n|---|---|---|---|\n");
        tables.AppendJoin("", rows.Select(static row => row.Later));

        output.WriteLine(tables.ToString());
        if (Environment.GetEnvironmentVariable("TIANWEN_RECOVERY_PROBE_OUT") is { Length: > 0 } path)
        {
            await File.WriteAllTextAsync(path, tables.ToString(), ct);
        }
    }

    private static double Through(double magnitudes) => Math.Pow(10.0, -0.4 * magnitudes);

    private static async Task<(string Light, string Longer, string Later)> RowsAsync(Field field, CancellationToken ct)
    {
        if (!Image.TryReadFitsFile(field.Light, out var read) || read is not { } light)
        {
            var unread = $"| {field.Name} | not read |\n";
            return (unread, unread, unread);
        }

        var exposure = light.ImageMeta.ExposureDuration;
        var sky = new SkyAround(light);
        var (clear, stars, _) = await StarlightOfAsync(light, exposure, ct);
        var shares = await SharesAsync(light, sky, field, clear, ct);
        // What ended a pause before: the stars of a frame of 5 s, at most a hundred asked for, over the stars of the light.
        var fiveSeconds = TimeSpan.FromSeconds(Math.Min(exposure.TotalSeconds, 5));
        var counts = new List<string>();
        foreach (var (magnitudes, glow) in new[] { Clouds[0], Clouds[2], Clouds[^1] })
        {
            var frame = Exposed(light, sky, field, fiveSeconds, Through(magnitudes), glow);
            var found = await frame.FindStarsAsync(frame.ReferenceStarChannel, snrMin: 10, maxStars: 100, cancellationToken: ct);
            counts.Add(string.Create(CultureInfo.InvariantCulture, $"{100.0 * found.Count / Math.Max(1, stars):0} %"));
        }

        var longer = Exposed(light, sky, field, exposure * 8, 1, 1);
        var (clearLonger, _, cutOff) = await StarlightOfAsync(longer, exposure * 8, ct);
        var sharesOfLonger = await SharesAsync(light, sky, field, clearLonger, ct);

        var second = $"| {field.Name} | none | | |\n";
        if (field.Later.Length > 0 && Image.TryReadFitsFile(field.Later, out var later) && later is not null)
        {
            var (laterLight, laterStars, _) = await StarlightOfAsync(later, later.ImageMeta.ExposureDuration, ct);
            var apart = (later.ImageMeta.ExposureStartTime - light.ImageMeta.ExposureStartTime).TotalMinutes;
            second = string.Create(CultureInfo.InvariantCulture, $"| {field.Name} | {apart:0} min | {laterLight.ShareOf(clear) ?? float.NaN:0.00} | {(double)laterStars / Math.Max(1, stars):0.00} |\n");
        }

        return (
            string.Create(CultureInfo.InvariantCulture, $"| {field.Name} | {exposure.TotalSeconds:0} s | {stars} | {clear.TestExposure.TotalSeconds:0} s | {shares} | {string.Join(" | ", counts)} |\n"),
            string.Create(CultureInfo.InvariantCulture, $"| {field.Name} | {exposure.TotalSeconds * 8:0} s | {cutOff} | {clearLonger.TestExposure.TotalSeconds:0} s | {sharesOfLonger} |\n"),
            second);
    }

    /// <summary>What a test frame of the field shows of the starlight of <paramref name="against"/>, clear and under each cloud.</summary>
    private static async Task<string> SharesAsync(Image light, SkyAround sky, Field field, Starlight against, CancellationToken ct)
    {
        var row = new List<string>();
        foreach (var (magnitudes, glow) in Clouds)
        {
            var frame = Exposed(light, sky, field, against.TestExposure, Through(magnitudes), glow);
            var (seen, _, _) = await StarlightOfAsync(frame, against.TestExposure, ct);
            row.Add(string.Create(CultureInfo.InvariantCulture, $"{seen.ShareOf(against) ?? float.NaN:0.00}"));
        }
        return string.Join(" | ", row);
    }

    /// <summary>The starlight of a frame as the session takes it, with the number of its stars and of the saturated ones among them.</summary>
    private static async Task<(Starlight Light, int Stars, int Saturated)> StarlightOfAsync(Image image, TimeSpan exposure, CancellationToken ct)
    {
        var stars = await image.FindStarsAsync(image.ReferenceStarChannel, snrMin: Starlight.DetectionSnr, maxStars: 1000, cancellationToken: ct);
        return (Starlight.Of(image, stars, exposure), stars.Count, stars.Count(star => image.IsSaturatedAt(image.ReferenceStarChannel, star.XCentroid, star.YCentroid)));
    }

    /// <summary>
    /// The field of <paramref name="light"/> exposed for <paramref name="exposure"/> through a sky that lets <paramref name="through"/> of the starlight by and
    /// is <paramref name="glow"/> times as bright: what stands above the sky around it is dimmed, and the frame has the noise of its own electrons.
    /// </summary>
    private static Image Exposed(Image light, SkyAround sky, Field field, TimeSpan exposure, double through, double glow)
    {
        var (width, height) = (light.Width, light.Height);
        var share = exposure / light.ImageMeta.ExposureDuration;
        var data = new float[height, width];
        var extremes = new (float Min, float Max)[height];
        Parallel.For(0, height, y =>
        {
            var random = new Random(20261222 + y);
            var row = light.GetChannelSpan(0).Slice(y * width, width);
            var (min, max) = (float.MaxValue, float.MinValue);
            for (var x = 0; x < width; x++)
            {
                var around = sky.At(x, y);
                var lit = Math.Max(0.0, around * glow + (row[x] - sky.Pedestal - around) * through);
                var electrons = Poisson(random, lit * field.ElectronsPerAdu * share) + field.ReadNoise * Gaussian(random);
                // Cut at the light's own highest sample, which is where its camera ends.
                var sample = (float)Math.Clamp(Math.Round(sky.Pedestal + electrons / field.ElectronsPerAdu), 0.0, light.MaxValue);
                data[y, x] = sample;
                (min, max) = (MathF.Min(min, sample), MathF.Max(max, sample));
            }
            extremes[y] = (min, max);
        });
        return new Image([data], light.BitDepth, extremes.Max(static e => e.Max), extremes.Min(static e => e.Min), 0f, light.ImageMeta with { ExposureDuration = exposure });
    }

    private static double Gaussian(Random random)
        => Math.Sqrt(-2.0 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2.0 * Math.PI * random.NextDouble());

    private static double Poisson(Random random, double mean)
    {
        if (mean > 30.0)
        {
            return Math.Max(0.0, Math.Round(mean + Math.Sqrt(mean) * Gaussian(random)));
        }

        var limit = Math.Exp(-mean);
        var count = 0;
        for (var product = random.NextDouble(); product > limit; product *= random.NextDouble())
        {
            count++;
        }
        return count;
    }

    /// <summary>
    /// The sky of a light around every place, above the light's pedestal: the median of the photosites of one colour in blocks of 64 pixels, and between
    /// the middles of the blocks what lies between them. Every camera is read as if it had a mosaic of two by two, which is the same for one without.
    /// </summary>
    private sealed class SkyAround
    {
        private const int Block = 64;
        private readonly float[,,] _medians; // place in the mosaic, row of blocks, column of blocks

        public SkyAround(Image light)
        {
            var (width, height) = (light.Width, light.Height);
            var plane = light.GetChannelSpan(0);
            // The darkest thousandth, since the archive does not say what each camera adds. Rather too high than too low, which makes the sky a little
            // darker than it was, and with it the noise of the short frames.
            Pedestal = StatisticsHelper.NthSmallest(plane.ToArray().AsSpan(), plane.Length / 1000);

            var (rows, columns) = (Math.Max(1, height / Block), Math.Max(1, width / Block));
            _medians = new float[4, rows, columns];
            Span<float> samples = stackalloc float[Block * Block / 4];
            for (var place = 0; place < 4; place++)
            {
                for (var row = 0; row < rows; row++)
                {
                    for (var column = 0; column < columns; column++)
                    {
                        var count = 0;
                        for (var y = row * Block + place / 2; y < Math.Min(height, (row + 1) * Block); y += 2)
                        {
                            for (var x = column * Block + place % 2; x < Math.Min(width, (column + 1) * Block); x += 2)
                            {
                                samples[count++] = plane[y * width + x];
                            }
                        }
                        _medians[place, row, column] = MathF.Max(0f, StatisticsHelper.MedianFast(samples[..count]) - Pedestal);
                    }
                }
            }
        }

        public float Pedestal { get; }

        public double At(int x, int y)
        {
            var place = (y % 2) * 2 + x % 2;
            var (row, down) = Between(y, _medians.GetLength(1));
            var (column, across) = Between(x, _medians.GetLength(2));
            var (nextRow, nextColumn) = (Math.Min(row + 1, _medians.GetLength(1) - 1), Math.Min(column + 1, _medians.GetLength(2) - 1));
            return double.Lerp(
                double.Lerp(_medians[place, row, column], _medians[place, row, nextColumn], across),
                double.Lerp(_medians[place, nextRow, column], _medians[place, nextRow, nextColumn], across), down);
        }

        /// <summary>The block whose middle lies before a place, and how far on towards the next one's the place is.</summary>
        private static (int Block, double On) Between(int at, int blocks)
        {
            var place = Math.Clamp((at + 0.5) / Block - 0.5, 0, blocks - 1);
            return ((int)place, place - (int)place);
        }
    }
}
