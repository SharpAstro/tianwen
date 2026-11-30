using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Where the time of a night goes in the Workbench (TIA2576): the import's inventory (files a second, headers only), a first
/// open's frame fingerprint read (<see cref="FrameDigestIndex.LastTimings"/>) and a second one answered from the index, and
/// the stack's phases (each phase's time and ticks, and the longest stretch with no tick while work went on), on a night the
/// size of the owner's 10P folder: 135 lights, 120 darks, 51 flats, 200 bias by default.
/// </summary>
/// <remarks>
/// <para><b>Env-gated and Heavy:</b> <c>TIANWEN_STACK_PROBE_OUT</c> is a folder to keep between runs; the synthetic night is
/// written under its <c>night/</c> once and read again on a re-run, and the report is written to its <c>report.md</c>.
/// <c>TIANWEN_STACK_PROBE_SIZE</c> sets the frame's side in pixels (default 2048) and <c>TIANWEN_STACK_PROBE_LIGHTS</c> the
/// light count (default 135). It is a measurement, run off the owner's laptop (on DE1 or CI); it asserts only that no phase
/// stood still past <see cref="LongestSilence"/> while work went on.</para>
/// </remarks>
[Collection("Imaging")]
public sealed class StackPhaseTimingProbe(ITestOutputHelper output)
{
    /// <summary>The longest the strip may stand still while a phase works: "never stands still for more than a few seconds".</summary>
    private static readonly TimeSpan LongestSilence = TimeSpan.FromSeconds(10);

    private const double Latitude = 48.2;
    private const double Longitude = 16.4;

    [Fact(Timeout = 7_200_000)]
    [Trait("Category", "Heavy")]
    public async Task ANightOfTheOwnersSizeSaysWhereItsTimeGoesAndNoPhaseStandsStill()
    {
        var outDir = Environment.GetEnvironmentVariable("TIANWEN_STACK_PROBE_OUT") ?? "";
        Assert.SkipWhen(outDir.Length == 0, "set TIANWEN_STACK_PROBE_OUT to a folder to keep to run the stack phase timing probe");
        var size = int.TryParse(Environment.GetEnvironmentVariable("TIANWEN_STACK_PROBE_SIZE"), out var s) && s >= 256 ? s : 2048;
        var lights = int.TryParse(Environment.GetEnvironmentVariable("TIANWEN_STACK_PROBE_LIGHTS"), out var l) && l >= 2 ? l : 135;
        var ct = TestContext.Current.CancellationToken;
        var report = new StringBuilder();
        void Say(string line)
        {
            output.WriteLine(line);
            report.AppendLine(line);
        }

        var night = Path.Combine(outDir, "night");
        var written = Stopwatch.StartNew();
        var made = WriteNight(night, size, lights);
        Say($"# Stack phase timing probe: {lights} lights, 120 darks, 51 flats, 200 bias of {size} x {size} on {Environment.MachineName} ({Environment.ProcessorCount} logical processors)");
        Say(made ? $"Wrote the night in {written.Elapsed.TotalSeconds:0.0} s" : "The night was there from an earlier run");

        // (a) The import's inventory: headers only.
        var inventory = Stopwatch.StartNew();
        var reads = 0;
        var capture = await CaptureDetection.DetectAsync(night, new CaptureDetectionOptions
        {
            GradeLights = false,
            Progress = new SynchronousProgress<CaptureReadProgress>(each => reads = Math.Max(reads, each.Read)),
        }, ct);
        inventory.Stop();
        var files = capture.Groups.Sum(static g => g.Files.Length);
        Say($"## Inventory\n{files} files in {inventory.Elapsed.TotalSeconds:0.00} s: {files / inventory.Elapsed.TotalSeconds:0} files/s ({reads} header reads reported)");

        // (b) A first open's fingerprint read of the lights, then a second one from the index.
        var store = Path.Combine(outDir, "store-" + Guid.NewGuid().ToString("N"));
        try
        {
            for (var pass = 1; pass <= 2; pass++)
            {
                var index = await FrameDigestIndex.OpenAsync(store, ct);
                var read = Stopwatch.StartNew();
                index.KeyOf(night, verify: false, out var refusal, ct).ShouldNotBeEmpty(refusal);
                read.Stop();
                await index.SaveAsync(ct);
                var t = index.LastTimings.ShouldNotBeNull();
                Say($"## Fingerprint read, {(pass == 1 ? "first open" : "second open")}\n{t.Frames} frames in {read.Elapsed.TotalSeconds:0.00} s: listed {t.Listing.TotalMilliseconds:0} ms, digested {t.Digesting.TotalMilliseconds:0} ms, keyed {t.Keying.TotalMilliseconds:0} ms; {t.FromIndex} from the index, {t.Digested} digested");
            }
        }
        finally
        {
            Directory.Delete(store, recursive: true);
        }

        // (c) The stack's phases, timed off its own progress.
        var ticks = new ConcurrentQueue<(long At, StackingProgress Tick)>();
        var stackOut = Path.Combine(outDir, "stack-" + Guid.NewGuid().ToString("N"));
        var start = Stopwatch.GetTimestamp();
        try
        {
            var pipeline = new StackingPipeline(new StackingOptions(DataRoot: night, OutputDir: stackOut), new XunitLogger(output), catalogDb: null,
                progress: new SynchronousProgress<StackingProgress>(tick => ticks.Enqueue((Stopwatch.GetTimestamp(), tick))));
            var groups = 0;
            await foreach (var _ in pipeline.RunAsync(ct))
            {
                groups++;
            }

            groups.ShouldBe(1, "one object, one exposure");
        }
        finally
        {
            if (Directory.Exists(stackOut))
            {
                Directory.Delete(stackOut, recursive: true);
            }
        }

        var end = Stopwatch.GetTimestamp();
        var all = ticks.OrderBy(static t => t.At).ToList();
        Say($"## Stack, {Stopwatch.GetElapsedTime(start, end).TotalSeconds:0.0} s in all\n| Phase | Time | Ticks | Longest silence | Items |\n|---|---|---|---|---|");
        var worst = TimeSpan.Zero;
        var worstAt = string.Empty;
        var stages = new List<(string Name, List<(long At, StackingProgress Tick)> Ticks)>();
        foreach (var tick in all)
        {
            var name = tick.Tick.Phase is StackingPhase.Integrating && tick.Tick.Integration is { } i ? $"Integrating ({i.Phase})" : tick.Tick.Phase.ToString();
            if (stages.Count == 0 || stages[^1].Name != name)
            {
                stages.Add((name, []));
            }

            stages[^1].Ticks.Add(tick);
        }

        for (var k = 0; k < stages.Count; k++)
        {
            var (name, list) = stages[k];
            var until = k + 1 < stages.Count ? stages[k + 1].Ticks[0].At : end;
            var gaps = list.Zip(list.Skip(1).Select(static t => t.At).Append(until), static (a, b) => Stopwatch.GetElapsedTime(a.At, b)).ToList();
            var longest = gaps.Max();
            if (longest > worst)
            {
                // Which tick the silence followed, so a burst after it and a stall before the next phase read apart.
                var after = gaps.IndexOf(longest);
                (worst, worstAt) = (longest, $"{name}, after tick {after + 1} of {list.Count} (\"{list[after].Tick.Item}\")");
            }

            var items = list.Select(static t => t.Tick.Integration is { TotalItems: > 0 } i ? i.TotalItems : t.Tick.TotalItems).DefaultIfEmpty(0).Max();
            Say($"| {name} | {Stopwatch.GetElapsedTime(list[0].At, until).TotalSeconds:0.0} s | {list.Count} | {longest.TotalSeconds:0.0} s | {items} |");
        }

        Say($"Longest stretch with no tick: {worst.TotalSeconds:0.0} s, in {worstAt}");
        await File.WriteAllTextAsync(Path.Combine(outDir, "report.md"), report.ToString(), ct);
        worst.ShouldBeLessThan(LongestSilence, $"the strip stood still in {worstAt}");
    }

    // The night, written once: lights of one object with a dither, darks matching them, flats, bias. False when it was there already.
    private static bool WriteNight(string night, int size, int lights)
    {
        var done = Path.Combine(night, ".written");
        if (File.Exists(done))
        {
            return false;
        }

        var random = new Random(2576);
        for (var i = 0; i < lights; i++)
        {
            var pixels = SyntheticStarFieldRenderer.Render(size, size, defocusSteps: 0, offsetX: (random.NextDouble() * 20) - 10, offsetY: (random.NextDouble() * 20) - 10,
                skyBackground: 300, readNoise: 5, starCount: 400, seed: 42, maxADU: 65535, noiseSeed: 1000 + i);
            Write(night, "LIGHT", $"light_60s_{i:0000}.fits", FrameType.Light, 60, pixels, i);
        }

        for (var i = 0; i < 120; i++)
        {
            Write(night, "DARK", $"dark_60s_{i:0000}.fits", FrameType.Dark, 60, Flat(size, 120, i), i);
        }

        for (var i = 0; i < 51; i++)
        {
            Write(night, "FLAT", $"flat_2s_{i:0000}.fits", FrameType.Flat, 2, Flat(size, 25000, i), i);
        }

        for (var i = 0; i < 200; i++)
        {
            Write(night, "BIAS", $"bias_{i:0000}.fits", FrameType.Bias, 0, Flat(size, 100, i), i);
        }

        File.WriteAllText(done, "");
        return true;
    }

    private static float[,] Flat(int size, float level, int seed)
        => SyntheticStarFieldRenderer.Render(size, size, defocusSteps: 0, offsetX: 0, offsetY: 0, skyBackground: level, readNoise: 5, starCount: 0, maxADU: 65535, noiseSeed: seed);

    private static void Write(string night, string folder, string name, FrameType type, double seconds, float[,] pixels, int i)
    {
        var meta = new ImageMeta
        {
            Instrument = "Synth",
            // 23:00 in Vienna on the longest night: astronomical dark, a minute and a half apart.
            ExposureStartTime = new DateTimeOffset(2026, 12, 21, 22, 0, 0, TimeSpan.Zero).AddSeconds(90 * i),
            ExposureDuration = TimeSpan.FromSeconds(seconds),
            FrameType = type,
            PixelSizeX = 3.76f,
            PixelSizeY = 3.76f,
            FocalLength = 1000,
            BinX = 1,
            BinY = 1,
            CCDTemperature = -5f,
            SensorType = SensorType.Monochrome,
            ObjectName = type == FrameType.Light ? "NGC 7000" : "",
            Gain = 100,
            Offset = 25,
            Latitude = (float)Latitude,
            Longitude = (float)Longitude,
        };
        var dir = Path.Combine(night, folder);
        Directory.CreateDirectory(dir);
        new Image(data: [pixels], bitDepth: BitDepth.Int16, maxValue: 65535f, minValue: 0f, pedestal: 0f, imageMeta: meta).WriteToFitsFile(Path.Combine(dir, name));
    }
}
