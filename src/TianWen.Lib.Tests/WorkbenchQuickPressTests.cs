using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using TianWen.Lib.IO;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What a second quick press does in the workbench's window, and a choice made while an earlier press is still being answered
/// (docs/architecture/workbench-app.md): a press acts on the steps the person sees, or does nothing and the control says why; what they
/// choose meanwhile stays chosen; and nothing that ends late brings back a project they left. What is under way is held by the test (the
/// project file's lock for a change, a step the runner asks for a read), so no timing decides the order.
/// </summary>
[Collection("Viewer")]
public sealed class WorkbenchQuickPressTests : IDisposable
{
    private readonly TempFolders _folders = new();
    private readonly AddOperation _add = new("add");

    public void Dispose() => _folders.Dispose();

    private OperationCatalog Catalog() => new([_add]);

    // Settled: a test that looks at the tails waiting for the frame has only its own in the queue (WorkbenchE2E.StartSettledAsync).
    private Task<WorkbenchE2E> StartAsync(CancellationToken ct)
    {
        var catalog = Catalog();
        return WorkbenchE2E.StartSettledAsync(1f, new WorkbenchRunner(catalog), catalog, ct);
    }

    // A project of pictures, each with one "add" step for every amount named, in that order.
    private async Task<string> PicturesAsync(CancellationToken ct, params (string Name, float[] Amounts)[] pictures)
    {
        var folder = _folders.Create("pictures-").FullName;
        var project = WorkbenchFixtures.Project([.. pictures.Select((picture, index) => WorkbenchFixtures.Picture(picture.Name,
            WorkbenchFixtures.WriteMaster(folder, "master-" + picture.Name, WorkbenchFixtures.Master(seed: index + 1)),
            [.. picture.Amounts.Select(static amount => WorkbenchFixtures.Edit("add", new JsonObject { ["amount"] = amount }))]))]);
        await WorkbenchProjectFile.WriteAsync(folder, project, ct);
        return folder;
    }

    // The steps of an image as the project file has them now, each named by its amount.
    private static async Task<float[]> AmountsAsync(string folder, string image, CancellationToken ct)
    {
        var project = (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project.ShouldNotBeNull();
        return [.. project.Images.Single(each => each.Name == image).Edits.Select(static edit => edit.Settings.ShouldNotBeNull()["amount"].ShouldNotBeNull().GetValue<float>())];
    }

    // The amount of the step that is selected on the screen.
    private static float SelectedAmount(WorkbenchE2E e2e)
        => e2e.State.View.ShouldNotBeNull().ProjectImage.ShouldNotBeNull().Edits[e2e.State.SelectedStep].Settings.ShouldNotBeNull()["amount"].ShouldNotBeNull().GetValue<float>();

    // A press and a release with no frame after them: the next one meets the window as it was painted before this one.
    private static void Press(WorkbenchE2E e2e, ClickableRegion region)
    {
        var (x, y) = (region.X + (region.Width / 2f), region.Y + (region.Height / 2f));
        e2e.Host.HandlePointer(new InputEvent.MouseDown(x, y, MouseButton.Left));
        e2e.Host.HandlePointer(new InputEvent.MouseUp(x, y, MouseButton.Left));
    }

    private static ClickableRegion RegionOf(WorkbenchE2E e2e, string action)
        => e2e.Regions().Single(region => region.Result is HitResult.ButtonHit hit && hit.Action == action);

    private static ClickableRegion Play(WorkbenchE2E e2e, string image, int index) => RegionOf(e2e, $"{WorkbenchScreen<RgbaImage>.PlayHitPrefix}{image}:{index}");

    // Frames until nothing is under way: no change being written, no read, no run.
    private static Task SettleAsync(WorkbenchE2E e2e, CancellationToken ct)
        => e2e.PumpUntilAsync(() => e2e.State is { IsReading: false, ChangesUnderWay: 0 } && !e2e.Actions.Jobs.IsRunning, "nothing to be under way", ct);

    /// <summary>
    /// Holds the lock of a project's file, as another program that writes it would: a change the window makes stands at it until it is
    /// let go.
    /// </summary>
    private sealed class HeldProjectFile : IAsyncDisposable
    {
        private readonly TaskCompletionSource _letGo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _held = Task.CompletedTask;

        public static async Task<HeldProjectFile> HoldAsync(string folder, CancellationToken ct)
        {
            var file = new HeldProjectFile();
            var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // On the pool: the callback waits where it is called.
            file._held = Task.Run(() => SharedFile.UpdateJsonIfAsync(
                WorkbenchProjectFile.PathIn(folder),
                WorkbenchJsonContext.Default.WorkbenchProject,
                _ =>
                {
                    holding.SetResult();
                    file._letGo.Task.Wait(ct);
                    return null;
                },
                cancellationToken: ct), ct);
            await holding.Task.WaitAsync(ct);
            return file;
        }

        public async ValueTask DisposeAsync()
        {
            _letGo.TrySetResult();
            await _held;
        }
    }

    // From now the runner's answers about the steps wait until the source is completed.
    private TaskCompletionSource HoldAnswers(CancellationToken ct)
    {
        var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _add.WhenAsked = () => letGo.Task.Wait(ct);
        return letGo;
    }

    [Fact(Timeout = 120_000)]
    public async Task EveryControlARunHoldsSaysOnHoverWhatItWaitsFor()
    {
        // A dimmed control that has a hover text of its own said what it does, never why it does not answer.
        var ct = TestContext.Current.CancellationToken;
        var gate = new GateOperation();
        var catalog = new OperationCatalog([new RotateOperation(), gate]);
        var folder = _folders.Create("held-").FullName;
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m",
            WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1)),
            WorkbenchFixtures.Edit(RotateOperation.Id, new JsonObject { ["angle"] = 90 }), WorkbenchFixtures.Edit("gate"))), ct);
        await using var e2e = await WorkbenchE2E.StartSettledAsync(1f, new WorkbenchRunner(catalog), catalog, ct);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.Actions.SelectStep(0);
        await SettleAsync(e2e, ct);
        string Hover(string label) => e2e.RegionOfLabel(label).Tooltip.ShouldNotBeNull(label);
        // The field of the angle, where it stands before the run. A field has no hover text of its own: it is its row's, the topmost there that has one.
        var angle = e2e.Regions().Single(static region => region.Result is HitResult.TextInputHit);
        var (angleX, angleY) = (angle.X + (angle.Width / 2f), angle.Y + (angle.Height / 2f));
        string? HoverOnAngle() => e2e.Regions().Last(region => region.Tooltip is not null && angleX >= region.X && angleX < region.X + region.Width
            && angleY >= region.Y && angleY < region.Y + region.Height).Tooltip;
        HoverOnAngle().ShouldNotBeNull().ShouldContain("press Enter to save");
        var field = angle.Result.ShouldBeOfType<HitResult.TextInputHit>().Input;
        bool TakesTheKeyboard()
        {
            e2e.Click(angle);
            return field.IsActive;
        }
        TakesTheKeyboard().ShouldBeTrue("a press on the field is how a number is typed");
        Hover("■ Stop").ShouldBe("No run is going");
        Hover("+ Step ›").ShouldNotBe(WorkbenchActions.StepsWaitForTheRun);

        // The step at its gate has no field: the run goes to it, and the step with the angle is looked at meanwhile.
        e2e.Actions.SelectStep(1);
        await SettleAsync(e2e, ct);
        e2e.ClickRun();
        await e2e.PumpFramesUntilAsync(() => gate.Started.Task.IsCompleted, "the step at its gate", ct);
        e2e.Actions.SelectStep(0);
        e2e.Frame();

        Hover("■ Stop").ShouldStartWith("End the run");
        Hover("+ Step ›").ShouldBe(WorkbenchActions.StepsWaitForTheRun);
        Hover("Remove").ShouldBe(WorkbenchActions.StepsWaitForTheRun);
        HoverOnAngle().ShouldBe(WorkbenchActions.StepsWaitForTheRun, "a number of the step");
        TakesTheKeyboard().ShouldBeFalse("what is typed into it could not be saved");
        RegionOf(e2e, WorkbenchScreen<RgbaImage>.StepSwitchHit).Tooltip.ShouldBe(WorkbenchActions.StepsWaitForTheRun, "the step's own switch");

        gate.Release.SetResult();
        await SettleAsync(e2e, ct);
        e2e.Actions.SelectStep(0);
        await SettleAsync(e2e, ct);
        e2e.Frame();
        Hover("■ Stop").ShouldBe("No run is going");
        Hover("Remove").ShouldNotBe(WorkbenchActions.StepsWaitForTheRun);
        HoverOnAngle().ShouldNotBeNull().ShouldContain("press Enter to save");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondPressOnRemoveTakesNoSecondStep(bool firstIsWritten)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await PicturesAsync(ct, ("m", [1f, 2f, 3f, 4f]));
        await using var e2e = await StartAsync(ct);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.Actions.SelectStep(1);
        e2e.Frame();

        var remove = e2e.RegionOfLabel("Remove");
        Press(e2e, remove);
        if (firstIsWritten)
        {
            // The step is gone from the file, and no frame has asked for the steps as they are now.
            await e2e.Tracker.DrainAsync();
            (await AmountsAsync(folder, "m", ct)).ShouldBe([1f, 3f, 4f], "premise: the first press is written");
        }

        Press(e2e, remove);
        await SettleAsync(e2e, ct);

        (await AmountsAsync(folder, "m", ct)).ShouldBe([1f, 3f, 4f], "only the step that was selected is removed");
        e2e.State.View.ShouldNotBeNull().Image.ShouldNotBeNull().Steps.Length.ShouldBe(3);
        SelectedAmount(e2e).ShouldBe(1f, "the step before it is selected");
        e2e.State.TreeRefusal.ShouldBeNull();
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhileAStepIsBeingRemovedNothingRunsOrMovesAndEveryControlSaysWhy(bool written)
    {
        // A step's number is only certain once the answer to the change is on show: a ▶ pressed in between ran two steps for one.
        var ct = TestContext.Current.CancellationToken;
        var folder = await PicturesAsync(ct, ("m", [1f, 2f, 3f]));
        await using var e2e = await StartAsync(ct);
        await e2e.OpenProjectAsync(folder, ct);
        await e2e.PumpUntilAsync(() => e2e.Actions.RunToHereOffer().CanRun, "a run to be offered", ct);

        // Held where the change is being written, or where it is and the steps are being read again.
        var file = written ? null : await HeldProjectFile.HoldAsync(folder, ct);
        var answers = written ? HoldAnswers(ct) : null;
        e2e.Click(e2e.RegionOfLabel("Remove"));
        if (written)
        {
            await e2e.PumpFramesUntilAsync(() => e2e.State is { IsReading: true, ChangesUnderWay: 0 }, "the steps to be read again", ct);
        }

        var (run, steps) = written ? (WorkbenchActions.RunWaitsForTheRead, WorkbenchActions.StepsWaitForTheRead)
            : (WorkbenchActions.RunWaitsForTheChange, WorkbenchActions.StepsWaitForTheChange);
        foreach (var label in new[] { "+ Step ›", "Remove" })
        {
            var control = e2e.RegionOfLabel(label);
            control.Cursor.ShouldBe(CursorKind.NotAllowed, label);
            control.Tooltip.ShouldBe(steps, label);
        }

        // The tree still shows 1, 2, 3; the second row's step is the file's first by now, or is about to be.
        var play = Play(e2e, "m", 1);
        play.Cursor.ShouldBe(CursorKind.NotAllowed);
        play.Tooltip.ShouldBe(run);
        var offer = e2e.Actions.RunToHereOffer();
        (offer.CanRun, offer.Label).ShouldBe((false, run), "the toolbar's button says the same");
        Press(e2e, play);
        Press(e2e, e2e.RegionOfLabel("Remove"));
        e2e.Actions.RunToRow("m", 1);
        e2e.Actions.RunToHere();
        e2e.Actions.RemoveSelected();
        e2e.Actions.AddStepAfterSelected("add");
        e2e.Actions.Jobs.IsRunning.ShouldBeFalse();

        answers?.SetResult();
        if (file is not null)
        {
            await file.DisposeAsync();
        }

        await SettleAsync(e2e, ct);
        _add.Runs.ShouldBe(0, "nothing pressed meanwhile ran");
        (await AmountsAsync(folder, "m", ct)).ShouldBe([2f, 3f], "nor changed a step");

        // The row pressed now is the row that runs.
        e2e.Click(Play(e2e, "m", 0));
        await SettleAsync(e2e, ct);
        _add.Runs.ShouldBe(1);
    }

    [Fact(Timeout = 120_000)]
    public async Task AnImageOnlyLookedAtAfterAPlayOnAnotherIsNotRun()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await PicturesAsync(ct, ("a", [1f]), ("b", [2f]), ("c", [3f]));
        await using var e2e = await StartAsync(ct);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.State.View.ShouldNotBeNull().ImageName.ShouldBe("a", "premise");

        // The ▶ of b opens b and runs it once it is on show; the click on c comes before that.
        e2e.Actions.RunToRow("b", 0);
        e2e.Actions.SelectTreeRow("c", 0);
        await SettleAsync(e2e, ct);
        e2e.State.View.ShouldNotBeNull().ImageName.ShouldBe("c");
        _add.Runs.ShouldBe(0, "c was only looked at, and b is not on show");

        // With no other choice after it the ▶ of b does what it says.
        e2e.Actions.RunToRow("b", 0);
        await SettleAsync(e2e, ct);
        var view = e2e.State.View.ShouldNotBeNull();
        view.ImageName.ShouldBe("b");
        _add.Runs.ShouldBe(1);
        view.Image.ShouldNotBeNull().Steps[0].State.ShouldBe(StepState.Kept);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStepOrImageChosenWhileAnotherImageIsReadIsTheOneThatComes(bool byTheImageBox)
    {
        // The image on show is a choice too while another is on its way: it once was taken for no choice at all, and the other came.
        var ct = TestContext.Current.CancellationToken;
        var folder = await PicturesAsync(ct, ("a", [1f, 2f]), ("b", [3f]));
        await using var e2e = await StartAsync(ct);
        await e2e.OpenProjectAsync(folder, ct);
        var answers = HoldAnswers(ct);

        e2e.Actions.SelectTreeRow("b", 0);
        e2e.Frame();
        if (byTheImageBox)
        {
            e2e.Actions.ChooseImage("a");
        }
        else
        {
            e2e.Actions.SelectTreeRow("a", 1);
        }

        answers.SetResult();
        await SettleAsync(e2e, ct);
        e2e.State.View.ShouldNotBeNull().ImageName.ShouldBe("a");
        SelectedAmount(e2e).ShouldBe(byTheImageBox ? 1f : 2f);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStepChosenWhileARemovalIsReadBackStaysChosen(bool reading)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await PicturesAsync(ct, ("m", [1f, 2f, 3f, 4f]));
        await using var e2e = await StartAsync(ct);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.Actions.SelectStep(1);
        var answers = HoldAnswers(ct);
        e2e.Actions.RemoveSelected();
        if (reading)
        {
            await e2e.PumpFramesUntilAsync(() => e2e.State.IsReading, "the steps to be read again", ct);
        }

        // The tree still shows 1, 2, 3, 4: this is the step that adds 4, which is the third of the file by the time the answer is in.
        e2e.Actions.SelectTreeRow("m", 3);
        answers.SetResult();
        await SettleAsync(e2e, ct);

        (await AmountsAsync(folder, "m", ct)).ShouldBe([1f, 3f, 4f]);
        SelectedAmount(e2e).ShouldBe(4f, "the step the person clicked, by the number it has now");
    }

    [Fact(Timeout = 120_000)]
    public async Task AStepChosenWhileAnotherIsAddedOrSetStaysChosen()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await PicturesAsync(ct, ("m", [1f, 2f, 3f]));
        await using var e2e = await StartAsync(ct);
        await e2e.OpenProjectAsync(folder, ct);
        SelectedAmount(e2e).ShouldBe(1f, "premise: a project opens on its first step");

        // A setting of the first step, then a click on the second before the answer: the read-back once took the selection back.
        e2e.Actions.SetSetting("amount", "10");
        e2e.Actions.SelectTreeRow("m", 1);
        await SettleAsync(e2e, ct);
        e2e.State.SettingRefusal.ShouldBeNull();
        (await AmountsAsync(folder, "m", ct)).ShouldBe([10f, 2f, 3f]);
        SelectedAmount(e2e).ShouldBe(2f);

        // A step added after the second, then a click on the third, which is the fourth by then.
        e2e.Actions.AddStepAfterSelected("add");
        e2e.Actions.SelectTreeRow("m", 2);
        await SettleAsync(e2e, ct);
        e2e.State.TreeRefusal.ShouldBeNull();
        e2e.State.View.ShouldNotBeNull().Image.ShouldNotBeNull().Steps.Length.ShouldBe(4);
        SelectedAmount(e2e).ShouldBe(3f);

        // With no click after it the new step is the one selected.
        e2e.Actions.AddStepAfterSelected("add");
        await SettleAsync(e2e, ct);
        e2e.State.SelectedStep.ShouldBe(4, "after the step that adds 3");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeWrittenAfterItsProjectWasLeftBringsNothingBack(bool forAnother)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await PicturesAsync(ct, ("m", [1f, 2f]));
        var other = await PicturesAsync(ct, ("n", [5f]));
        await using var e2e = await StartAsync(ct);
        await e2e.OpenProjectAsync(folder, ct);

        await using (await HeldProjectFile.HoldAsync(folder, ct))
        {
            e2e.Actions.RemoveSelected();
            e2e.State.ChangesUnderWay.ShouldBe(1);
            if (forAnother)
            {
                e2e.Actions.OpenProject(other).ShouldBeTrue();
                await e2e.PumpFramesUntilAsync(() => e2e.State is { IsReading: false, View.ImageName: "n" }, "the other project", ct);
            }
            else
            {
                e2e.Actions.CloseProject().ShouldBeTrue();
            }
        }

        await SettleAsync(e2e, ct);
        e2e.Frame();
        e2e.Frame();

        (await AmountsAsync(folder, "m", ct)).ShouldBe([2f], "the press was made and is written");
        e2e.State.TreeRefusal.ShouldBeNull();
        if (forAnother)
        {
            e2e.State.View.ShouldNotBeNull().Folder.ShouldBe(Path.GetFullPath(other));
            e2e.Actions.RunWaits.ShouldBeNull("nothing of the project that was left holds the other's steps");
        }
        else
        {
            e2e.State.View.ShouldBeNull();
            e2e.Actions.OnHome.ShouldBeTrue();
        }
    }

    [Theory(Timeout = 120_000)]
    [InlineData("while its steps are read again")]
    [InlineData("when they are read and not on show yet")]
    [InlineData("while another project is opened")]
    public async Task AProjectClosedDuringAReadStaysClosed(string when)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await PicturesAsync(ct, ("m", [1f, 2f]));
        var other = await PicturesAsync(ct, ("n", [5f]));
        await using var e2e = await StartAsync(ct);
        await e2e.OpenProjectAsync(folder, ct);
        var answered = when.StartsWith("when", StringComparison.Ordinal);
        var answers = answered ? null : HoldAnswers(ct);

        e2e.Actions.OpenProject(when.Contains("another", StringComparison.Ordinal) ? other : folder).ShouldBeTrue();
        e2e.State.IsReading.ShouldBeTrue();
        if (answered)
        {
            while (e2e.Tracker.PendingDescriptions.Any(static each => each.StartsWith("Read the workbench project", StringComparison.Ordinal)))
            {
                await Task.Delay(10, ct);
            }
        }
        else
        {
            e2e.Frame();
        }

        e2e.Actions.CloseProject().ShouldBeTrue();
        answers?.SetResult();
        await SettleAsync(e2e, ct);
        e2e.Frame();

        e2e.State.View.ShouldBeNull("the answer that was on its way opens nothing");
        e2e.State.Opening.ShouldBeNull();
        e2e.Actions.OnHome.ShouldBeTrue();
    }

    [Fact(Timeout = 120_000)]
    public async Task APressOnTheStepsOfAProjectBeingOpenedOpensNoOther()
    {
        // The steps its file holds are listed at once, over the project that was on show: a press on one opened that project again.
        var ct = TestContext.Current.CancellationToken;
        var folder = await PicturesAsync(ct, ("m", [1f, 2f]), ("second", [3f]));
        var other = await PicturesAsync(ct, ("m", [5f, 6f]));
        await using var e2e = await StartAsync(ct);
        await e2e.OpenProjectAsync(folder, ct);
        var answers = HoldAnswers(ct);
        e2e.Actions.OpenProject(other).ShouldBeTrue();
        await e2e.PumpFramesUntilAsync(() => e2e.Actions.Opening?.Project is not null, "the steps of its file", ct);

        // Both projects have an image of this name.
        var row = e2e.Regions().First(static region => region.Result is HitResult.ButtonHit { Action: "TreeStep:m:1" or "Step:1" });
        row.Cursor.ShouldBe(CursorKind.NotAllowed);
        row.Tooltip.ShouldNotBeNull().ShouldContain(WorkbenchActions.RowWaitsForTheOpening);
        Press(e2e, row);
        e2e.Actions.ChooseImage("second");
        e2e.Actions.StepsWait.ShouldBe(WorkbenchActions.StepsWaitForTheOpening);
        e2e.Actions.AddStepAfterSelected("add");
        e2e.Actions.RunWaits.ShouldNotBeNull().ShouldStartWith("Cannot run yet: Opening ");

        answers.SetResult();
        await SettleAsync(e2e, ct);
        var view = e2e.State.View.ShouldNotBeNull();
        view.Folder.ShouldBe(Path.GetFullPath(other), "the project that was chosen last");
        view.ImageName.ShouldBe("m");
        (await AmountsAsync(folder, "m", ct)).ShouldBe([1f, 2f], "and nothing was added to the one before it");
        (await AmountsAsync(other, "m", ct)).ShouldBe([5f, 6f]);
    }

    [Fact(Timeout = 120_000)]
    public async Task AChangeMadeByHandWhileARenewalReadsTheCaptureIsKept()
    {
        // The headers of a large capture take a while: the steps the person changed meanwhile were written over by the workflow's.
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("capture-").FullName, "night-1");
        Directory.CreateDirectory(capture);
        File.WriteAllBytes(Path.Combine(capture, "frame.fits"), new byte[2880]);
        // An earlier Quick look: Crop straight after Stack, which is refused now, and nobody has changed the steps.
        ImmutableArray<ProjectImage> outgrown =
            [new ProjectImage { Name = "old", Path = capture, Edits = [WorkbenchFixtures.Edit(StackOperation.Id), WorkbenchFixtures.Edit(CropOperation.Id)] }];
        var workdir = WorkbenchProjects.WorkdirOf(capture);
        Directory.CreateDirectory(workdir);
        await WorkbenchProjectFile.WriteAsync(workdir, new WorkbenchProject
        {
            Images = outgrown, Workflow = BuiltInWorkflows.QuickLook, WorkflowOrigin = WorkbenchWorkflows.SignatureOf(outgrown),
        }, ct);
        var catalog = new OperationCatalog([new CalibrateOperation(), new GradeOperation(), new StackOperation(), new CropOperation(), new StretchOperation()]);
        await using var e2e = await WorkbenchE2E.StartSettledAsync(1f, new WorkbenchRunner(catalog), catalog, ct);

        // The answer that says a step is refused starts the reading of the capture's headers, and no frame comes after the one that took it.
        e2e.Actions.OpenProject(workdir).ShouldBeTrue();
        await e2e.PumpFramesUntilFirstAsync(() => e2e.State is { IsReading: false, View: not null }, "the project's status", ct);
        e2e.Actions.SelectStep(1);
        e2e.Actions.RemoveSelected();
        e2e.State.ChangesUnderWay.ShouldBe(1, "premise: the removal was taken");

        await SettleAsync(e2e, ct);
        e2e.Frame();
        await SettleAsync(e2e, ct);
        var project = (await WorkbenchProjectFile.ReadAsync(workdir, ct)).Project.ShouldNotBeNull();
        project.Images.Single().Name.ShouldBe("old", "the workflow's own steps were not written");
        project.Images.Single().Edits.Select(static edit => edit.Operation).ShouldBe([StackOperation.Id], "the person's change stands");
        e2e.State.TreeNote.ShouldBeNull();
    }
}
