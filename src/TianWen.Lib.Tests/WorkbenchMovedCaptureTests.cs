using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A project made for a capture folder lies inside it, so the frames it stacks are the ones it lies beside, wherever the folder is moved,
/// renamed or copied to. Until 2026-12-22 project.json held the folder's full path: a moved night was refused as missing, and a copy went on
/// stacking the original's frames.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchMovedCaptureTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private string NewCapture(string prefix) => Path.Combine(_folders.Create(prefix).FullName, "night");

    private static void WriteLights(string capture, int count)
    {
        for (var i = 0; i < count; i++)
        {
            WorkbenchSettingsEditTests.WriteFrame(capture, $"light_{i}.fits", FrameType.Light, 60, "M31");
        }
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (var folder in Directory.EnumerateDirectories(from))
        {
            Copy(folder, Path.Combine(to, Path.GetFileName(folder)));
        }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProjectStacksTheCaptureItLiesInAfterTheFolderMovedOrWasCopied(bool copied)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = NewCapture("before-");
        WriteLights(capture, 5);
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        var now = NewCapture("after-");
        if (copied)
        {
            Copy(capture, now);
        }
        else
        {
            Directory.Move(capture, now);
        }

        var workdir = WorkbenchProjects.WorkdirOf(now);
        var (project, unreadable) = await WorkbenchProjectFile.ReadAsync(workdir, ct);

        unreadable.ShouldBeNull();
        ProjectStackEdits.Of(project.ShouldNotBeNull(), workdir).ShouldNotBeNull().Frames
            .ShouldBe(now, copied ? "the copy stacks its own frames, not those of the folder it was copied from" : "the project names the folder's new place");
    }

    [Fact(Timeout = 120_000)]
    public async Task ACaptureFolderThatWasMovedKeepsItsStepsAndTheKindsSetByHand()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = NewCapture("before-");
        WriteLights(capture, 6);
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        (await WorkbenchProjects.ReassignAsync(capture, "light_5.fits", FrameType.Dark, ct)).Refusal.ShouldBeNull();
        var runner = new WorkbenchRunner(WorkbenchFixtures.CaptureCatalog());
        var before = (await runner.StatusAsync(WorkbenchProjects.WorkdirOf(capture), cancellationToken: ct)).Images.Single();
        before.Refusal.ShouldBeNull();
        before.Steps.ShouldAllBe(static step => step.Key.Length > 0);
        var moved = NewCapture("after-");
        Directory.Move(capture, moved);

        var after = (await runner.StatusAsync(WorkbenchProjects.WorkdirOf(moved), cancellationToken: ct)).Images.Single();

        after.Refusal.ShouldBeNull();
        (await WorkbenchProjects.ReassignmentsAsync(moved, ct)).Select(static each => each.Format()).ShouldBe(["light_5.fits=dark"], "the kinds set by hand moved with the folder");
        after.Steps.Select(static step => step.Key).ShouldBe(before.Steps.Select(static step => step.Key), "the same frames at the same places in the folder are the same steps");
    }

    [Fact(Timeout = 120_000)]
    public async Task AProjectWrittenWithItsCapturesFullPathIsReadAsTheCaptureItLiesIn()
    {
        // The projects written before: they hold the full path the folder had then.
        var ct = TestContext.Current.CancellationToken;
        var capture = NewCapture("old-");
        WriteLights(capture, 4);
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        var workdir = WorkbenchProjects.WorkdirOf(capture);
        var file = WorkbenchProjectFile.PathIn(workdir);
        var written = JsonNode.Parse(await File.ReadAllTextAsync(file, ct)).ShouldNotBeNull();
        var image = written["images"].ShouldNotBeNull()[0].ShouldNotBeNull();
        image["path"].ShouldNotBeNull().GetValue<string>().ShouldBe("..", "premise: a new project names its capture from where it lies");
        image["path"] = capture;
        await File.WriteAllTextAsync(file, written.ToJsonString(), ct);
        var moved = NewCapture("moved-");
        Directory.Move(capture, moved);

        var (project, unreadable) = await WorkbenchProjectFile.ReadAsync(WorkbenchProjects.WorkdirOf(moved), ct);

        unreadable.ShouldBeNull();
        ProjectStackEdits.Of(project.ShouldNotBeNull(), WorkbenchProjects.WorkdirOf(moved)).ShouldNotBeNull().Frames.ShouldBe(moved);
    }
}
