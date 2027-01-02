using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The stacker places red and blue on green per frame (#1993): synthetic RGGB lights whose red and blue are shifted OPPOSITELY from
/// green by an amount that changes frame to frame (as dispersion does with altitude), stacked through the whole pipeline, then the
/// master's own stars read with <see cref="Image.ChannelOffsets"/>. With alignment on, each colour's centroid sits on green's to
/// 0.03 px on the debayered paths and on the Bayer drizzle paths; with it off it sits where the average shift puts it, well outside.
/// </summary>
/// <remarks>
/// Synthetic because the truth has to be exact: every colour's star is rendered at the sky position plus the frame's dither plus that
/// colour's own shift, and the photosite then takes the colour its cell gives it, so the shift lives in the SOURCE pixels as the
/// optics put it. Each strategy runs the same lights; the bound is the same for all of them.
/// </remarks>
public class ColourAlignmentStackingTests(ITestOutputHelper output)
{
    private const int Size = 256;
    private const int FrameCount = 20;
    private const int StarCount = 48;
    private const float Sigma = 2.0f;
    private const float Noise = 4f;
    private const double Tolerance = 0.03;
    private const double Middle = (Size - 1) / 2d;

    // The shifts of one unit of dispersion; each frame scales them (below). Blue opposite to red, as dispersion does.
    private static readonly (double Dx, double Dy) RedUnit = (0.28, 0.15);
    private static readonly (double Dx, double Dy) BlueUnit = (-0.15, -0.08);

    // (level, gain) per colour R G B, as a sensor's differ.
    private static readonly (float Level, float Gain)[] Colours = [(1100f, 1.00f), (1500f, 0.85f), (900f, 0.55f)];

    /// <summary>The dispersion at frame <paramref name="f"/>, as a multiple of the unit: it grows across the session, as a target sinks.</summary>
    private static double Dispersion(int f) => 0.35 + (0.04 * f);

    /// <summary>Stars scattered with a minimum spacing (a regular grid defeats the quad match), each its own brightness.</summary>
    private static List<(double X, double Y, double Amplitude)> StarField()
    {
        var rnd = new Random(1993);
        var stars = new List<(double X, double Y, double Amplitude)>();
        while (stars.Count < StarCount)
        {
            var x = 28 + (rnd.NextDouble() * (Size - 56));
            var y = 28 + (rnd.NextDouble() * (Size - 56));
            if (stars.TrueForAll(s => ((s.X - x) * (s.X - x)) + ((s.Y - y) * (s.Y - y)) > 22d * 22d))
            {
                stars.Add((x, y, 5000d + (rnd.NextDouble() * 8000d)));
            }
        }

        return stars;
    }

    private static double Gaussian(Random rnd)
        => Math.Sqrt(-2d * Math.Log(1d - rnd.NextDouble())) * Math.Cos(2d * Math.PI * rnd.NextDouble());

    /// <param name="platesOf">The folder of the lights that these are the plates of: the same exposures with their stars taken out, each of which names its light by the
    /// digest of that one's data, as a star remover's plates do.</param>
    /// <param name="remnant">The share of each star's light that a remover left on the plates, its red and blue moved the other way from the light's.</param>
    private static void WriteLights(string lightsDir, double redLarger = 0d, int starless = -1, float greensApart = 0f, bool still = false, string? platesOf = null,
        double remnant = 0d, bool emptySky = false)
    {
        var stars = emptySky ? [] : platesOf is null ? StarField()
            : remnant > 0d ? StarField().ConvertAll(s => (s.X, s.Y, Amplitude: s.Amplitude * remnant)) : [];
        var dither = new Random(7);
        var pattern = SensorType.RGGB.GetBayerPatternMatrix(0, 0);
        for (var f = 0; f < FrameCount; f++)
        {
            // A whole-pixel wander (as a guider's dither) plus a fixed lattice of sub-pixel phases, 5 x 4 over the 2 px Bayer cell: the
            // drizzle then samples every colour evenly whatever the draw, so what the master reads is the correction and not the luck
            // of twenty random phases (which read 0.03 px off with nothing to correct).
            var wanderX = f == 0 || still ? 0d : Math.Round((dither.NextDouble() * 6d) - 3d);
            var wanderY = f == 0 || still ? 0d : Math.Round((dither.NextDouble() * 6d) - 3d);
            var ditherX = still ? 0d : wanderX + ((f % 5) * 0.4d);
            var ditherY = still ? 0d : wanderY + ((f / 5) * 0.5d);
            var dispersion = remnant > 0d ? -Dispersion(f) : Dispersion(f);
            var rnd = new Random(100 + f);
            var data = new float[Size, Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var colour = pattern[y & 1, x & 1];
                    var (shiftX, shiftY) = colour switch
                    {
                        0 => (RedUnit.Dx * dispersion, RedUnit.Dy * dispersion),
                        2 => (BlueUnit.Dx * dispersion, BlueUnit.Dy * dispersion),
                        _ => (0d, 0d),
                    };
                    var (level, gain) = Colours[colour];
                    var value = (double)level + (colour == 1 && (y & 1) == 1 ? greensApart : 0f);
                    // The lens draws a colour larger about the frame's middle, wherever the dither puts a star.
                    var larger = colour == 0 ? redLarger : 0d;
                    foreach (var (sx, sy, amplitude) in f == starless ? [] : stars)
                    {
                        var dx = x - (sx + ditherX + shiftX + (larger * (sx + ditherX - Middle)));
                        var dy = y - (sy + ditherY + shiftY + (larger * (sy + ditherY - Middle)));
                        value += amplitude * gain * Math.Exp(-((dx * dx) + (dy * dy)) / (2d * Sigma * Sigma));
                    }

                    data[y, x] = (float)Math.Round(value + (Noise * Gaussian(rnd)));
                }
            }

            var name = $"light_{f:D2}.fits";
            new Image([data], BitDepth.Int16, 16383f, 0f, 0f, Meta(f, FrameType.Light)).WriteToFitsFile(
                Path.Combine(lightsDir, name),
                wcs: null,
                extraHeaders: platesOf is null ? null : new Dictionary<string, (object Value, string Comment)>
                {
                    [FrameProvenance.SourceDigestKeyword] = (StackManifest.DigestData(Path.Combine(platesOf, name)), "Data digest of the frame this was derived from"),
                });
        }
    }

    private static ImageMeta Meta(int f, FrameType type) => new ImageMeta
    {
        Instrument = "SynthColourAlign",
        ExposureStartTime = new DateTimeOffset(2026, 5, 18, 0, 0, 0, TimeSpan.Zero).AddSeconds(f),
        ExposureDuration = TimeSpan.FromSeconds(1),
        FrameType = type,
        PixelSizeX = 3.76f,
        PixelSizeY = 3.76f,
        FocalLength = 1000,
        BinX = 1,
        BinY = 1,
        CCDTemperature = -5f,
        SensorType = SensorType.RGGB,
        ObjectName = "SynthColourAlign",
        Gain = 100,
        Offset = 25,
    };

    /// <summary>Darks of the lights' exposure, an even pedestal under the noise, so that the lights are calibrated.</summary>
    private static void WriteDarks(string darksDir)
    {
        Directory.CreateDirectory(darksDir);
        for (var f = 0; f < 3; f++)
        {
            var (noise, data) = (new Random(300 + f), new float[Size, Size]);
            foreach (ref var value in MemoryMarshal.CreateSpan(ref data[0, 0], data.Length))
            {
                value = (float)Math.Round(80d + (Noise * Gaussian(noise)));
            }
            new Image([data], BitDepth.Int16, 16383f, 0f, 0f, Meta(f, FrameType.Dark)).WriteToFitsFile(Path.Combine(darksDir, $"dark_{f:D2}.fits"));
        }
    }

    /// <summary>Stacks the lights and reads the master's colours on its own stars (green's detection, every colour read on them).</summary>
    private async Task<ChannelOffsetsResult> StackAndReadAsync(IntegrationStrategyKind? forced, bool disableDrizzle, bool alignColours, double redLarger = 0d)
    {
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir, redLarger);
        return await ReadMasterAsync(workspace, await StackAsync(workspace, forced, disableDrizzle, alignColours, manifestPath: null));
    }

    private async Task<GroupResult> StackAsync(
        TempStackingWorkspace workspace, IntegrationStrategyKind? forced, bool disableDrizzle, bool alignColours, string? manifestPath,
        DebayerAlgorithm debayer = DebayerAlgorithm.AHD, bool nominal = false, int drizzleMinFrames = 6, int? lightsAtOnce = null, ILogger? logger = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new StackingOptions(
            DataRoot: workspace.RootDir,
            OutputDir: workspace.OutputDir,
            ForcedStrategy: forced,
            DisableBayerDrizzle: disableDrizzle,
            DrizzleOptions: new DrizzleOptions(MinFrameCount: drizzleMinFrames),
            ManifestPath: manifestPath,
            RejectCloud: false,
            AlignColours: alignColours,
            StackDebayerAlg: debayer)
        {
            NominalProbe = nominal,
            LightsAtOnce = lightsAtOnce,
        };
        var pipeline = new StackingPipeline(options, logger ?? new XunitLogger(output), catalogDb: null);

        var results = new List<GroupResult>();
        await foreach (var r in pipeline.RunAsync(ct))
        {
            results.Add(r);
        }

        results.Count.ShouldBe(1);
        var result = results[0];
        result.SkipReason.ShouldBeEmpty();
        result.FramesMatched.ShouldBeGreaterThanOrEqualTo(FrameCount - 2);
        result.MasterFitsPath.ShouldNotBeNull();
        return result;
    }

    private static Image LoadMaster(TempStackingWorkspace workspace, GroupResult result)
    {
        // The autocrop: the covered part of the canvas, with no NaN margin for the detection to trip over.
        result.MasterFitsPath.ShouldNotBeNull();
        var masterPath = result.MasterFitsPath;
        var autocrop = Path.Combine(
            Path.GetDirectoryName(masterPath) ?? workspace.OutputDir,
            Path.GetFileNameWithoutExtension(masterPath) + "_autocrop.fits");
        Image.TryReadFitsFile(File.Exists(autocrop) ? autocrop : masterPath, out var master).ShouldBeTrue();
        master.ShouldNotBeNull();
        master.ChannelCount.ShouldBe(3);
        return master;
    }

    private async Task<ChannelOffsetsResult> ReadMasterAsync(TempStackingWorkspace workspace, GroupResult result)
    {
        var master = LoadMaster(workspace, result);
        var stars = await master.FindStarsAsync(channel: 1, snrMin: 20f, minStars: 15, cancellationToken: TestContext.Current.CancellationToken);
        var read = master.ChannelOffsets(stars);
        output.WriteLine($"master stars {stars.Count}, used {read.StarsUsed}; red ({read.Red.Dx:+0.000;-0.000},{read.Red.Dy:+0.000;-0.000}) blue ({read.Blue.Dx:+0.000;-0.000},{read.Blue.Dy:+0.000;-0.000})");
        read.IsMeasured.ShouldBeTrue();
        read.StarsUsed.ShouldBeGreaterThanOrEqualTo(15);
        return read;
    }

    public static TheoryData<IntegrationStrategyKind?, bool, string> Paths => new()
    {
        // The debayered paths: the in-RAM integrator behind the warp producer, and the strip-warping TilePipelined.
        // Drizzle is NOT disabled here: 20 lights against MinFrameCount 6 make an auto-pick drizzle plausible, and a forced
        // debayering strategy must still read the demosaiced offsets (a gate on "drizzle is plausible" left these uncorrected).
        { IntegrationStrategyKind.InRamAllFrames, false, "debayered, warped by the producer" },
        { IntegrationStrategyKind.TilePipelined, false, "debayered, warped per strip" },
        // The Bayer drizzle paths: the streaming one, and the strip-pipelined one.
        { IntegrationStrategyKind.BayerDrizzle, false, "drizzle" },
        { IntegrationStrategyKind.TilePipelinedDrizzle, false, "drizzle, per strip" },
    };

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task RedAndBlueLandOnGreenWithinThreeHundredthsOfAPixelWhenAligned(IntegrationStrategyKind? kind, bool disableDrizzle, string path)
    {
        output.WriteLine(path);
        var read = await StackAndReadAsync(kind, disableDrizzle, alignColours: true);

        read.Red.Dx.ShouldBe(0d, Tolerance);
        read.Red.Dy.ShouldBe(0d, Tolerance);
        read.Blue.Dx.ShouldBe(0d, Tolerance);
        read.Blue.Dy.ShouldBe(0d, Tolerance);
    }

    // #2916: a wide lens draws red larger than green, here by .8 %, which is 1.4 px in a corner of these small frames. One shift a frame left the stars near
    // the edge with red tails.
    [Theory]
    [MemberData(nameof(Paths))]
    public async Task AColourTheLensDrawsLargerLandsOnGreenInTheCornersToo(IntegrationStrategyKind? kind, bool disableDrizzle, string path)
    {
        const double larger = .008;
        output.WriteLine(path);
        var read = await StackAndReadAsync(kind, disableDrizzle, alignColours: true, larger);

        var cornerPx = read.Middle.Length();
        output.WriteLine($"red is {read.Red.Larger * 100:0.0000} % larger, {read.Red.Larger * cornerPx:0.000} px in the corners; blue {read.Blue.Larger * cornerPx:0.000} px; the lens drew red {larger * cornerPx:0.00} px out");
        (larger * cornerPx).ShouldBeGreaterThan(1.3);
        read.Red.Dx.ShouldBe(0d, Tolerance);
        read.Red.Dy.ShouldBe(0d, Tolerance);
        (read.Red.Larger * cornerPx).ShouldBe(0d, Tolerance);
        (read.Blue.Larger * cornerPx).ShouldBe(0d, Tolerance);
    }

    // What the run says of its frames is what a user has to go by: a cloudy light with no stars reads no colours, and every other one does, whether the
    // stack debayers or drizzles.
    [Theory]
    [InlineData(IntegrationStrategyKind.InRamAllFrames)]
    [InlineData(IntegrationStrategyKind.BayerDrizzle)]
    public async Task TheRunSaysHowManyFramesHadNoStarsToReadTheColoursOn(IntegrationStrategyKind kind)
    {
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir, starless: FrameCount - 1);
        await StackAsync(workspace, kind, disableDrizzle: false, alignColours: true, manifestPath: null);

        output.Output.ShouldContain($"colour alignment: {FrameCount - 1} of {FrameCount} frames measured, 1 aligned with zero offsets");
    }

    /// <summary>
    /// A camera that holds its two greens at two levels (#2922), here one of a pixel's noise apart. The demosaic carries the step into green row by row, the
    /// same in every frame, so the stack keeps it while its noise falls. The frames lie on each other: where they wander by odd steps too, the rows
    /// average out, and how well they do is the luck of a night.
    /// </summary>
    [Theory]
    [InlineData(IntegrationStrategyKind.InRamAllFrames)]
    [InlineData(IntegrationStrategyKind.TilePipelined)]
    public async Task TheStackOfACameraWithTwoLevelsOfGreenHasNoRowPatternAndTheRunSaysSo(IntegrationStrategyKind kind)
    {
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir, greensApart: Noise, still: true);
        var master = LoadMaster(workspace, await StackAsync(workspace, kind, disableDrizzle: true, alignColours: true, manifestPath: null));

        // Neighbouring rows, pixel by pixel, so that the stars drop out.
        var green = master.GetChannelArray(1);
        var steps = new List<float>();
        var levels = new List<float>();
        for (var y = 8; y < master.Height - 9; y++)
        {
            for (var x = 8; x < master.Width - 8; x++)
            {
                levels.Add(green[y, x]);
                steps.Add((y & 1) == 0 ? green[y + 1, x] - green[y, x] : green[y, x] - green[y + 1, x]);
            }
        }
        // The master is written on a scale of its own; green's level is what the lights were drawn with.
        var perUnit = Colours[1].Level / Median(levels);
        var rows = Median(steps) * perUnit;
        output.WriteLine($"odd rows of green stand {rows:+0.000;-0.000} over even ones, the camera's greens {Noise} apart");
        Math.Abs(rows).ShouldBeLessThan(0.02f * Noise);
        output.Output.ShouldContain($"of a pixel's noise apart on {FrameCount} of {FrameCount} lights; each is brought to one level");

        static float Median(List<float> values) => StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(values));
    }

    /// <summary>
    /// VNG has no form for a strip of a frame. Asked for it, the strip strategy registered every light and then ended in an unhandled
    /// exception (#2929). Stated by hand it is refused now, before a light is read.
    /// </summary>
    [Fact]
    public async Task AStatedStrategyThatCannotDoTheDemosaicIsRefusedBeforeALightIsRead()
    {
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir);

        var refusal = await Should.ThrowAsync<IntegrationRefusedException>(() => StackAsync(
            workspace, IntegrationStrategyKind.TilePipelined, disableDrizzle: true, alignColours: true, manifestPath: null, DebayerAlgorithm.VNG));

        output.WriteLine(refusal.Message);
        refusal.Message.ShouldContain("--strategy TilePipelined cannot stack these lights");
        refusal.Message.ShouldContain("AHD can and VNG cannot");
        output.Output.ShouldNotContain("colour alignment");
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task RedAndBlueStayOffGreenWhenAlignmentIsOff(IntegrationStrategyKind? kind, bool disableDrizzle, string path)
    {
        output.WriteLine(path);
        var read = await StackAndReadAsync(kind, disableDrizzle, alignColours: false);

        // The frames' own shifts average to about 0.20 px (red, x) and -0.11 px (blue, x). A colour demosaic pulls red and blue
        // toward green, so a debayered master keeps only part of that (AHD: about 80 % of red's, 50 % of blue's, measured 0.055 px
        // on blue): the bound for blue is therefore 1.5 x Tolerance, still clear of the aligned reading's 0.03 and of its noise.
        Math.Abs(read.Red.Dx).ShouldBeGreaterThan(Tolerance * 3);
        Math.Abs(read.Blue.Dx).ShouldBeGreaterThan(Tolerance * 1.5);
    }

    /// <summary>
    /// A manifest run takes each frame's colour offsets from the manifest and never measures them on its own plates (#1993): a starless
    /// layer has no stars to read. Pinned through a manifest whose offsets were swapped for ones that correct nothing: the master of
    /// the run that reads it comes out as uncorrected as with alignment off, where a run that measured would land on green again.
    /// </summary>
    [Fact]
    public async Task AManifestRunUsesTheRecordedOffsetsAndDoesNotMeasure()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir);

        // The producing run records its offsets: twelve floats a frame (the mosaic's reading, then the demosaiced one the warp removes).
        var first = await StackAsync(workspace, IntegrationStrategyKind.InRamAllFrames, disableDrizzle: true, alignColours: true, manifestPath: null);
        first.MasterFitsPath.ShouldNotBeNull();
        var firstMasterPath = first.MasterFitsPath;
        var recorded = await StackManifest.TryReadAsync(StackManifest.PathFor(firstMasterPath), ct);
        recorded.ShouldNotBeNull();
        var matched = Array.FindAll(recorded.Frames, f => f.Fate is FrameFate.Matched);
        matched.Length.ShouldBeGreaterThanOrEqualTo(FrameCount - 2);
        foreach (var frame in matched)
        {
            frame.ColourOffsets.ShouldNotBeNull();
            frame.ColourOffsets.Length.ShouldBe(12);
        }

        // Reusing the manifest as written reproduces the alignment ...
        var control = await ReadMasterAsync(workspace, await StackAsync(
            workspace, IntegrationStrategyKind.InRamAllFrames, disableDrizzle: true, alignColours: true, StackManifest.PathFor(firstMasterPath)));
        control.Red.Dx.ShouldBe(0d, Tolerance);
        control.Blue.Dx.ShouldBe(0d, Tolerance);

        // A manifest holding the mosaic's six floats only (a drizzle run writes no demosaiced half) reused on a debayered run: the
        // demosaiced half is read on this run's plates, which still have their stars, and the alignment holds.
        var mosaicOnly = recorded with
        {
            Frames = [.. recorded.Frames.Select(f => f.ColourOffsets is { Length: 12 } o ? f with { ColourOffsets = o[..6] } : f)],
        };
        var mosaicOnlyPath = Path.Combine(workspace.OutputDir, "mosaic-only.manifest.json");
        await mosaicOnly.WriteAsync(mosaicOnlyPath, ct);
        var completed = await ReadMasterAsync(workspace, await StackAsync(
            workspace, IntegrationStrategyKind.InRamAllFrames, disableDrizzle: true, alignColours: true, mosaicOnlyPath));
        completed.Red.Dx.ShouldBe(0d, Tolerance);
        completed.Blue.Dx.ShouldBe(0d, Tolerance);

        // ... and offsets of 0.001 px on every colour, with the frames' own stars untouched and still there to be measured, leave the
        // colours where the frames put them: the run read the manifest and did not look.
        var tampered = recorded with
        {
            Frames = [.. recorded.Frames.Select(f => f.ColourOffsets is null
                ? f
                : f with { ColourOffsets = [0.001f, 0.001f, 0.001f, 0.001f, 0.001f, 0.001f, 0.001f, 0.001f, 0.001f, 0.001f, 0.001f, 0.001f] })],
        };
        var tamperedPath = Path.Combine(workspace.OutputDir, "tampered.manifest.json");
        await tampered.WriteAsync(tamperedPath, ct);
        var reused = await ReadMasterAsync(workspace, await StackAsync(
            workspace, IntegrationStrategyKind.InRamAllFrames, disableDrizzle: true, alignColours: true, tamperedPath));
        Math.Abs(reused.Red.Dx).ShouldBeGreaterThan(Tolerance * 3);
        Math.Abs(reused.Blue.Dx).ShouldBeGreaterThan(Tolerance * 1.5);
    }

    // The way the stack chose by itself, by its own log line. It chooses for the nominal host in these tests (nominal: true), so on every computer the same.
    private IntegrationStrategyKind PickedKind()
        => Enum.Parse<IntegrationStrategyKind>(Regex.Match(output.Output, @"\[strategy\] picked (\w+)").Groups[1].Value);

    private static async Task<ManifestFrame[]> MatchedFramesAsync(GroupResult result)
    {
        var manifest = await StackManifest.TryReadAsync(StackManifest.PathFor(result.MasterFitsPath.ShouldNotBeNull()), TestContext.Current.CancellationToken);
        var matched = Array.FindAll(manifest.ShouldNotBeNull().Frames, f => f.Fate is FrameFate.Matched);
        matched.Length.ShouldBeGreaterThanOrEqualTo(FrameCount - 2);
        return matched;
    }

    private static void ShouldBeTheSamePixels(Image master, Image other)
    {
        (master.Width, master.Height, master.ChannelCount).ShouldBe((other.Width, other.Height, other.ChannelCount));
        for (var c = 0; c < master.ChannelCount; c++)
        {
            var one = master.GetChannelSpan(c);
            var two = other.GetChannelSpan(c);
            var different = 0;
            for (var i = 0; i < one.Length; i++)
            {
                different += BitConverter.SingleToInt32Bits(one[i]) == BitConverter.SingleToInt32Bits(two[i]) ? 0 : 1;
            }

            different.ShouldBe(0, $"channel {c}, of {one.Length} pixels");
        }
    }

    /// <summary>
    /// What a demosaic leaves of the colours' offsets is of no use to a drizzle, which demosaics nothing, and reading it was a fifth of the measure pass. The drizzle
    /// that the stack picks by itself does without it, as a forced one does, and its master is the same to the bit.
    /// </summary>
    [Fact]
    public async Task ADrizzleTheStackPicksDoesNotReadWhatADemosaicWouldLeave()
    {
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir);

        var picked = await StackAsync(workspace, forced: null, disableDrizzle: false, alignColours: true, manifestPath: null, nominal: true);
        var kind = PickedKind();
        kind.ShouldBeOneOf(IntegrationStrategyKind.BayerDrizzle, IntegrationStrategyKind.TilePipelinedDrizzle);
        foreach (var frame in await MatchedFramesAsync(picked))
        {
            frame.ColourOffsets.ShouldNotBeNull().Length.ShouldBe(6, "the mosaic's reading alone");
        }

        var master = LoadMaster(workspace, picked);
        ShouldBeTheSamePixels(master, LoadMaster(workspace, await StackAsync(workspace, kind, disableDrizzle: false, alignColours: true, manifestPath: null)));
    }

    /// <summary>
    /// A drizzle stated where drizzle is opted out is not among the strategies, so the night is demosaiced: that is known before a light is measured, and the
    /// reading does not wait for the pick, which would load every light a second time. Nor does what the stated drizzle needs count: a group with
    /// fewer lights than its minimum is stacked all the same.
    /// </summary>
    [Theory]
    [InlineData(6)]
    [InlineData(FrameCount + 1)]
    public async Task ADrizzleStatedWhereDrizzleIsOptedOutReadsAtOnce(int drizzleMinFrames)
    {
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir);

        var stacked = await StackAsync(
            workspace, IntegrationStrategyKind.BayerDrizzle, disableDrizzle: true, alignColours: true, manifestPath: null, nominal: true,
            drizzleMinFrames: drizzleMinFrames);

        PickedKind().ShouldNotBeOneOf(IntegrationStrategyKind.BayerDrizzle, IntegrationStrategyKind.TilePipelinedDrizzle);
        output.Output.ShouldNotContain("what that leaves of their colours' offsets is read now");
        foreach (var frame in await MatchedFramesAsync(stacked))
        {
            frame.ColourOffsets.ShouldNotBeNull().Length.ShouldBe(12);
        }
    }

    /// <summary>
    /// That the frames do not lie apart is known only once they are registered. Such a night is demosaiced after all, and what the demosaic leaves of the colours'
    /// offsets is read then: the same reading on the same lights, so the master is the one of a run that knew from the start, to the bit.
    /// </summary>
    [Fact]
    public async Task ANightThatStandsStillIsDemosaicedWithTheReadingThatWaitedForThePick()
    {
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir, still: true);

        var picked = await StackAsync(workspace, forced: null, disableDrizzle: false, alignColours: true, manifestPath: null, nominal: true);
        var kind = PickedKind();
        kind.ShouldNotBeOneOf(IntegrationStrategyKind.BayerDrizzle, IntegrationStrategyKind.TilePipelinedDrizzle);
        output.Output.ShouldContain($"{kind} demosaics the lights, so what that leaves of their colours' offsets is read now, on {FrameCount} lights");
        var waited = await MatchedFramesAsync(picked);
        var master = LoadMaster(workspace, picked);

        var known = await StackAsync(workspace, kind, disableDrizzle: false, alignColours: true, manifestPath: null);
        ShouldBeTheSamePixels(master, LoadMaster(workspace, known));
        var readAtOnce = await MatchedFramesAsync(known);
        for (var f = 0; f < waited.Length; f++)
        {
            waited[f].ColourOffsets.ShouldNotBeNull().Length.ShouldBe(12);
            waited[f].ColourOffsets.ShouldBe(readAtOnce[f].ColourOffsets);
        }
    }

    /// <summary>
    /// A drizzled stack's manifest holds the mosaic's reading alone. A layer of its lights with their stars taken out has nothing to read the other on, so that is
    /// read on the lights the manifest names, and the layer's colours lie where those of a stack of the lights themselves do. So too where the remover left a
    /// remnant of each star, which is not what the colours are read on.
    /// </summary>
    [Theory]
    [InlineData(0d)]
    [InlineData(0.1d)]
    public async Task ALayerWithoutStarsOfADrizzledStackIsReadOnTheLightsItsManifestNames(double remnant)
    {
        using var lights = new TempStackingWorkspace();
        WriteLights(lights.LightsDir);
        var themselves = await MatchedFramesAsync(await StackAsync(lights, IntegrationStrategyKind.InRamAllFrames, disableDrizzle: false, alignColours: true, manifestPath: null));
        var drizzled = await StackAsync(lights, IntegrationStrategyKind.BayerDrizzle, disableDrizzle: false, alignColours: true, manifestPath: null);
        var named = await MatchedFramesAsync(drizzled);
        named[0].ColourOffsets.ShouldNotBeNull().Length.ShouldBe(6);

        using var plates = new TempStackingWorkspace();
        WriteLights(plates.LightsDir, platesOf: lights.LightsDir, remnant: remnant);
        var layer = await MatchedFramesAsync(await StackAsync(
            plates, IntegrationStrategyKind.InRamAllFrames, disableDrizzle: false, alignColours: true, StackManifest.PathFor(drizzled.MasterFitsPath.ShouldNotBeNull())));

        layer.Length.ShouldBe(named.Length, "a plate on which no star is found is one all the same, and the two layers agree on depth");
        output.Output.ShouldContain($"read on the lights that the manifest names, for {named.Length} frames");
        foreach (var plate in layer)
        {
            var light = Array.Find(themselves, l => l.ExposureStartUtc == plate.ExposureStartUtc).ShouldNotBeNull();
            plate.ColourOffsets.ShouldNotBeNull().Length.ShouldBe(12);
            plate.ColourOffsets.ShouldBe(light.ColourOffsets.ShouldNotBeNull(), 1e-4);
        }
    }

    /// <summary>
    /// How many lights are measured at once changes the time and nothing else: the master and every number that the manifest holds of a frame are the same to the bit. So for
    /// a night whose frames lie apart, and for one that stands still and has its lights read once more, several at once there too.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HowManyLightsAreMeasuredAtOnceChangesNothing(bool still)
    {
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir, still: still);

        var alone = await StackAsync(workspace, forced: null, disableDrizzle: false, alignColours: true, manifestPath: null, nominal: true, lightsAtOnce: 1);
        var (master, frames) = (LoadMaster(workspace, alone), await FramesAsJsonAsync(alone));

        var together = await StackAsync(workspace, forced: null, disableDrizzle: false, alignColours: true, manifestPath: null, nominal: true, lightsAtOnce: 5);
        ShouldBeTheSamePixels(master, LoadMaster(workspace, together));
        (await FramesAsJsonAsync(together)).ShouldBe(frames);
    }

    /// <summary>
    /// With as many lights under way as there are threads each light has one (<see cref="SideBySide.ThreadsForEach"/>), and every loop in the work on it has to ask for that, as
    /// <see cref="ParallelFor"/> does. So for a drizzle, which has more of them under way than a stack that demosaics its lights.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(IntegrationStrategyKind.InRamAllFrames, true)]
    public async Task NoLoopInTheWorkOnALightTakesMoreThanItsThreads(IntegrationStrategyKind? forced, bool disableDrizzle)
    {
        Assert.SkipWhen(Environment.ProcessorCount >= FrameCount, "There are not as many lights as this computer has threads.");
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir);
        WriteDarks(Path.Combine(workspace.RootDir, "DARK"));
        using var loops = new LoopsWhereThereIsOneThread();

        var log = new RecordingLogger(new XunitLogger(output));

        _ = await StackAsync(workspace, forced, disableDrizzle, alignColours: true, manifestPath: null, nominal: true, lightsAtOnce: FrameCount, logger: log);

        log.Messages.Count(static line => line.Contains("dark master: ", StringComparison.Ordinal) && !line.Contains("NONE", StringComparison.Ordinal)).ShouldBe(1, "premise: the lights are calibrated");
        loops.HeardOf.ShouldBeGreaterThan(0, "the combining spreads");
        loops.Begun.ShouldBeEmpty();
    }

    /// <summary>The same of every way to demosaic a light.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(DebayerAlgorithm.BilinearMono)]
    [InlineData(DebayerAlgorithm.VNG)]
    [InlineData(DebayerAlgorithm.AHD)]
    [InlineData(DebayerAlgorithm.MHC)]
    [InlineData(DebayerAlgorithm.MHCHeld)]
    public async Task ADemosaicTakesNoMoreThanItsThreads(DebayerAlgorithm algorithm)
    {
        var ct = TestContext.Current.CancellationToken;
        var random = new Random(3090);
        var mosaic = new float[97, 64];
        foreach (ref var value in MemoryMarshal.CreateSpan(ref mosaic[0, 0], mosaic.Length))
        {
            value = 1000f + (500f * random.NextSingle());
        }
        var light = new Image([mosaic], BitDepth.Float32, 1500f, 1000f, 0f, new ImageMeta { SensorType = SensorType.RGGB });
        var spread = await light.DebayerAsync(algorithm, cancellationToken: ct);
        using var loops = new LoopsWhereThereIsOneThread();

        var onOneThread = await OnOneThreadAsync(stop => light.DebayerAsync(algorithm, cancellationToken: stop), ct);

        loops.Begun.ShouldBeEmpty();
        for (var c = 0; c < spread.ChannelCount; c++)
        {
            onOneThread.GetChannelSpan(c).SequenceEqual(spread.GetChannelSpan(c)).ShouldBeTrue($"channel {c}, to the bit");
        }
    }

    /// <summary>The same of a warp whose kernel makes a plane of its own first (<see cref="WarpInterpolation.Lanczos3Rooted"/>).</summary>
    [Fact(Timeout = 60_000)]
    public async Task ARootedWarpTakesNoMoreThanItsThreads()
    {
        var ct = TestContext.Current.CancellationToken;
        var random = new Random(3090);
        var plane = new float[97, 129]; // wider than a block of the noise estimate, or the plane is not taken to its root
        foreach (ref var value in MemoryMarshal.CreateSpan(ref plane[0, 0], plane.Length))
        {
            value = 1000f + (500f * random.NextSingle());
        }
        var light = new Image([plane], BitDepth.Float32, 1500f, 1000f, 0f, new ImageMeta { SensorType = SensorType.Monochrome });
        Task<Image> WarpAsync(CancellationToken stop) => light.WarpToReferenceGridAsync(Matrix3x2.CreateTranslation(0.4f, 0.6f), 129, 97, WarpInterpolation.Lanczos3Rooted, stop);
        RootedPlane.TryCreate(light, 0, plane).ShouldNotBeNull("premise: this plane is taken to its root");
        using var loops = new LoopsWhereThereIsOneThread();

        _ = await OnOneThreadAsync(WarpAsync, ct);

        loops.Begun.ShouldBeEmpty();
    }

    /// <summary><paramref name="work"/>, done as the work on one of as many pictures as there are threads is, so that it has one thread.</summary>
    private static async Task<T> OnOneThreadAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct) where T : class
    {
        var all = Environment.ProcessorCount;
        var (begun, done) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var atWork = 0;

        var results = await SideBySide.SelectAsync<int, T?>([.. Enumerable.Range(0, all)], all, async (item, stop) =>
        {
            if (Interlocked.Increment(ref atWork) == all)
            {
                begun.SetResult();
            }
            await begun.Task.WaitAsync(stop);
            if (item > 0)
            {
                await done.Task.WaitAsync(stop);
                return null;
            }
            var made = await work(stop);
            done.SetResult();
            return made;
        }, ct).ToListAsync(ct);

        return results[0].ShouldNotBeNull();
    }

    /// <summary>
    /// A graphics card is looked for while the lights of a drizzle are measured, whether or not their colours are placed. Lights of an empty sky end the stack before anything is added up, so a card
    /// that was asked for was asked for ahead.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADrizzlesCardIsLookedForWhileTheLightsAreMeasured(bool alignColours)
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        WriteLights(workspace.LightsDir, emptySky: true);
        var cards = new CardsAskedFor();
        var options = new StackingOptions(
            DataRoot: workspace.RootDir,
            OutputDir: workspace.OutputDir,
            ForcedStrategy: IntegrationStrategyKind.BayerDrizzle,
            RejectCloud: false,
            AlignColours: alignColours);

        var results = await new StackingPipeline(options, new XunitLogger(output), catalogDb: null, graphicsCards: cards).RunAsync(ct).ToListAsync(ct);

        results.ShouldHaveSingleItem().SkipReason.ShouldNotBeEmpty("premise: nothing is added up");
        cards.Asked.ShouldBe(1);
    }

    /// <summary>Counts how often it was asked for a card, and has none.</summary>
    private sealed class CardsAskedFor : IGraphicsCards
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public ImmutableArray<string> Describe() => [];

        public bool TryChoose(ComputeDevice device, [NotNullWhen(true)] out IGraphicsCard? card, [NotNullWhen(false)] out string? whyNot)
        {
            Interlocked.Increment(ref _asked);
            (card, whyNot) = (null, "none here");
            return false;
        }
    }

    /// <summary>
    /// How many lights are measured at once goes by the computer's threads and by the memory that is free: one for each thread, and no more than fit where the memory is short or the
    /// pictures are large.
    /// </summary>
    [Theory]
    [InlineData(3008, 3008, 16, 32.0, 16)]
    [InlineData(3008, 3008, 64, 32.0, 59)]
    [InlineData(3008, 3008, 4, 32.0, 4)]
    [InlineData(3008, 3008, 2, 32.0, 2)]
    [InlineData(3008, 3008, 1, 32.0, 1)]
    [InlineData(3008, 3008, 16, 2.0, 3)]
    [InlineData(3008, 3008, 16, 1.0, 1)]
    [InlineData(3008, 3008, 16, 0.0, 1)]
    [InlineData(9576, 6388, 16, 32.0, 8)]
    [InlineData(9576, 6388, 16, 8.0, 2)]
    public void HowManyLightsAreMeasuredAtOnceGoesByThreadsAndFreeMemory(int width, int height, int processors, double freeGigabytes, int expected)
        => StackingPipeline.LightsAtOnce(width, height, processors, (long)(freeGigabytes * (1L << 30))).ShouldBe(expected);

    private static async Task<string[]> FramesAsJsonAsync(GroupResult result)
    {
        var manifest = await StackManifest.TryReadAsync(StackManifest.PathFor(result.MasterFitsPath.ShouldNotBeNull()), TestContext.Current.CancellationToken);
        return [.. manifest.ShouldNotBeNull().Frames.Select(static f => JsonSerializer.Serialize(f, StackManifestJsonContext.Default.ManifestFrame))];
    }
}
