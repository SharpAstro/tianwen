using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A folder of comet lights just works (#2576): the inventory reads the comet off the OBJECT card, the comet workflow then fits and is the
/// one to choose with no track in the folder, and making the project fetches the track into the project's folder (never the capture's)
/// through a fake Horizons source, or says in words why it could not and still makes the project.
/// </summary>
public sealed class WorkbenchCometFolderTests : IDisposable
{
    private static readonly DateTimeOffset Night = new(2026, 11, 2, 20, 0, 0, TimeSpan.Zero);

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static void WriteLight(string path, DateTimeOffset start, string objectName)
    {
        var meta = new ImageMeta("synth", start, TimeSpan.FromSeconds(60), FrameType.Light, "",
            3.76f, 3.76f, 130, FocuserPositions.None, Filter.None, 1, 1, float.NaN, SensorType.Monochrome, 0, 0,
            RowOrder.TopDown, 48.2f, 16.3f, ObjectName: objectName, SiteElevation: 200f);
        new Image([new float[8, 8]], BitDepth.Float32, 1f, 0f, 0f, meta).WriteToFitsFile(path);
    }

    private string CaptureOf(string objectName)
    {
        var folder = _folders.Create("comet-folder-").FullName;
        WriteLight(Path.Combine(folder, "a.fits"), Night, objectName);
        WriteLight(Path.Combine(folder, "b.fits"), Night.AddMinutes(30), objectName);
        return folder;
    }

    private static WorkflowFacts CometFacts(string folder, string? track = null)
        => new(folder, 40, true, ["IDAS LPS-D3"], track, "10P_60s", "10P/Tempel 2", "RGGB", Comet: true);

    // Nothing here runs a step: a workflow is written for a catalog, whose lack of a deblurrer or a denoiser leaves those steps out.
    private static readonly OperationCatalog NoOperations = new([]);

    private static CometTrack Answer(CometTrackRequest request)
        => new(CometTrack.CurrentSchemaVersion, CometTrack.Horizons, request.Designation, request.SiteLatDeg, request.SiteLonDeg, request.SiteElevMetres,
            [.. Enumerable.Range(0, 4).Select(i => new EphemerisSample(request.Start.AddMinutes(20 * i), 300.1 + 0.01 * i, -12.5 + 0.005 * i))]);

    private sealed class FakeHorizons(Func<CometTrackRequest, (CometTrack? Track, string? Refusal)> answer)
    {
        public int Asked { get; private set; }

        public Task<(CometTrack? Track, string? Refusal)> FetchAsync(CometTrackRequest request, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(answer(request));
        }
    }

    private sealed class Lines : IProgress<string>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Seen { get; } = new();

        public void Report(string value) => Seen.Enqueue(value);
    }

    [Fact]
    public async Task TheInventoryReadsACometOffTheObjectCardAndSaysSoOnTheGroup()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = CaptureOf("10P/Tempel 2");

        var capture = await CaptureDetection.DetectAsync(folder, new CaptureDetectionOptions(), ct);

        var group = capture.Groups.Single(static each => each.Kind == DetectedGroupKind.Lights);
        group.IsComet.ShouldBeTrue();
        group.Heading.ShouldStartWith("Lights · 10P/Tempel 2, a comet");
        WorkflowFacts.From(capture).Comet.ShouldBeTrue();
        WorkflowFacts.From(capture).TargetName.ShouldBe("10P/Tempel 2", "the target is the OBJECT card, not the heading's words");
    }

    [Fact]
    public async Task AnObjectThatIsNoCometDesignationIsNotCalledOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = CaptureOf("M 31");

        var capture = await CaptureDetection.DetectAsync(folder, new CaptureDetectionOptions(), ct);

        capture.Groups.Single(static each => each.Kind == DetectedGroupKind.Lights).IsComet.ShouldBeFalse();
        capture.Groups.Single(static each => each.Kind == DetectedGroupKind.Lights).Heading.ShouldNotContain("a comet");
    }

    [Fact]
    public async Task ATrackTheProjectHoldsIsListedAndUsed()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = CaptureOf("10P/Tempel 2");
        var workdir = WorkbenchProjects.WorkdirOf(folder);
        Directory.CreateDirectory(workdir);
        await Answer(new CometTrackRequest("10P", 48.2, 16.3, 200, Night, Night.AddHours(1), TimeSpan.FromMinutes(20))).WriteAsync(Path.Combine(workdir, "10P.track.json"), ct);

        var capture = await CaptureDetection.DetectAsync(folder, new CaptureDetectionOptions(), ct);

        capture.Groups.Single(static each => each.Kind == DetectedGroupKind.CometTrack).Files.Single().FullPath.ShouldBe(Path.Combine(workdir, "10P.track.json"));
        WorkflowFacts.From(capture).CometTrack.ShouldBe(Path.Combine(workdir, "10P.track.json"));
    }

    [Fact]
    public void ACometFolderWithNoTrackFitsTheCometWorkflowFirstAndTheOthersSayTheySmearIt()
    {
        var answers = BuiltInWorkflows.Answer(CometFacts("night"));

        var comet = answers.Single(static each => each.Template.Id == BuiltInWorkflows.CometColour);
        comet.Fit.Fits.ShouldBeTrue();
        comet.Best.ShouldBeTrue("the comet workflow is the one to choose for this folder");
        comet.Fit.Why.ShouldContain("The one to choose for this folder.");
        comet.Fit.Why.ShouldContain("fetched from JPL Horizons when the project is created");
        answers.First(static each => each.Fit.Fits).Template.Id.ShouldBe(BuiltInWorkflows.CometColour);
        answers.Single(static each => each.Template.Id == BuiltInWorkflows.DeepSkyColour).Fit.Why.ShouldEndWith("Treats the comet as any object, so it smears.");
        answers.Single(static each => each.Template.Id == BuiltInWorkflows.QuickLook).Fit.Why.ShouldEndWith("Treats the comet as any object, so it smears.");
    }

    [Fact]
    public async Task MakingTheProjectFetchesTheTrackIntoTheWorkdirAndNeverTheCaptureFolder()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = CaptureOf("10P/Tempel 2");
        var horizons = new FakeHorizons(static request => (Answer(request), null));
        var lines = new Lines();
        var before = Directory.EnumerateFileSystemEntries(folder).Order().ToArray();

        var applied = await WorkbenchWorkflows.ApplyAsync(folder, BuiltInWorkflows.CometColour, CometFacts(folder), NoOperations,
            new WorkflowApplyOptions { FetchTrack = horizons.FetchAsync, Progress = lines }, ct);

        applied.Refusal.ShouldBeNull();
        applied.Unfetched.ShouldBeNull();
        horizons.Asked.ShouldBe(1);
        var workdir = WorkbenchProjects.WorkdirOf(folder);
        applied.TrackFile.ShouldBe(Path.Combine(workdir, "10P_Tempel_2.track.json"));
        CometTrack.TryRead(applied.TrackFile!, out var track, out var refusal).ShouldBeTrue(refusal);
        track.Designation.ShouldBe("10P");
        Directory.EnumerateFileSystemEntries(folder).Where(static path => !path.EndsWith("workdir", StringComparison.Ordinal)).Order().ToArray()
            .ShouldBe(before, "the capture folder holds the frames it held: the track went into the project's folder");
        applied.Project.ShouldNotBeNull().Images.Single(static image => image.Name == "comet-track").Path
            .ShouldBe("10P_Tempel_2.track.json", "named from the project's folder, so the capture can be moved or copied with its project");
        lines.Seen.ShouldContain(static line => line.StartsWith("Asking JPL Horizons for the track of 10P"));
    }

    [Fact]
    public async Task ATrackTheFolderOrTheProjectHoldsIsUsedAndHorizonsIsNotAsked()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = CaptureOf("10P/Tempel 2");
        var held = Path.Combine(_folders.Create("held-").FullName, "10P.track.json");
        await Answer(new CometTrackRequest("10P", 48.2, 16.3, 200, Night, Night.AddHours(1), TimeSpan.FromMinutes(20))).WriteAsync(held, ct);
        var horizons = new FakeHorizons(static _ => throw new InvalidOperationException("Horizons must not be asked"));

        var applied = await WorkbenchWorkflows.ApplyAsync(folder, BuiltInWorkflows.CometColour, CometFacts(folder, held), NoOperations,
            new WorkflowApplyOptions { FetchTrack = horizons.FetchAsync }, ct);

        applied.Refusal.ShouldBeNull();
        horizons.Asked.ShouldBe(0);
        applied.TrackFile.ShouldBe(held);
    }

    [Fact]
    public async Task AFailedFetchStillMakesTheProjectAndSaysWhatHappenedAndWhatToDo()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = CaptureOf("10P/Tempel 2");
        var horizons = new FakeHorizons(static _ => (null, "Horizons answered 0 position(s) of 10P"));

        var applied = await WorkbenchWorkflows.ApplyAsync(folder, BuiltInWorkflows.CometColour, CometFacts(folder), NoOperations,
            new WorkflowApplyOptions { FetchTrack = horizons.FetchAsync }, ct);

        applied.Refusal.ShouldBeNull("the project is made");
        applied.Project.ShouldNotBeNull();
        var unfetched = applied.Unfetched.ShouldNotBeNull();
        unfetched.Words.ShouldBe("The comet's track was not fetched: Horizons answered 0 position(s) of 10P.");
        unfetched.Target.ShouldBe(applied.TrackFile);
        unfetched.InFull.ShouldStartWith(unfetched.Words);
        unfetched.InFull.ShouldContain($"until a track is at {unfetched.Target}");
        unfetched.InFull.ShouldContain($"tianwen comet track \"{folder}\" --output \"{unfetched.Target}\"", Case.Sensitive, "what to type, whole");
        File.Exists(unfetched.Target).ShouldBeFalse("no track, so the comet stack's original is not there and the step refuses in place");
    }

    [Fact]
    public async Task ATrackThatWasNotFetchedCanBeAskedForAgainAndTheProjectIsNotTouched()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = CaptureOf("10P/Tempel 2");
        var facts = CometFacts(folder);
        var applied = await WorkbenchWorkflows.ApplyAsync(folder, BuiltInWorkflows.CometColour, facts, NoOperations,
            new WorkflowApplyOptions { FetchTrack = static (_, _) => Task.FromResult<(CometTrack?, string?)>((null, "offline")) }, ct);
        var target = applied.Unfetched.ShouldNotBeNull().Target;
        var file = WorkbenchProjectFile.PathIn(WorkbenchProjects.WorkdirOf(folder));
        var before = await File.ReadAllBytesAsync(file, ct);
        var horizons = new FakeHorizons(static request => (Answer(request), null));
        var options = new WorkflowApplyOptions { FetchTrack = horizons.FetchAsync };

        (await WorkbenchWorkflows.FetchTrackAsync(folder, target, facts, options, ct)).ShouldBeNull("the track is there now");

        CometTrack.TryRead(target, out var track, out var refusal).ShouldBeTrue(refusal);
        track.Designation.ShouldBe("10P");
        (await File.ReadAllBytesAsync(file, ct)).ShouldBe(before, "only the track is written: the steps are the person's");
        (await WorkbenchWorkflows.FetchTrackAsync(folder, target, facts, options, ct)).ShouldBeNull();
        horizons.Asked.ShouldBe(1, "a track that is there is not asked for");
    }

    [Theory]
    [InlineData("No such host is known.")]
    [InlineData("No such host is known")]
    public async Task WhyATrackWasNotFetchedIsOneSentence(string why)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = CaptureOf("10P/Tempel 2");

        var unfetched = await WorkbenchWorkflows.FetchTrackAsync(folder, Path.Combine(folder, "workdir", "t.track.json"), CometFacts(folder),
            new WorkflowApplyOptions { FetchTrack = (_, _) => Task.FromResult<(CometTrack?, string?)>((null, why)) }, ct);

        unfetched.ShouldNotBeNull().Words.ShouldBe("The comet's track was not fetched: No such host is known.");
    }

    [Fact]
    public async Task TheFirstPictureOfACometProjectIsItsCometStackAndNotTheTrack()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = CaptureOf("10P/Tempel 2");
        var applied = await WorkbenchWorkflows.ApplyAsync(folder, BuiltInWorkflows.CometColour, CometFacts(folder), NoOperations,
            new WorkflowApplyOptions { FetchTrack = static (request, _) => Task.FromResult<(CometTrack?, string?)>((Answer(request), null)) }, ct);
        var project = applied.Project.ShouldNotBeNull();
        project.Images[0].Name.ShouldBe("comet-track", "premise: the workflow writes the track first");

        WorkbenchProjects.FirstPictureOf(project).ShouldNotBeNull().Name.ShouldEndWith("-comet-stack");
        WorkbenchProjects.FirstPictureOf(project with { Images = [project.Images[0]] }).ShouldNotBeNull().Name.ShouldBe("comet-track", "nothing else to show");
        WorkbenchProjects.FirstPictureOf(project with { Images = [] }).ShouldBeNull();
    }

    [Fact]
    public async Task ANetworkFailureIsWordedNotThrown()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = CaptureOf("10P/Tempel 2");

        var applied = await WorkbenchWorkflows.ApplyAsync(folder, BuiltInWorkflows.CometColour, CometFacts(folder), NoOperations,
            new WorkflowApplyOptions { FetchTrack = static (_, _) => throw new System.Net.Http.HttpRequestException("No such host is known") }, ct);

        applied.Project.ShouldNotBeNull();
        applied.Unfetched.ShouldNotBeNull().Why.ShouldBe("No such host is known");
    }

    [Fact]
    public async Task CancelStopsTheFetchAndWritesNothing()
    {
        var folder = CaptureOf("10P/Tempel 2");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var options = new WorkflowApplyOptions
        {
            FetchTrack = (_, token) =>
            {
                cancel.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult<(CometTrack?, string?)>((null, null));
            },
        };

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await WorkbenchWorkflows.ApplyAsync(folder, BuiltInWorkflows.CometColour, CometFacts(folder), NoOperations, options, cancel.Token));

        File.Exists(Path.Combine(WorkbenchProjects.WorkdirOf(folder), "project.json")).ShouldBeFalse("nothing was written");
    }
}
