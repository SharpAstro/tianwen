using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.OnnxRuntime;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.AI.Imaging.Onnx;
using TianWen.AI.Imaging.RcAstro;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// TianWen's own star remover as it ships (R22 half's seed 0, after R9c's and R7's of 2026-12-03, #1702): its contract against the shipped file, the
/// backends it serves under, and the enhance program it shapes. The split's two steps on its plate (core protection and
/// the dig fill) are <see cref="DigFillTests"/>'.
/// <para>The tests that read the weights are gated like the denoiser's: an LFS pointer stub skips them. Nothing here
/// runs the model, so nothing here costs an inference.</para>
/// </summary>
[Collection("Imaging")]
public class TianWenStarRemoverTests
{
    private const string SkipWithoutWeights =
        $"{TianWenStarRemover.ModelFileName} not found (or is an unmaterialized LFS pointer); run 'git lfs pull' to enable this test.";

    private const string Sxt = "RC-Astro StarXTerminator (sxt)";

    private static readonly EnhanceOptions UnderTianWen = new(EnhanceBackend.TianWen);

    /// <summary>A resolver that finds nothing: a host whose install lacks the weights.</summary>
    private sealed class NoModels : IModelResolver
    {
        public string Resolve(string modelFileName) => throw new FileNotFoundException("not installed", modelFileName);

        public bool TryResolve(string modelFileName, out string? absolutePath)
        {
            absolutePath = null;
            return false;
        }
    }

    /// <summary>The in-house lane where its weights are: serves everything and takes the dig fill.</summary>
    private sealed class InHouse : IStarRemover, IEnhancerAvailability
    {
        public string Name => "Test/in-house";

        public bool TakesDigFill => true;

        public bool CanServe(int channelCount, EnhanceOptions options) => true;

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default) => Task.FromResult(input);
    }

    private sealed class InHouseWithCatalogue : IStarRemover, IEnhancerAvailability
    {
        public string Name => "Test/in-house-catalogue";

        public bool TakesDigFill => true;

        public bool TakesCatalogue => true;

        public bool CanServe(int channelCount, EnhanceOptions options) => true;

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default) => Task.FromResult(input);
    }

    private sealed class StarXTerminator : IStarRemover
    {
        public string Name => Sxt;

        public bool TakesDigFill => false;

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default) => Task.FromResult(input);
    }

    private static RcAstroCli NotInstalled()
        => new(null, static (_, _) => throw new InvalidOperationException("nothing is installed, so nothing is probed"));

    private static RcAstroCli Licensed() => new("/fake/rc-astro", static (_, _) => new RcAstroCli.LicenseProbe(true, 0, "Permanently licensed"));

    private static DeferredStarRemover Dispatcher(RcAstroCli cli) => new(cli, static () => new StarXTerminator(), static () => new InHouse());

    private static Image Colour(int w, int h) => new(
        [new float[h, w], new float[h, w], new float[h, w]], BitDepth.Float32, 1.0f, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });

    private static bool HasWeights() => new ModelResolver().TryResolve(TianWenStarRemover.ModelFileName, out _);

    [Fact]
    public void TheShippedContractNamesTheShippedFileAndStatesWhatTheRemoverFeeds()
    {
        new ModelResolver().TryResolve(ModelContract.ContractFileName(TianWenStarRemover.ModelFileName), out var found)
            .ShouldBeTrue("the shipped contract is copied beside the binaries like the weights are");
        var path = found.ShouldNotBeNull();
        var contract = ModelContract.Parse(File.ReadAllBytes(path), TianWenStarRemover.ModelFileName, path);

        contract.ContractVersion.ShouldBe(ModelContract.SupportedVersion);
        contract.Model.ShouldBe(TianWenStarRemover.ModelFileName, "a contract names its own file, so R22 half's export name was changed with the file's");
        contract.OnnxSha256.ShouldBe("2e1aafa23b4968818cea07efebefeec5caaeb2e883dd23de65e1bc5cb7a3cf8b", "R22 half seed 0's weights as exported");
        contract.Domain.ShouldBe(ModelDomain.MtfStretched);
        contract.StretchMedianTarget.ShouldBe(AiNafnetInputs.TargetMedian);
        contract.StretchBlackPointSigma.ShouldBeNull("R22's tiles take their black point from a quantile, not a depth in sigma");
        contract.StretchBlackPointQuantile.ShouldBe(1e-5, "the quantile black point (#2309): no one pixel decides a channel's black point");
        contract.StretchWellCovered.ShouldBe(true, "stretched from the well-covered area, as R14's line was trained");
        contract.InputFor(ModelRoles.Image).ShouldNotBeNull().Channels.ShouldBe(3);
        contract.InputFor(ModelRoles.Plane).ShouldNotBeNull().Scale.ShouldBe(StretchedNoise.PlaneScale);
        contract.InputFor(ModelRoles.Catalogue).ShouldNotBeNull().Channels.ShouldBe(CataloguePlanes.Channels);
        contract.CatalogueVersion.ShouldBe(CataloguePlanes.Version);
        // The stacker's per-frame removal and the comet's star layer run the shipped remover with no scene (#2722), and
        // a catalogue model trained with no blank planes refuses a frame with no scene (StarRemoverRunner.SceneFor).
        contract.CatalogueBlankShare.ShouldNotBeNull().ShouldBeGreaterThan(0.0, "a shipped catalogue model must run on a frame with no plate solution");
    }

    [Fact]
    public void TheShippedModelPassesItsContractThroughARealSession()
    {
        if (!new ModelResolver().TryResolve(TianWenStarRemover.ModelFileName, out var modelPath))
        {
            Assert.Skip(SkipWithoutWeights);
            return;
        }

        // What OnnxTianWenStarRemover.Open checks, on a plain CPU session: the weights' hash, the graph's three inputs
        // (image, plane and catalogue planes, each found by the role its contract gives it) and the feed the runner gives
        // them, with the black point and the stretch area the contract states.
        using var session = new InferenceSession(modelPath);
        var contract = ModelContract.LoadBeside(modelPath);
        var imageInput = contract.InputFor(ModelRoles.Image).ShouldNotBeNull().Name;
        var (height, width) = OnnxIoNames.ImageInputTileSize(session, imageInput);
        height.ShouldBe(256);
        width.ShouldBe(256);

        var feed = OnnxTianWenStarRemover.Feed(contract.StretchBlackPointSigma, contract.ContextPx, contract.ContextDown, catalogue: true) with
        {
            StretchWellCovered = contract.StretchWellCovered == true,
            StretchBlackPointQuantile = contract.StretchBlackPointQuantile,
        };
        contract.Check(modelPath, feed, ModelGraph.From(session)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ItServesMonoAndColourWhereItsFilesAreAndOpensNothingUntilItRuns()
    {
        var absent = new TianWenStarRemover(new NoModels());
        absent.CanServe(3, EnhanceOptions.Default).ShouldBeFalse("no weights, nothing to run");
        absent.CanServe(1, UnderTianWen).ShouldBeFalse();
        absent.TakesDigFill.ShouldBeTrue();
        // Made and asked without a file read: the weights are looked for at the first enhance, and refused there.
        await Should.ThrowAsync<FileNotFoundException>(() => absent.EnhanceAsync(Colour(8, 8), TestContext.Current.CancellationToken));

        if (!HasWeights())
        {
            Assert.Skip(SkipWithoutWeights);
            return;
        }

        using var shipped = new TianWenStarRemover(new ModelResolver());
        shipped.CanServe(3, EnhanceOptions.Default).ShouldBeTrue();
        shipped.CanServe(1, EnhanceOptions.Default).ShouldBeTrue("R22 was shown a third of its synthetic rows as a mono frame put in all three channels");
        shipped.CanServe(2, UnderTianWen).ShouldBeFalse();
        shipped.CanServe(4, UnderTianWen).ShouldBeFalse();
        shipped.TakesCatalogue.ShouldBeTrue("R22 reads the frame's catalogue planes, so a step it serves is keyed by them");
        shipped.Name.ShouldBe($"Star remover (TianWen R22h, {TianWenStarRemover.ModelFileName}, {OnnxTianWenStarRemover.DefaultViews} views)");
    }

    [Fact]
    public void WithoutRcAstroOursServesUnderAutoAndUnderTianWen()
    {
        var remover = Dispatcher(NotInstalled());

        foreach (var options in new[] { EnhanceOptions.Default, UnderTianWen })
        {
            remover.CanServe(3, options).ShouldBeTrue();
            remover.CanServe(1, options).ShouldBeTrue();
            remover.NameUnder(options).ShouldBe("Test/in-house");
            remover.OriginUnder(options).ShouldBe(new EnhancerOrigin(EnhancerOrigin.TianWen));
            remover.ChooseFor(options).ShouldBeOfType<InHouse>().TakesDigFill.ShouldBeTrue("ours digs, so the split fills its plate behind the dispatcher");
        }
        remover.Refusal(UnderTianWen).ShouldBeNull();
    }

    [Fact]
    public void WithStarXTerminatorLicensedAutoKeepsItAndTianWenChoosesOurs()
    {
        var remover = Dispatcher(Licensed());

        remover.NameUnder(EnhanceOptions.Default).ShouldBe(Sxt, "RC-Astro stays preferred under Auto where it serves");
        remover.ChooseFor(EnhanceOptions.Default).ShouldBeOfType<StarXTerminator>().TakesDigFill.ShouldBeFalse("StarXTerminator's plate is never filled");
        remover.NameUnder(new EnhanceOptions(EnhanceBackend.ForceRcAstro)).ShouldBe(Sxt);

        remover.NameUnder(UnderTianWen).ShouldBe("Test/in-house");
        remover.ChooseFor(UnderTianWen).ShouldBeOfType<InHouse>().TakesDigFill.ShouldBeTrue();
    }

    [Fact]
    public void TheDispatcherAnswersTakesCatalogueForTheBackendItWouldRun()
    {
        DeferredStarRemover With(RcAstroCli cli) => new(cli, static () => new StarXTerminator(), static () => new InHouseWithCatalogue());

        With(NotInstalled()).TakesCatalogue.ShouldBeTrue("the in-house lane's model has a catalogue input, so the step key must say so");
        With(Licensed()).TakesCatalogue.ShouldBeFalse("StarXTerminator serves under Auto and reads no catalogue");
        Dispatcher(NotInstalled()).TakesCatalogue.ShouldBeFalse("an in-house model with no catalogue input");
    }

    [Fact]
    public void TheRemoveStarsStepKeyNamesTheCataloguePlanesBehindTheDispatcher()
    {
        var withCatalogue = new RemoveStarsOperation(new DeferredStarRemover(NotInstalled(), static () => new StarXTerminator(), static () => new InHouseWithCatalogue()), null, null);
        var without = new RemoveStarsOperation(Dispatcher(NotInstalled()), null, null);

        withCatalogue.ServedBy(new RemoveStarsSettings()).ShouldContain("catalogue planes v");
        without.ServedBy(new RemoveStarsSettings()).ShouldNotContain("catalogue planes");
    }

    /// <summary>
    /// An enhance that states the in-house backend runs our remover even where StarXTerminator is licensed, so its key names
    /// the catalogue planes and its split is given the frame's scene; under Auto StarXTerminator runs, which reads none
    /// (#2722). Both answers come from the backend the step resolves, never from what Auto would pick.
    /// </summary>
    [Fact]
    public async Task AnEnhanceUnderOurBackendNamesAndFeedsTheCataloguePlanesWhereStarXTerminatorIsLicensed()
    {
        var ct = TestContext.Current.CancellationToken;
        var reads = new CatalogueRecorder(takesCatalogue: true);
        var pipeline = new SharpenPipeline(starRemover: new DeferredStarRemover(Licensed(), static () => new StarXTerminator(), () => reads),
            objectDb: await SharedCatalogDB.InitAsync(ct));
        var enhance = new EnhanceOperation(pipeline);

        enhance.ServedBy(new EnhanceSettings()).ShouldNotContain("catalogue planes");
        enhance.ServedBy(new EnhanceSettings { Backend = EnhanceBackend.TianWen }).ShouldContain(CatalogueScene.StepKeyWords);

        await pipeline.ProcessAsync(new SharpenRequest(CatalogueSceneEverywhereTests.Plane(3, 0.3f), [new RemoveStarsStep()],
            Wcs: CatalogueSceneEverywhereTests.FrameAt(11.5964, -63.0198, 2.0, 64)), UnderTianWen, null, ct);
        reads.Seen.ShouldHaveSingleItem().ShouldNotBeNull().Solved.ShouldBeTrue("the run is ours, so the scene goes to it");
    }

    [Fact]
    public void TheRunAndItsDigFillShareOneLicenceAnswer()
    {
        // A refused licence is asked again on every resolution, and here the second ask is granted: asked twice, the run
        // would have been ours and its dig fill StarXTerminator's (none). ChooseFor asks once, and the split asks nothing more.
        var asks = 0;
        var cli = new RcAstroCli("/fake/rc-astro", (_, _) => asks++ == 0
            ? new RcAstroCli.LicenseProbe(false, 77, "License check failed")
            : new RcAstroCli.LicenseProbe(true, 0, "Permanently licensed"));
        var remover = Dispatcher(cli);

        var chosen = remover.ChooseFor(EnhanceOptions.Default);

        chosen.ShouldBeOfType<InHouse>("refused at the one ask, so ours runs");
        chosen.TakesDigFill.ShouldBeTrue("and its plate is the one asked about the dig fill");
        asks.ShouldBe(1);
    }

    [Fact]
    public void TheEnhanceProgramSplitsTheStarsUnderTianWenAndUnderAutoWithoutRcAstro()
    {
        var pipeline = new SharpenPipeline(starRemover: Dispatcher(NotInstalled()));
        var frame = Colour(8, 8);

        pipeline.CapabilitiesFor(frame, UnderTianWen).StarRemoval.ShouldBeTrue();
        pipeline.CanonicalProgram(frame, UnderTianWen).SplitStars.ShouldBeTrue("TianWen's program holds the star split now that ours serves");
        pipeline.CanonicalProgram(frame, EnhanceOptions.Default).SplitStars.ShouldBeTrue("and so does Auto's where StarXTerminator does not serve");
        pipeline.DescribeRoles(UnderTianWen, pipeline.CanonicalProgram(frame, UnderTianWen)).ShouldContain("stars Test/in-house");
    }

    [Fact]
    public void BothCompositionsRegisterItAndServeItUnderTianWenWhereItsWeightsAre()
    {
        var weights = HasWeights();

        var services = new ServiceCollection();
        services.AddSingleton(NullLoggerFactory.Instance);
        services.AddLogging();
        services.AddTianWenAi();
        using (var provider = services.BuildServiceProvider())
        {
            provider.GetRequiredService<IStarRemover>().ShouldBeOfType<TianWenStarRemover>();
            var pipeline = provider.GetRequiredService<SharpenPipeline>();
            pipeline.CanonicalProgram(Colour(8, 8), UnderTianWen).SplitStars.ShouldBe(weights);
        }

        var withRc = new ServiceCollection();
        withRc.AddSingleton(NullLoggerFactory.Instance);
        withRc.AddLogging();
        withRc.AddRcAstroAi();
        using (var provider = withRc.BuildServiceProvider())
        {
            // Under TianWen the dispatcher takes ours without asking RC-Astro anything, installed or not.
            var deferred = provider.GetRequiredService<IStarRemover>().ShouldBeOfType<DeferredStarRemover>();
            deferred.CanServe(3, UnderTianWen).ShouldBe(weights);
            deferred.NameUnder(UnderTianWen).ShouldStartWith("Star remover (TianWen R22h, ");
            deferred.ChooseFor(UnderTianWen).ShouldBeOfType<TianWenStarRemover>().TakesDigFill.ShouldBeTrue();
        }
    }
}
