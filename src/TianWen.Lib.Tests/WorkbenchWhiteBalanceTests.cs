using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.ColorCalibration;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The white balance of a master that states none (#2284): measured from its stars against the star catalogue, after a plate solve where it has
/// no solution, by the step and its verb to the byte; and what each says where there is no balance to be had.
/// </summary>
public sealed class WorkbenchWhiteBalanceTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private const string Broadband = "Optolong L-Quad Enhance";
    private const string LineSelective = "Optolong L-Ultimate 3nm";
    private const string KnownCamera = "SVBONY SV605CC";

    // A field of stars of known colour through a camera and a filter, in a file of its own.
    private (string Path, Image Image, ICelestialObjectDB Catalogue, WCS Wcs, Image Saturation) Field(string filter = Broadband, bool solved = true, double hoursOff = 0)
    {
        var (master, _, catalogue, wcs, saturation) = SaturationSidecarTests.BuildField(smear: true);
        var image = new Image([master.GetChannelArray(0), master.GetChannelArray(1), master.GetChannelArray(2)], BitDepth.Float32, master.MaxValue, master.MinValue, 0f,
            new ImageMeta { Instrument = KnownCamera, SensorType = SensorType.Color, Filter = Filter.FromName(filter) });
        var path = Path.Combine(_folders.Create("field-").FullName, "field.fits");
        image.WriteToFitsFile(path, solved ? wcs with { CenterRA = wcs.CenterRA + hoursOff } : null);
        return (path, image, catalogue, wcs, saturation);
    }

    private async Task<string> ProjectAsync(string file, params ProjectEdit[] edits)
    {
        var folder = _folders.Create("balance-").FullName;
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("field", file, edits)), TestContext.Current.CancellationToken);
        return folder;
    }

    private static string Said(WorkbenchReport report)
        => string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message).Append(report.Refusal));

    // The step's own command line through the real verb, which writes the file the line names.
    private static async Task<string> ByItsVerbAsync(StepReport step, ICelestialObjectDB? catalogue, IPlateSolver? solver, CancellationToken cancellationToken)
    {
        var said = new List<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Add(call.Arg<string>()));
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Add("error: " + call.Arg<string>()));
        var verb = new ImageSubCommand(host, new SharpenPipeline(), Substitute.For<IStarRemover>(), Substitute.For<IGradientCorrector>(), new ClassicalBackgroundExtractor(),
            new MasterPreviewRenderer(catalogDb: null, NullLogger.Instance), objectDb: catalogue, plateSolver: solver).Build();
        var line = step.CommandLine.ToArray();
        line[..3].ShouldBe([StepCommandLine.Program, "image", "white-balance"]);
        (await verb.Parse(line[2..]).InvokeAsync(cancellationToken: cancellationToken)).ShouldBe(0, string.Join(Environment.NewLine, said));
        return line[Array.IndexOf(line, "-o") + 1];
    }

    private static void ShouldBeTheSameFile(string actual, string expected, string what)
        => File.ReadAllBytes(actual).AsSpan().SequenceEqual(File.ReadAllBytes(expected)).ShouldBeTrue(what);

    [Fact(Timeout = 300_000)]
    public async Task AMasterThatStatesNoBalanceHasOneMeasuredFromItsStarsByTheStepAndByItsVerb()
    {
        // Refused until 2026-12-22, so the colour workflow stopped here on every stack of its own making.
        var ct = TestContext.Current.CancellationToken;
        var (file, image, catalogue, _, saturation) = Field();
        IntegrationFitsWriter.WriteSaturationMap(file, saturation, frameCount: 3);
        var solver = new FixedPlateSolver(solution: null);
        var project = await ProjectAsync(file, WorkbenchFixtures.Edit(WhiteBalanceOperation.Id));

        var report = await new WorkbenchRunner(new OperationCatalog([new WhiteBalanceOperation(solver, catalogue)]))
            .RunAsync(project, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(Said(report));
        solver.Solves.ShouldBe(0, "the master has a plate solution, so nothing is solved");
        var step = report.Images.Single().Steps.Single();
        // The balance is the one a stack that enhances its master solves, with the stars that were saturated in the frames left out. It is measured on
        // the file, whose plate solution has a header's digits.
        Image.TryReadFitsFile(file, out var read, out var held).ShouldBeTrue();
        read.ShouldNotBeNull();
        var measured = await new MasterPreviewRenderer(catalogue, NullLogger.Instance).SolveWhiteBalanceAsync(read, held, read.ImageMeta, ct, saturation);
        var balance = measured.ToApply.ShouldNotBeNull("premise: the field's balance can be measured");
        var expected = image.WithWhiteBalanceApplied(balance);
        var written = WorkbenchFixtures.Read(step.Output.ShouldNotBeNull());
        var stated = written.ImageMeta.ColourCalibration.ShouldNotBeNull();
        (stated.Source, stated.Applied).ShouldBe((ColourCalibrationSource.Spcc, true), "the file says the balance is in its pixels");
        for (var channel = 0; channel < 3; channel++)
        {
            written.GetChannelSpan(channel).SequenceEqual(expected.GetChannelSpan(channel)).ShouldBeTrue($"channel {channel} holds the balance measured");
        }

        ShouldBeTheSameFile(await ByItsVerbAsync(step, catalogue, solver, ct), step.Output, "the verb writes the step's file");
        IntegrationFitsWriter.TryReadSaturationMap(step.Output, out _).ShouldBeTrue("and the counts go on with the result");
    }

    [Theory(Timeout = 300_000)]
    [InlineData(null, ColourWhite.SunLikeStar)]
    [InlineData("AverageSpiralGalaxy", ColourWhite.AverageSpiralGalaxy)]
    public async Task AMasterBehindALineFilterIsBalancedOnItsStarsAgainstTheWhiteThatIsAskedFor(string? white, ColourWhite expected)
    {
        // Refused until 2026-12-31: the stars shine through the filter's windows too, and say how strongly the camera sees each.
        var ct = TestContext.Current.CancellationToken;
        var (file, image, catalogue, _, _) = Field(filter: LineSelective);
        var settings = new JsonObject();
        if (white is not null)
        {
            settings["white"] = white;
        }

        var solver = new FixedPlateSolver(solution: null);
        var project = await ProjectAsync(file, WorkbenchFixtures.Edit(WhiteBalanceOperation.Id, settings));

        var report = await new WorkbenchRunner(new OperationCatalog([new WhiteBalanceOperation(solver, catalogue)]))
            .RunAsync(project, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(Said(report));
        var step = report.Images.Single().Steps.Single();
        var written = WorkbenchFixtures.Read(step.Output.ShouldNotBeNull());
        var stated = written.ImageMeta.ColourCalibration.ShouldNotBeNull();
        (stated.Source, stated.Applied, stated.White).ShouldBe((ColourCalibrationSource.Spcc, true, expected));
        // Asked of green: the colour with the largest gain stays as it is (white must not go above 1), and that is red or blue here.
        written.GetChannelSpan(1).SequenceEqual(image.GetChannelSpan(1)).ShouldBeFalse("the balance is in the pixels");
        ShouldBeTheSameFile(await ByItsVerbAsync(step, catalogue, solver, ct), step.Output, "the verb writes the step's file");
    }

    [Fact(Timeout = 300_000)]
    public async Task AMasterWithNoPlateSolutionIsSolvedFirstAndTheResultIsWhatASolveAndThenABalanceMake()
    {
        var ct = TestContext.Current.CancellationToken;
        var (file, _, catalogue, wcs, _) = Field(solved: false);
        var solver = new FixedPlateSolver(wcs);
        var catalog = new OperationCatalog([new SolveOperation(solver), new WhiteBalanceOperation(solver, catalogue)]);
        var alone = await ProjectAsync(file, WorkbenchFixtures.Edit(WhiteBalanceOperation.Id));
        var both = await ProjectAsync(file, WorkbenchFixtures.Edit(SolveOperation.Id), WorkbenchFixtures.Edit(WhiteBalanceOperation.Id));

        var one = await new WorkbenchRunner(catalog).RunAsync(alone, new WorkbenchRunOptions { Say = output.WriteLine }, ct);
        one.Succeeded.ShouldBeTrue(Said(one));
        solver.Solves.ShouldBe(1);
        var two = await new WorkbenchRunner(catalog).RunAsync(both, cancellationToken: ct);
        two.Succeeded.ShouldBeTrue(Said(two));

        var balanced = one.Images.Single().Steps.Single();
        ShouldBeTheSameFile(balanced.Output.ShouldNotBeNull(), two.Images.Single().Steps[1].Output.ShouldNotBeNull(), "one step or two, one result");
        Image.TryReadFitsFile(balanced.Output, out _, out var solution).ShouldBeTrue();
        solution.ShouldNotBeNull("the solution found on the way goes with the result").HasCDMatrix.ShouldBeTrue();
        ShouldBeTheSameFile(await ByItsVerbAsync(balanced, catalogue, solver, ct), balanced.Output, "the verb solves it too");
    }

    /// <summary>What stands in the way of a balance.</summary>
    public enum Obstacle
    {
        NoCatalogue,
        NoSolver,
        CannotBeSolved,
        StarsNobodyKnows,
    }

    [Theory(Timeout = 300_000)]
    [InlineData(Obstacle.NoCatalogue, "there is no star catalogue here")]
    [InlineData(Obstacle.NoSolver, "it has no plate solution, and nothing here can solve it")]
    [InlineData(Obstacle.CannotBeSolved, "it could not be plate solved")]
    [InlineData(Obstacle.StarsNobodyKnows, "too few of its stars could be matched with the star catalogue")]
    public async Task WithNoBalanceToBeHadTheStepSaysWhyAndGoesOnOnlyWhereItIsAskedTo(Obstacle obstacle, string why)
    {
        var ct = TestContext.Current.CancellationToken;
        // The catalogue holds this field's stars alone, so a plate solution of another part of the sky finds none of them.
        var (file, image, stars, _, _) = Field(
            solved: obstacle is not (Obstacle.NoSolver or Obstacle.CannotBeSolved),
            hoursOff: obstacle is Obstacle.StarsNobodyKnows ? 2 : 0);
        var catalogue = obstacle is Obstacle.NoCatalogue ? null : stars;
        var solver = obstacle is Obstacle.NoSolver ? null : new FixedPlateSolver(solution: null);
        var runner = new WorkbenchRunner(new OperationCatalog([new WhiteBalanceOperation(solver, catalogue)]));
        var strict = await ProjectAsync(file, WorkbenchFixtures.Edit(WhiteBalanceOperation.Id));
        var optional = await ProjectAsync(file, WorkbenchFixtures.Edit(WhiteBalanceOperation.Id, new JsonObject { ["optional"] = true }));
        var said = new List<string>();

        var refused = (await runner.RunAsync(strict, cancellationToken: ct)).Images.Single().Steps.Single();
        var went = await runner.RunAsync(optional, new WorkbenchRunOptions { Say = said.Add }, ct);

        refused.State.ShouldBe(StepState.Refused);
        refused.Message.ShouldNotBeNull().ShouldContain(why);
        refused.Message.ShouldContain($"switch \"{WhiteBalanceOperation.OptionalLabel}\" on (--optional)", customMessage: "the refusal says what to do");
        went.Succeeded.ShouldBeTrue(Said(went));
        said.ShouldContain(line => line.Contains("goes on with its colours as they are") && line.Contains(why));
        var step = went.Images.Single().Steps.Single();
        var written = WorkbenchFixtures.Read(step.Output.ShouldNotBeNull());
        written.ImageMeta.ColourCalibration.ShouldBeNull("nothing says these colours are balanced");
        for (var channel = 0; channel < 3; channel++)
        {
            written.GetChannelSpan(channel).SequenceEqual(image.GetChannelSpan(channel)).ShouldBeTrue($"channel {channel} is as it was");
        }

        ShouldBeTheSameFile(await ByItsVerbAsync(step, catalogue, solver, ct), step.Output, "the verb with --optional writes the step's file");
    }

    [Fact(Timeout = 120_000)]
    public async Task ABalanceThatIsInThePixelsIsNeverMultipliedInAgain()
    {
        // A triple stated for a master already balanced was multiplied on top of it, by the step and by the enhance.
        var ct = TestContext.Current.CancellationToken;
        var (_, image, catalogue, wcs, _) = Field();
        var balanced = image.WithWhiteBalanceApplied(new ColourCalibration(1.5f, 1f, 0.75f, ColourCalibrationSource.Spcc));
        var file = Path.Combine(_folders.Create("balanced-").FullName, "balanced.fits");
        balanced.WriteToFitsFile(file, wcs);
        var project = await ProjectAsync(file, WorkbenchFixtures.Edit(WhiteBalanceOperation.Id, new JsonObject { ["whiteBalance"] = new JsonArray(1.5, 1, 0.75) }));

        var step = (await new WorkbenchRunner(new OperationCatalog([new WhiteBalanceOperation(plateSolver: null, catalogue)])).RunAsync(project, cancellationToken: ct))
            .Images.Single().Steps.Single();

        step.State.ShouldBe(StepState.Refused);
        step.Message.ShouldNotBeNull().ShouldContain("its white balance is in its pixels already");
        (await EnhanceOperation.WhiteBalanceToApplyAsync(balanced.ImageMeta, [1.5f, 1f, 0.75f], white: null, say: null, ct)).ShouldBeNull("nor does the enhance put it in again");
        (await EnhanceOperation.WhiteBalanceToApplyAsync(image.ImageMeta, [1.5f, 1f, 0.75f], white: null, say: null, ct)).ShouldNotBeNull("where it is not in yet, it does");
    }

    [Fact]
    public void WhatABalanceIsMeasuredWithIsInTheStepsKeyUnlessItIsStated()
    {
        var catalogue = Substitute.For<ICelestialObjectDB>();
        var solver = new FixedPlateSolver(solution: null);
        var measured = new WhiteBalanceSettings();
        var stated = new WhiteBalanceSettings { WhiteBalance = [1.5f, 1f, 0.75f] };

        new WhiteBalanceOperation(solver, catalogue).ServedBy(measured).ShouldBe("embedded star catalogue");
        new WhiteBalanceOperation(plateSolver: null, catalogue).ServedBy(measured).ShouldBe("embedded star catalogue, no plate solver");
        new WhiteBalanceOperation(solver).ServedBy(measured).ShouldBe("no star catalogue");
        new WhiteBalanceOperation().ServedBy(stated).ShouldBeEmpty("a stated balance asks nothing of this computer");
    }
}
