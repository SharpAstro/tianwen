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
    // So many that five show the sky where the droplets lay, or one.
    private const int Lights = 14, WithDew = 9, OneWithout = WithDew + 1;

    // What stands so many noises of a mean of nine pixels off the sky, on a stack that has fewer lights there than elsewhere; and on one that has a single light there, with the grain of that one.
    private const float ARing = 9f, ARingInTheGrainOfOne = 25f;

    // On plain sky wherever the lights carry them.
    private static readonly (int X, int Y, int Radius)[] Droplets = [(112, 250, 6), (236, 118, 8), (300, 262, 10)];

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Theory(Timeout = 120_000)]
    [InlineData(IntegrationStrategyKind.Float16Staged, Lights)]
    [InlineData(IntegrationStrategyKind.BayerDrizzle, Lights)]
    [InlineData(IntegrationStrategyKind.Float16Staged, OneWithout)]
    [InlineData(IntegrationStrategyKind.BayerDrizzle, OneWithout)]
    public async Task AMasterOfTheDatasetHasTheSkyWhereDropletsLay(IntegrationStrategyKind strategy, int count)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = _folders.Create("dew").FullName;
        var (lights, darks) = (Directory.CreateDirectory(Path.Combine(root, "LIGHT")).FullName, Directory.CreateDirectory(Path.Combine(root, "DARK")).FullName);
        WriteNight(lights, count);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(darks);
        var calibrator = new Calibrator(Dark: await MasterFrameBuilder.BuildDarkMasterAsync(DatasetSyntheticFixtures.ReadFrames(darks, "dark_*.fits"), ct));
        var session = new ImagingSession(lights, "synth/dew", "SynthBayer", "SynthRgb", "", [.. DatasetSyntheticFixtures.ReadFrames(lights, "light_*.fits")]);

        var night = (await SessionRegistrar.RegisterAsync(session, calibrator, Path.Combine(root, "scratch"), minSubs: 4,
            drizzleMinFrames: strategy is IntegrationStrategyKind.BayerDrizzle ? count : count + 1, logger: new XunitLogger(output), cancellationToken: ct)).ShouldNotBeNull();

        night.MasterStrategy.ShouldBe(strategy);
        // The tiler writes 0 for a cell without data and fills nothing.
        HasNoCellWithoutLight(night.Master, count);
        HasTheSkyWhereDropletsLay(night.Master, count);
        // The tiler's own light is the stack's: without data where the first light shows a droplet, and nowhere else inside.
        var first = await night.WarpedSubs.LoadAsync(night.Subs[0], ct);
        var (droplet, plane) = (Droplets[2], first.GetChannelArray(1));
        var at = OnTheCanvas(droplet.X, droplet.Y, 0, count);
        float.IsNaN(plane[at.Y, at.X]).ShouldBeTrue();
        float.IsFinite(plane[at.Y + 40, at.X]).ShouldBeTrue();
        first.Release();
    }

    /// <summary>
    /// A session with half masters. The one sub without dew goes into one half alone, and the other has the sky there from what lies round the droplets; with five, both halves have it from their own.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(Lights)]
    [InlineData(OneWithout)]
    public async Task NoHalfMasterOfTheDatasetIsBlackWhereDropletsLay(int count)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = _folders.Create("dew").FullName;
        var (lights, darks) = (Directory.CreateDirectory(Path.Combine(root, "LIGHT")).FullName, Directory.CreateDirectory(Path.Combine(root, "DARK")).FullName);
        WriteNight(lights, count);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(darks);
        var calibrator = new Calibrator(Dark: await MasterFrameBuilder.BuildDarkMasterAsync(DatasetSyntheticFixtures.ReadFrames(darks, "dark_*.fits"), ct));
        var session = new ImagingSession(lights, "synth/dew", "SynthBayer", "SynthRgb", "", [.. DatasetSyntheticFixtures.ReadFrames(lights, "light_*.fits")]);

        var night = await SessionRegistrar.RegisterAsync(session, calibrator, Path.Combine(root, "scratch"), minSubs: 4,
            drizzleMinFrames: count + 1, minSubsForHalfMasters: 4, logger: new XunitLogger(output), cancellationToken: ct);

        night.ShouldNotBeNull();
        foreach (var master in new[] { night.Master, night.HalfMasterA.ShouldNotBeNull(), night.HalfMasterB.ShouldNotBeNull() })
        {
            HasNoCellWithoutLight(master, count);
            HasTheSkyWhereDropletsLay(master, count, ARingInTheGrainOfOne);
        }
    }

    /// <summary>The stacker a person runs. One light is enough to show the sky, as of the seventeen that it takes of the M42 of 2022-12-03 by itself.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(IntegrationStrategyKind.InRamAllFrames, Lights)]
    [InlineData(IntegrationStrategyKind.TilePipelined, Lights)]
    [InlineData(IntegrationStrategyKind.BayerDrizzle, Lights)]
    [InlineData(IntegrationStrategyKind.TilePipelinedDrizzle, Lights)]
    [InlineData(IntegrationStrategyKind.InRamAllFrames, OneWithout)]
    [InlineData(IntegrationStrategyKind.TilePipelined, OneWithout)]
    [InlineData(IntegrationStrategyKind.BayerDrizzle, OneWithout)]
    [InlineData(IntegrationStrategyKind.TilePipelinedDrizzle, OneWithout)]
    public async Task AStackByAnyStrategyHasTheSkyWhereDropletsLay(IntegrationStrategyKind strategy, int lights)
    {
        var master = await StackAsync(strategy, lights);
        var (holes, cells) = HolesUnderTheDroplets(master, lights);

        // A photosite that is known to be bad gives a drizzle nothing, and where one light alone shows the sky that leaves a hole of four cells. Whoever reads a stack fills those.
        output.WriteLine($"{holes} of {cells} cells under the droplets hold no light");
        holes.ShouldBeLessThan(lights == OneWithout ? cells / 100 : 1);
        master.FillInteriorHolesInPlace();
        HasTheSkyWhereDropletsLay(master, lights);
    }

    /// <summary>
    /// The light that alone shows the sky is the one that all others are placed on. Its photosites lie on the drizzle's cells, so it has red for one in four, and the others are holes between those.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ADrizzleHasTheSkyWhereTheReferenceAloneShowsIt()
    {
        var master = await StackAsync(IntegrationStrategyKind.BayerDrizzle, OneWithout, reference: $"light_{WithDew:00}");

        var (holes, cells) = HolesUnderTheDroplets(master, OneWithout);
        output.WriteLine($"{holes} of {cells} cells under the droplets hold no light");
        holes.ShouldBeInRange(cells / 20, cells / 2, "premise: many cells lack a colour, and not all");
        master.FillInteriorHolesInPlace();
        HasTheSkyWhereDropletsLay(master, OneWithout);
    }

    /// <summary>
    /// Every light shows the droplets, and none all of the sky under one. The stack has no data where none of them has, which it says in the same way whatever made it, and who fills that sees no ring.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(IntegrationStrategyKind.InRamAllFrames)]
    [InlineData(IntegrationStrategyKind.TilePipelined)]
    [InlineData(IntegrationStrategyKind.Float16Staged)]
    [InlineData(IntegrationStrategyKind.ChunkedTwoPass)]
    [InlineData(IntegrationStrategyKind.BayerDrizzle)]
    public async Task AStackHasHolesAndNoRingsWhereNoLightShowsTheSky(IntegrationStrategyKind strategy)
    {
        var master = await StackAsync(strategy, WithDew);

        foreach (var (x, y, _) in Droplets)
        {
            var (first, last) = (OnTheCanvas(x, y, 0, WithDew), OnTheCanvas(x, y, WithDew - 1, WithDew));
            for (var c = 0; c < master.ChannelCount; c++)
            {
                float.IsNaN(master.GetChannelArray(c)[(first.Y + last.Y) / 2, (first.X + last.X) / 2]).ShouldBeTrue($"colour {c}, in the middle of where the droplet lay at ({x}, {y})");
            }
        }
        var ring = master.AbsentPixels().ShouldNotBeNull();
        ring[0, master.Width - 1].ShouldBeTrue("premise: the canvas is wider than what the lights reach");
        // A drizzle and the two-pass stack write NaN round the picture too.
        if (strategy is not (IntegrationStrategyKind.BayerDrizzle or IntegrationStrategyKind.ChunkedTwoPass))
        {
            master.GetChannelArray(0)[0, master.Width - 1].ShouldBe(0f, "the ring round the picture stays as it was");
        }
        master.FillInteriorHolesInPlace().ShouldBeGreaterThan(0);
        HasTheSkyWhereDropletsLay(master, WithDew, ARingInTheGrainOfOne);
    }

    /// <summary>
    /// A pixel at the edge of a hole can have one colour and not another. The two-pass stack says so for each by itself, as the stack that holds all frames does.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task TheTwoPassStackLacksTheSameColoursAtTheSamePixels()
    {
        var (all, twoPass) = (await StackAsync(IntegrationStrategyKind.InRamAllFrames, WithDew), await StackAsync(IntegrationStrategyKind.ChunkedTwoPass, WithDew));

        var ring = all.AbsentPixels().ShouldNotBeNull();
        var (some, differ) = (0, 0);
        for (var y = 0; y < all.Height; y++)
        {
            for (var x = 0; x < all.Width; x++)
            {
                if (ring[y, x])
                {
                    continue;
                }
                var lacking = 0;
                for (var c = 0; c < all.ChannelCount; c++)
                {
                    var without = float.IsNaN(all.GetChannelArray(c)[y, x]);
                    lacking += without ? 1 : 0;
                    differ += without == float.IsNaN(twoPass.GetChannelArray(c)[y, x]) ? 0 : 1;
                }
                some += lacking > 0 && lacking < all.ChannelCount ? 1 : 0;
            }
        }
        some.ShouldBeGreaterThan(0, "premise: some pixels lack one colour and have another");
        differ.ShouldBe(0);
    }

    private async Task<Image> StackAsync(IntegrationStrategyKind strategy, int lights, string? reference = null)
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        WriteNight(workspace.LightsDir, lights);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(Directory.CreateDirectory(Path.Combine(workspace.RootDir, "DARK")).FullName);
        var options = new StackingOptions(DataRoot: workspace.RootDir, OutputDir: workspace.OutputDir, ForcedStrategy: strategy, DrizzleOptions: new DrizzleOptions(MinFrameCount: 6),
            ReferenceFrameHint: reference);

        var results = new List<GroupResult>();
        await foreach (var result in new StackingPipeline(options, new XunitLogger(output), catalogDb: null).RunAsync(ct))
        {
            results.Add(result);
        }

        var stack = results.ShouldHaveSingleItem();
        stack.SkipReason.ShouldBeEmpty();
        Image.TryReadFitsFile(stack.MasterFitsPath.ShouldNotBeNull(), out var master).ShouldBeTrue();
        return master.ShouldNotBeNull();
    }

    /// <summary>The first lights within a few pixels of each other, their droplets at one place of the sensor; then the telescope goes on, and they are gone.</summary>
    private static (double DX, double DY) SkyAt(int light) => light < WithDew ? (0.9 * light, 0.6 * light) : (38 + (2.3 * light), (1.7 * light) - 60);

    private static void WriteNight(string folder, int lights)
    {
        var light = 0;
        RgbBayerSyntheticFixture.WriteSyntheticLights(folder, lights, int.MaxValue, SkyAt, raw =>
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
    private static (int X, int Y) OnTheCanvas(int x, int y, int light, int lights)
    {
        var (most, its) = ((DX: Enumerable.Range(0, lights).Max(static i => SkyAt(i).DX), DY: Enumerable.Range(0, lights).Max(static i => SkyAt(i).DY)), SkyAt(light));
        return ((int)Math.Round(x - its.DX + most.DX), (int)Math.Round(y - its.DY + most.DY));
    }

    private static void HasNoCellWithoutLight(Image master, int lights)
    {
        for (var c = 0; c < master.ChannelCount; c++)
        {
            var plane = master.GetChannelArray(c);
            foreach (var droplet in Droplets)
            {
                var (left, right, top, bottom) = Under(droplet, lights);
                var dark = 0;
                for (var row = top; row <= bottom; row++)
                {
                    for (var column = left; column <= right; column++)
                    {
                        dark += float.IsFinite(plane[row, column]) && plane[row, column] != 0f ? 0 : 1;
                    }
                }
                dark.ShouldBe(0, $"colour {c}, where the droplet lay at ({droplet.X}, {droplet.Y})");
            }
        }
    }

    private static (int Holes, int Cells) HolesUnderTheDroplets(Image master, int lights)
    {
        var (holes, cells) = (0, 0);
        for (var c = 0; c < master.ChannelCount; c++)
        {
            var plane = master.GetChannelArray(c);
            foreach (var droplet in Droplets)
            {
                var (left, right, top, bottom) = Under(droplet, lights);
                for (var row = top; row <= bottom; row++)
                {
                    for (var column = left; column <= right; column++)
                    {
                        (holes, cells) = (holes + (float.IsNaN(plane[row, column]) ? 1 : 0), cells + 1);
                    }
                }
            }
        }
        return (holes, cells);
    }

    private void HasTheSkyWhereDropletsLay(Image master, int lights, float? limit = null)
    {
        var aRing = limit ?? (lights == OneWithout ? ARingInTheGrainOfOne : ARing);
        for (var c = 0; c < master.ChannelCount; c++)
        {
            var plane = master.GetChannelArray(c);
            foreach (var (x, y, radius) in Droplets)
            {
                var (left, right, top, bottom) = Under((x, y, radius), lights);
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
                least.ShouldBeGreaterThan(-aRing);
                most.ShouldBeLessThan(aRing);
            }
        }
    }

    /// <summary>The part of the canvas that a droplet's shadow lies in, wherever the lights that show it put it.</summary>
    private static (int Left, int Right, int Top, int Bottom) Under((int X, int Y, int Radius) droplet, int lights)
    {
        var (first, last) = (OnTheCanvas(droplet.X, droplet.Y, 0, lights), OnTheCanvas(droplet.X, droplet.Y, WithDew - 1, lights));
        var margin = droplet.Radius + 2;
        return (Math.Min(first.X, last.X) - margin, Math.Max(first.X, last.X) + margin, Math.Min(first.Y, last.Y) - margin, Math.Max(first.Y, last.Y) + margin);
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
