using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Extensions;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <c>AddWorkbench()</c> as a host composes it: every operation is built by the container from its constructor, and a
/// host that registered no enhancer and no AI still has them all.
/// </summary>
public sealed class WorkbenchRegistrationTests
{
    [Fact]
    public void AHostWithNoEnhancerHasEveryOperationAndTheRunnerBuiltByTheContainer()
    {
        // ValidateOnBuild builds every registration's constructor now, so one the container cannot fill fails here and
        // not the first time a project names it.
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddWorkbench()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var catalog = provider.GetRequiredService<OperationCatalog>();

        catalog.All.Select(static operation => operation.Description.Id).ShouldBe(
        [
            AddLineOperation.Id, AddStarsOperation.Id, AlignOperation.Id, BlendOperation.Id, CalibrateOperation.Id, CombineOperation.Id, CometStackOperation.Id, CompressHighlightsOperation.Id, ContinuumOperation.Id, CropOperation.Id,
            DarkenDustOperation.Id, DeblurOperation.Id, DenoiseOperation.Id, DenoiseColourOperation.Id, EnhanceOperation.Id, FillDigsOperation.Id, GradeOperation.Id, GradientOperation.Id,
            LinearFitOperation.Id, LrgbOperation.Id, LuminanceOperation.Id, MatchPsfOperation.Id, MixOperation.Id, NormalizeLinesOperation.Id, PaletteOperation.Id, PlanetaryComposeOperation.Id,
            PlanetarySharpenOperation.Id, PlanetaryStackOperation.Id, ProtectCoresOperation.Id, ReduceBackgroundOperation.Id, RemoveGiantsOperation.Id, RemoveStarsOperation.Id, ResizeOperation.Id, RotateOperation.Id, SaturateOperation.Id, ScnrOperation.Id,
            SeparateLinesOperation.Id, SolveOperation.Id, StackOperation.Id, StretchOperation.Id, WhiteBalanceOperation.Id,
        ]);
        provider.GetServices<IOperation>().Count().ShouldBe(catalog.All.Count, "the catalog holds every operation registered, each once");
        provider.GetRequiredService<WorkbenchRunner>().ShouldNotBeNull();
        provider.GetRequiredService<OperationCatalog>().ShouldBeSameAs(catalog, "one catalog a host");
    }

    /// <summary>The app's step panel reads each operation's one sentence, so none may be left empty, and none uses a dash for an aside.</summary>
    [Fact]
    [Trait("Category", "Invariant")]
    public void EveryOperationSaysInOneSentenceWhatItDoes()
    {
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddWorkbench()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        foreach (var operation in provider.GetRequiredService<OperationCatalog>().All)
        {
            var summary = operation.Description.Summary;
            summary.ShouldNotBeNullOrWhiteSpace($"'{operation.Description.Id}' has a Summary");
            summary.ShouldEndWith(".", customMessage: $"'{operation.Description.Id}' says it in a sentence");
            summary.ShouldNotContain("—", customMessage: operation.Description.Id);
            summary.ShouldNotContain("--", customMessage: operation.Description.Id);
        }
    }

    /// <summary>The step panel and <c>workbench operations</c> say what each setting does, so none may be there without its words, and no words without a setting.</summary>
    [Fact]
    [Trait("Category", "Invariant")]
    public void EveryOperationDescribesEachOfItsSettings()
    {
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddWorkbench()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        foreach (var operation in provider.GetRequiredService<OperationCatalog>().All)
        {
            // The contract's properties too: a setting can be left out of the default settings' text.
            var written = JsonNode.Parse(operation.DefaultSettings).ShouldNotBeNull().AsObject().Select(static setting => setting.Key);
            var settings = written.Union(OperationSettingsForm.Describe(operation).Select(static field => field.Name), StringComparer.Ordinal);
            operation.Description.Settings.Select(static described => described.Name).Order(StringComparer.Ordinal)
                .ShouldBe(settings.Order(StringComparer.Ordinal), operation.Description.Id);
            operation.Description.Settings.ShouldAllBe(static described => described.Summary.Length > 0, operation.Description.Id);
        }
    }

    /// <summary>
    /// The step panel shows these sentences as the operations word them (Gradient and Remove stars are the mockup's words in
    /// docs/designs/workbench/Main.dc.html; the others add a true clause or are worded for any image), so a change of one is a
    /// change of what a person reads and is made here on purpose.
    /// </summary>
    [Fact]
    [Trait("Category", "Invariant")]
    public void TheOperationsSayTheirSentencesInTheStepPanel()
    {
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddWorkbench()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var catalog = provider.GetRequiredService<OperationCatalog>();

        var expected = new (string Id, string Sentence)[]
        {
            (CropOperation.Id, "Cuts off the stacking edges, where too few frames overlap, or cuts to a rectangle stated by hand."),
            (GradientOperation.Id, "Removes the sky gradient and light pollution."),
            (DeblurOperation.Id, "Sharpens stars and detail, keeping their brightness: it takes out the blur of the telescope and the seeing."),
            (RemoveStarsOperation.Id, "Splits the image into a starless plate and a star layer."),
            (DenoiseOperation.Id, "Smooths the noise in the image while it keeps the detail."),
            (AddStarsOperation.Id, "Puts the star layer back onto the starless plate."),
            (StackOperation.Id, "Registers the lights on their stars and integrates them, with their calibration frames, into one master for each group."),
            (CometStackOperation.Id, "Registers the lights on the nucleus along the comet's track, so the comet is sharp and the stars are trailed."),
            (SolveOperation.Id, "Finds where the image points on the sky and records it; the pixels are not changed."),
        };
        foreach (var (id, sentence) in expected)
        {
            catalog.All.Single(each => each.Description.Id == id).Description.Summary.ShouldBe(sentence, id);
        }

        catalog.All.Single(each => each.Description.Id == WhiteBalanceOperation.Id).Description.Title.ShouldBe("White balance (SPCC)");
    }

    /// <summary>
    /// The solve is built by hand because it takes the factory's pick: left to the container, a constructor that asks
    /// for an <see cref="IPlateSolver"/> is handed the LAST one registered, which is not the factory.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TheSolveStepAsksTheSolverFactoryAndNotTheLastSolverRegistered()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FixedPlateSolver(solution: null);
        var other = new FixedPlateSolver(solution: null);
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IPlateSolverFactory>(factory)
            .AddSingleton<IPlateSolver>(other)
            .AddWorkbench()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var solve = provider.GetRequiredService<OperationCatalog>().All.OfType<SolveOperation>().Single();
        var image = WorkbenchFixtures.Master(seed: 1);

        await solve.SolveAsync(new SolveSettings(), image, "some.fits", say: null, ct);

        factory.Solves.ShouldBe(1, "the step asks the factory");
        other.Solves.ShouldBe(0, "and not the solver registered after it");
    }

    /// <summary>The white balance solves a master that has no solution (#2284), and by the same solver; the catalogue it measures against is the host's.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TheWhiteBalanceStepAsksTheSolverFactoryToo()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FixedPlateSolver(solution: null);
        var other = new FixedPlateSolver(solution: null);
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IPlateSolverFactory>(factory)
            .AddSingleton<IPlateSolver>(other)
            .AddSingleton(Substitute.For<ICelestialObjectDB>())
            .AddWorkbench()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var balance = provider.GetRequiredService<OperationCatalog>().All.OfType<WhiteBalanceOperation>().Single();
        var plane = WorkbenchFixtures.Master(seed: 1).GetChannelArray(0);
        var colour = new Image([plane, plane, plane], BitDepth.Float32, 1f, 0f, 0f,
            new ImageMeta { Instrument = "SVBONY SV605CC", SensorType = SensorType.Color, Filter = Filter.FromName("Optolong L-Quad Enhance") });
        using var folders = new TempFolders();
        var file = System.IO.Path.Combine(folders.Create("unsolved-").FullName, "unsolved.fits");
        colour.WriteToFitsFile(file);

        var outcome = await balance.RunAsync(new WhiteBalanceSettings(), [OperationInput.FromFile(file)], file + ".out.fits", null, ct);

        outcome.Succeeded.ShouldBeFalse("nothing solves it, so there is no balance");
        factory.Solves.ShouldBe(1, "the step asks the factory");
        other.Solves.ShouldBe(0, "and not the solver registered after it");
    }
}
