using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The reader half of #2554: every reader of the shown image's steps takes the view and the selection once and indexes what it
/// checked. Each test puts a stale selection on the state as a frame could find it (past the end, -1, a frame group) and asks every
/// reader: each gives its no-step answer, none throws, and the frame paints.
/// </summary>
[Collection("Viewer")]
public sealed class WorkbenchSelectionReadTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private async Task<string> ThreeStepProjectAsync()
    {
        var folder = _folders.Create("steps-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        var project = WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master,
            WorkbenchFixtures.Edit("add", new JsonObject { ["amount"] = 1f }),
            WorkbenchFixtures.Edit("add", new JsonObject { ["amount"] = 2f }),
            WorkbenchFixtures.Edit("add", new JsonObject { ["amount"] = 3f })));
        await WorkbenchProjectFile.WriteAsync(folder, project, TestContext.Current.CancellationToken);
        return folder;
    }

    private static WorkbenchE2E Start()
    {
        var catalog = new OperationCatalog([new AddOperation("add")]);
        return WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog);
    }

    private static void EveryReaderHasNoStepAnswer(WorkbenchE2E e2e)
    {
        var actions = e2e.Actions;
        Should.NotThrow(() =>
        {
            actions.Panel().ShouldBeNull();
            actions.SelectedStepTitle.ShouldBeNull();
            actions.SettingControls().ShouldBeEmpty();
            actions.ViewOffer().ResultFile.ShouldBeNull();
            actions.ViewOffer().InputFile.ShouldBeNull();
            actions.RunToHereOffer().CanRun.ShouldBeFalse();
            actions.EmptyStateWords().ShouldBe("Select a step to see its output.");
            actions.Wanted();
            actions.Gives().ShouldBeEmpty();
            actions.RequestPlan();
            actions.SetStepEnabled(false);
            actions.RemoveSelected();
        });
        e2e.Frame();
    }

    [Theory(Timeout = 300_000)]
    [InlineData(3)]
    [InlineData(99)]
    [InlineData(-1)]
    public async Task AStaleSelectionGetsTheNoStepAnswerFromEveryReader(int selected)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ThreeStepProjectAsync();
        await using var e2e = Start();
        await e2e.OpenProjectAsync(folder, ct);
        e2e.State.View!.Image!.Steps.Length.ShouldBe(3);

        e2e.State.SelectedStep = selected;
        EveryReaderHasNoStepAnswer(e2e);
        await e2e.Tracker.DrainAsync();
    }

    [Fact(Timeout = 300_000)]
    public async Task AFrameGroupSelectedGivesNoStepTitleAndNoEmptyState()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ThreeStepProjectAsync();
        await using var e2e = Start();
        await e2e.OpenProjectAsync(folder, ct);

        e2e.State.SelectedStep = 1;
        e2e.State.SelectedFrames = "Lights";
        Should.NotThrow(() =>
        {
            e2e.Actions.SelectedStepTitle.ShouldBeNull();
            e2e.Actions.Wanted();
            e2e.Actions.RunToHereOffer();
            e2e.Actions.EmptyStateWords();
        });
        e2e.Frame();
    }

    [Fact(Timeout = 300_000)]
    public async Task AValidSelectionGivesTheTitleAndThePanelTheSameStep()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ThreeStepProjectAsync();
        await using var e2e = Start();
        await e2e.OpenProjectAsync(folder, ct);

        for (var index = 0; index < 3; index++)
        {
            e2e.State.SelectedStep = index;
            var panel = e2e.Actions.Panel();
            panel.ShouldNotBeNull();
            e2e.Actions.SelectedStepTitle.ShouldBe(panel.Step.Title);
            e2e.Actions.SettingControls().ShouldNotBeEmpty();
        }

        e2e.Frame();
    }

    [Theory(Timeout = 300_000)]
    [InlineData(true, StackOperation.Id)]
    [InlineData(false, StackOperation.Id)]
    [InlineData(true, CometStackOperation.Id)]
    [InlineData(false, CometStackOperation.Id)]
    public async Task TheStackAfterAGradeOffersNoQualityCutOrCloudChoiceOfItsOwn(bool gradeOn, string stack)
    {
        // Grade decides (#2649): the stack takes the grade's verdicts and never reads its own cut or cloud choice, so its panel does not offer them.
        // The comet stack's settings are the stack's and it takes the grade alike. A Grade step switched off passes nothing on: the stack
        // judges for itself again and offers both.
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("graded-").FullName;
        var frames = Directory.CreateDirectory(Path.Combine(_folders.Create("night-").FullName, "LIGHT")).Parent.ShouldNotBeNull().FullName;
        var track = Path.Combine(frames, "track.json");
        await File.WriteAllTextAsync(track, "{}", ct);
        var stackEdit = stack == CometStackOperation.Id ? WorkbenchFixtures.Edit(stack, null, "comet-track") : WorkbenchFixtures.Edit(stack);
        var night = WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(GradeOperation.Id) with { Enabled = gradeOn }, stackEdit);
        var project = stack == CometStackOperation.Id
            ? WorkbenchFixtures.Project(WorkbenchFixtures.Picture("comet-track", track), night)
            : WorkbenchFixtures.Project(night);
        await WorkbenchProjectFile.WriteAsync(folder, project, ct);
        var catalog = new OperationCatalog([new GradeOperation(), new StackOperation(), new CometStackOperation()]);
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog);
        await e2e.OpenProjectAsync(folder, ct);
        if (e2e.State.View?.ImageName != "night")
        {
            e2e.Actions.ChooseImage("night");
            await e2e.PumpUntilAsync(() => e2e.State.View?.ImageName == "night" && !e2e.State.IsReading, "the night's image", ct);
        }

        e2e.State.SelectedStep = 1;
        var names = e2e.Actions.SettingControls().Select(static control => control.Field.Name).ToArray();

        names.ShouldNotBeEmpty("the stack's other settings are offered");
        // Set in places of their own (the Frames list, Inspect), so never a row of JSON the panel cannot edit.
        names.ShouldNotContain("reassign");
        names.ShouldNotContain("reject");
        names.ShouldNotContain("keep");
        names.Contains("qualityRejectSigma").ShouldBe(!gradeOn);
        names.Contains("rejectCloud").ShouldBe(!gradeOn);

        e2e.State.SelectedStep = 0;
        e2e.Actions.SettingControls().Select(static control => control.Field.Name).ShouldContain("qualityRejectSigma", "the grade offers the cut it decides");
    }

    [Fact(Timeout = 60_000)]
    public async Task AStepTakenFromTheStoreShowsTheLogOfTheRunThatMadeIt()
    {
        // A run that only takes a step from the store says nothing but "kept", and the Log view was empty of what the step said when it ran.
        var ct = TestContext.Current.CancellationToken;
        var folder = await ThreeStepProjectAsync();
        var add = new AddOperation("add") { Says = "added the pedestal" };
        var catalog = new OperationCatalog([add]);
        var runner = new WorkbenchRunner(catalog);
        (await runner.RunAsync(folder, cancellationToken: ct)).Refusal.ShouldBeNull();
        var second = await runner.RunAsync(folder, cancellationToken: ct);
        second.Images.Single().Steps.ShouldAllBe(static step => step.State == StepState.Kept, "the second run makes nothing");
        add.Runs.ShouldBe(3);

        await using var e2e = WorkbenchE2E.Start(1f, runner, catalog);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.State.SelectedStep = 1;
        await e2e.PumpUntilAsync(() => e2e.Actions.Log().FromTheStore, "the step's own log", ct);

        var log = e2e.Actions.Log();
        log.Lines.ShouldContain(static line => line.Text.Contains("added the pedestal"), "the step's lines from the run that made it");
        log.Title.ShouldStartWith("Log of ");
        log.Title.ShouldNotBe(WorkbenchActions.LastRunLogTitle);
    }

    [Fact(Timeout = 120_000)]
    public async Task AStepNotYetMadeShowsTheLastRunsLog()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ThreeStepProjectAsync();
        await using var e2e = Start();
        await e2e.OpenProjectAsync(folder, ct);
        e2e.State.SelectedStep = 0;
        e2e.Frame();

        var log = e2e.Actions.Log();
        log.FromTheStore.ShouldBeFalse("nothing was made, so there is no log of the step's own");
        log.Title.ShouldBe(WorkbenchActions.LastRunLogTitle);
        log.Empty.ShouldBe(WorkbenchActions.NoRunYetLog, "no run is going, so the view never says one has said nothing yet");
    }

    [Fact(Timeout = 60_000)]
    public async Task AKeptStepWhoseRunKeptNoLogSaysSoInsteadOfARunThatHasSaidNothingYet()
    {
        // A step made before logs were kept showed "The run has said nothing yet." with no run going (#2659, the 10p_slice Grade step).
        var ct = TestContext.Current.CancellationToken;
        var folder = await ThreeStepProjectAsync();
        var catalog = new OperationCatalog([new AddOperation("add")]);
        var runner = new WorkbenchRunner(catalog);
        (await runner.RunAsync(folder, cancellationToken: ct)).Refusal.ShouldBeNull();
        var key = (await runner.StatusAsync(folder, cancellationToken: ct)).Images.Single().Steps[1].Key;
        File.Delete(StepStore.LogPathIn(Path.Combine(folder, StepStore.FolderName), key));

        await using var e2e = WorkbenchE2E.Start(1f, runner, catalog);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.State.SelectedStep = 1;
        await e2e.PumpUntilAsync(() => e2e.Actions.Log().Empty.Contains("kept no log"), "the step's missing log said", ct);

        var log = e2e.Actions.Log();
        log.Lines.ShouldBeEmpty();
        log.Empty.ShouldStartWith(WorkbenchActions.NoRunYetLog);
        log.Empty.ShouldNotContain("has said nothing yet");
    }

    [Fact]
    public void AStepsKeptLogStopsAtTheJobLogsBoundAndCountsWhatItLetGo()
    {
        var log = new WorkbenchRunner.StepLog();
        for (var i = 0; i < WorkbenchRunner.StepLog.MostLines + 25; i++)
        {
            log.Add(StepLogLevel.Normal, $"line {i}");
        }

        log.Lines.Count().ShouldBe(WorkbenchRunner.StepLog.MostLines);
        log.Dropped.ShouldBe(25);
        log.Lines.First().Text.ShouldBe("line 25", "the newest are kept");
        WorkbenchRunner.StepLog.MostLines.ShouldBe(WorkbenchJobs.MostLines, "the same bound as the job log's");
    }
}
