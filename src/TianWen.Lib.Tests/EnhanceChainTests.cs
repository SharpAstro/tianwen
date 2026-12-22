using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;
using Scaling = TianWen.Lib.Tests.WorkbenchEnhanceParityTests.Scaling;

namespace TianWen.Lib.Tests;

/// <summary>
/// The enhance laid out as a chain of the single steps (<see cref="EnhanceChain"/>) gives the one-step enhance's picture:
/// both run through one project, on one set of stand-in enhancers, and the chain's last result is the enhance's, pixel
/// for pixel. This is the enhance retrofit's test (the owner's choices, 2026-11-26): one routine per step.
/// </summary>
[Collection("Imaging")]
public sealed class EnhanceChainTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Fact(Timeout = 600_000)]
    public Task TheChainOfSingleStepsIsTheOneStepEnhance() => ChainIsTheEnhanceAsync(WorkbenchFixtures.Master(seed: 1), adu: false);

    /// <summary>
    /// A master in ADU: every step writes on its input's scale (#2202) and so does the one-step enhance (#2804), so the two are the
    /// same image in ADU, with no factor between them.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public Task TheChainOnAnAduMasterIsTheOneStepEnhanceInAdu()
    {
        var unit = WorkbenchFixtures.Master(seed: 1);
        var adu = unit.MultipliedBy(30000f, unit.ImageMeta with { UnitReferred = false }, unitReferred: false);
        return ChainIsTheEnhanceAsync(adu, adu: true);
    }

    /// <summary>
    /// A deblurred master on a unit scale with highlights above 1.0 (#2504): the pipeline divides it by its peak for the models and the
    /// enhance multiplies the result back by that, as the single steps do, so the chain and the one-step enhance agree here too (#2804).
    /// </summary>
    [Fact(Timeout = 600_000)]
    public Task TheChainOnALiftedUnitReferredMasterIsTheOneStepEnhance()
    {
        var unit = WorkbenchFixtures.Master(seed: 1);
        var lifted = unit.MultipliedBy(3f, unit.ImageMeta with { UnitReferred = true }, unitReferred: true);
        lifted.MaxValue.ShouldBeGreaterThan(1.5f, "premise: a highlight stands above 1.0 on a unit scale");
        return ChainIsTheEnhanceAsync(lifted, adu: false);
    }

    /// <summary>
    /// A master with its frame counts beside it, through a denoiser that reads them, as TianWen's own does: the enhance has them off the
    /// master's file and the chain's denoise off the files of the steps before it, so both treat the thin edge of the stack alike.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task TheChainOnAMasterWithItsFrameCountsIsTheOneStepEnhance()
    {
        var denoiser = new CountedDenoiser(full: 16);

        await ChainIsTheEnhanceAsync(WorkbenchFixtures.Master(seed: 1), adu: false, denoiser);

        denoiser.Counted.ShouldBeGreaterThan(1, "premise: the enhance and the chain each handed it the counts");
        denoiser.Uncounted.ShouldBe(0, "a denoise that is not handed them takes the thin edge for as clean as the middle");
    }

    // Pulls a pixel fewer frames reached harder than one all of them did, and counts how often it was told which those are.
    private sealed class CountedDenoiser(float full) : IDenoiseEnhancer
    {
        private int _counted;
        private int _uncounted;

        public string Name => "Test/Denoiser";

        public int Counted => Volatile.Read(ref _counted);

        public int Uncounted => Volatile.Read(ref _uncounted);

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _uncounted);
            return Task.FromResult(Scaled(input, null));
        }

        public Task<Image> EnhanceWithCoverageAsync(Image input, Image coverage, DenoiseVariant variant, EnhanceOptions options,
            IProgress<float>? progress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _counted);
            (coverage.Width, coverage.Height).ShouldBe((input.Width, input.Height), "the counts are on the image's own grid");
            return Task.FromResult(Scaled(input, coverage));
        }

        private Image Scaled(Image input, Image? coverage)
        {
            var (channels, width, height) = input.Shape;
            var planes = new float[channels][,];
            for (var c = 0; c < channels; c++)
            {
                var source = input.GetChannelSpan(c);
                var counts = coverage is null ? default : coverage.GetChannelSpan(Math.Min(c, coverage.ChannelCount - 1));
                var plane = new float[height, width];
                for (var i = 0; i < source.Length; i++)
                {
                    plane[i / width, i % width] = source[i] * (counts.IsEmpty || counts[i] >= full ? 0.8f : 0.6f);
                }

                planes[c] = plane;
            }

            return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, input.ImageMeta);
        }
    }

    // How many frames reached each pixel: 16, and a thin strip of 4 along the left edge.
    private static Image Counts(int width, int height)
    {
        var plane = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                plane[y, x] = x < 24 ? 4f : 16f;
            }
        }

        return new Image([plane], BitDepth.Float32, 16f, 4f, 0f, WorkbenchFixtures.Meta());
    }

    private async Task ChainIsTheEnhanceAsync(Image master, bool adu, CountedDenoiser? counted = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("enhance-chain-").FullName;
        var masterPath = Path.Combine(folder, "master.fits");
        master.WriteToFitsFile(masterPath);
        if (counted is not null)
        {
            IntegrationFitsWriter.WriteCoverageMap(masterPath, Counts(master.Width, master.Height), frameCount: 16);
        }

        // One set of enhancers for the enhance and for the steps: the deblur, the star removal and the denoise are then one
        // routine run on one model each, and so is the gradient (the classical fit serving as the corrector).
        var (deblurrer, remover) = (new Scaling("Test/Deblurrer", 0.95f), new Scaling("Test/Remover", 0.5f));
        IDenoiseEnhancer denoiser = counted is null ? new Scaling("Test/Denoiser", 0.8f) : counted;
        var gradient = new ClassicalBackgroundExtractor();
        var pipeline = new SharpenPipeline(starRemover: remover, denoiser: denoiser, gradientCorrector: gradient, deblurrer: deblurrer);
        var enhance = new EnhanceOperation(pipeline);
        var settings = new EnhanceSettings();
        EnhanceOperation.TryOptions(settings, out var options, out var refusal).ShouldBeTrue(refusal);
        var program = await enhance.ProgramAsync(enhance.Start(master, options), settings, stretchedInPipeline: false, recombine: true, output.WriteLine, ct);

        var (chain, why) = EnhanceChain.ImagesFor(program, settings, master, "chain", new ProjectImage { Path = masterPath });

        why.ShouldBeNull();
        chain.Select(static image => image.Name).ShouldBe(["chain-starless", "chain-stars", "chain"]);
        chain[0].Edits.Select(static edit => edit.Operation).ShouldBe(
            [DeblurOperation.Id, GradientOperation.Id, RemoveStarsOperation.Id, DenoiseOperation.Id],
            "the enhance's plate steps, read off its program, each the single step that runs the same routine");
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            [WorkbenchFixtures.Picture("enhanced", masterPath, WorkbenchFixtures.Edit(EnhanceOperation.Id)), .. chain]), ct);
        var runner = new WorkbenchRunner(new OperationCatalog(
        [
            enhance,
            new DeblurOperation(deblurrer),
            new GradientOperation(gradient, gradient),
            new RemoveStarsOperation(remover),
            new DenoiseOperation(denoiser),
            new ScnrOperation(),
            new WhiteBalanceOperation(),
            new AddStarsOperation(),
        ]));

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        Image.TryReadFitsFile(Path.Combine(folder, ResultOf(report, "enhanced")), out var oneStep).ShouldBeTrue();
        Image.TryReadFitsFile(Path.Combine(folder, ResultOf(report, "chain")), out var chained).ShouldBeTrue();
        oneStep.ShouldNotBeNull();
        chained.ShouldNotBeNull();
        chained.Shape.ShouldBe(oneStep.Shape);
        var a = oneStep.GetChannelSpan(0);
        var b = chained.GetChannelSpan(0);
        oneStep.IsUnitReferred.ShouldBe(!adu, "the enhance's result is on its input's scale");
        chained.IsUnitReferred.ShouldBe(!adu, "and so is the chain's");
        var worst = 0f;
        for (var i = 0; i < a.Length; i++)
        {
            worst = MathF.Max(worst, MathF.Abs(a[i] - b[i]));
        }

        output.WriteLine($"largest difference {worst:E2} on a peak of {chained.MaxValue:F4}");
        worst.ShouldBeLessThanOrEqualTo(1e-6f * chained.MaxValue, "the chain of single steps is the one-step enhance, pixel for pixel, on its input's scale");
    }

    /// <summary>
    /// The colour half: a ringed OSC master that states a broadband SPCC balance not yet in its pixels, so the program
    /// puts the balance in first, levels the sky after the gradient and runs SCNR on the balanced stars. The chain's
    /// white-balance, gradient (with its sky level) and SCNR steps are then held to the enhance, away from the ring, and the
    /// ring is absence in both.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task TheColourChainWithItsBalanceSkyLevelAndScnrIsTheOneStepEnhance()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("enhance-chain-colour-").FullName;
        var masterPath = Path.Combine(folder, "master.fits");
        const int Ring = 6;
        var master = RingedColourStatingABalance(Ring);
        master.WriteToFitsFile(masterPath);
        var (deblurrer, remover, denoiser) = (new Scaling("Test/Deblurrer", 0.95f), new Scaling("Test/Remover", 0.5f), new Scaling("Test/Denoiser", 0.8f));
        var gradient = new ClassicalBackgroundExtractor();
        var enhance = new EnhanceOperation(new SharpenPipeline(starRemover: remover, denoiser: denoiser, gradientCorrector: gradient, deblurrer: deblurrer));
        var settings = new EnhanceSettings();
        EnhanceOperation.TryOptions(settings, out var options, out var refusal).ShouldBeTrue(refusal);
        var program = await enhance.ProgramAsync(enhance.Start(master, options), settings, stretchedInPipeline: false, recombine: true, output.WriteLine, ct);

        var (chain, why) = EnhanceChain.ImagesFor(program, settings, master, "chain", new ProjectImage { Path = masterPath });

        why.ShouldBeNull();
        chain[0].Edits.Select(static edit => edit.Operation).ShouldBe(
            [WhiteBalanceOperation.Id, DeblurOperation.Id, GradientOperation.Id, RemoveStarsOperation.Id, DenoiseOperation.Id],
            "the balance the master states goes in first, as the enhance puts it in");
        chain[1].Edits.Select(static edit => edit.Operation).ShouldBe([ScnrOperation.Id], "SCNR on the stars, which the balance made neutral");
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            [WorkbenchFixtures.Picture("enhanced", masterPath, WorkbenchFixtures.Edit(EnhanceOperation.Id)), .. chain]), ct);
        var runner = new WorkbenchRunner(new OperationCatalog(
        [
            enhance, new WhiteBalanceOperation(), new DeblurOperation(deblurrer), new GradientOperation(gradient, gradient),
            new RemoveStarsOperation(remover), new DenoiseOperation(denoiser), new ScnrOperation(), new AddStarsOperation(),
        ]));

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        Image.TryReadFitsFile(Path.Combine(folder, ResultOf(report, "enhanced")), out var oneStep).ShouldBeTrue();
        Image.TryReadFitsFile(Path.Combine(folder, ResultOf(report, "chain")), out var chained).ShouldBeTrue();
        oneStep.ShouldNotBeNull();
        chained.ShouldNotBeNull();
        chained.Shape.ShouldBe(oneStep.Shape);
        var (channels, width, height) = oneStep.Shape;
        var worst = 0f;
        var ringPresent = 0;
        for (var c = 0; c < channels; c++)
        {
            var a = oneStep.GetChannelSpan(c);
            var b = chained.GetChannelSpan(c);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var at = (y * width) + x;
                    if (x < Ring || y < Ring || x >= width - Ring || y >= height - Ring)
                    {
                        // The ring is absence in both: zero in the enhance's, NaN or zero in the chain's, never a level.
                        ringPresent += (a[at] is 0f && (b[at] is 0f || float.IsNaN(b[at]))) ? 0 : 1;
                        continue;
                    }

                    worst = MathF.Max(worst, MathF.Abs(a[at] - b[at]));
                }
            }
        }

        output.WriteLine($"largest difference {worst:E2} on a peak of {oneStep.MaxValue:F4}; ring pixels not absent: {ringPresent}");
        ringPresent.ShouldBe(0, "the canvas ring stays absence through every step of the chain, as through the enhance");
        worst.ShouldBeLessThanOrEqualTo(1e-5f * oneStep.MaxValue, "the colour chain is the one-step enhance, pixel for pixel, away from the ring");
    }

    // Three planes of the workbench master as one OSC colour master with a ring, through a broadband filter the curves know,
    // stating an SPCC balance that is not in its pixels yet, as a stacked master states its own.
    private static Image RingedColourStatingABalance(int ring)
    {
        var (red, green, blue) = (WorkbenchFixtures.Master(seed: 1, ring: ring), WorkbenchFixtures.Master(seed: 2, gain: 1.4f, ring: ring),
            WorkbenchFixtures.Master(seed: 3, gain: 0.8f, ring: ring));
        return new Image([red.GetChannelArray(0), green.GetChannelArray(0), blue.GetChannelArray(0)], BitDepth.Float32,
            MathF.Max(red.MaxValue, MathF.Max(green.MaxValue, blue.MaxValue)), 0f, 0f,
            new ImageMeta
            {
                Instrument = "SVBONY SV605CC",
                SensorType = SensorType.Color,
                Filter = Filter.FromName("Optolong L-Quad Enhance"),
                ColourCalibration = new ColourCalibration(1.52f, 1f, 1.78f, ColourCalibrationSource.Spcc),
            });
    }

    [Fact]
    public void AProgramStepNoSingleStepRunsIsRefusedInWords()
    {
        var program = LinearEnhanceProgram.For(EnhanceCapabilities.AllRoles(deblur: false)) with { StellarSharpen = true };

        var (images, refusal) = EnhanceChain.ImagesFor(program, new EnhanceSettings(), WorkbenchFixtures.Master(seed: 1), "chain",
            new ProjectImage { Path = "master.fits" });

        images.ShouldBeEmpty();
        refusal.ShouldNotBeNull().ShouldContain(nameof(SharpenStarsStep));
        EnhanceChain.ImagesFor(LinearEnhanceProgram.For(EnhanceCapabilities.AllRoles(deblur: false)), new EnhanceSettings { DenoiseBlend = 0.5f },
            WorkbenchFixtures.Master(seed: 1), "chain", new ProjectImage { Path = "master.fits" }).Refusal.ShouldNotBeNull().ShouldContain("denoiseBlend");
    }

    /// <summary>
    /// <c>tianwen workbench chain</c> lays out an image whose one edit is an enhance, from the file its edits start from, and
    /// refuses in words an image it cannot lay out and a name the project already has.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task TheChainVerbAddsTheChainBesideTheImageAndRefusesWhatItCannotLayOut()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("enhance-chain-verb-").FullName;
        var masterPath = Path.Combine(folder, "master.fits");
        WorkbenchFixtures.Master(seed: 1).WriteToFitsFile(masterPath);
        var remover = new Scaling("Test/Remover", 0.5f);
        var catalog = new OperationCatalog(
        [
            new EnhanceOperation(new SharpenPipeline(starRemover: remover, denoiser: new Scaling("Test/Denoiser", 0.8f))),
            new RemoveStarsOperation(remover), new DenoiseOperation(new Scaling("Test/Denoiser", 0.8f)), new AddStarsOperation(),
            new CropOperation(),
        ]);
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("enhanced", masterPath, WorkbenchFixtures.Edit(EnhanceOperation.Id)),
            WorkbenchFixtures.Picture("cropped", masterPath, WorkbenchFixtures.Edit(CropOperation.Id, new JsonObject { ["width"] = 64, ["height"] = 64 }))), ct);
        var (command, said) = WorkbenchVerb(catalog);

        (await command.Parse(["chain", folder, "enhanced"]).InvokeAsync(cancellationToken: ct)).ShouldBe(0, string.Join("\n", said));
        var laidOut = (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project.ShouldNotBeNull();
        laidOut.Images.Select(static image => image.Name).ShouldBe(["enhanced", "cropped", "enhanced-chain-starless", "enhanced-chain-stars", "enhanced-chain"]);

        said.Clear();
        (await command.Parse(["chain", folder, "enhanced"]).InvokeAsync(cancellationToken: ct)).ShouldBe(1);
        said.ShouldContain(line => line.Contains("already has an image named"), "laid out twice under one name, the second is refused");
        said.Clear();
        (await command.Parse(["chain", folder, "cropped"]).InvokeAsync(cancellationToken: ct)).ShouldBe(1);
        said.ShouldContain(line => line.Contains("one edit is an enhance"), "an image whose edit is not an enhance is not laid out");
        said.Clear();
        (await command.Parse(["chain", folder, "nothing"]).InvokeAsync(cancellationToken: ct)).ShouldBe(1);
        said.ShouldContain(line => line.Contains("has no image named nothing"));
    }

    /// <summary>
    /// <c>tianwen workbench chain</c> on an image that starts from another: from an image with no edits the chain starts from
    /// that image's file; from one whose step has not run it is refused until the project is run, and then starts where the
    /// enhance did; from another image's extra result it is refused; and <c>--name</c> names the chain.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task TheChainVerbStartsWhereTheEnhanceStartsAndTakesAName()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("enhance-chain-from-").FullName;
        var masterPath = Path.Combine(folder, "master.fits");
        WorkbenchFixtures.Master(seed: 1).WriteToFitsFile(masterPath);
        var (remover, denoiser) = (new Scaling("Test/Remover", 0.5f), new Scaling("Test/Denoiser", 0.8f));
        var catalog = new OperationCatalog(
        [
            new EnhanceOperation(new SharpenPipeline(starRemover: remover, denoiser: denoiser)),
            new RemoveStarsOperation(remover), new DenoiseOperation(denoiser), new AddStarsOperation(),
        ]);
        var enhance = WorkbenchFixtures.Edit(EnhanceOperation.Id);
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("plain", masterPath),
            WorkbenchFixtures.Picture("denoised", masterPath, WorkbenchFixtures.Edit(DenoiseOperation.Id)),
            WorkbenchFixtures.Picture("split", masterPath, WorkbenchFixtures.Edit(RemoveStarsOperation.Id)),
            new ProjectImage { Name = "on-plain", From = "plain", Edits = [enhance] },
            new ProjectImage { Name = "on-denoised", From = "denoised", Edits = [enhance] },
            new ProjectImage { Name = "on-stars", From = "split", Result = RemoveStarsOperation.Stars, Edits = [enhance] }), ct);
        var (command, said) = WorkbenchVerb(catalog);

        // From an image with no edits: its own file, and --name names the chain.
        (await command.Parse(["chain", folder, "on-plain", "--name", "first"]).InvokeAsync(cancellationToken: ct)).ShouldBe(0, string.Join("\n", said));
        var laidOut = (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project.ShouldNotBeNull();
        laidOut.Images.Select(static image => image.Name).ShouldContain("first");
        laidOut.Images.Single(static image => image.Name == "first-starless").From.ShouldBe("plain", "the chain starts where the enhance does");

        // From an image whose step has not run: nothing to read yet.
        said.Clear();
        (await command.Parse(["chain", folder, "on-denoised"]).InvokeAsync(cancellationToken: ct)).ShouldBe(1);
        said.ShouldContain(line => line.Contains("has no file to read yet"), "the chain is read off the enhance's program for the image it starts from");

        // Once it has run, from its kept result.
        var report = await new WorkbenchRunner(catalog).RunAsync(folder, new WorkbenchRunOptions { Image = "denoised", Say = output.WriteLine }, ct);
        report.Succeeded.ShouldBeTrue(report.Refusal);
        said.Clear();
        (await command.Parse(["chain", folder, "on-denoised"]).InvokeAsync(cancellationToken: ct)).ShouldBe(0, string.Join("\n", said));
        laidOut = (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project.ShouldNotBeNull();
        laidOut.Images.Single(static image => image.Name == "on-denoised-chain-starless").From.ShouldBe("denoised");

        // From another image's extra result: refused.
        said.Clear();
        (await command.Parse(["chain", folder, "on-stars"]).InvokeAsync(cancellationToken: ct)).ShouldBe(1);
        said.ShouldContain(line => line.Contains("extra result"));
    }

    // `tianwen workbench` over the catalog, with what it says and every error collected.
    private static (Command Command, List<string> Said) WorkbenchVerb(OperationCatalog catalog)
    {
        var said = new List<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Add(call.Arg<string>()));
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Add("error: " + call.Arg<string>()));
        return (new WorkbenchSubCommand(host, catalog, new WorkbenchRunner(catalog)).Build(), said);
    }

    // The file the last step of the named image wrote, relative to the project's folder.
    private static string ResultOf(WorkbenchReport report, string image)
        => report.Images.Single(each => each.Name == image).Steps[^1].Output.ShouldNotBeNull($"{image} has a stored result");
}
