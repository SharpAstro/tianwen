using System;
using System.Collections.Generic;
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

    private static OperationCatalog Catalog() => new([new StackOperation()]);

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

    private static async Task<StackSettings> SettingsAsync(string workdir, CancellationToken ct)
    {
        var (project, _) = await WorkbenchProjectFile.ReadAsync(workdir, ct);
        var edit = project.ShouldNotBeNull().Images.Single().Edits.Single();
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

    private async Task<(GroupResult Group, StackManifest Manifest)> StackAsync(TempStackingWorkspace workspace, StackingOptions with)
    {
        var ct = TestContext.Current.CancellationToken;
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

        var (group, manifest) = await StackAsync(workspace, new StackingOptions(string.Empty, string.Empty) { RejectedByHand = ["LIGHT/frame_02.fits"] });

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

    [Fact(Timeout = 240_000)]
    public async Task AGateRejectKeptByHandIsStackedAndStillRecordsWhatTheGateSaid()
    {
        using var workspace = new TempStackingWorkspace();
        WriteFrames(workspace.LightsDir);
        var place = $"LIGHT/frame_{Outlier:D2}.fits";

        var (plain, plainManifest) = await StackAsync(workspace, new StackingOptions(string.Empty, string.Empty));
        Of(plainManifest, Outlier).Fate.ShouldBe(FrameFate.SkippedQualityReject, "the out-of-focus light is the gate's to drop");
        Of(plainManifest, Outlier).RejectReasons.ShouldNotBeNullOrEmpty();

        var (kept, keptManifest) = await StackAsync(workspace, new StackingOptions(string.Empty, string.Empty) { KeptByHand = [place] });

        Of(keptManifest, Outlier).Fate.ShouldBe(FrameFate.Matched, "a light kept by hand is never left out by the gate");
        Of(keptManifest, Outlier).RejectReasons.ShouldBe(Of(plainManifest, Outlier).RejectReasons, "what the gate would have said is still recorded");
        kept.FramesMatched.ShouldBe(plain.FramesMatched + 1);

        // A hand reject wins over a keep.
        var (_, both) = await StackAsync(workspace, new StackingOptions(string.Empty, string.Empty) { KeptByHand = [place], RejectedByHand = [place] });
        Of(both, Outlier).Fate.ShouldBe(FrameFate.SkippedHandReject);
    }
}
