using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What the workbench's window shows is of the project on show, and what it could not do it says (docs/architecture/workbench-app.md): no
/// frames, lights, calibration, target or picture of the project before it; a refused Reject says why; the stack's Files say which lights it
/// leaves out and why, in a capture of any size; and a workflow that was switched to says what it goes without.
/// </summary>
[Collection("Viewer")]
public sealed class WorkbenchProjectOnShowTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    // A night of lights and a dark; the project is in the capture's workdir, or in a folder of its own as `workbench new --project` makes it.
    private async Task<(string Capture, string Project)> CaptureAsync(CancellationToken ct, string target = "10P/Tempel 2", bool elsewhere = false, string prefix = "light", int lights = 4)
    {
        var capture = Path.Combine(_folders.Create("capture-").FullName, "night");
        for (var i = 1; i <= lights; i++)
        {
            WorkbenchSettingsEditTests.WriteFrame(capture, $"{prefix}_{i:0000}.fits", FrameType.Light, 60, target);
        }

        WorkbenchSettingsEditTests.WriteFrame(capture, "dark_0001.fits", FrameType.Dark, 60, target);
        var project = elsewhere ? _folders.Create("elsewhere-").FullName : WorkbenchProjects.WorkdirOf(capture);
        (await WorkbenchProjects.NewAsync(project, capture, ct)).Refusal.ShouldBeNull();
        return (capture, project);
    }

    private static WorkbenchE2E Start(OperationCatalog? operations = null, float dpiScale = 1f)
    {
        var catalog = operations ?? WorkbenchFixtures.CaptureCatalog();
        return WorkbenchE2E.Start(dpiScale, new WorkbenchRunner(catalog), catalog);
    }

    // Four lights of a comet, with the times and the site a track is asked for by.
    private string CometCapture()
    {
        var capture = Path.Combine(_folders.Create("comet-").FullName, "10P");
        Directory.CreateDirectory(capture);
        var night = new DateTimeOffset(2026, 11, 2, 20, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 4; i++)
        {
            var meta = new ImageMeta("synth", night.AddMinutes(10 * i), TimeSpan.FromSeconds(60), FrameType.Light, "", 3.76f, 3.76f, 130, FocuserPositions.None, Filter.None, 1, 1,
                float.NaN, SensorType.Monochrome, 0, 0, RowOrder.TopDown, 48.2f, 16.3f, ObjectName: "10P/Tempel 2", SiteElevation: 200f);
            new Image([new float[8, 8]], BitDepth.Float32, 1f, 0f, 0f, meta).WriteToFitsFile(Path.Combine(capture, $"light_{i}.fits"));
        }

        return capture;
    }

    private static CometTrack TrackOf(CometTrackRequest request)
        => new(CometTrack.CurrentSchemaVersion, CometTrack.Horizons, request.Designation, request.SiteLatDeg, request.SiteLonDeg, request.SiteElevMetres,
            [.. Enumerable.Range(0, 4).Select(i => new EphemerisSample(request.Start.AddMinutes(20 * i), 300.1 + 0.01 * i, -12.5 + 0.005 * i))]);

    // The project open, its capture read.
    private static async Task OpenAsync(WorkbenchE2E e2e, string project, CancellationToken ct)
    {
        await e2e.OpenProjectAsync(project, ct);
        await SettleAsync(e2e, ct);
    }

    // The project open with its lights on show.
    private static async Task<WorkbenchE2E> OpenLightsAsync(string project, CancellationToken ct)
    {
        var e2e = Start();
        try
        {
            await OpenAsync(e2e, project, ct);
            e2e.Click(e2e.Region("Frames:Lights"));
            await SettleAsync(e2e, ct);
            e2e.State.Inspection.ShouldNotBeEmpty("premise: the lights are inspected");
            return e2e;
        }
        catch
        {
            await e2e.DisposeAsync();
            throw;
        }
    }

    // Frames until nothing is under way: no change being written, no read of the project or its lights, no run.
    private static Task SettleAsync(WorkbenchE2E e2e, CancellationToken ct)
        => e2e.PumpUntilAsync(() => e2e.State is { IsReading: false, ChangesUnderWay: 0, Inspecting: false, Calibrating: false } && !e2e.Actions.Jobs.IsRunning,
            "nothing to be under way", ct);

    // As SettleAsync, and nothing goes on behind the window either: the look whether a workflow is outgrown reads the capture first and is a change
    // of its own after that, which would hold a press back.
    private static Task QuietAsync(WorkbenchE2E e2e, CancellationToken ct)
        => e2e.PumpUntilAsync(() => e2e.State is { IsReading: false, ChangesUnderWay: 0, Inspecting: false, Calibrating: false } && !e2e.Actions.Jobs.IsRunning
            && !e2e.Actions.HasTailForFrame && !e2e.Tracker.PendingDescriptions.Any(), "nothing to be under way behind the window", ct);

    private static StepState StateOf(WorkbenchE2E e2e, string operation)
        => e2e.State.View.ShouldNotBeNull().Reports.SelectMany(static report => report.Steps).Single(step => step.Operation == operation).State;

    // Everything the last frame painted as one text with single spaces: a sentence is painted a word a piece.
    private static string Painted(WorkbenchE2E e2e)
        => string.Join(' ', string.Join(' ', e2e.Texts().Select(static each => each.Text)).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static ImmutableArray<InspectedLight> Lights(WorkbenchE2E e2e) => [.. e2e.State.Inspection.SelectMany(static group => group.Rows)];

    [Fact(Timeout = 240_000)]
    public async Task ARefusedRejectSaysWhyBesideTheLightsUntilTheNextOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var (capture, project) = await CaptureAsync(ct, lights: 6);
        await using var e2e = await OpenLightsAsync(project, ct);
        e2e.Actions.SelectInspected("light_0002.fits", InputModifier.None);
        e2e.Actions.SelectInspected("light_0003.fits", InputModifier.Ctrl);
        await SettleAsync(e2e, ct);
        // One of the two is deleted in the file manager meanwhile.
        File.Delete(Path.Combine(capture, "light_0002.fits"));

        e2e.Actions.RejectWaits.ShouldBeNull("premise: Reject is offered");
        e2e.Click(e2e.Region("InspectReject"));
        await SettleAsync(e2e, ct);

        e2e.State.HandRefusal.ShouldNotBeNull().ShouldStartWith("The lights were not left out: light_0002.fits is not a file of the capture");
        Painted(e2e).ShouldContain("The lights were not left out: light_0002.fits is not a file of the capture", Case.Sensitive, "nothing said why the press did nothing");
        Lights(e2e).Select(static light => light.Place).Order(StringComparer.Ordinal).ToArray()
            .ShouldBe(["light_0001.fits", "light_0003.fits", "light_0004.fits", "light_0005.fits", "light_0006.fits"], "the capture is read again, so the file that is gone is off the list");
        Lights(e2e).ShouldAllBe(static light => light.Hand == HandState.None, "a refused press changes nothing");

        e2e.Actions.SelectInspected("light_0003.fits", InputModifier.None);
        e2e.Frame();
        e2e.Click(e2e.Region("InspectReject"));
        await SettleAsync(e2e, ct);
        e2e.State.HandRefusal.ShouldBeNull();
        Lights(e2e).Where(static light => light.Hand == HandState.Rejected).Select(static light => light.Place).ToArray().ShouldBe(["light_0003.fits"]);
    }

    [Fact(Timeout = 240_000)]
    public async Task TheStacksFilesSayWhichLightsItLeavesOutAndWhy()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, project) = await CaptureAsync(ct, lights: 6);
        await using var e2e = await OpenLightsAsync(project, ct);
        e2e.Actions.SelectInspected("light_0002.fits", InputModifier.None);
        e2e.Frame();
        e2e.Click(e2e.Region("InspectReject"));
        await SettleAsync(e2e, ct);

        e2e.SelectStepOf(StackOperation.Id);
        e2e.Actions.ChooseView(WorkbenchViewKind.Files);
        await SettleAsync(e2e, ct);

        e2e.Actions.FilesNote.ShouldBeNull("which lights are left out is known");
        var lights = e2e.Actions.Files().ShouldNotBeNull().Rows.Where(static row => row.Kind == nameof(FrameType.Light)).OrderBy(static row => row.Place, StringComparer.Ordinal).ToList();
        lights.Select(static row => row.Place).ToArray()
            .ShouldBe(["light_0001.fits", "light_0002.fits", "light_0003.fits", "light_0004.fits", "light_0005.fits", "light_0006.fits"]);
        (lights[1].Role, lights[1].State, lights[1].Why).ShouldBe((WorkbenchFileRoles.LeftOut, "left out", "by you"), "it was once listed as taken");
        lights.Where(static row => row.Place != "light_0002.fits").ShouldAllBe(static row => row.Role == WorkbenchFileRoles.Input && row.State == "taken" && row.Why == null);
        Painted(e2e).ShouldContain("Left out: by you");
    }

    [Fact(Timeout = 240_000)]
    public async Task ACaptureOfManyFramesStillListsWhatItsStackLeavesOut()
    {
        // The list had one bound for all of its parts, so three hundred lights left no room for a file that is left out, nor for the result.
        var ct = TestContext.Current.CancellationToken;
        var (capture, project) = await CaptureAsync(ct);
        await using var e2e = Start();
        await OpenAsync(e2e, project, ct);
        e2e.SelectStepOf(StackOperation.Id);
        WorkbenchFrameGroup Group(string name, FrameType kind, string why, params string[] places)
            => new(name, [.. places])
            {
                Details = [.. places.Select(place => new DetectedFile(place, Path.Combine(capture, place), kind, kind, why, false, false, 60, "", -5f, 100, "camera"))],
            };
        e2e.State.Frames = new WorkbenchFrames(capture,
        [
            Group("Lights", FrameType.Light, "IMAGETYP = Light", [.. Enumerable.Range(1, 310).Select(static i => $"many_{i:0000}.fits")]),
            Group("Not stacked", FrameType.Focus, "IMAGETYP = Focus", "focus_0001.fits", "focus_0002.fits"),
        ]);

        e2e.Actions.ChooseView(WorkbenchViewKind.Files);
        await SettleAsync(e2e, ct);

        var list = e2e.Actions.Files().ShouldNotBeNull();
        (list.Taken, list.LeftOut).ShouldBe((310, 2));
        Painted(e2e).ShouldContain("310 taken, 2 left out");
        // The end of the list, which is past the window's foot: only the rows on the screen are painted.
        var canvas = e2e.Host.Screen.CanvasRect;
        e2e.Host.HandlePointer(new InputEvent.Scroll(-10_000f, canvas.X + (canvas.Width / 2f), canvas.Y + (canvas.Height / 2f)));
        e2e.Frame();
        e2e.Frame();
        var painted = Painted(e2e);
        painted.ShouldContain("many_0300.fits");
        painted.ShouldNotContain("many_0301.fits");
        painted.ShouldContain("10 more are not listed here.");
        painted.ShouldContain("Left out: IMAGETYP = Focus");
        painted.ShouldContain("focus_0001.fits");
        painted.ShouldContain("focus_0002.fits");
        painted.Split("Left out: IMAGETYP = Focus").Length.ShouldBe(2, "files left out for one reason stand under it together");
    }

    [Fact(Timeout = 240_000)]
    public async Task AProjectWithNoCaptureOfItsOwnShowsNoneOfTheProjectBeforeIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (firstCapture, first) = await CaptureAsync(ct);
        var (_, second) = await CaptureAsync(ct, target: "M 42", elsewhere: true);
        await using var e2e = Start();
        await OpenAsync(e2e, first, ct);
        e2e.State.Frames.ShouldNotBeNull().Folder.ShouldBe(firstCapture, "premise");
        Painted(e2e).ShouldContain("10P/Tempel 2", Case.Sensitive, "premise: the window names the target");

        await OpenAsync(e2e, second, ct);
        e2e.SelectStepOf(StackOperation.Id);
        e2e.Actions.ChooseView(WorkbenchViewKind.Files);
        await SettleAsync(e2e, ct);

        e2e.Actions.HasCaptureFolder.ShouldBeFalse("premise: the second project is not in its capture's workdir");
        e2e.State.Frames.ShouldBeNull();
        (e2e.Actions.Files()?.Rows ?? []).ShouldNotContain(row => row.FullPath.StartsWith(firstCapture, StringComparison.OrdinalIgnoreCase));
        Painted(e2e).ShouldNotContain("10P/Tempel 2");
    }

    [Theory(Timeout = 240_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLightsOfTheNextProjectAreNeverTheLastOnes(bool closedFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, first) = await CaptureAsync(ct);
        var (_, second) = await CaptureAsync(ct, target: "M 42", prefix: "orion");
        await using var e2e = await OpenLightsAsync(first, ct);
        e2e.Actions.SelectInspected("light_0002.fits", InputModifier.None);
        await SettleAsync(e2e, ct);
        e2e.State.Calibration.ShouldNotBeNull("premise: the first project's calibration is on show with its lights");
        if (closedFirst)
        {
            e2e.Actions.CloseProject().ShouldBeTrue("premise: no run holds the project");
            await e2e.PumpUntilAsync(() => e2e.Actions.OnHome, "Home", ct);
        }

        await OpenAsync(e2e, second, ct);
        // The press on Lights asks for this project's lights, and until they are in there are none to show.
        e2e.Actions.SelectFrames("Lights");
        e2e.State.Inspection.ShouldBeEmpty("these would be the last project's lights");
        e2e.State.InspectSelected.ShouldBeEmpty();
        e2e.State.Calibration.ShouldBeNull();

        await SettleAsync(e2e, ct);
        Lights(e2e).Select(static light => light.Place).Order(StringComparer.Ordinal).ToArray().ShouldBe(["orion_0001.fits", "orion_0002.fits", "orion_0003.fits", "orion_0004.fits"]);
    }

    [Fact(Timeout = 120_000)]
    public async Task AProjectThatCannotBeReadShowsNoPictureOfTheOneBeforeIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("picture-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master)), ct);
        var broken = _folders.Create("broken-").FullName;
        await File.WriteAllTextAsync(WorkbenchProjectFile.PathIn(broken), "{ this is no project", ct);
        await using var e2e = Start();
        await OpenAsync(e2e, folder, ct);
        e2e.Actions.Wanted().ShouldNotBeNull().File.ShouldBe(master, "premise: the picture is on the canvas");
        Painted(e2e).ShouldNotContain(WorkbenchScreen<RgbaImage>.NoPictureWords);

        await OpenAsync(e2e, broken, ct);
        var view = e2e.State.View.ShouldNotBeNull();
        view.Folder.ShouldBe(Path.GetFullPath(broken));
        view.Refusal.ShouldNotBeNull();
        var wanted = e2e.Actions.Wanted().ShouldNotBeNull();
        (wanted.Input, wanted.File).ShouldBe((null, null), "the viewer still holds the last picture, and it is another project's");
        Painted(e2e).ShouldContain(WorkbenchScreen<RgbaImage>.NoPictureWords);

        await OpenAsync(e2e, folder, ct);
        e2e.Actions.Wanted().ShouldNotBeNull().File.ShouldBe(master);
        e2e.Controller.Document.ShouldNotBeNull().FilePath.ShouldBe(master);
        Painted(e2e).ShouldNotContain(WorkbenchScreen<RgbaImage>.NoPictureWords);
    }

    [Fact(Timeout = 240_000)]
    public async Task AWorkflowSwitchedToSaysThatTheCometsTrackWasNotFetchedAndWhatItGoesWithout()
    {
        // The Import page said both and a switch in the workbench neither: the comet stack was refused with no word of why there is no track.
        var ct = TestContext.Current.CancellationToken;
        var capture = CometCapture();
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        await using var e2e = Start();
        var asked = 0;
        e2e.Actions.FetchTrack = (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult<(CometTrack? Track, string? Refusal)>((null, "the test answers no track"));
        };
        await OpenAsync(e2e, WorkbenchProjects.WorkdirOf(capture), ct);

        e2e.Actions.SwitchWorkflow(BuiltInWorkflows.CometColour);
        // A project no workflow wrote asks first; where nothing is asked this does nothing.
        e2e.Actions.ConfirmSwitch();
        await SettleAsync(e2e, ct);

        e2e.State.TreeRefusal.ShouldBeNull();
        Volatile.Read(ref asked).ShouldBe(1, "the person chose it, so the track is asked for, once");
        e2e.State.View.ShouldNotBeNull().Project.ShouldNotBeNull().Workflow.ShouldBe(BuiltInWorkflows.CometColour);
        var note = e2e.State.TreeNote.ShouldNotBeNull();
        note.ShouldStartWith("The comet's track was not fetched: the test answers no track.");
        note.ShouldContain("Without deblur: this program does not have it.");
        var painted = Painted(e2e);
        painted.ShouldContain("The comet's track was not fetched: the test answers no track.");
        painted.ShouldContain("Without deblur: this program does not have it.");
    }

    [Fact(Timeout = 240_000)]
    public async Task ACometProjectOpensOnItsCometStackAndHomeNamesItSo()
    {
        // The comet workflow writes the comet's track first. Every such project opened on it, with no step selected and the track's JSON handed to
        // the viewer as a picture, and Home listed it as "comet-track".
        var ct = TestContext.Current.CancellationToken;
        var capture = CometCapture();
        var project = WorkbenchProjects.WorkdirOf(capture);
        var catalog = WorkbenchSaysWhyCaptureTests.Catalog();
        var facts = WorkflowFacts.From(await CaptureDetection.DetectAsync(capture, new CaptureDetectionOptions(), ct));
        var applied = await WorkbenchWorkflows.ApplyAsync(capture, BuiltInWorkflows.CometColour, facts, catalog,
            new WorkflowApplyOptions { FetchTrack = static (request, _) => Task.FromResult<(CometTrack? Track, string? Refusal)>((TrackOf(request), null)) }, ct);
        applied.Unfetched.ShouldBeNull();
        applied.Project.ShouldNotBeNull().Images[0].Name.ShouldBe("comet-track", "premise: the track stands first");
        await using var e2e = Start(catalog);

        await OpenAsync(e2e, project, ct);

        var name = e2e.State.View.ShouldNotBeNull().ImageName.ShouldNotBeNull();
        name.ShouldEndWith("-comet-stack");
        e2e.State.SelectedStep.ShouldBe(0, "a project opens on its first step");
        e2e.State.OriginalFile.ShouldBeNull("the original is a folder of frames");
        e2e.Actions.MissingTrack.ShouldBeNull("the track is there");
        await e2e.PumpUntilAsync(() => File.Exists(WorkbenchRecentProjects.PathFor(e2e.External)), "the opened project to be remembered", ct);
        (await WorkbenchRecentProjects.LoadAsync(e2e.External, ct)).Single().Target.ShouldBe(name);

        await e2e.OpenProjectAsync(project, ct, "comet-track");
        await SettleAsync(e2e, ct);
        e2e.State.View.ShouldNotBeNull().ImageName.ShouldBe("comet-track", "it can still be chosen");
        e2e.State.OriginalFile.ShouldBeNull("a track is no picture");
        e2e.State.OriginalNote.ShouldNotBeNull().ShouldContain("a comet's track");
    }

    [Theory(Timeout = 240_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ACometsTrackThatIsNotThereCanBeFetchedFromTheTreeAndNoStepIsTouched(float dpiScale)
    {
        // The words were to make the project again, and the window refuses a folder that holds one: a track that could not be fetched was a dead end.
        var ct = TestContext.Current.CancellationToken;
        var capture = CometCapture();
        var project = WorkbenchProjects.WorkdirOf(capture);
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        await using var e2e = Start(WorkbenchSaysWhyCaptureTests.Catalog(), dpiScale);
        var asked = 0;
        Func<CometTrackRequest, Task<(CometTrack? Track, string? Refusal)>> answer = static _ => Task.FromResult<(CometTrack?, string?)>((null, "the test answers no track"));
        e2e.Actions.FetchTrack = (request, _) =>
        {
            Interlocked.Increment(ref asked);
            return answer(request);
        };
        await OpenAsync(e2e, project, ct);
        e2e.Actions.MissingTrack.ShouldBeNull("premise: the project of a new capture reads no track");
        e2e.Actions.SwitchWorkflow(BuiltInWorkflows.CometColour);
        e2e.Actions.ConfirmSwitch();
        await QuietAsync(e2e, ct);
        var target = Path.Combine(project, "10P_Tempel_2.track.json");
        e2e.Actions.MissingTrack.ShouldBe(target);
        StateOf(e2e, CometStackOperation.Id).ShouldBe(StepState.Blocked, "premise: the comet stack has no track to read");

        // A change by hand, which choosing the workflow again would replace.
        e2e.SelectStepOf(GradeOperation.Id);
        e2e.Actions.SetStepEnabled(false);
        await QuietAsync(e2e, ct);
        WorkbenchWorkflows.HandChanges(e2e.State.View.ShouldNotBeNull().Project.ShouldNotBeNull()).ShouldBe(1, "premise: the step was switched off by hand");
        var steps = await File.ReadAllTextAsync(WorkbenchProjectFile.PathIn(project), ct);

        // Asked again and refused again: it says why, and it can be asked once more.
        answer = static _ => Task.FromResult<(CometTrack?, string?)>((null, "the test still answers no track"));
        Painted(e2e).ShouldContain("The comet stack waits for the comet's track.");
        e2e.Click(e2e.RegionOfLabel("Fetch the track"));
        await QuietAsync(e2e, ct);
        Volatile.Read(ref asked).ShouldBe(2);
        e2e.State.TreeNote.ShouldBe("The comet's track was not fetched: the test still answers no track.");
        Painted(e2e).ShouldContain("The comet stack waits for the comet's track.");
        File.Exists(target).ShouldBeFalse();

        // While it is asked for, the row says what is being done and the button why it does not answer.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        answer = async request =>
        {
            await held.Task;
            return (TrackOf(request), null);
        };
        e2e.Click(e2e.RegionOfLabel("Fetch the track"));
        await e2e.PumpFramesUntilAsync(() => Painted(e2e).Contains("Asking JPL Horizons for the track of 10P…", StringComparison.Ordinal), "the row to say what is being done", ct);
        e2e.State.TreeNote.ShouldBeNull("what the last fetch said is over");
        var button = e2e.RegionOfLabel("Fetch the track");
        button.Tooltip.ShouldBe(WorkbenchActions.StepsWaitForTheChange);
        e2e.Click(button);
        held.SetResult();
        await QuietAsync(e2e, ct);

        Volatile.Read(ref asked).ShouldBe(3, "a second press while it is asked for asks for nothing");
        CometTrack.TryRead(target, out _, out var refusal).ShouldBeTrue(refusal);
        e2e.Actions.MissingTrack.ShouldBeNull();
        e2e.State.TreeNote.ShouldBeNull();
        e2e.State.FetchingTrack.ShouldBeNull();
        Painted(e2e).ShouldNotContain("The comet stack waits");
        e2e.Texts().ShouldNotContain(static each => each.Text == "Fetch the track");
        StateOf(e2e, CometStackOperation.Id).ShouldNotBe(StepState.Blocked);
        (await File.ReadAllTextAsync(WorkbenchProjectFile.PathIn(project), ct)).ShouldBe(steps, "the steps are as the person left them");
    }

    [Fact(Timeout = 120_000)]
    public async Task ATrackReadFromOutsideTheProjectIsNamedAndNotOffered()
    {
        // It is a file of the person's own: a fetch would write into a folder that is not the project's.
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("track-elsewhere-").FullName;
        var track = Path.Combine(_folders.Create("tracks-").FullName, "10P.track.json");
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("m", WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1))), WorkbenchFixtures.Picture("comet-track", track)), ct);
        await using var e2e = Start();
        await OpenAsync(e2e, folder, ct);

        e2e.Actions.MissingTrack.ShouldBe(track);
        e2e.Actions.CanFetchTrack.ShouldBeFalse();
        Painted(e2e).ShouldContain("The comet stack waits for the comet's track:");
        e2e.Texts().ShouldNotContain(static each => each.Text == "Fetch the track");
        e2e.Actions.FetchMissingTrack();
        await QuietAsync(e2e, ct);
        File.Exists(track).ShouldBeFalse();
    }
}
