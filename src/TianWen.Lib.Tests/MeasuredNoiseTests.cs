using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.AI.Imaging.Onnx;
using TianWen.Cli;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <c>remove-stars --measured-noise</c> (E16c step 2's S5): TianWen's own model reads its noise plane from the standard error
/// the stack measured beside a master, not from an estimate read with the frame's stars in. The runner's measured plane is its
/// estimated plane with the measurement in the model's place; the split hands each plane its measured noise on that plane's
/// input scale; the operation reads the sidecar beside each file, and says where there is none.
/// </summary>
public sealed class MeasuredNoiseTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    /// <summary>
    /// The runner's two plane functions agree where the measurement is what the estimate's model gives (each channel its own
    /// calibration, all three combined as the runner combines them), and the measured plane follows the measurement where it
    /// does not: a field whose noise between the stars is 0.6 of the estimate gets a plane 0.6 as high.
    /// </summary>
    [Fact]
    public void TheRunnersMeasuredPlaneIsItsEstimatedPlaneWithTheMeasurementInTheModelsPlace()
    {
        const int size = 64, channels = 3;
        const float level = 0.3f;
        var n = size * size;
        StretchedNoise.ChannelStretch[] stretches = [new(0.08, 0.001), new(0.10, 0.002), new(0.07, 0.001)];
        LinearDegradation.NoiseCalibration[] calibrations = [new(0.0, 0.02, 0.004, 1), new(0.0, 0.03, 0.003, 1), new(0.0, 0.02, 0.005, 1)];
        var chw = Enumerable.Repeat(level, channels * n).ToArray();
        var sigma = new float[channels * n];
        for (var c = 0; c < channels; c++)
        {
            var linear = Image.MidtonesTransferFunction(1.0 - stretches[c].MidtonesBalance, level) + stretches[c].OrigMin;
            Array.Fill(sigma, (float)calibrations[c].SigmaAt(linear, N2nLinearRunner.MasterPlaneDepth), c * n, n);
        }

        var estimated = N2nLinearRunner.ChunkPlane(chw, channels, size, size, stretches, calibrations);
        var measured = N2nLinearRunner.ChunkMeasuredPlane(chw, sigma, channels, size, size, stretches);
        for (var i = 0; i < n; i++)
        {
            measured[i].ShouldBe(estimated[i], estimated[i] * 1e-5f);
        }

        var lower = N2nLinearRunner.ChunkMeasuredPlane(chw, [.. sigma.Select(static s => s * 0.6f)], channels, size, size, stretches);
        (lower[(n / 2) + (size / 2)] / estimated[(n / 2) + (size / 2)]).ShouldBe(0.6f, 1e-4f);
    }

    /// <summary>
    /// The runner refuses a measured noise far above its own estimate (#2831): the estimate reads the frame with its stars in,
    /// so it can only overstate the grain between them, and a standard error five times it (a stack that read the sky's drift
    /// as noise) is not the grain. A sound one, under the estimate, is taken; a channel with no measurement refuses it.
    /// </summary>
    [Fact]
    public void TheRunnerRefusesAMeasuredNoiseFarAboveItsEstimate()
    {
        var calibration = new LinearDegradation.NoiseCalibration(0.0, 0.02, 0.004, 40);
        var sigma = (float)calibration.SigmaAt(calibration.BackgroundAdu, N2nLinearRunner.MasterPlaneDepth);

        StarRemoverRunner.AcceptsMeasuredNoise(Flat(sigma * 0.6f), [calibration], out var sound).ShouldBeTrue();
        sound[0].ShouldBe(0.6, 1e-4);
        StarRemoverRunner.AcceptsMeasuredNoise(Flat(sigma * 5f), [calibration], out var drifted).ShouldBeFalse();
        drifted[0].ShouldBe(5.0, 1e-4);
        StarRemoverRunner.AcceptsMeasuredNoise(Flat(float.NaN), [calibration], out _).ShouldBeFalse("no measurement is no reason to trust one");
    }

    /// <summary>
    /// The split puts a set of planes on one scale, dividing a set above 1 by its peak; each plane's measured noise goes to the
    /// remover divided by the same divisor, so the two stay on one scale, and a plane given none is handed none.
    /// </summary>
    [Fact]
    public async Task EachPlanesMeasuredNoiseReachesTheRemoverOnItsPlanesScale()
    {
        var ct = TestContext.Current.CancellationToken;
        var remover = new NoiseRecorder();
        Image[] adu = [Flat(400f), Flat(1000f)];
        Image?[] errors = [Flat(8f), null];

        await NarrowbandCombination.SplitStarsAsync(adu, remover, protectCores: null, fillDigs: false, catalogStars: null,
            holdAtOrUnderPlane: true, EnhanceOptions.Default, errors, progress: null, ct);

        remover.Seen.ToArray().ShouldBe([8f / 1000f, float.NaN], "the set's peak, 1000, divides the plane and its noise alike; the second plane has none");

        var unit = new NoiseRecorder();
        await NarrowbandCombination.SplitStarsAsync([Flat(0.4f)], unit, protectCores: null, fillDigs: false, catalogStars: null,
            holdAtOrUnderPlane: true, EnhanceOptions.Default, [Flat(0.008f)], progress: null, ct);
        unit.Seen.ToArray().ShouldBe([0.008f], "a set that fits [0, 1] goes as it is, and so does its noise");

        await Should.ThrowAsync<ArgumentException>(() => NarrowbandCombination.SplitStarsAsync(adu, remover, protectCores: null, fillDigs: false,
            catalogStars: null, holdAtOrUnderPlane: true, EnhanceOptions.Default, [Flat(8f)], progress: null, ct));
    }

    /// <summary>
    /// <c>remove-stars --measured-noise</c> reads the standard error the stack wrote beside the master
    /// (<see cref="IntegrationFitsWriter.WriteStandardErrorMap"/>) and hands it to the remover; without the flag it hands none,
    /// and a master with no sidecar is estimated and said.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task RemoveStarsReadsTheMeasuredNoiseBesideTheMasterOnlyWhenAsked()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = _folders.Create("measured-noise-verb-").FullName;
        var withSidecar = Path.Combine(dir, "master.fits");
        Flat(0.3f).WriteToFitsFile(withSidecar, wcs: null);
        // A gentle ramp, 0.0036 to 0.0044 across the frame: the sidecar is stored as a logarithm over its own range.
        IntegrationFitsWriter.WriteStandardErrorMap(withSidecar, Ramp(0.0036f, 0.0044f), frameCount: 40);
        var centre = Ramp(0.0036f, 0.0044f)[0, 8, 8];
        var without = Path.Combine(dir, "bare.fits");
        Flat(0.3f).WriteToFitsFile(without, wcs: null);
        var remover = new NoiseRecorder();
        var (command, said) = ImageCommand(remover);

        async Task RunAsync(string input, string name, params string[] more)
        {
            said.Clear();
            var exit = await command.Parse(["remove-stars", input, "--no-protect-cores", "--no-fill-digs", "--no-stars", .. more, "-o", Path.Combine(dir, name + ".fits")])
                .InvokeAsync(cancellationToken: ct);
            foreach (var line in said)
            {
                output.WriteLine(line);
            }
            exit.ShouldBe(0);
        }

        await RunAsync(withSidecar, "plain");
        remover.Seen.TryDequeue(out var plain).ShouldBeTrue();
        float.IsNaN(plain).ShouldBeTrue("without --measured-noise the remover is handed no measured noise");

        await RunAsync(withSidecar, "measured", "--measured-noise");
        remover.Seen.TryDequeue(out var measured).ShouldBeTrue();
        measured.ShouldBe(centre, centre * 2e-3f, "the sidecar's standard error, read back in the master's units");
        said.ShouldContain(line => line.Contains("its plane is read from its measured noise"));

        await RunAsync(without, "estimated", "--measured-noise");
        remover.Seen.TryDequeue(out var estimated).ShouldBeTrue();
        float.IsNaN(estimated).ShouldBeTrue("a master with no sidecar is estimated");
        said.ShouldContain(line => line.Contains("no standard error beside it; its plane is estimated"));

        // A remover that reads no measured noise (RC-Astro): the sidecar is not read and the run says so once.
        var deaf = new NoiseRecorder { TakesMeasuredNoise = false };
        var (deafCommand, deafSaid) = ImageCommand(deaf);
        var deafExit = await deafCommand.Parse(["remove-stars", withSidecar, "--no-protect-cores", "--no-fill-digs", "--no-stars", "--measured-noise", "-o", Path.Combine(dir, "deaf.fits")])
            .InvokeAsync(cancellationToken: ct);
        deafExit.ShouldBe(0);
        deaf.Seen.TryDequeue(out var deafSeen).ShouldBeTrue();
        float.IsNaN(deafSeen).ShouldBeTrue("a remover that reads no measured noise is handed none");
        deafSaid.ShouldContain(line => line.Contains("reads no measured noise"));
        deafSaid.ShouldNotContain(line => line.Contains("its plane is read from its measured noise"));
    }

    /// <summary>The operation's own command line carries the setting, so an edit list's step and the verb run alike.</summary>
    [Fact]
    public void TheSettingIsOnTheOperationsCommandLine()
    {
        var operation = new RemoveStarsOperation(new NoiseRecorder());
        var outputs = new[] { new StepOutputs("out.fits") };
        operation.CommandLine(new RemoveStarsSettings(), ["in.fits"], outputs).ShouldNotContain("--measured-noise");
        operation.CommandLine(new RemoveStarsSettings { MeasuredNoise = true }, ["in.fits"], outputs).ShouldContain("--measured-noise");
    }

    private static Image Ramp(float from, float to)
    {
        var plane = new float[16, 16];
        for (var y = 0; y < 16; y++)
        {
            for (var x = 0; x < 16; x++)
            {
                plane[y, x] = from + ((to - from) * x / 15f);
            }
        }
        return new Image([plane], BitDepth.Float32, to, from, 0f, new ImageMeta());
    }

    private static Image Flat(float value)
    {
        var plane = new float[16, 16];
        for (var y = 0; y < 16; y++)
        {
            for (var x = 0; x < 16; x++)
            {
                plane[y, x] = value;
            }
        }
        return new Image([plane], BitDepth.Float32, value, value, 0f, new ImageMeta());
    }

    // The real image command, its remover the given one, with what it said.
    private static (System.CommandLine.Command Command, List<string> Said) ImageCommand(IStarRemover remover)
    {
        var said = new List<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Add(call.Arg<string>()));
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Add("error: " + call.Arg<string>()));
        var command = new ImageSubCommand(
            host,
            new SharpenPipeline(),
            remover,
            Substitute.For<IGradientCorrector>(),
            Substitute.For<IBackgroundExtractor>(),
            new MasterPreviewRenderer(catalogDb: null, NullLogger.Instance),
            objectDb: null).Build();
        return (command, said);
    }

    /// <summary>A star remover that hands its input back and records, for each run, the measured noise it was handed at the
    /// centre (NaN where none), read during the run since the split releases it after.</summary>
    private sealed class NoiseRecorder : IStarRemover
    {
        public string Name => "Test/noise-recorder";

        public bool TakesMeasuredNoise { get; init; } = true;

        public ConcurrentQueue<float> Seen { get; } = new();

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
            => EnhanceAsync(input, EnhanceOptions.Default, null, cancellationToken);

        public Task<Image> EnhanceAsync(Image input, EnhanceOptions options, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
        {
            Seen.Enqueue(options.StandardError is { } error ? error[0, error.Height / 2, error.Width / 2] : float.NaN);
            var (channels, w, h) = input.Shape;
            var data = new float[channels][,];
            for (var c = 0; c < channels; c++)
            {
                data[c] = new float[h, w];
                input.GetChannelSpan(c).CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref data[c][0, 0], w * h));
            }
            return Task.FromResult(new Image(data, BitDepth.Float32, input.MaxValue, input.MinValue, 0f, input.ImageMeta));
        }
    }
}
