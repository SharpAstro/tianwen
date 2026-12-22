using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A comet's night stacked on the comet as a step of a project (#2489): the frames' folder is the image's original, the
/// comet's track is a file the step takes (the owner's call of 2026-11-25: a step never asks Horizons, its key holds
/// the ephemeris), and each group gives the comet master and the star layer beside it, the files
/// <c>tianwen stack --comet-track</c> writes.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchCometStackTests(ITestOutputHelper output) : IDisposable
{
    // The field SolveHintCacheTests renders and solves, seen from a site that is night at the frames' time.
    private const double TargetRA = 8.468;
    private const double TargetDec = -41.24;
    private const float Latitude = -33.9f;
    private const float Longitude = 151.2f;
    private const float Elevation = 120f;
    private const int Frames = 6;

    // Where the comet is at the first frame's start, in the frames' pixels, and how it moves: 30 minutes carry it 21 px.
    private static readonly Vector2 AnchorPx = new(1500f, 1400f);
    private static readonly Vector2 RatePxPerHour = new(36f, -24f);
    private static readonly DateTimeOffset NightStart = new(2026, 1, 1, 14, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Exposure = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(240);

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    /// <summary>The pipeline's own lines in the test's output, for the step and for the verb.</summary>
    private sealed class PipelineLog(ITestOutputHelper output) : ILogger<StackingPipeline>
    {
        private readonly XunitLogger _inner = new(output);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => _inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private static string Said(WorkbenchReport report)
        => string.Join("; ", report.Images.Select(static image => image.Refusal).Concat(report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));

    private static ImageReport Of(WorkbenchReport report, string name) => report.Images.Single(image => image.Name == name);

    /// <summary>The real <c>stack</c> verb on <paramref name="catalogDb"/>, saying what it says into <paramref name="said"/>.</summary>
    private static Command Verb(ConcurrentQueue<string> said, ILogger<StackingPipeline> log, ICelestialObjectDB catalogDb, IExternal external,
        Func<StackingOptions, int>? sink = null, IStarRemover? remover = null)
    {
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Enqueue(call.Arg<string>()));
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Enqueue("error: " + call.Arg<string>()));
        return new StackSubCommand(host, log, catalogDb, new SharpenPipeline(), external, remover) { OptionsSink = sink }.Build();
    }

    // A small master a stack could have written: its channels, its white balance or none, and its manifest beside it or
    // not (the manifest's content is never read before a stack runs on it).
    private static string WriteMaster(string folder, string name, int channels, ColourCalibration? balance, bool withManifest)
    {
        var meta = new ImageMeta("synth", NightStart, TimeSpan.FromSeconds(60), FrameType.Light, "",
            3.76f, 3.76f, 130, FocuserPositions.None, Filter.None, 1, 1, float.NaN, channels == 1 ? SensorType.Monochrome : SensorType.Color, 0, 0,
            RowOrder.TopDown, Latitude, Longitude, ColourCalibration: balance);
        var path = Path.Combine(folder, name + ".fits");
        new Image([.. Enumerable.Range(0, channels).Select(static _ => new float[8, 8])], BitDepth.Float32, 1f, 0f, 0f, meta).WriteToFitsFile(path);
        if (withManifest)
        {
            File.WriteAllText(StackManifest.PathFor(path), "{}");
        }

        return path;
    }

    private static CometTrack AnyTrack() => new(
        CometTrack.CurrentSchemaVersion, CometTrack.Horizons, "10P", Latitude, Longitude, Elevation,
        [new EphemerisSample(NightStart, 127.0, -41.2), new EphemerisSample(NightStart.AddHours(1), 127.01, -41.21)]);

    /// <summary>A setting that says nothing, a rate given by halves, and a star layer's setting where no star layer is
    /// made are refused in words; the stack's own settings are refused as the stack refuses them.</summary>
    [Theory]
    [InlineData("""{"rateX":1.5}""", "give both or neither")]
    [InlineData("""{"rateX":1.5,"rateY":-2,"composite":false}""", "a rate carries no position")]
    [InlineData("""{"rateX":1.5,"rateY":-2,"starLayer":false}""", "a rate carries no position")]
    [InlineData("""{"starLayer":false,"maskArcsec":120}""", "starLayer is off")]
    [InlineData("""{"maskArcsec":0}""", "maskArcsec is arcseconds")]
    [InlineData("""{"starRemovalMode":"splitCfa"}""", "removeStars is off")]
    [InlineData("""{"quadStars":3}""", "a quad is four stars")]
    [InlineData("""{"comet":"10P"}""", "cannot be read")]
    public void SettingsThatCannotRunAreRefusedInWords(string settings, string says)
    {
        new CometStackOperation().TryReadSettings(settings, out _, out var refusal).ShouldBeFalse();

        refusal.ShouldNotBeNull().ShouldContain(says);
    }

    /// <summary>
    /// What a step's line MEANS, through the verb's real options: where the comet's track is or what its rate is, and the
    /// star layer's settings, resolve to the options the step runs with. No folder is scanned
    /// (<see cref="StackSubCommand.OptionsSink"/>).
    /// </summary>
    [Fact]
    public async Task AStepsLineSaysItsTrackOrItsRateAndResolvesThroughTheVerbToTheOptionsTheStepRunsWith()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = _folders.Create("frames-").FullName;
        var into = Path.Combine(_folders.Create("into-").FullName, "masters");
        var trackPath = Path.Combine(_folders.Create("track-").FullName, "10P.json");
        var track = AnyTrack();
        await track.WriteAsync(trackPath, ct);
        var operation = new CometStackOperation();
        StackingOptions? resolved = null;
        var said = new ConcurrentQueue<string>();
        var verb = Verb(said, new PipelineLog(output), Substitute.For<ICelestialObjectDB>(), Substitute.For<IExternal>(), options =>
        {
            resolved = options;
            return 0;
        });

        var lines = new (string Name, CometStackSettings Settings, bool WithTrack, string[] Says)[]
        {
            ("a track at the defaults", new CometStackSettings(), true, ["--comet-track", trackPath]),
            ("a track, its star layer's settings moved", new CometStackSettings { Composite = false, MaskArcsec = 120, QuadStars = 60 }, true,
                ["--comet-track", trackPath, "--no-composite", "--comet-mask-arcsec", "120", "--quad-stars", "60"]),
            ("no star layer", new CometStackSettings { StarLayer = false }, true, ["--comet-track", trackPath, "--no-star-layer"]),
            ("a rate", new CometStackSettings { RateX = 1.5f, RateY = -2f }, false, ["--comet-rate", "1.5,-2"]),
        };

        foreach (var (name, settings, withTrack, says) in lines)
        {
            operation.Refusal(settings).ShouldBeNull(name);
            var line = operation.CommandLine(settings, withTrack ? [frames, trackPath] : [frames], into).ToArray();
            output.WriteLine(StepCommandLine.Display(line));
            line[..10].ShouldBe(
                [StepCommandLine.Program, "stack", frames, "--output", into, "--no-plate-solve", "--output-format", "none", "--no-clear-night-references", "--nominal-host"],
                name);
            foreach (var word in says)
            {
                line.ShouldContain(word, name);
            }

            resolved = null;
            said.Clear();

            var exit = await verb.Parse(line[2..]).InvokeAsync(cancellationToken: ct);

            exit.ShouldBe(0, $"{name}: {string.Join(Environment.NewLine, said)}");
            var options = resolved.ShouldNotBeNull(name);
            var expected = CometStackOperation.OptionsOf(settings, frames, into, withTrack ? track : null);
            // The track is read twice, so it is held by what it says; the enhance options are the one member the verb
            // always builds where a step, which never enhances, has none.
            (options with { EnhanceOptions = null, CometTrack = null }).ShouldBe(expected with { CometTrack = null }, name);
            if (withTrack)
            {
                var read = options.CometTrack.ShouldNotBeNull(name);
                read.Designation.ShouldBe(track.Designation, name);
                read.Samples.ShouldBe(track.Samples, name);
            }
            else
            {
                options.CometTrack.ShouldBeNull(name);
            }

            // Every master is left unsolved and the reference frame is still solved where a track places the comet.
            options.SolveMaster.ShouldBeFalse(name);
        }
    }

    /// <summary>The verb refuses a track it cannot read and a track beside a designation in words, before any scan.</summary>
    [Fact]
    public async Task TheVerbRefusesATrackItCannotReadAndATrackBesideADesignation()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = _folders.Create("frames-").FullName;
        var trackPath = Path.Combine(_folders.Create("track-").FullName, "10P.json");
        await AnyTrack().WriteAsync(trackPath, ct);
        var said = new ConcurrentQueue<string>();
        var verb = Verb(said, new PipelineLog(output), Substitute.For<ICelestialObjectDB>(), Substitute.For<IExternal>(), static _ => 0);

        (await verb.Parse([frames, "--comet-track", Path.Combine(frames, "none.json")]).InvokeAsync(cancellationToken: ct)).ShouldBe(1);
        said.ShouldContain(line => line.Contains("there is no comet track at"));

        said.Clear();
        (await verb.Parse([frames, "--comet-track", trackPath, "--comet", "10P"]).InvokeAsync(cancellationToken: ct)).ShouldBe(1);
        said.ShouldContain(line => line.Contains("names its own comet"));
    }

    /// <summary>A star remover stood in for, serving a mono input, a colour one or both, whose plate is a copy of its
    /// input: a new image, since the caller owns both what it hands and what it gets back.</summary>
    private sealed class StandInRemover(string name, bool mono = true, bool colour = true) : IStarRemover, IEnhancerAvailability
    {
        public string Name => name;

        public bool CanServe(int channelCount, EnhanceOptions options) => channelCount == 1 ? mono : colour;

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            var planes = new float[input.ChannelCount][,];
            for (var c = 0; c < planes.Length; c++)
            {
                var source = input.GetChannelArray(c);
                planes[c] = new float[source.GetLength(0), source.GetLength(1)];
                Array.Copy(source, planes[c], source.Length);
            }

            return Task.FromResult(new Image(planes, input.BitDepth, input.MaxValue, input.MinValue, input.Pedestal, input.ImageMeta));
        }
    }

    // A small night (four of StackingCloudEmptiedGroupTest's lights: 51 N, 0 E, 2026-12-21 from midnight; four, since the
    // stack drops a group of fewer as a ghost sub-group, MinSubGroupFrames) and a track of 10P asked from the given
    // latitude, every ten minutes from 23:50 to 00:20, in a project of their own.
    private async Task<(string Project, string Track)> SmallNightAsync(string name, float trackLatitude, CancellationToken ct)
    {
        var frames = Path.Combine(_folders.Create($"{name}-night-").FullName, "2026-12-21");
        Directory.CreateDirectory(frames);
        StackingCloudEmptiedGroupTest.WriteFrames(frames, FrameType.Light, skyBackground: 100.0, count: 4);
        var trackPath = Path.Combine(_folders.Create($"{name}-track-").FullName, "10P.json");
        var start = new DateTimeOffset(2026, 12, 20, 23, 50, 0, TimeSpan.Zero);
        await new CometTrack(CometTrack.CurrentSchemaVersion, CometTrack.Horizons, "10P", trackLatitude, 0f, 0,
            [.. Enumerable.Range(0, 4).Select(i => new EphemerisSample(start.AddMinutes(10 * i), 127.0 + 0.001 * i, -41.2))]).WriteAsync(trackPath, ct);
        var project = _folders.Create($"{name}-project-").FullName;
        await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(CometStackOperation.Id, null, "track")),
            WorkbenchFixtures.Picture("track", trackPath)), ct);
        return (project, trackPath);
    }

    /// <summary>
    /// The step's key holds the ephemeris and what serves the star layer: a track whose bytes moved is another key, and
    /// so is a star remover that subtracts the body where none did, each said in words; a remover that serves one kind
    /// of master says which. All from a status, which stacks nothing.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task TheKeyHoldsTheTrackItsBytesAndWhatServesTheStarLayer()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, trackPath) = await SmallNightAsync("key", 51f, ct);
        async Task<StepReport> StepUnder(IStarRemover? remover)
            => Of(await new WorkbenchRunner(new OperationCatalog([new CometStackOperation(starRemover: remover)])).StatusAsync(project, cancellationToken: ct), "night").Steps[0];

        var none = await StepUnder(null);
        none.Key.ShouldNotBeNullOrEmpty();
        none.ServedBy.ShouldBe("star layer: the body excluded, no star remover serves");

        // One position of the comet moved by a ten-thousandth of a degree: another ephemeris, another key.
        CometTrack.TryRead(trackPath, out var track, out var refusal).ShouldBeTrue(refusal);
        await (track with { Samples = track.Samples.SetItem(1, track.Samples[1] with { RaDeg = track.Samples[1].RaDeg + 1e-4 }) }).WriteAsync(trackPath, ct);
        var moved = await StepUnder(null);
        moved.Key.ShouldNotBe(none.Key, "the track is an original read by its bytes, so the key holds the ephemeris");

        var subtracting = await StepUnder(new StandInRemover("Stand-in remover"));
        subtracting.ServedBy.ShouldBe("star layer: the body subtracted by Stand-in remover");
        subtracting.Key.ShouldNotBe(moved.Key, "a body subtracted is other pixels than a body excluded");

        (await StepUnder(new StandInRemover("Stand-in remover", colour: false))).ServedBy
            .ShouldBe("star layer: the body subtracted by Stand-in remover on a mono master, excluded on a colour one");
        (await StepUnder(new StandInRemover("Stand-in remover", mono: false))).ServedBy
            .ShouldBe("star layer: the body subtracted by Stand-in remover on a colour master, excluded on a mono one");
    }

    /// <summary>
    /// A track asked from another site reaches the person through the step: the group is skipped with the track's own
    /// reason, worded for a track and not for <c>--comet</c>, before anything is registered or solved.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ATrackFromAnotherSiteSkipsTheGroupAndTheStepSaysWhy()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, _) = await SmallNightAsync("site", 40f, ct);
        // A catalogue is there (the step is served); the track is refused before it is asked anything.
        var runner = new WorkbenchRunner(new OperationCatalog([new CometStackOperation(new PipelineLog(output), Substitute.For<ICelestialObjectDB>())]));

        var report = await runner.RunAsync(project, cancellationToken: ct);

        var step = Of(report, "night").Steps[0];
        step.State.ShouldBe(StepState.Refused, Said(report));
        var message = step.Message.ShouldNotBeNull();
        message.ShouldContain("was asked from (40.0000, 0.0000) and the frames were taken at (51.0000, 0.0000)");
        message.ShouldContain("give a track asked from these frames' site over their night, or a rate");
        message.ShouldNotContain("--comet");
    }

    /// <summary>
    /// A run that follows another (#2489's second leg): its line names the master's manifest and, where it inherits it,
    /// the master itself, with each frame's stars removed; through the verb's real options it resolves to what the step
    /// runs with, the white balance read off the master's own cards.
    /// </summary>
    [Fact]
    public async Task AFollowingRunsLineNamesItsManifestAndItsBalanceAndResolvesThroughTheVerb()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = _folders.Create("frames-").FullName;
        var into = Path.Combine(_folders.Create("into-").FullName, "masters");
        var trackPath = Path.Combine(_folders.Create("track-").FullName, "10P.json");
        await AnyTrack().WriteAsync(trackPath, ct);
        var followed = WriteMaster(_folders.Create("masters-").FullName, "master_10P", 3,
            new ColourCalibration(1.25f, 1f, 0.8f, ColourCalibrationSource.SkyBackground), withManifest: true);
        Image.TryReadFitsHeader(followed, out var header).ShouldBeTrue();
        var balance = header.Meta.ColourCalibration.ShouldNotBeNull("premise: the master states its white balance");
        var remover = new StandInRemover("Stand-in remover");
        var operation = new CometStackOperation(starRemover: remover);
        var settings = new CometStackSettings { RemoveStars = true, StarRemovalMode = StarRemovalMode.SplitCfa, InheritWhiteBalance = true, StarLayer = false };
        operation.Refusal(settings).ShouldBeNull();

        var line = operation.CommandLine(settings, [frames, trackPath, followed], into).ToArray();

        output.WriteLine(StepCommandLine.Display(line));
        foreach (var word in new[] { "--remove-stars", "--star-removal-mode", "splitcfa", "--manifest", StackManifest.PathFor(followed), "--inherit-wb", followed, "--no-star-layer" })
        {
            line.ShouldContain(word);
        }

        StackingOptions? resolved = null;
        var said = new ConcurrentQueue<string>();
        var verb = Verb(said, new PipelineLog(output), Substitute.For<ICelestialObjectDB>(), Substitute.For<IExternal>(), options =>
        {
            resolved = options;
            return 0;
        }, remover);

        var exit = await verb.Parse(line[2..]).InvokeAsync(cancellationToken: ct);

        exit.ShouldBe(0, string.Join(Environment.NewLine, said));
        var options = resolved.ShouldNotBeNull();
        (options with { EnhanceOptions = null, CometTrack = null })
            .ShouldBe(CometStackOperation.OptionsOf(settings, frames, into, track: null, StackManifest.PathFor(followed), balance));
        options.InheritedWhiteBalance.ShouldBe(balance);
        options.RemoveStarsPerFrame.ShouldBeTrue();
    }

    /// <summary>
    /// The chain: a master a comet-stack step wrote states no balance of its own, so a run that follows it with
    /// inheritWhiteBalance is refused; once its own run inherited one, its master carries the cards the post-processing
    /// stamps for an inherited balance (WBSOURCE, WBRED, WBGREEN, WBBLUE, with the donor's source, render or no render:
    /// <c>InheritedWhiteBalanceStampTests</c>), and the run that follows it takes that balance.
    /// </summary>
    [Fact]
    public async Task AMasterWhoseRunInheritedABalanceGivesItToTheRunThatFollowsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = _folders.Create("frames-").FullName;
        var into = Path.Combine(_folders.Create("into-").FullName, "masters");
        var trackPath = Path.Combine(_folders.Create("track-").FullName, "10P.json");
        await AnyTrack().WriteAsync(trackPath, ct);
        // A colour master as a comet-stack step writes it (no render, no enhance): a manifest beside it, and no balance.
        var layer = WriteMaster(_folders.Create("masters-").FullName, "master_10P", 3, balance: null, withManifest: true);
        var operation = new CometStackOperation(catalogDb: Substitute.For<ICelestialObjectDB>());
        var settings = new CometStackSettings { InheritWhiteBalance = true, StarLayer = false };

        var refused = (await operation.RunIntoAsync(settings, [.. new[] { frames, trackPath, layer }.Select(OperationInput.FromFile)],
            _folders.Create("refused-").FullName, null, ct)).Outcome;
        refused.Message.ShouldContain("states no white balance");

        // Its run followed an original that stated a balance, with inheritWhiteBalance: the four cards
        // MasterPostProcessor.StampColourCalibrationAsync writes on the master, with the donor's source kept. The source
        // is the sky background's (SKYBG), since a master with no WBSOURCE card reads as SPCC (ColourCalibration.FromCard)
        // and so could not show the card was written.
        var donor = new ColourCalibration(1.31f, 1f, 0.77f, ColourCalibrationSource.SkyBackground);
        await FitsHeaderEditor.SetStringCardAsync(layer, "WBSOURCE", ColourCalibration.CardOf(donor.Source), overwriteExisting: true, apply: true, cancellationToken: ct);
        await FitsHeaderEditor.SetNumericCardAsync(layer, "WBRED", donor.R, overwriteExisting: true, apply: true, cancellationToken: ct);
        await FitsHeaderEditor.SetNumericCardAsync(layer, "WBGREEN", donor.G, overwriteExisting: true, apply: true, cancellationToken: ct);
        await FitsHeaderEditor.SetNumericCardAsync(layer, "WBBLUE", donor.B, overwriteExisting: true, apply: true, cancellationToken: ct);
        Image.TryReadFitsHeader(layer, out var header).ShouldBeTrue();
        var stated = header.Meta.ColourCalibration.ShouldNotBeNull("premise: the master states the balance its run inherited");
        stated.Source.ShouldBe(ColourCalibrationSource.SkyBackground);
        stated.R.ShouldBe(donor.R, 1e-6f);
        stated.G.ShouldBe(donor.G, 1e-6f);
        stated.B.ShouldBe(donor.B, 1e-6f);

        var line = operation.CommandLine(settings, [frames, trackPath, layer], into).ToArray();

        output.WriteLine(StepCommandLine.Display(line));
        line.ShouldContain("--inherit-wb");
        line.ShouldContain(layer);
        StackingOptions? resolved = null;
        var said = new ConcurrentQueue<string>();
        var verb = Verb(said, new PipelineLog(output), Substitute.For<ICelestialObjectDB>(), Substitute.For<IExternal>(), options =>
        {
            resolved = options;
            return 0;
        });

        (await verb.Parse(line[2..]).InvokeAsync(cancellationToken: ct)).ShouldBe(0, string.Join(Environment.NewLine, said));
        resolved.ShouldNotBeNull().InheritedWhiteBalance.ShouldBe(stated);
    }

    /// <summary>
    /// A run that follows another is refused in words, before any frame is read, where what it is given cannot serve
    /// it: a master where the track goes, a master with no manifest beside it, a balance asked of no master or of one
    /// that states none, and stars to remove with no remover that serves.
    /// </summary>
    [Fact]
    public async Task AFollowingRunIsRefusedInWordsWhereWhatItIsGivenCannotServeIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = _folders.Create("frames-").FullName;
        var trackPath = Path.Combine(_folders.Create("track-").FullName, "10P.json");
        await AnyTrack().WriteAsync(trackPath, ct);
        var masters = _folders.Create("masters-").FullName;
        var balance = new ColourCalibration(1.25f, 1f, 0.8f, ColourCalibrationSource.SkyBackground);
        var colour = WriteMaster(masters, "master_colour", 3, balance, withManifest: true);
        // A master with no manifest beside it, as an enhance's image is (master_x_sharpened.fits: the manifest is
        // written for the master's own path alone), so a balance it states is never reached.
        var bare = WriteMaster(masters, "master_bare", 3, balance, withManifest: false);
        var mono = WriteMaster(masters, "master_mono", 1, balance: null, withManifest: true);
        // A colour master as a workbench step writes it (no render, no enhance): a manifest, and no balance.
        var stepMade = WriteMaster(masters, "master_step", 3, balance: null, withManifest: true);
        // A catalogue is there, so what is refused is what the run was given.
        var operation = new CometStackOperation(catalogDb: Substitute.For<ICelestialObjectDB>());
        async Task<OperationOutcome> Run(CometStackSettings settings, params string[] paths)
            => (await operation.RunIntoAsync(settings, [.. paths.Select(OperationInput.FromFile)], _folders.Create("into-").FullName, null, ct)).Outcome;

        (await Run(new CometStackSettings(), frames, colour)).Message.ShouldContain("takes the comet's track first and the master it follows after it");
        (await Run(new CometStackSettings(), frames, trackPath, bare)).Message.ShouldContain("has no manifest beside it");
        (await Run(new CometStackSettings { InheritWhiteBalance = true }, frames, trackPath)).Message.ShouldContain("inheritWhiteBalance takes the white balance");
        (await Run(new CometStackSettings { InheritWhiteBalance = true }, frames, trackPath, mono)).Message.ShouldContain("states no white balance");
        var refused = (await Run(new CometStackSettings { InheritWhiteBalance = true }, frames, trackPath, stepMade)).Message;
        refused.ShouldContain("states no white balance");
        refused.ShouldContain("a master a workbench step wrote has none of its own");
        var notServed = await Run(new CometStackSettings { RemoveStars = true }, frames, trackPath);
        notServed.Failure.ShouldBe(OperationFailure.NotServed);
        notServed.Message.ShouldContain("no star remover serves");
    }

    /// <summary>The key says which remover takes each frame's stars, beside what the star layer does, and says it in
    /// words where none serves.</summary>
    [Fact]
    public void TheKeySaysWhichRemoverTakesEachFramesStarsBesideTheStarLayer()
    {
        new CometStackOperation(starRemover: new StandInRemover("Stand-in remover")).Served(new CometStackSettings { RemoveStars = true }).By
            .ShouldBe("each frame's stars removed by Stand-in remover (mosaic); star layer: the body subtracted by Stand-in remover");
        new CometStackOperation().Served(new CometStackSettings { RemoveStars = true, StarLayer = false }).By
            .ShouldBe("each frame's stars removed, and no star remover serves");
    }

    /// <summary>
    /// A comet's night (a field that plate-solves, with a comet moving across it) stacked as a step on its track, with no
    /// network: the comet master is registered on the comet at the track's rate and the star layer on the stars, each a
    /// result of the step under its name, and both are the files the step's line makes the verb write, to the byte. Then
    /// the comet layer that follows the comet master, each frame's stars removed and the run driven by its manifest, is
    /// the verb's file too.
    /// </summary>
    // Heavy by measurement: 57.5 s on Linux and 68.6 s on Windows in its first CI run (#2517), two stacks of six 9 Mpx
    // frames, each with its star layer, and a plate solve of the reference in each; 1 min 52 s and 2 min 3 s in the
    // heavy run. The comet layer that follows (#2489's second leg) adds the stored master's stack and the follower's, each frame's stars removed, and the verb's run of the follower.
    [Fact(Timeout = 600_000)]
    [Trait("Category", "Heavy")]
    public async Task TheCometStepsMastersAreTheFilesTianwenStackWritesOnTheTrack()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var frames = Path.Combine(_folders.Create("comet-night-").FullName, "2026-01-01");
        var lights = Directory.CreateDirectory(Path.Combine(frames, "LIGHT")).FullName;
        var project = _folders.Create("comet-").FullName;
        var trackPath = Path.Combine(_folders.Create("comet-track-").FullName, "10P.track.json");
        await WriteCometNightAsync(lights, trackPath, db, ct);

        await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(CometStackOperation.Id, null, "track")),
            WorkbenchFixtures.Picture("track", trackPath)), ct);
        var log = new PipelineLog(output);
        // No star remover: the star layer EXCLUDES the body, and there is no composite (that needs the body subtracted).
        var runner = new WorkbenchRunner(new OperationCatalog([new CometStackOperation(log, db)]));
        var store = Path.Combine(project, StepStore.FolderName);

        var told = new Fractions();
        var first = await runner.RunAsync(project, new WorkbenchRunOptions { Say = output.WriteLine, Progress = told }, ct);

        var step = Of(first, "night").Steps[0];
        step.State.ShouldBe(StepState.Ran, Said(first));
        first.Succeeded.ShouldBeTrue(Said(first));
        // It says how far it is, as the stack does: the bar of a comet's stack stood still for its whole length.
        told.Told.Length.ShouldBeGreaterThan(5);
        told.Told.ShouldBe([.. told.Told.Order()], "it never goes back");
        told.Told.ShouldAllBe(static fraction => fraction >= 0 && fraction <= 1);
        StepResultsList.TryRead(step.Output.ShouldNotBeNull(), out var names).ShouldBeTrue();
        var group = names.Single(static name => !name.EndsWith(CometStackOperation.StarsEnding, StringComparison.Ordinal));
        names.Order(StringComparer.Ordinal).ToArray().ShouldBe([group, group + CometStackOperation.StarsEnding],
            "the comet master and its star layer; no composite, since no star remover serves here");
        string Stored(string name) => Path.Combine(store, StepStore.FileNameOf(StepKey.OfResult(step.Key, name)));
        var (comet, stars) = (Stored(group), Stored(group + CometStackOperation.StarsEnding));

        // The comet master is registered on the comet, at the rate its track gives once projected through the reference
        // frame's plate solution; the star layer on the stars.
        var cometHeader = HeaderOf(comet);
        cometHeader.ShouldContain("ALIGNMNT= 'Comet");
        cometHeader.ShouldContain("TRACKOBJ= '10P");
        cometHeader.ShouldContain("DRIFTSRC= 'Horizons");
        CardNumber(cometHeader, "DRIFTX").ShouldBe(RatePxPerHour.X, 1.0, "the rate the track was made with, read back through the reference's solve");
        CardNumber(cometHeader, "DRIFTY").ShouldBe(RatePxPerHour.Y, 1.0);
        HeaderOf(stars).ShouldContain("ALIGNMNT= 'Sidereal");

        // The step's line through the real verb: the same two files, to the byte.
        var line = step.CommandLine.ToArray();
        line.ShouldContain("--comet-track");
        line.ShouldContain(trackPath, "the line names the track the step was given");
        var into = Path.Combine(_folders.Create("verb-").FullName, "output");
        line[4] = into;
        var said = new ConcurrentQueue<string>();
        var verb = Verb(said, log, db, new FakeExternal(output, root: _folders.Create("memory-")));
        output.WriteLine(StepCommandLine.Display(line));

        var exit = await verb.Parse(line[2..]).InvokeAsync(cancellationToken: ct);

        exit.ShouldBe(0, string.Join(Environment.NewLine, said));
        ShouldBeTheSameFile(comet, Path.Combine(into, $"master_{group}.fits"), $"the comet master of '{group}'");
        ShouldBeTheSameFile(stars, Path.Combine(into, $"master_{group}{CometStackOperation.StarsEnding}.fits"), $"the star layer of '{group}'");
        File.Exists(Path.Combine(into, $"master_{group}{CometStackOperation.CompositeEnding}.fits")).ShouldBeFalse("the verb writes no composite either");

        // Run again: the track is an original read by its bytes, so nothing has moved and nothing is stacked again.
        var second = await runner.RunAsync(project, cancellationToken: ct);
        Of(second, "night").Steps[0].State.ShouldBe(StepState.Kept, Said(second));

        // The comet layer that follows the comet master (#2489's second leg): each frame's stars removed (by a stand-in
        // that hands back a copy of its input), the run driven by the master's manifest, so it shares its frames and its
        // reference. A master given as an original follows by the same StackManifest.PathFor, which the fast tests hold
        // with hand-written masters; here the master is the first step's stored result, so it is the store's companion
        // manifest that is found.
        var remover = new StandInRemover("Stand-in remover");
        var layerRunner = new WorkbenchRunner(new OperationCatalog([new CometStackOperation(log, db, remover)]));

        // A picture that starts from the night step's result `group`, so it is the stored master's companion manifest (the
        // store keeps it beside each master under the result's name) that StackManifest.PathFor finds. The night step makes no star layer, so its key does not
        // hang on the remover and the extra stack is cheap.
        var chained = _folders.Create("comet-chain-").FullName;
        await WorkbenchProjectFile.WriteAsync(chained, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(CometStackOperation.Id,
                new JsonObject { ["starLayer"] = false }, "track")),
            WorkbenchFixtures.Picture("track", trackPath),
            WorkbenchFixtures.StartingFromResult("comet", "night", group),
            WorkbenchFixtures.Picture("starless", frames, WorkbenchFixtures.Edit(CometStackOperation.Id,
                new JsonObject { ["removeStars"] = true, ["starLayer"] = false }, "track", "comet"))), ct);

        var chainReport = await layerRunner.RunAsync(chained, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        var chainStep = Of(chainReport, "starless").Steps[0];
        chainStep.State.ShouldBe(StepState.Ran, Said(chainReport));
        var nightStep = Of(chainReport, "night").Steps[0];
        var storedMaster = Path.Combine(chained, StepStore.FolderName, StepStore.FileNameOf(StepKey.OfResult(nightStep.Key, group)));
        File.Exists(StackManifest.PathFor(storedMaster)).ShouldBeTrue("premise: the store keeps the manifest beside the master");
        var chainLine = chainStep.CommandLine.ToArray();
        chainLine.ShouldContain(StackManifest.PathFor(storedMaster), "the line names the stored master's companion manifest");

        var chainInto = Path.Combine(_folders.Create("verb-chain-").FullName, "output");
        chainLine[4] = chainInto;
        var chainSaid = new ConcurrentQueue<string>();
        var chainVerb = Verb(chainSaid, log, db, new FakeExternal(output, root: _folders.Create("memory-chain-")), remover: remover);

        (await chainVerb.Parse(chainLine[2..]).InvokeAsync(cancellationToken: ct)).ShouldBe(0, string.Join(Environment.NewLine, chainSaid));

        var chainedLayer = Path.Combine(chained, StepStore.FolderName, StepStore.FileNameOf(StepKey.OfResult(chainStep.Key, group)));
        ShouldBeTheSameFile(chainedLayer, Path.Combine(chainInto, $"master_{group}.fits"), $"the starless comet layer of '{group}' that follows the stored master");
    }

    // How far a run said it was, in the order it said it.
    private sealed class Fractions : IProgress<WorkbenchProgress>
    {
        private readonly ConcurrentQueue<double> _told = new();

        public double[] Told => [.. _told];

        public void Report(WorkbenchProgress value)
        {
            if (value.Kind == WorkbenchProgressKind.Fraction)
            {
                _told.Enqueue(value.Fraction);
            }
        }
    }

    // The ASCII header blocks of a FITS file, up to and with its END card.
    private static string HeaderOf(string fits)
    {
        var bytes = File.ReadAllBytes(fits);
        var text = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 2880 * 16));
        var end = text.IndexOf("END" + new string(' ', 77), StringComparison.Ordinal);
        return end < 0 ? text : text[..(end + 80)];
    }

    // The number a card holds, from its 80 columns: the value between the '=' and any '/'.
    private static double CardNumber(string header, string keyword)
    {
        for (var at = 0; at + 80 <= header.Length; at += 80)
        {
            var card = header.Substring(at, 80);
            if (card.StartsWith(keyword.PadRight(8), StringComparison.Ordinal) && card[8] == '=')
            {
                var value = card[10..];
                var slash = value.IndexOf('/');
                return double.Parse((slash < 0 ? value : value[..slash]).Trim(), CultureInfo.InvariantCulture);
            }
        }

        throw new ShouldAssertException($"the header holds no {keyword} card");
    }

    private static void ShouldBeTheSameFile(string actual, string expected, string what)
    {
        File.Exists(expected).ShouldBeTrue($"{what}: the verb wrote no {Path.GetFileName(expected)}");
        var (a, e) = (File.ReadAllBytes(actual), File.ReadAllBytes(expected));
        var at = a.AsSpan().CommonPrefixLength(e);
        if (at == a.Length && at == e.Length)
        {
            return;
        }

        // A FITS header is 80-character cards, so the card holding the first difference says what differs.
        var card = at / 80 * 80;
        string Card(byte[] bytes) => card + 80 <= bytes.Length ? Encoding.ASCII.GetString(bytes, card, 80).TrimEnd() : "(past its end)";
        Assert.Fail($"{what}: the step's file and the verb's differ at byte {at} (lengths {a.Length} and {e.Length}). "
            + $"The 80 bytes there read '{Card(a)}' in the step's and '{Card(e)}' in the verb's.");
    }

    /// <summary>
    /// A comet's night: the field the fake camera renders from the catalogue, six frames five minutes apart from one site,
    /// with a comet added to each where it is at the frame's mid-exposure; and its track, the comet's place every five
    /// minutes from before the first frame to after the last, turned into the sky through the first frame's plate
    /// solution as Horizons would state it.
    /// </summary>
    private async Task WriteCometNightAsync(string lights, string trackPath, ICelestialObjectDB db, CancellationToken ct)
    {
        var time = new FakeTimeProviderWrapper(NightStart);
        var external = new FakeExternal(output, time);
        var camera = new FakeCameraDriver(new FakeDevice(DeviceType.Camera, 2), external.BuildServiceProvider());
        await camera.ConnectAsync(ct);
        camera.TrueBestFocus = 1000;
        camera.FocusPosition = 1000;
        camera.FocalLength = 130;
        camera.Target = new Target(TargetRA, TargetDec, "10P", null);
        camera.CelestialObjectDB = db;
        camera.Latitude = Latitude;
        camera.Longitude = Longitude;
        camera.SiteElevation = Elevation;
        ICameraDriver driver = camera;

        WCS? solution = null;
        for (var i = 0; i < Frames; i++)
        {
            await camera.StartExposureAsync(Exposure, cancellationToken: ct);
            await time.SleepAsync(Exposure, ct);
            (await camera.GetImageReadyAsync(ct)).ShouldBeTrue();
            var frame = (await driver.GetImageAsync(ct)).ShouldNotBeNull();
            if (solution is null)
            {
                var solved = await new CatalogPlateSolver(db, NullLogger.Instance).SolveImageAsync(
                    frame, frame.GetImageDim(), searchOrigin: new WCS(TargetRA, TargetDec), searchRadius: 3d, cancellationToken: ct);
                solution = solved.Solution.ShouldNotBeNull("the premise is a field that plate-solves");
            }

            var mid = frame.ImageMeta.ExposureStartTime + frame.ImageMeta.ExposureDuration / 2;
            WithComet(frame, PlaceAt(mid)).WriteToFitsFile(Path.Combine(lights, $"10P_{i:D2}.fits"));
            await time.SleepAsync(Gap, ct);
        }

        var wcs = solution.ShouldNotBeNull();
        var samples = ImmutableArray.CreateBuilder<EphemerisSample>();
        var last = NightStart + (Exposure + Gap) * Frames;
        for (var at = NightStart - TimeSpan.FromMinutes(10); at <= last + TimeSpan.FromMinutes(10); at += TimeSpan.FromMinutes(5))
        {
            var place = PlaceAt(at);
            // PixelToSky answers RA in hours; a track states it in degrees.
            var (ra, dec) = wcs.PixelToSky(place.X, place.Y).ShouldNotBeNull();
            samples.Add(new EphemerisSample(at, ra * 15.0, dec));
        }

        await new CometTrack(CometTrack.CurrentSchemaVersion, CometTrack.Horizons, "10P", Latitude, Longitude, Elevation, samples.ToImmutable())
            .WriteAsync(trackPath, ct);
    }

    // Where the comet is at an instant, in the frames' pixels.
    private static Vector2 PlaceAt(DateTimeOffset at) => AnchorPx + RatePxPerHour * (float)(at - NightStart).TotalHours;

    // The frame with a comet added: a round head 3 px in sigma, 4000 ADU at its peak, held under the sensor's full scale.
    private static Image WithComet(Image frame, Vector2 at)
    {
        const float Peak = 4000f;
        const float Sigma = 3f;
        var source = frame.GetChannelArray(0);
        var (height, width) = (source.GetLength(0), source.GetLength(1));
        var plane = new float[height, width];
        Array.Copy(source, plane, source.Length);
        var max = frame.MaxValue;
        for (var y = Math.Max(0, (int)at.Y - 15); y <= Math.Min(height - 1, (int)at.Y + 15); y++)
        {
            for (var x = Math.Max(0, (int)at.X - 15); x <= Math.Min(width - 1, (int)at.X + 15); x++)
            {
                var r2 = (x - at.X) * (x - at.X) + (y - at.Y) * (y - at.Y);
                plane[y, x] = MathF.Min(65535f, plane[y, x] + Peak * MathF.Exp(-r2 / (2 * Sigma * Sigma)));
                max = MathF.Max(max, plane[y, x]);
            }
        }

        return new Image([plane], frame.BitDepth, max, frame.MinValue, frame.Pedestal, frame.ImageMeta);
    }
}
