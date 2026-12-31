using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A night with dew on the sensor, stacked (#2573). Most of its lights hold the droplets over nearly the same sky, as those of the M42 of 2022-12-03 did, so no clip between the lights can tell: the stack
/// has the sky there, from the lights that came after, and no ring.
/// </summary>
public sealed class DewInAStackTests(ITestOutputHelper output) : IDisposable
{
    private const int Lights = 14, WithDew = 9;

    // What stands so many noises of a mean of nine pixels off the sky, on a stack that has fewer lights there than elsewhere.
    private const float ARing = 9f;

    // On plain sky wherever the lights carry them.
    private static readonly (int X, int Y, int Radius)[] Droplets = [(112, 250, 6), (236, 118, 8), (300, 262, 10)];

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Theory(Timeout = 120_000)]
    [InlineData(IntegrationStrategyKind.Float16Staged)]
    [InlineData(IntegrationStrategyKind.BayerDrizzle)]
    public async Task AMasterOfTheDatasetHasTheSkyWhereDropletsLay(IntegrationStrategyKind strategy)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = _folders.Create("dew").FullName;
        var (lights, darks) = (Directory.CreateDirectory(Path.Combine(root, "LIGHT")).FullName, Directory.CreateDirectory(Path.Combine(root, "DARK")).FullName);
        WriteNight(lights);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(darks);
        var calibrator = new Calibrator(Dark: await MasterFrameBuilder.BuildDarkMasterAsync(DatasetSyntheticFixtures.ReadFrames(darks, "dark_*.fits"), ct));
        var session = new ImagingSession(lights, "synth/dew", "SynthBayer", "SynthRgb", "", [.. DatasetSyntheticFixtures.ReadFrames(lights, "light_*.fits")]);

        var night = await SessionRegistrar.RegisterAsync(session, calibrator, Path.Combine(root, "scratch"), minSubs: 4,
            drizzleMinFrames: strategy is IntegrationStrategyKind.BayerDrizzle ? Lights - 4 : Lights + 1, logger: new XunitLogger(output), cancellationToken: ct);

        night.ShouldNotBeNull().MasterStrategy.ShouldBe(strategy);
        HasTheSkyWhereDropletsLay(night.Master);
        // The tiler's own light is the stack's: without data where the first light shows a droplet, and nowhere else inside.
        var first = await night.WarpedSubs.LoadAsync(night.Subs[0], ct);
        var (droplet, plane) = (Droplets[2], first.GetChannelArray(1));
        var at = OnTheCanvas(droplet.X, droplet.Y, 0);
        float.IsNaN(plane[at.Y, at.X]).ShouldBeTrue();
        float.IsFinite(plane[at.Y + 40, at.X]).ShouldBeTrue();
        first.Release();
    }

    /// <summary>The stacker a person runs.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(IntegrationStrategyKind.InRamAllFrames)]
    [InlineData(IntegrationStrategyKind.TilePipelined)]
    [InlineData(IntegrationStrategyKind.BayerDrizzle)]
    [InlineData(IntegrationStrategyKind.TilePipelinedDrizzle)]
    public async Task AStackByAnyStrategyHasTheSkyWhereDropletsLay(IntegrationStrategyKind strategy)
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        WriteNight(workspace.LightsDir);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(Directory.CreateDirectory(Path.Combine(workspace.RootDir, "DARK")).FullName);
        var options = new StackingOptions(DataRoot: workspace.RootDir, OutputDir: workspace.OutputDir, ForcedStrategy: strategy, DrizzleOptions: new DrizzleOptions(MinFrameCount: 6));

        var results = new List<GroupResult>();
        await foreach (var result in new StackingPipeline(options, new XunitLogger(output), catalogDb: null).RunAsync(ct))
        {
            results.Add(result);
        }

        var stack = results.ShouldHaveSingleItem();
        stack.SkipReason.ShouldBeEmpty();
        Image.TryReadFitsFile(stack.MasterFitsPath.ShouldNotBeNull(), out var master).ShouldBeTrue();
        HasTheSkyWhereDropletsLay(master.ShouldNotBeNull());
    }

    /// <summary>The first lights within a few pixels of each other, their droplets at one place of the sensor; then the telescope goes on, and they are gone.</summary>
    private static (double DX, double DY) SkyAt(int light) => light < WithDew ? (0.9 * light, 0.6 * light) : (38 + (2.3 * light), (1.7 * light) - 60);

    private static void WriteNight(string folder)
    {
        var light = 0;
        RgbBayerSyntheticFixture.WriteSyntheticLights(folder, Lights, int.MaxValue, SkyAt, raw =>
        {
            if (light++ >= WithDew)
            {
                return;
            }
            foreach (var (x, y, radius) in Droplets)
            {
                for (var row = y - radius; row <= y + radius; row++)
                {
                    for (var column = x - radius; column <= x + radius; column++)
                    {
                        // A ring that takes nearly all light, about a middle that gathers it. The camera's own floor is under both.
                        var part = Math.Sqrt(((column - x) * (column - x)) + ((row - y) * (row - y))) / radius;
                        var through = part > 1.0 ? 1f : part > 0.45 ? 0.07f : 2.4f;
                        raw[row, column] = RgbBayerSyntheticFixture.DarkLevel + (through * (raw[row, column] - RgbBayerSyntheticFixture.DarkLevel));
                    }
                }
            }
        });
    }

    /// <summary>Where a photosite of a light lies on the canvas, which holds what any light saw and no more: to a pixel, whichever light the others were placed on.</summary>
    private static (int X, int Y) OnTheCanvas(int x, int y, int light)
    {
        var (most, its) = ((DX: Enumerable.Range(0, Lights).Max(static i => SkyAt(i).DX), DY: Enumerable.Range(0, Lights).Max(static i => SkyAt(i).DY)), SkyAt(light));
        return ((int)Math.Round(x - its.DX + most.DX), (int)Math.Round(y - its.DY + most.DY));
    }

    private void HasTheSkyWhereDropletsLay(Image master)
    {
        for (var c = 0; c < master.ChannelCount; c++)
        {
            var plane = master.GetChannelArray(c);
            foreach (var (x, y, radius) in Droplets)
            {
                var (first, last) = (OnTheCanvas(x, y, 0), OnTheCanvas(x, y, WithDew - 1));
                var (left, right, top, bottom) = (Math.Min(first.X, last.X) - radius - 2, Math.Max(first.X, last.X) + radius + 2, Math.Min(first.Y, last.Y) - radius - 2, Math.Max(first.Y, last.Y) + radius + 2);
                var (under, round) = (new List<float>(), new List<float>());
                for (var row = top - 14; row <= bottom + 14; row++)
                {
                    for (var column = left - 14; column <= right + 14; column++)
                    {
                        (row >= top && row <= bottom && column >= left && column <= right ? under : round).Add(MeanOfNine(plane, column, row));
                    }
                }
                under.ShouldAllBe(static v => float.IsFinite(v), "no light is all that saw the sky there");
                var (sky, spread) = StatisticsHelper.MedianAndMad(round.ToArray());
                var (least, most) = ((under.Min() - sky) / (1.4826f * spread), (under.Max() - sky) / (1.4826f * spread));
                output.WriteLine($"colour {c}, droplet at ({x}, {y}): from {least:0.0} to {most:0.0} noises about the sky");
                least.ShouldBeGreaterThan(-ARing);
                most.ShouldBeLessThan(ARing);
            }
        }
    }

    private static float MeanOfNine(float[,] plane, int x, int y)
    {
        var sum = 0f;
        for (var k = 0; k < 9; k++)
        {
            sum += plane[y - 1 + (k / 3), x - 1 + (k % 3)];
        }
        return sum / 9f;
    }
}
