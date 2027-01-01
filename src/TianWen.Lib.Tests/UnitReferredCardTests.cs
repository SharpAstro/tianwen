using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Workbench;
using Xunit;
using static TianWen.Lib.Tests.UnitScaleFakes;

namespace TianWen.Lib.Tests;

/// <summary>
/// A file says its samples are on a unit scale (<c>UNITREF</c>, <see cref="ImageMeta.UnitReferred"/>), so an image whose
/// deblurred star stands above 2.0 is still read as unit-referred, and its stars are found (#2504).
/// </summary>
/// <remarks>
/// The numbers are 10P/Tempel 2's: a master peaking at 0.855 on a sky of 0.0068 came back from BlurXTerminator peaking at
/// 2.995, which judged by its peak alone is ADU. Read that way its histogram, its background and its star list were empty,
/// and every step after it in a chain divided the frame by 2.995.
/// </remarks>
public sealed class UnitReferredCardTests(ITestOutputHelper output) : IDisposable
{
    private const int Width = 512;
    private const int Height = 512;
    private const int PlantedStars = 40;
    private const float Sky = 0.0068f;
    private const float LiftedPeak = 2.995f;

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Fact]
    public async Task ADeblurredStarAboveTwoStaysUnitReferredWhenTheFileSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("unitref-").FullName;
        var declared = Path.Combine(folder, "declared.fits");
        var silent = Path.Combine(folder, "silent.fits");
        StarField(LiftedPeak, Meta() with { UnitReferred = true }).WriteToFitsFile(declared);
        StarField(LiftedPeak, Meta()).WriteToFitsFile(silent);

        Image.TryReadFitsFile(declared, out var read).ShouldBeTrue();
        Image.TryReadFitsFile(silent, out var unsaid).ShouldBeTrue();
        read.ShouldNotBeNull();
        unsaid.ShouldNotBeNull();
        output.WriteLine($"declared: peak {read.MaxValue}, UNITREF {read.ImageMeta.UnitReferred}; silent: peak {unsaid.MaxValue}");

        // The peak says what the peak is, and only the card says the scale.
        read.MaxValue.ShouldBe(LiftedPeak, 1e-3f);
        read.HasUnitScalePeak.ShouldBeFalse("a peak of 2.995 is not a unit-scale peak, and the property still says so");
        read.ImageMeta.UnitReferred.ShouldBeTrue("the card round-trips");
        read.IsUnitReferred.ShouldBeTrue("the file says its samples are on a unit scale");
        read.IsUnitScaledFloat.ShouldBeTrue("so the histogram bins it as [0, 1] data");
        unsaid.IsUnitReferred.ShouldBeFalse("premise: without the card the peak decides, and judges this frame ADU (#2504)");

        var stars = await read.FindStarsAsync(0, snrMin: 10f, minStars: 20, logger: new XunitLogger(output), cancellationToken: ct);
        output.WriteLine($"found {stars.Count} of {PlantedStars + 1} stars");
        stars.Count.ShouldBeGreaterThan(PlantedStars / 2, "a frame read as unit-referred finds its stars; read as ADU it found none");
    }

    [Fact]
    public async Task TheDeblurStepWritesTheCardAndIsVersionFour()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("unitref-deblur-").FullName;
        var master = Path.Combine(folder, "master.fits");
        var result = Path.Combine(folder, "deblurred.fits");
        StarField(0.855f, Meta()).WriteToFitsFile(master);
        var deblur = new DeblurOperation(new LiftingDeblurrer(3.5f));

        var outcome = await deblur.RunJointAsync(new DeblurSettings(), [OperationInput.FromFile(master)], [new StepOutputs(result)], output.WriteLine, ct);

        outcome.Failure.ShouldBe(OperationFailure.None, outcome.Message);
        deblur.Description.Version.ShouldBe(5, "a version 1 result, which every reader took for ADU, runs again; "
            + "version 3: a BOTTOM-UP photo no longer comes back upside down (#2820); "
            + "version 4: the master's coverage and saturation go on with the result; "
            + "version 5: the grain of a hole's rim no longer runs into it (#2573)");
        Image.TryReadFitsFile(result, out var read).ShouldBeTrue();
        read.ShouldNotBeNull();
        read.MaxValue.ShouldBeGreaterThan(2f, "premise: the lifted star stands above where the peak alone says unit scale");
        read.ImageMeta.UnitReferred.ShouldBeTrue("the file the step wrote carries UNITREF");
        SkyOf(read).ShouldBe(Sky, Sky * 0.05f, "the deblur leaves the sky on its input's scale");
    }

    [Theory]
    [InlineData(GradientBackend.Classical)]
    [InlineData(GradientBackend.Graxpert)]
    public async Task TheGradientStepOnADeblurredFileKeepsItsScaleAndTheCard(GradientBackend backend)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("unitref-flatten-").FullName;
        var deblurred = Path.Combine(folder, "deblurred.fits");
        var result = Path.Combine(folder, "flattened.fits");
        StarField(LiftedPeak, Meta() with { UnitReferred = true }).WriteToFitsFile(deblurred);
        // A model that refuses a peak above 1.5, as GraXpert's background model and TianWen's ONNX models do.
        var flatten = new GradientOperation(new ClassicalBackgroundExtractor(), new GuardedCorrector());

        var outcome = await flatten.RunAsync(new GradientSettings { Backend = backend }, [OperationInput.FromFile(deblurred)], result, output.WriteLine, ct);

        outcome.Failure.ShouldBe(OperationFailure.None, outcome.Message);
        Image.TryReadFitsFile(result, out var read).ShouldBeTrue();
        read.ShouldNotBeNull();
        output.WriteLine($"{backend}: peak {read.MaxValue}, sky {SkyOf(read)}, UNITREF {read.ImageMeta.UnitReferred}");
        read.ImageMeta.UnitReferred.ShouldBeTrue("the step carries its input's card onto its result");
        read.MaxValue.ShouldBeGreaterThan(2f, "the lifted star is still on the input's scale");
        SkyOf(read).ShouldBe(Sky, Sky * 0.25f, $"the sky stays at {Sky}, not {Sky / LiftedPeak} as when the step divided the frame by its lifted star");
    }

    /// <summary>
    /// A master in ADU comes back in ADU, its background too: <c>image flatten</c> gave both on [0, 1] and said nothing, so the file no
    /// longer compared with its siblings (#2202).
    /// </summary>
    /// <param name="backend">The classical fit, or a model.</param>
    /// <param name="depth">How the file holds its samples.</param>
    /// <param name="fullScale">The sensor's full scale where the file states one (SATURATE); it is then the divisor, not the peak.</param>
    [Theory]
    [InlineData(GradientBackend.Classical, BitDepth.Float32, null)]
    [InlineData(GradientBackend.Classical, BitDepth.Float32, 65535f)]
    [InlineData(GradientBackend.Classical, BitDepth.Int16, null)]
    [InlineData(GradientBackend.Graxpert, BitDepth.Float32, null)]
    [InlineData(GradientBackend.Graxpert, BitDepth.Float32, 65535f)]
    public async Task TheGradientStepOnAFileInAduKeepsItsScale(GradientBackend backend, BitDepth depth, float? fullScale)
    {
        var ct = TestContext.Current.CancellationToken;
        const float sky = 1200f;
        const float peak = 30000f;
        var folder = _folders.Create("adu-flatten-").FullName;
        var master = Path.Combine(folder, "master.fits");
        var result = Path.Combine(folder, "flattened.fits");
        var field = StarField(peak, Meta() with { SensorFullScaleAdu = fullScale }, sky: sky);
        new Image([field.GetChannelArray(0)], depth, field.MaxValue, field.MinValue, 0f, field.ImageMeta).WriteToFitsFile(master);
        var flatten = new GradientOperation(new ClassicalBackgroundExtractor(), new GuardedCorrector());
        var settings = new GradientSettings { Backend = backend };

        var outcome = await flatten.RunAsync(settings, [OperationInput.FromFile(master)], result, output.WriteLine, ct);

        outcome.Failure.ShouldBe(OperationFailure.None, outcome.Message);
        Image.TryReadFitsFile(master, out var source).ShouldBeTrue();
        Image.TryReadFitsFile(result, out var read).ShouldBeTrue();
        source.ShouldNotBeNull();
        read.ShouldNotBeNull();
        output.WriteLine($"peak {source.MaxValue} to {read.MaxValue}, sky {SkyOf(source)} to {SkyOf(read)}, full scale {read.ImageMeta.SensorFullScaleAdu}");
        source.IsUnitReferred.ShouldBeFalse("premise: the master is in ADU");
        read.IsUnitReferred.ShouldBeFalse("so is what the step wrote");
        SkyOf(read).ShouldBe(sky, sky * 0.1f);
        read.MaxValue.ShouldBe(peak, peak * 0.05f);
        read.ImageMeta.SensorFullScaleAdu.ShouldBe(source.ImageMeta.SensorFullScaleAdu);

        var (both, _) = await flatten.ExtractAsync(source, settings, keepBackground: true, output.WriteLine, ct);
        var background = both.ShouldNotBeNull().Background.ShouldNotBeNull();
        background.IsUnitReferred.ShouldBeFalse("--save-gradient's file is on the same scale");
        SkyOf(background).ShouldBe(sky, sky * 0.1f);
    }

    /// <summary>
    /// The enhance writes on its input's scale, as every single step does (#2804): its models are given [0, 1] whatever the input, and
    /// an input in ADU comes back in ADU, on its own peak and sky and with its full scale still stated.
    /// </summary>
    [Theory]
    [InlineData(30000f, 1200f, false, null)]
    [InlineData(30000f, 1200f, false, 65535f)]
    [InlineData(0.855f, Sky, true, null)]
    public async Task TheEnhanceWritesOnItsInputsScale(float peak, float sky, bool unitReferred, float? fullScale)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("unitref-enhance-").FullName;
        var (input, result) = (Path.Combine(folder, "master.fits"), Path.Combine(folder, "enhanced.fits"));
        var source = StarField(peak, Meta() with { SensorFullScaleAdu = fullScale }, sky: sky);
        source.WriteToFitsFile(input);
        var enhance = new EnhanceOperation(new SharpenPipeline(denoiser: new GuardedDenoiser()));
        enhance.Start(source, EnhanceOptions.Default).Normalised.IsUnitReferred.ShouldBeTrue("a model is given [0, 1]");

        var outcome = await enhance.RunAsync(new EnhanceSettings(), [OperationInput.FromFile(input)], result, output.WriteLine, ct);

        outcome.Succeeded.ShouldBeTrue(outcome.Message);
        Image.TryReadFitsFile(result, out var read).ShouldBeTrue();
        read.ShouldNotBeNull().IsUnitReferred.ShouldBe(unitReferred);
        read.MaxValue.ShouldBe(peak, peak * 0.05f);
        SkyOf(read).ShouldBe(sky, sky * 0.1f);
        read.ImageMeta.SensorFullScaleAdu.ShouldBe(fullScale, "the sensor's full scale is still stated where the input stated one");
    }


    /// <summary>
    /// A lifted unit-referred master that states a sensor full scale above its peak (SATURATE 4, peak 2.995): the models are given it
    /// divided by the full scale, so the result must be multiplied back by that, not by the peak (the reported divisor is the one applied).
    /// </summary>
    [Fact]
    public async Task TheEnhanceMultipliesBackByTheDivisorItApplied()
    {
        var ct = TestContext.Current.CancellationToken;
        const float fullScale = 4f;
        var source = StarField(LiftedPeak, Meta() with { UnitReferred = true, SensorFullScaleAdu = fullScale });
        var pipeline = new SharpenPipeline(denoiser: new GuardedDenoiser());

        var result = await pipeline.ProcessAsync(new SharpenRequest(source, [new DenoiseFrameStep()]), EnhanceOptions.Default, cancellationToken: ct);

        result.ModelRangeDivisor.ShouldBe(fullScale, "the pipeline divided by the stated full scale, which stands above the peak");
        var written = result.Final.ShouldNotBeNull().BackOnTheScaleOfAnEnhanceOf(source, result.ModelRangeDivisor);
        written.MaxValue.ShouldBe(LiftedPeak, LiftedPeak * 0.1f, "the lifted star is where it was");
        SkyOf(written).ShouldBe(Sky, Sky * 0.25f);
    }

    /// <summary>
    /// <c>image sharpen</c> writes its final and its plates through one method: a lifted unit-referred master comes back with its star
    /// still above 1.0 and its sky where it was (#2804), and an ADU master in ADU.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImageSharpenWritesALiftedMasterOnItsInputsScale(bool lifted)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("unitref-sharpen-cli-").FullName;
        var path = Path.Combine(folder, "sharpened.fits");
        var (peak, sky) = lifted ? (LiftedPeak, Sky) : (30000f, 1200f);
        var source = StarField(peak, lifted ? Meta() with { UnitReferred = true } : Meta(), sky: sky);
        var pipeline = new SharpenPipeline(denoiser: new GuardedDenoiser());
        // As `image sharpen` does: the input goes onto the unit scale first (EnhanceOperation.Start), the original is what the writer reads.
        var normalised = new EnhanceOperation(pipeline).Start(source, EnhanceOptions.Default).Normalised;
        var result = await pipeline.ProcessAsync(new SharpenRequest(normalised, [new DenoiseFrameStep()]), EnhanceOptions.Default, cancellationToken: ct);

        TianWen.Cli.ImageSubCommand.WriteOnTheScaleOf(source, result.ModelRangeDivisor, result.Final.ShouldNotBeNull(), path, null, []);

        Image.TryReadFitsFile(path, out var read).ShouldBeTrue();
        read.ShouldNotBeNull().IsUnitReferred.ShouldBe(lifted);
        read.MaxValue.ShouldBe(peak, peak * 0.1f);
        SkyOf(read).ShouldBe(sky, sky * 0.25f);
    }

    /// <summary>The node's enhance endpoint keeps a lifted unit-referred master's star above 1.0 too (#2804).</summary>
    [Fact]
    public async Task TheNodesEnhanceKeepsTheScaleOfALiftedUnitReferredMaster()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("unitref-enhance-hosted-lifted-").FullName;
        var (input, result) = (Path.Combine(folder, "deblurred.fits"), Path.Combine(folder, "enhanced.fits"));
        StarField(LiftedPeak, Meta() with { UnitReferred = true }).WriteToFitsFile(input);
        var enhancer = new TianWen.Hosting.HostedImageEnhancer(new SharpenPipeline(denoiser: new GuardedDenoiser()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TianWen.Hosting.HostedImageEnhancer>.Instance);
        var done = new TaskCompletionSource<TianWen.Hosting.EnhanceJobCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        enhancer.Completed += (_, e) => done.TrySetResult(e);

        enhancer.TryStart(new TianWen.Hosting.Dto.EnhanceRequestDto { InputPath = input, OutputPath = result }, EnhanceOptions.Default, ct).ShouldBeTrue();
        var completed = await done.Task.WaitAsync(ct);

        completed.Succeeded.ShouldBeTrue(completed.Error);
        Image.TryReadFitsFile(result, out var read).ShouldBeTrue();
        read.ShouldNotBeNull().IsUnitReferred.ShouldBeTrue();
        read.MaxValue.ShouldBeGreaterThan(2f, "the lifted star is still on the input's scale");
        SkyOf(read).ShouldBe(Sky, Sky * 0.25f);
    }


    /// <summary>
    /// A deblurred master that says it is on a unit scale with a star above 1.0 (#2504): the pipeline divides it by its peak for the
    /// models, and the enhance multiplies the result back, so the lifted star is still there and the sky is where it was (#2804).
    /// </summary>
    [Fact]
    public async Task TheEnhanceKeepsTheScaleOfALiftedUnitReferredMaster()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("unitref-enhance-lifted-").FullName;
        var (input, result) = (Path.Combine(folder, "deblurred.fits"), Path.Combine(folder, "enhanced.fits"));
        StarField(LiftedPeak, Meta() with { UnitReferred = true }).WriteToFitsFile(input);
        var enhance = new EnhanceOperation(new SharpenPipeline(denoiser: new GuardedDenoiser()));

        var outcome = await enhance.RunAsync(new EnhanceSettings(), [OperationInput.FromFile(input)], result, output.WriteLine, ct);

        outcome.Succeeded.ShouldBeTrue(outcome.Message);
        Image.TryReadFitsFile(result, out var read).ShouldBeTrue();
        read.ShouldNotBeNull().IsUnitReferred.ShouldBeTrue();
        read.MaxValue.ShouldBeGreaterThan(2f, "the lifted star is still on the input's scale, not divided by its peak");
        SkyOf(read).ShouldBe(Sky, Sky * 0.25f, $"the sky stays at {Sky}, not {Sky / LiftedPeak}");
    }

    /// <summary>The node's enhance endpoint writes on its input's scale too (#2804): an input in ADU comes back in ADU.</summary>
    [Fact]
    public async Task TheNodesEnhanceWritesOnItsInputsScale()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("unitref-enhance-hosted-").FullName;
        var (input, result) = (Path.Combine(folder, "master.fits"), Path.Combine(folder, "enhanced.fits"));
        StarField(30000f, Meta(), sky: 1200f).WriteToFitsFile(input);
        var enhancer = new TianWen.Hosting.HostedImageEnhancer(new SharpenPipeline(denoiser: new GuardedDenoiser()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TianWen.Hosting.HostedImageEnhancer>.Instance);
        var done = new TaskCompletionSource<TianWen.Hosting.EnhanceJobCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        enhancer.Completed += (_, e) => done.TrySetResult(e);

        enhancer.TryStart(new TianWen.Hosting.Dto.EnhanceRequestDto { InputPath = input, OutputPath = result }, EnhanceOptions.Default, ct).ShouldBeTrue();
        var completed = await done.Task.WaitAsync(ct);

        completed.Succeeded.ShouldBeTrue(completed.Error);
        Image.TryReadFitsFile(result, out var read).ShouldBeTrue();
        read.ShouldNotBeNull().IsUnitReferred.ShouldBeFalse();
        read.MaxValue.ShouldBe(30000f, 1500f);
        SkyOf(read).ShouldBe(1200f, 120f);
    }

    [Fact]
    public async Task ACropOfADeblurredFileKeepsTheCard()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("unitref-crop-").FullName;
        var deblurred = Path.Combine(folder, "deblurred.fits");
        var result = Path.Combine(folder, "cropped.fits");
        StarField(LiftedPeak, Meta() with { UnitReferred = true }).WriteToFitsFile(deblurred);

        var outcome = await new CropOperation().RunAsync(new CropSettings { X = 32, Y = 32, Width = 448, Height = 448 },
            [OperationInput.FromFile(deblurred)], result, output.WriteLine, ct);

        outcome.Failure.ShouldBe(OperationFailure.None, outcome.Message);
        Image.TryReadFitsFile(result, out var read).ShouldBeTrue();
        read.ShouldNotBeNull();
        read.Width.ShouldBe(448);
        read.MaxValue.ShouldBeGreaterThan(2f, "premise: the lifted star is inside the crop");
        read.IsUnitReferred.ShouldBeTrue("the crop carries the card");
    }

    [Fact]
    public async Task TheEnhancePipelineTakesADeclaredImageIntoItsModelsRangeForEveryRoute()
    {
        var ct = TestContext.Current.CancellationToken;
        var declared = StarField(LiftedPeak, Meta() with { UnitReferred = true });
        // A denoiser with the guard TianWen's ONNX models and GraXpert carry, in the whole-frame program, which is what
        // every route (the enhance step, image sharpen, the viewer, the node's enhance endpoint) hands the pipeline.
        var pipeline = new SharpenPipeline(denoiser: new GuardedDenoiser());

        var result = await pipeline.ProcessAsync(new SharpenRequest(declared, [new DenoiseFrameStep()]), EnhanceOptions.Default, cancellationToken: ct);

        var final = result.Final.ShouldNotBeNull("a declared 2.995 image reaches the guarded model divided by its peak, and is not refused");
        final.MaxValue.ShouldBeLessThanOrEqualTo(1f + 1e-6f, "the enhance's result is on [0, 1], as such a file's was before #2504");
    }

    [Fact]
    public void TheCombineIsVersionEleven()
        => new CombineOperation().Description.Version.ShouldBe(11,
            "version 2: a combine with deblur keeps its masters' scale; version 3: its colour denoise runs the gated passes; "
            + "version 4: its star removal runs StarXTerminator at tile overlap 0.5 and TianWen's remover at two views; "
            + "version 5: its star split's hold is floored at the sky where a master is itself a hole (#2701); "
            + "version 6: a BOTTOM-UP photo no longer comes back from an RC-Astro tool upside down (#2820); "
            + "version 7: its star split takes a giant star out by measurement before TianWen's own remover sees the photo (#2892); "
            + "version 8: a giant with a nebula of its own too, and the nebula stays (#2897); "
            + "version 9: beside a giant's bright neighbour no hard edge stays (#2913); "
            + "version 10: what a telescope draws beside all giants of a photo goes with them (#2919); "
            + "version 11: its denoise measures the noise without the empty canvas round the masters");

    [Fact]
    public void ScaleFloatValuesIntoModelRangeDividesADeclaredImageByItsPeakAndLeavesAnyOther()
    {
        var declared = StarField(LiftedPeak, Meta() with { UnitReferred = true });
        var plain = StarField(0.855f, Meta());

        var into = declared.ScaleFloatValuesIntoModelRange();

        declared.ModelRangeDivisor.ShouldBe(declared.MaxValue);
        into.MaxValue.ShouldBeLessThanOrEqualTo(1f + 1e-6f, "a model refusing a peak above 1.5 takes it");
        into.ImageMeta.UnitReferred.ShouldBeFalse("divided by its peak, 1.0 is no longer its full scale");
        plain.ModelRangeDivisor.ShouldBe(1f);
        plain.ScaleFloatValuesIntoModelRange().ShouldBeSameAs(plain, "an image the deblur never touched reaches the models as before");
    }

    [Fact]
    public void AFileNothingLiftedSaysNothingAndItsPeakDecides()
    {
        var folder = _folders.Create("unitref-plain-").FullName;
        var master = Path.Combine(folder, "master.fits");
        var adu = Path.Combine(folder, "adu.fits");
        StarField(0.855f, Meta()).WriteToFitsFile(master);
        StarField(60000f, Meta(), sky: 1200f).WriteToFitsFile(adu);

        OperationInput.FromFile(master).TryRead(out var unit, out _, out var refusal).ShouldBeTrue(refusal);
        OperationInput.FromFile(adu).TryRead(out var counts, out _, out refusal).ShouldBeTrue(refusal);
        unit.ShouldNotBeNull();
        counts.ShouldNotBeNull();

        unit.ImageMeta.UnitReferred.ShouldBeFalse("a step's file and its verb's stay byte for byte the same where nothing lifted");
        unit.IsUnitReferred.ShouldBeTrue("its peak says it");
        counts.ImageMeta.UnitReferred.ShouldBeFalse();
        counts.IsUnitReferred.ShouldBeFalse();
    }

    [Fact]
    public async Task ADeblurInMemorySaysItsResultIsOnItsInputsUnitScale()
    {
        var ct = TestContext.Current.CancellationToken;
        var master = StarField(0.855f, Meta());

        // BlurX lifted 10P's brightest star about 3.5 times; the default headroom keeps it under the deblurrer's ceiling.
        var (deblurred, atCeiling) = await NarrowbandCombination.DeblurAsync([master], new LiftingDeblurrer(3.5f), cancellationToken: ct);

        atCeiling.ShouldBe(0);
        deblurred[0].MaxValue.ShouldBeGreaterThan(2f, "premise: the lifted star stands above where the peak alone says unit scale");
        deblurred[0].ImageMeta.UnitReferred.ShouldBeTrue("the combine composes the deblurred planes in memory, before any file, so the routine says it");
        deblurred[0].IsUnitReferred.ShouldBeTrue();
    }

    [Fact]
    public void ARescaleClearsTheDeclarationAndAnUnchangedScaleKeepsIt()
    {
        var declared = StarField(LiftedPeak, Meta() with { UnitReferred = true });

        var adu = declared.ScaleFloatValues(ushort.MaxValue);

        adu.ImageMeta.UnitReferred.ShouldBeFalse("multiplied out to ADU, 1.0 is no longer the full scale");
        adu.IsUnitReferred.ShouldBeFalse();
        adu.MaxValue.ShouldBe(declared.MaxValue * ushort.MaxValue, declared.MaxValue * ushort.MaxValue * 1e-5f, "the full scale maps to 65535, a lifted star above it");
        declared.ImageMeta.Rescale(1f).UnitReferred.ShouldBeTrue("a factor of one is no rescale");
        declared.ScaleFloatValuesToUnit().ShouldBeSameAs(declared, "a declared unit image is on its scale already and is not divided by its peak");
    }

    [Fact]
    public void TheStretchReadsADeclaredImageAtFaceValueAsItsHistogramDoes()
    {
        var declared = StarField(LiftedPeak, Meta() with { UnitReferred = true });
        var stats = StretchSolver.CollectPerChannelStats(declared, 1);

        var asDeclared = StretchSolver.ComputeStretchUniforms(StretchMode.Linked, StretchParameters.Default, stats, null,
            declared.MaxValue, imageUnitReferred: declared.IsUnitReferred);
        var byPeak = StretchSolver.ComputeStretchUniforms(StretchMode.Linked, StretchParameters.Default, stats, null, declared.MaxValue);

        asDeclared.NormFactor.ShouldBe(1f);
        byPeak.NormFactor.ShouldBe(1f / declared.MaxValue, 1e-6f, "premise: the peak alone divides the frame by its lifted star");
    }

    // A unit-scale sky with planted Gaussian stars, the brightest lifted to `peak` as a deblur lifts one.
    private static Image StarField(float peak, ImageMeta meta, float sky = Sky)
    {
        var plane = new float[Height, Width];
        var rng = new Random(42);
        var noise = sky * 0.03f;
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                plane[y, x] = sky + noise * (float)(rng.NextDouble() - 0.5);
            }
        }

        var step = Width / 8;
        var planted = 0;
        for (var gy = 1; gy < 8 && planted <= PlantedStars; gy++)
        {
            for (var gx = 1; gx < 8 && planted <= PlantedStars; gx++)
            {
                // The first star is the lifted one; the rest sit well inside the full scale.
                var amplitude = planted == 0 ? peak - sky : (peak / LiftedPeak) * (0.05f + 0.25f * (float)rng.NextDouble());
                for (var dy = -5; dy <= 5; dy++)
                {
                    for (var dx = -5; dx <= 5; dx++)
                    {
                        plane[(gy * step) + dy, (gx * step) + dx] += amplitude * MathF.Exp(-((dx * dx) + (dy * dy)) / 4f);
                    }
                }
                planted++;
            }
        }

        var max = float.NegativeInfinity;
        var min = float.PositiveInfinity;
        foreach (var v in plane)
        {
            max = MathF.Max(max, v);
            min = MathF.Min(min, v);
        }

        return new Image([plane], BitDepth.Float32, max, min, 0f, meta);
    }

    private static ImageMeta Meta() => new("synth", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(60), FrameType.Light, "",
        3.76f, 3.76f, 400, FocuserPositions.None, Filter.None, 1, 1, float.NaN, SensorType.Monochrome, 0, 0,
        RowOrder.TopDown, float.NaN, float.NaN);
}
