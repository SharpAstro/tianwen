using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Reject and restore a light by hand (#1644): each is a setting of the stack step (so its key changes and the capture folder is never written),
/// the stack leaves a hand-rejected light out with a fate of its own, and a light the gate dropped that is restored is stacked.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchRejectRestoreTests(ITestOutputHelper output) : IDisposable
{
    private const int FrameSize = 512;
    private const int FrameCount = 10;
    private const int Outlier = 7;
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static OperationCatalog Catalog() => new([new StackOperation(), new GradeOperation()]);

    private async Task<(string Capture, string Workdir)> ProjectAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("capture-").FullName, "night");
        WorkbenchSettingsEditTests.WriteFrame(capture, "light_0001.fits", FrameType.Light, 60);
        WorkbenchSettingsEditTests.WriteFrame(capture, "light_0002.fits", FrameType.Light, 60);
        WorkbenchSettingsEditTests.WriteFrame(capture, "light_0003.fits", FrameType.Light, 60);
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        return (capture, WorkbenchProjects.WorkdirOf(capture));
    }

    private static async Task<string> StepKeyAsync(string workdir, CancellationToken ct)
        => (await new WorkbenchRunner(Catalog()).StatusAsync(workdir, image: null, ct)).Images.Single().Steps.Single(static step => step.Operation == StackOperation.Id).Key;

    // The project with its stack step's settings changed and every other step (the Grade before it, #2649) left as it was.
    private static (string? Refusal, WorkbenchProject? Changed) WithStackSettings(WorkbenchProject current,
        params (string Setting, System.Text.Json.Nodes.JsonNode? Value)[] values)
    {
        var image = current.Images.Single();
        var stack = image.Edits.Single(static each => each.Operation == StackOperation.Id);
        var (refusal, withSettings) = WorkbenchWorkflows.WithSettings(Catalog(), stack, values);
        return withSettings is null
            ? (refusal, null)
            : (null, current with { Images = [image with { Edits = [.. image.Edits.Select(each => each == stack ? withSettings : each)] }] });
    }

    private static async Task<StackSettings> SettingsAsync(string workdir, CancellationToken ct)
    {
        var (project, _) = await WorkbenchProjectFile.ReadAsync(workdir, ct);
        var edit = project.ShouldNotBeNull().Images.Single().Edits.Single(static each => each.Operation == StackOperation.Id);
        return edit.Settings is null ? new StackSettings() : System.Text.Json.JsonSerializer.Deserialize(edit.Settings.ToJsonString(), OperationSettingsJsonContext.Default.StackSettings)!;
    }

    [Fact(Timeout = 120_000)]
    public async Task ARejectAndARestoreChangeTheStepKeyAndRestoreRoundTrips()
    {
        var ct = TestContext.Current.CancellationToken;
        var (capture, workdir) = await ProjectAsync();
        var original = await StepKeyAsync(workdir, ct);
        var framesBefore = Directory.EnumerateFiles(capture, "*", SearchOption.AllDirectories).Where(static path => !path.Contains("workdir", StringComparison.Ordinal))
            .Select(static path => (path, File.GetLastWriteTimeUtc(path))).ToArray();

        var rejected = await LightHandEdits.RejectAsync(workdir, Catalog(), "light_0002.fits", ct);

        rejected.Refusal.ShouldBeNull();
        rejected.Rejected.ShouldBe(["light_0002.fits"]);
        var afterReject = await StepKeyAsync(workdir, ct);
        afterReject.ShouldNotBe(original, "a hand reject is part of the step's key, so the stack runs again");
        (await SettingsAsync(workdir, ct)).Reject.ShouldBe(["light_0002.fits"]);

        var restored = await LightHandEdits.RestoreAsync(workdir, Catalog(), "light_0002.fits", ct);

        restored.Refusal.ShouldBeNull();
        (restored.Rejected, restored.Kept).ShouldBe((System.Collections.Immutable.ImmutableArray<string>.Empty, System.Collections.Immutable.ImmutableArray<string>.Empty));
        (await StepKeyAsync(workdir, ct)).ShouldBe(original, "taking a hand reject back leaves the step exactly as it was");
        var settings = await SettingsAsync(workdir, ct);
        (settings.Reject.IsDefaultOrEmpty, settings.Keep.IsDefaultOrEmpty).ShouldBe((true, true));

        // The capture folder was only read.
        Directory.EnumerateFiles(capture, "*", SearchOption.AllDirectories).Where(static path => !path.Contains("workdir", StringComparison.Ordinal))
            .Select(static path => (path, File.GetLastWriteTimeUtc(path))).ToArray().ShouldBe(framesBefore);
    }

    [Fact(Timeout = 120_000)]
    public async Task ARestoreOfALightThatWasNotRejectedKeepsItPastTheGateAndARejectTakesItOffTheKeepList()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        var original = await StepKeyAsync(workdir, ct);

        var restored = await LightHandEdits.RestoreAsync(workdir, Catalog(), "light_0003.fits", ct);

        restored.Kept.ShouldBe(["light_0003.fits"]);
        (await StepKeyAsync(workdir, ct)).ShouldNotBe(original, "a keep is part of the step's key");
        var rejected = await LightHandEdits.RejectAsync(workdir, Catalog(), "light_0003.fits", ct);

        rejected.Refusal.ShouldBeNull();
        rejected.Rejected.ToArray().ShouldBe(["light_0003.fits"], "the person's last word stands");
        rejected.Kept.IsEmpty.ShouldBeTrue();
    }

    // A press on several lights is one write of the project, and it reaches every stack edit of the capture, on or off, so the words stay in
    // step if the edit that is off is switched on later. A file refused anywhere in the press writes nothing at all.
    [Fact(Timeout = 120_000)]
    public async Task APressOnSeveralLightsWritesBothListsOfEveryStackEditOfTheCaptureOnceAndARefusalOnTheSecondFileWritesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        // A second image of the same capture whose stack edit is switched off.
        var (made, _) = await WorkbenchProjectFile.ReadAsync(workdir, ct);
        var first = made.ShouldNotBeNull().Images.ShouldHaveSingleItem();
        var stack = first.Edits.Single(static edit => edit.Operation == StackOperation.Id);
        var off = first with { Name = first.Name + " (off)", Edits = [stack with { Enabled = false, Settings = stack.Settings?.DeepClone().AsObject() }] };
        await WorkbenchProjectFile.WriteAsync(workdir, made with { Images = [first, off] }, ct);

        async Task<(ImmutableArray<string> Rejected, ImmutableArray<string> Kept)[]> ListsAsync()
        {
            var (project, _) = await WorkbenchProjectFile.ReadAsync(workdir, ct);
            return [.. project.ShouldNotBeNull().Images.SelectMany(static image => image.Edits).Where(static edit => edit.Operation == StackOperation.Id)
                .Select(static edit => (LightHandEdits.ListOf(edit, "reject"), LightHandEdits.ListOf(edit, "keep")))];
        }

        static void BothAre((ImmutableArray<string> Rejected, ImmutableArray<string> Kept)[] lists, string[] rejected, string[] kept, string when)
        {
            lists.Length.ShouldBe(2, "the switched-on stack edit and the one switched off");
            foreach (var (nowRejected, nowKept) in lists)
            {
                nowRejected.ToArray().ShouldBe(rejected, $"{when}: the reject list of each stack edit");
                nowKept.ToArray().ShouldBe(kept, $"{when}: the keep list of each stack edit");
            }
        }

        var rejected = await LightHandEdits.RejectAsync(workdir, Catalog(), ["light_0003.fits", "light_0001.fits"], ct);
        rejected.Refusal.ShouldBeNull();
        rejected.Rejected.ToArray().ShouldBe(["light_0001.fits", "light_0003.fits"]);
        BothAre(await ListsAsync(), ["light_0001.fits", "light_0003.fits"], [], "after rejecting two");

        // Restore takes the hand reject of one back and keeps the other past the gate, in the same press.
        var restored = await LightHandEdits.RestoreAsync(workdir, Catalog(), ["light_0001.fits", "light_0002.fits"], ct);
        restored.Refusal.ShouldBeNull();
        restored.Rejected.ToArray().ShouldBe(["light_0003.fits"]);
        restored.Kept.ToArray().ShouldBe(["light_0002.fits"]);
        BothAre(await ListsAsync(), ["light_0003.fits"], ["light_0002.fits"], "after restoring two");

        // The second file of the press is none of the capture's: nothing is written, the first file's word included.
        var before = await File.ReadAllBytesAsync(WorkbenchProjectFile.PathIn(workdir), ct);
        var refused = await LightHandEdits.RejectAsync(workdir, Catalog(), ["light_0002.fits", "nothing.fits"], ct);
        refused.Refusal.ShouldNotBeNull().ShouldContain("nothing.fits is not a file of the capture");
        (await File.ReadAllBytesAsync(WorkbenchProjectFile.PathIn(workdir), ct)).ShouldBe(before, "a refused press writes nothing");
        BothAre(await ListsAsync(), ["light_0003.fits"], ["light_0002.fits"], "after a refused press");
    }

    [Fact(Timeout = 120_000)]
    public async Task InspectDrawsFromTheGradingsReadingsAndReadsNoPixelAcrossAReject()
    {
        var ct = TestContext.Current.CancellationToken;
        var (capture, workdir) = await ProjectAsync();
        var reads = 0;
        var counting = new CaptureGradingOptions
        {
            PixelReader = path =>
            {
                Interlocked.Increment(ref reads);
                return Image.TryReadFitsFile(path, out var image) ? image : null;
            },
        };
        // The window grades once, and keeps the readings.
        var grading = await CaptureDetection.GradeWithReadingsAsync(await CaptureDetection.DetectAsync(capture, cancellationToken: ct), counting, ct);
        reads.ShouldBe(3, "the grading reads each light once");
        grading.Readings.Count.ShouldBe(3);

        var first = await LightInspector.InspectAsync(workdir, new WorkbenchRunner(Catalog()), null, grade: true, grading.Readings, counting, ct);
        (await LightHandEdits.RejectAsync(workdir, Catalog(), ["light_0002.fits"], ct)).Refusal.ShouldBeNull();
        var again = await LightInspector.InspectAsync(workdir, new WorkbenchRunner(Catalog()), null, grade: true, grading.Readings, counting, ct);

        reads.ShouldBe(3, "an inspection handed the readings, and one after a reject, read no pixel again");
        first.Groups.ShouldHaveSingleItem().Rows.ShouldAllBe(static row => row.Measured);
        var rejected = again.Groups.ShouldHaveSingleItem().Rows.Single(static row => row.Place == "light_0002.fits");
        (rejected.Measured, rejected.Outcome).ShouldBe((true, InspectedOutcome.LeftOutByHand));

        // Without the readings the same inspection grades for itself: the reads the window saves.
        await LightInspector.InspectAsync(workdir, new WorkbenchRunner(Catalog()), null, grade: true, null, counting, ct);
        reads.ShouldBe(6);
    }

    // Three lights make a group the stack does not stack (a group needs StackCalibration.MinSubGroupFrames): Inspect reads each left out for it,
    // from the stack's own plan, as Calibrate's inspection says of the group, never "stacked". A fourth light makes it a group the stack stacks.
    [Fact(Timeout = 120_000)]
    public async Task InspectReadsTheLightsOfAGroupTooSmallToStackAsLeftOutForItAsCalibrateSays()
    {
        var ct = TestContext.Current.CancellationToken;
        var (capture, workdir) = await ProjectAsync();
        var grading = await CaptureDetection.GradeWithReadingsAsync(await CaptureDetection.DetectAsync(capture, cancellationToken: ct), cancellationToken: ct);

        var small = await LightInspector.InspectAsync(workdir, new WorkbenchRunner(Catalog()), null, grade: false, grading.Readings, cancellationToken: ct);

        var rows = small.Groups.ShouldHaveSingleItem().Rows;
        rows.Length.ShouldBe(3);
        rows.ShouldAllBe(static row => row.Measured && row.Outcome == InspectedOutcome.GroupTooSmall && !row.CanRestore);
        rows[0].OutcomeWords.ShouldBe("left out: " + InspectedLight.GroupTooSmallWords);
        var calibration = (await CalibrationInspector.InspectAsync(workdir, null, ct)).Inspection.ShouldNotBeNull();
        calibration.LeftOut.ShouldHaveSingleItem().ShouldContain("3 light(s), left out of the stack: " + InspectedLight.GroupTooSmallWords);

        WorkbenchSettingsEditTests.WriteFrame(capture, "light_0004.fits", FrameType.Light, 60);
        var regraded = await CaptureDetection.GradeWithReadingsAsync(await CaptureDetection.DetectAsync(capture, cancellationToken: ct), cancellationToken: ct);
        var stacked = await LightInspector.InspectAsync(workdir, new WorkbenchRunner(Catalog()), null, grade: false, regraded.Readings, cancellationToken: ct);
        stacked.Groups.ShouldHaveSingleItem().Rows.ShouldAllBe(static row => row.Outcome != InspectedOutcome.GroupTooSmall);
        (await CalibrationInspector.InspectAsync(workdir, null, ct)).Inspection.ShouldNotBeNull().LeftOut.ShouldBeEmpty();
    }

    // Two targets of four lights each are two groups the stack stacks; a group exclude drops one. Inspect reads its lights left out by the filter
    // (never "stacked", never "too small"), Calibrate's inspection says the same of the group in one line, and the other group is untouched.
    // With a temperature tolerance above 0 the dropped group is still one line, as the stack's plan keys it.
    [Theory(Timeout = 120_000)]
    [InlineData(0.0)]
    [InlineData(2.0)]
    public async Task InspectReadsTheLightsOfAGroupTheGroupFilterDropsAsLeftOutForItAsCalibrateSays(double temperatureTolerance)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("capture-").FullName, "night");
        for (var i = 1; i <= 4; i++)
        {
            WorkbenchSettingsEditTests.WriteFrame(capture, $"m31_{i:0000}.fits", FrameType.Light, 60, "M31");
            // The M42 lights sit 1.5 degrees apart: one group within a tolerance of 2, two groups of two at 0. The dropped group is told per light
            // under the first and as a whole under the second, so a key made per light would show here and not on equal temperatures.
            WorkbenchSettingsEditTests.WriteFrame(capture, $"m42_{i:0000}.fits", FrameType.Light, 60, "M42", temperature: i <= 2 ? -5f : -6.5f);
        }

        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        var workdir = WorkbenchProjects.WorkdirOf(capture);
        var changed = await WorkbenchWorkflows.ChangeProjectAsync(workdir, current => WithStackSettings(current, ("groupExclude", System.Text.Json.Nodes.JsonValue.Create("M42")), ("groupTemperatureTolerance", System.Text.Json.Nodes.JsonValue.Create(temperatureTolerance))), ct);
        changed.Refusal.ShouldBeNull();

        var grading = await CaptureDetection.GradeWithReadingsAsync(await CaptureDetection.DetectAsync(capture, cancellationToken: ct), cancellationToken: ct);
        var inspected = await LightInspector.InspectAsync(workdir, new WorkbenchRunner(Catalog()), null, grade: false, grading.Readings, cancellationToken: ct);

        var rows = inspected.Groups.SelectMany(static group => group.Rows).ToList();
        rows.Count.ShouldBe(8);
        var dropped = rows.Where(static row => row.Outcome == InspectedOutcome.GroupFilteredOut).ToList();
        dropped.Count.ShouldBe(4);
        dropped.ShouldAllBe(static row => row.Place.StartsWith("m42_", StringComparison.Ordinal) && !row.CanRestore);
        dropped[0].OutcomeWords.ShouldBe("left out: " + InspectedLight.GroupFilteredOutWords);
        rows.Where(static row => row.Place.StartsWith("m31_", StringComparison.Ordinal))
            .ShouldAllBe(static row => row.Outcome != InspectedOutcome.GroupFilteredOut && row.Outcome != InspectedOutcome.GroupTooSmall);

        var calibration = (await CalibrationInspector.InspectAsync(workdir, null, ct)).Inspection.ShouldNotBeNull();
        calibration.Groups.ShouldHaveSingleItem();
        // Tolerance 0 splits M42 by temperature into two groups, so two lines of two lights; at 2.0 they are the one line of four.
        var leftOut = calibration.LeftOut;
        if (temperatureTolerance > 0)
        {
            leftOut.ShouldHaveSingleItem().ShouldContain("4 light(s), left out of the stack: " + InspectedLight.GroupFilteredOutWords);
        }
        else
        {
            leftOut.Length.ShouldBe(2);
            leftOut.ShouldAllBe(static line => line.Contains("2 light(s), left out of the stack: " + InspectedLight.GroupFilteredOutWords, StringComparison.Ordinal));
        }
    }

    // The lights Inspect hands on from the detection and a rescan of the headers (taken where the stack takes suspected cloud) name the same places
    // left out, so the two branches of the unstacked-places read agree on one capture.
    [Fact(Timeout = 120_000)]
    public async Task TheHandedThroughLightsAndARescanLeaveOutTheSamePlaces()
    {
        var ct = TestContext.Current.CancellationToken;
        var (capture, workdir) = await ProjectAsync();
        var grading = await CaptureDetection.GradeWithReadingsAsync(await CaptureDetection.DetectAsync(capture, cancellationToken: ct), cancellationToken: ct);

        async Task<string[]> LeftOutAsync(bool suspectedCloud)
        {
            var changed = await WorkbenchWorkflows.ChangeProjectAsync(workdir, current => WithStackSettings(current, ("includeMaybeCloud", System.Text.Json.Nodes.JsonValue.Create(suspectedCloud))), ct);
            changed.Refusal.ShouldBeNull();
            var inspected = await LightInspector.InspectAsync(workdir, new WorkbenchRunner(Catalog()), null, grade: false, grading.Readings, cancellationToken: ct);
            return [.. inspected.Groups.SelectMany(static group => group.Rows).Where(static row => row.Outcome == InspectedOutcome.GroupTooSmall).Select(static row => row.Place).Order()];
        }

        var handedThrough = await LeftOutAsync(suspectedCloud: false);
        var rescanned = await LeftOutAsync(suspectedCloud: true);
        handedThrough.Length.ShouldBe(3);
        rescanned.ShouldBe(handedThrough);
    }

    [Fact(Timeout = 120_000)]
    public async Task AFileThatIsNoFileOfTheCaptureOrIsInTheWorkdirOrHasNoProjectIsRefusedInWords()
    {
        var ct = TestContext.Current.CancellationToken;
        var (capture, workdir) = await ProjectAsync();

        (await LightHandEdits.RejectAsync(workdir, Catalog(), "nothing.fits", ct)).Refusal.ShouldNotBeNull().ShouldContain("not a file of the capture");
        File.WriteAllText(Path.Combine(workdir, "x.fits"), "x");
        (await LightHandEdits.RejectAsync(workdir, Catalog(), "workdir/x.fits", ct)).Refusal.ShouldNotBeNull().ShouldContain("never reads");
        (await LightHandEdits.RejectAsync(Path.Combine(capture, "nowhere"), Catalog(), "light_0001.fits", ct)).Refusal.ShouldNotBeNull();
    }

    // Ten synthetic frames of one field, one far out of focus: the gate drops it, and a place by hand overrules the gate either way.
    private static void WriteFrames(string lightsDir, Func<int, GuidingStats?>? guiding = null)
    {
        for (var i = 0; i < FrameCount; i++)
        {
            var pixels = SyntheticStarFieldRenderer.Render(
                width: FrameSize, height: FrameSize, defocusSteps: i == Outlier ? 40 : 0, offsetX: (i % 4) - 1.5, offsetY: (i % 3) - 1.0,
                exposureSeconds: 1.0, skyBackground: 100.0, readNoise: 5.0, starCount: 60, seed: 42, maxADU: 4096.0, noiseSeed: 42 + i);
            var meta = new ImageMeta
            {
                Instrument = "Synth",
                ExposureStartTime = new DateTimeOffset(2026, 5, 18, 0, 0, i, TimeSpan.Zero),
                ExposureDuration = TimeSpan.FromSeconds(1),
                FrameType = FrameType.Light,
                PixelSizeX = 3.76f,
                PixelSizeY = 3.76f,
                FocalLength = 1000,
                BinX = 1,
                BinY = 1,
                CCDTemperature = -5f,
                SensorType = SensorType.Monochrome,
                ObjectName = "SynthTarget",
                Gain = 100,
                Offset = 25,
                Guiding = guiding?.Invoke(i),
            };
            new Image(data: [pixels], bitDepth: BitDepth.Int16, maxValue: 4096f, minValue: 0f, pedestal: 0f, imageMeta: meta)
                .WriteToFitsFile(Path.Combine(lightsDir, $"frame_{i:D2}.fits"));
        }
    }

    private async Task<(GroupResult Group, StackManifest Manifest)> StackAsync(TempStackingWorkspace workspace, StackingOptions with, CancellationToken ct)
    {
        var pipeline = new StackingPipeline(with with { DataRoot = workspace.RootDir, OutputDir = workspace.OutputDir }, new XunitLogger(output), catalogDb: null);
        GroupResult? group = null;
        await foreach (var result in pipeline.RunAsync(ct))
        {
            group = result;
        }

        group.ShouldNotBeNull().SkipReason.ShouldBeEmpty();
        var manifest = await StackManifest.TryReadAsync(StackManifest.PathFor(group.MasterFitsPath.ShouldNotBeNull()), ct);
        return (group, manifest.ShouldNotBeNull());
    }

    private static ManifestFrame Of(StackManifest manifest, int frame) => manifest.Frames.Single(each => each.Path.EndsWith($"frame_{frame:D2}.fits", StringComparison.Ordinal));

    [Fact(Timeout = 240_000)]
    public async Task AHandRejectedLightIsLeftOutWithItsOwnFateAndTheManifestRecordsWhatWasMeasured()
    {
        using var workspace = new TempStackingWorkspace();
        WriteFrames(workspace.LightsDir);

        var (group, manifest) = await StackAsync(workspace, new StackingOptions(string.Empty, string.Empty) { RejectedByHand = ["LIGHT/frame_02.fits"] }, TestContext.Current.CancellationToken);

        var rejected = Of(manifest, 2);
        rejected.Fate.ShouldBe(FrameFate.SkippedHandReject, "a hand reject has a fate of its own, not a gate's");
        rejected.Metrics.ShouldNotBeNull("it was measured before it was left out").Stars.ShouldBeGreaterThan(0);
        group.FramesMatched.ShouldBeLessThan(FrameCount);
        manifest.Frames.Where(static each => each.Fate == FrameFate.SkippedHandReject).Count().ShouldBe(1);
        // Each frame's own measurements and the run's gate lines are recorded.
        Of(manifest, 0).Metrics.ShouldNotBeNull().Hfd.ShouldBeGreaterThan(0f);
        manifest.GateLimits.ShouldNotBeNull().ToLimits().Drawn.ShouldBeTrue();
    }

    [Fact(Timeout = 240_000)]
    public async Task ALightWhoseOwnGuidingIsAGustIsLeftOutByTheStackAndItsLogNamesTheGuiding()
    {
        // Every light in focus, each with its own exposure's guiding: a peak of 0.5 to 0.7 arcsec, and one light of 6 arcsec (a gust).
        const int Gust = 3;
        using var workspace = new TempStackingWorkspace();
        WriteFrames(workspace.LightsDir, i => new GuidingStats(0.4f, 0.3f, 0.3f, i == Gust ? 6f : 0.5f + (i % 3) * 0.1f, 60));
        var log = new RecordingLogger();
        var options = new StackingOptions(workspace.RootDir, workspace.OutputDir);
        GroupResult? group = null;
        await foreach (var result in new StackingPipeline(options, log, catalogDb: null).RunAsync(TestContext.Current.CancellationToken))
        {
            group = result;
        }

        var manifest = (await StackManifest.TryReadAsync(StackManifest.PathFor(group.ShouldNotBeNull().MasterFitsPath.ShouldNotBeNull()), TestContext.Current.CancellationToken)).ShouldNotBeNull();
        var gust = Of(manifest, Gust);
        gust.Fate.ShouldBe(FrameFate.SkippedQualityReject);
        Enum.Parse<FrameRejectReason>(gust.RejectReasons.ShouldNotBeNull()).HasFlag(FrameRejectReason.GuidingTooPoor).ShouldBeTrue();
        var limits = manifest.GateLimits.ShouldNotBeNull().ToLimits();
        (limits.GuidingDrawn, limits.GuidingIsPeak).ShouldBe((true, true));
        limits.GuidingAbove.ShouldBeLessThan(6f);
        log.Messages.ShouldContain(message => message.Contains($"reject frame_{Gust:D2}", StringComparison.Ordinal)
            && message.Contains(StackingPipeline.GuidingText(new GuidingStats(0.4f, 0.3f, 0.3f, 6f, 60), peak: true), StringComparison.Ordinal),
            "the log names the light and the guiding the gate judged");
        manifest.Frames.Where(static each => each.RejectReasons is { } why && Enum.Parse<FrameRejectReason>(why).HasFlag(FrameRejectReason.GuidingTooPoor))
            .ShouldHaveSingleItem("only the gust is judged on its guiding");
    }

    // The reference is the canvas every kept light is registered onto, so the score never picks a light left out by hand: with the best light
    // rejected, the log's reference line names another. A reference pinned by name stays, and the log says it is left out. A group whose every
    // light is rejected is skipped for want of a reference.
    [Fact(Timeout = 240_000)]
    public async Task TheScoreNeverPicksALightLeftOutByHandAsTheReferenceAndAGroupWithEveryLightRejectedIsSkipped()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        WriteFrames(workspace.LightsDir);

        async Task<(GroupResult Group, RecordingLogger Log)> RunAsync(StackingOptions with)
        {
            var log = new RecordingLogger();
            GroupResult? group = null;
            await foreach (var result in new StackingPipeline(with with { DataRoot = workspace.RootDir, OutputDir = workspace.OutputDir }, log, catalogDb: null).RunAsync(ct))
            {
                group = result;
            }

            return (group.ShouldNotBeNull(), log);
        }

        // The file the run's "reference: <file> (stars=...)" line names.
        static string ReferenceOf(RecordingLogger log)
            => System.Text.RegularExpressions.Regex.Match(log.Messages.Where(static message => message.TrimStart().StartsWith("reference: ", StringComparison.Ordinal)).ShouldHaveSingleItem().Trim(),
                @"^reference: (\S+) \(").Groups[1].Value;

        var (plain, plainLog) = await RunAsync(new StackingOptions(string.Empty, string.Empty));
        plain.SkipReason.ShouldBeEmpty();
        var best = ReferenceOf(plainLog);
        best.ShouldStartWith("frame_");

        var (rejected, rejectedLog) = await RunAsync(new StackingOptions(string.Empty, string.Empty) { RejectedByHand = ["LIGHT/" + best] });
        rejected.SkipReason.ShouldBeEmpty("the other lights stack onto another reference");
        var other = ReferenceOf(rejectedLog);
        other.ShouldStartWith("frame_");
        other.ShouldNotBe(best, "the score's pick is never a light left out by hand");
        var manifest = (await StackManifest.TryReadAsync(StackManifest.PathFor(rejected.MasterFitsPath.ShouldNotBeNull()), ct)).ShouldNotBeNull();
        manifest.Frames.Single(each => each.Path.EndsWith(best, StringComparison.Ordinal)).Fate.ShouldBe(FrameFate.SkippedHandReject);

        var (pinned, pinnedLog) = await RunAsync(new StackingOptions(string.Empty, string.Empty) { RejectedByHand = ["LIGHT/" + best], ReferenceFrameHint = best });
        pinned.SkipReason.ShouldBeEmpty();
        ReferenceOf(pinnedLog).ShouldBe(best, "a reference pinned by name stays: the canvas is the person's to name");
        var warned = $"reference {best} is left out by hand, but it was pinned";
        pinnedLog.Entries.Where(entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning && entry.Message.Contains(warned, StringComparison.Ordinal))
            .ShouldHaveSingleItem("the log says the pinned reference is left out by hand");

        var (none, noneLog) = await RunAsync(new StackingOptions(string.Empty, string.Empty) { RejectedByHand = [.. Enumerable.Range(0, FrameCount).Select(static i => $"LIGHT/frame_{i:D2}.fits")] });
        none.SkipReason.ShouldBe("no reference frame could be picked");
        none.MasterFitsPath.ShouldBeNull();
        noneLog.Messages.ShouldNotContain(static message => message.TrimStart().StartsWith("reference: ", StringComparison.Ordinal));
    }

    [Fact(Timeout = 240_000)]
    public async Task AGateRejectKeptByHandIsStackedAndStillRecordsWhatTheGateSaid()
    {
        using var workspace = new TempStackingWorkspace();
        WriteFrames(workspace.LightsDir);
        var place = $"LIGHT/frame_{Outlier:D2}.fits";

        var (plain, plainManifest) = await StackAsync(workspace, new StackingOptions(string.Empty, string.Empty), TestContext.Current.CancellationToken);
        Of(plainManifest, Outlier).Fate.ShouldBe(FrameFate.SkippedQualityReject, "the out-of-focus light is the gate's to drop");
        Of(plainManifest, Outlier).RejectReasons.ShouldNotBeNullOrEmpty();

        var (kept, keptManifest) = await StackAsync(workspace, new StackingOptions(string.Empty, string.Empty) { KeptByHand = [place] }, TestContext.Current.CancellationToken);

        Of(keptManifest, Outlier).Fate.ShouldBe(FrameFate.Matched, "a light kept by hand is never left out by the gate");
        Of(keptManifest, Outlier).RejectReasons.ShouldBe(Of(plainManifest, Outlier).RejectReasons, "what the gate would have said is still recorded");
        kept.FramesMatched.ShouldBe(plain.FramesMatched + 1);

        // A hand reject wins over a keep.
        var (_, both) = await StackAsync(workspace, new StackingOptions(string.Empty, string.Empty) { KeptByHand = [place], RejectedByHand = [place] }, TestContext.Current.CancellationToken);
        Of(both, Outlier).Fate.ShouldBe(FrameFate.SkippedHandReject);
    }
}
