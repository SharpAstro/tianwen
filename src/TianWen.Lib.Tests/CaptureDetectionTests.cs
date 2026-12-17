using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What a capture folder holds (#2553), on small synthetic FITS folders: the kind read off IMAGETYP, off a folder's name, off
/// the pixels (always marked unsure), a light no dark matches, a file under workdir that is never a frame, and a
/// reassignment that is recorded, changes the stack step's key and is taken by the scan.
/// </summary>
[Collection("Imaging")]
public sealed class CaptureDetectionTests : IDisposable
{
    private const int Size = 32;
    private const float FullScale = 4096f;
    private readonly TempFolders _folders = new();
    private int _serial;

    public void Dispose() => _folders.Dispose();

    // One small FITS: a flat level with a little deterministic noise, so the median is the level; stars (a few bright
    // pixels) when asked.
    private string Write(string folder, string name, FrameType type, double exposure, double level, int gain = 100, float temperature = -10f,
        string target = "", bool stars = false)
    {
        Directory.CreateDirectory(folder);
        var pixels = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                pixels[y, x] = (float)(level + (((x * 7) + (y * 13)) % 5) - 2);
            }
        }

        if (stars)
        {
            // Two 6x6 blocks, so a walk that takes every fourth pixel still meets them.
            foreach (var (bx, by) in new[] { (4, 4), (20, 18) })
            {
                for (var y = by; y < by + 6; y++)
                {
                    for (var x = bx; x < bx + 6; x++)
                    {
                        pixels[y, x] = 3900f;
                    }
                }
            }
        }

        var meta = new ImageMeta
        {
            Instrument = "Synth",
            ExposureStartTime = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero).AddMinutes(_serial++),
            ExposureDuration = TimeSpan.FromSeconds(exposure),
            FrameType = type,
            PixelSizeX = 3.76f,
            PixelSizeY = 3.76f,
            FocalLength = 1000,
            BinX = 1,
            BinY = 1,
            CCDTemperature = temperature,
            SensorType = SensorType.Monochrome,
            ObjectName = target,
            Gain = (short)gain,
            Offset = 25,
            Latitude = 48f,
            Longitude = 11f,
            SensorFullScaleAdu = FullScale,
        };
        var path = Path.Combine(folder, name + ".fits");
        new Image(data: [pixels], bitDepth: BitDepth.Int16, maxValue: FullScale, minValue: 0f, pedestal: 0f, imageMeta: meta).WriteToFitsFile(path);
        return path;
    }

    private string NewCapture() => Path.Combine(_folders.Create("capture-").FullName, "night");

    private static CaptureDetectionOptions NoGrade => new() { GradeLights = false };

    [Theory]
    [InlineData(151.2f, -33.9f)]
    [InlineData(-122.4f, 37.8f)]
    public void OneNightsFramesEitherSideOfLocalMidnightAreOneNightWhereverTheSiteIs(float longitude, float latitude)
    {
        // The site's own mean solar time, not a fixed UTC cut: 22:00 and 02:00 local are one night in Sydney and in San Francisco alike.
        var offset = TimeSpan.FromHours(longitude / 15.0);
        static ImageMeta At(DateTimeOffset t, float lat, float lon) => new("ASI533", t, TimeSpan.FromSeconds(30), FrameType.Light, "", 3.76f, 3.76f, 135,
            FocuserPositions.None, Filter.None, 1, 1, -5f, SensorType.Monochrome, 0, 0, RowOrder.TopDown, lat, lon);
        var evening = new DateTimeOffset(2026, 7, 6, 22, 0, 0, TimeSpan.Zero) - offset;
        var small = new DateTimeOffset(2026, 7, 7, 2, 0, 0, TimeSpan.Zero) - offset;

        var first = CaptureDetection.NightOf(At(evening, latitude, longitude));
        first.ShouldBe(new DateOnly(2026, 7, 6));
        CaptureDetection.NightOf(At(small, latitude, longitude)).ShouldBe(first);
    }

    [Fact(Timeout = 60_000)]
    public async Task FramesThatStateTheirTypeAreTakenForIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        for (var i = 0; i < 3; i++)
        {
            Write(folder, $"light_{i}", FrameType.Light, 60, 300, target: "M31", stars: true);
            Write(folder, $"dark_{i}", FrameType.Dark, 60, 100);
        }

        var detected = await CaptureDetection.DetectAsync(folder, NoGrade, ct);

        var lights = detected.Groups.Single(group => group.Kind == DetectedGroupKind.Lights);
        lights.Files.Length.ShouldBe(3);
        lights.Detail.ShouldContain("M31");
        lights.Detail.ShouldContain("60 s");
        lights.Detail.ShouldContain("gain 100");
        lights.Files.ShouldAllBe(file => file.Why == "IMAGETYP = Light" && !file.Unsure && file.Kind == FrameType.Light);
        var darks = detected.Groups.Single(group => group.Kind == DetectedGroupKind.Darks);
        darks.Files.Length.ShouldBe(3);
        darks.Files[0].ExposureSeconds.ShouldBe(60);
        darks.Files[0].Gain.ShouldBe(100);
        darks.Files[0].SensorTemperatureC.ShouldBe(-10f);
        darks.Files[0].Camera.ShouldBe("Synth");
        // Lights with a dark that matches, and nothing unsure: nothing to look at.
        detected.Groups.ShouldNotContain(group => group.Kind == DetectedGroupKind.NeedsALook);
    }

    [Fact(Timeout = 60_000)]
    public async Task FramesWithNoTypeTakeItFromTheFolderTheyAreIn()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        Write(Path.Combine(folder, "Lights"), "a", FrameType.None, 60, 300, stars: true);
        Write(Path.Combine(folder, "Darks"), "a", FrameType.None, 60, 100);
        Write(Path.Combine(folder, "Darks"), "b", FrameType.None, 60, 100);
        Write(Path.Combine(folder, "Flats"), "a", FrameType.None, 2, 2000);
        Write(Path.Combine(folder, "Flat Darks"), "a", FrameType.None, 2, 100);

        var detected = await CaptureDetection.DetectAsync(folder, NoGrade, ct);

        var byPlace = detected.Files.ToDictionary(file => file.Place);
        byPlace["Lights/a.fits"].Kind.ShouldBe(FrameType.Light);
        byPlace["Darks/a.fits"].Kind.ShouldBe(FrameType.Dark);
        byPlace["Darks/a.fits"].Why.ShouldBe("no IMAGETYP; folder named Darks");
        byPlace["Flats/a.fits"].Kind.ShouldBe(FrameType.Flat);
        byPlace["Flat Darks/a.fits"].Kind.ShouldBe(FrameType.DarkFlat);
        byPlace.Values.ShouldAllBe(file => !file.Unsure, "a folder's name is not a guess");
    }

    [Fact(Timeout = 60_000)]
    public async Task AFrameWithNeitherTypeNorFolderIsGuessedFromItsPixelsAndMarkedUnsure()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        Write(folder, "even", FrameType.None, 2, 2000);
        Write(folder, "stars", FrameType.None, 60, 300, stars: true);

        var detected = await CaptureDetection.DetectAsync(folder, new CaptureDetectionOptions { GuessKindFromPixels = true }, ct);

        var even = detected.Files.Single(file => file.Place == "even.fits");
        even.Kind.ShouldBe(FrameType.Flat);
        even.Unsure.ShouldBeTrue();
        even.Why.ShouldBe("no IMAGETYP; even field at 49 % of full scale");
        var stars = detected.Files.Single(file => file.Place == "stars.fits");
        stars.Kind.ShouldBe(FrameType.Light);
        stars.Unsure.ShouldBeTrue();
        stars.Why.ShouldBe("no IMAGETYP; stars in the field");
        var look = detected.Groups.Single(group => group.Kind == DetectedGroupKind.NeedsALook);
        look.Files.Select(file => file.Place).ShouldBe(["even.fits", "stars.fits"]);
    }

    [Fact(Timeout = 60_000)]
    public async Task ALightWithNoMatchingDarkNeedsALook()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        for (var i = 0; i < 3; i++)
        {
            Write(folder, $"light_{i}", FrameType.Light, 60, 300, target: "M31", stars: true);
            // Darks of another exposure and gain: no match.
            Write(folder, $"dark_{i}", FrameType.Dark, 10, 100, gain: 300);
        }

        var detected = await CaptureDetection.DetectAsync(folder, NoGrade, ct);

        var look = detected.Groups.Single(group => group.Kind == DetectedGroupKind.NeedsALook);
        look.Files.Length.ShouldBe(3);
        look.Files.ShouldAllBe(file => file.Note == "no dark at −10 °C" && !file.Unsure, "the missing dark is worded from its temperature, with a true minus");
        look.Detail.ShouldBe("not sure what these are");
        // They stay in their own group too, with the same note.
        detected.Groups.Single(group => group.Kind == DetectedGroupKind.Lights).Files.ShouldAllBe(file => file.Note != null);
    }

    [Fact(Timeout = 60_000)]
    public async Task EachGroupSaysWhatSetsItApartAsTheMockupWordsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        for (var i = 0; i < 3; i++)
        {
            Write(folder, $"light_{i}", FrameType.Light, 60, 300, target: "M31", stars: true, gain: 1600, temperature: -5f);
            Write(folder, $"dark_{i}", FrameType.Dark, 60, 100, gain: 1600, temperature: -5f);
            Write(Path.Combine(folder, "flats"), $"flat_{i}", FrameType.Flat, 2, 2000, gain: 1600);
            Write(folder, $"bias_{i}", FrameType.Bias, 0, 100, gain: 1600);
        }

        var detected = await CaptureDetection.DetectAsync(folder, NoGrade, ct);
        string DetailOf(DetectedGroupKind kind) => detected.Groups.Single(group => group.Kind == kind).Detail;

        // No camera in any of them; the darks say their temperature and that the lights use them, the flats how many runs.
        DetailOf(DetectedGroupKind.Lights).ShouldBe("M31 · 60 s · gain 1600 · 1 night");
        DetailOf(DetectedGroupKind.Darks).ShouldBe("60 s · −5 °C · matched to the lights");
        DetailOf(DetectedGroupKind.Flats).ShouldBe("one run");
        detected.Groups.Single(group => group.Kind == DetectedGroupKind.Flats).Title.ShouldBe("Flats");
    }

    [Fact(Timeout = 60_000)]
    public async Task ADarkNoLightUsesIsNotSaidToBeMatched()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        for (var i = 0; i < 3; i++)
        {
            Write(folder, $"light_{i}", FrameType.Light, 60, 300, target: "M31", stars: true);
            Write(folder, $"dark_{i}", FrameType.Dark, 10, 100, gain: 300);
        }

        var detected = await CaptureDetection.DetectAsync(folder, NoGrade, ct);

        detected.Groups.Single(group => group.Kind == DetectedGroupKind.Darks).Detail.ShouldBe("10 s · −10 °C");
    }

    [Fact(Timeout = 60_000)]
    public async Task AFileUnderWorkdirIsNeverAFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        Write(folder, "light_0", FrameType.Light, 60, 300, stars: true);
        Write(Path.Combine(folder, "workdir", "store"), "result", FrameType.Light, 60, 300, stars: true);

        var scan = await StackingPipeline.ScanFramesAsync(folder, outputDir: null, includeIntegrations: false, includeSuspectedCloud: false, reassigned: default, ct);
        var detected = await CaptureDetection.DetectAsync(folder, NoGrade, ct);

        scan.Frames.Select(frame => Path.GetFileName(frame.Path)).ShouldBe(["light_0.fits"]);
        detected.Files.Select(file => file.Place).ShouldBe(["light_0.fits"]);
    }

    [Fact(Timeout = 60_000)]
    public async Task AMapSidecarInTheFolderIsReportedAsIgnoredByTheScan()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        Write(folder, "light_0", FrameType.Light, 60, 300, stars: true);
        Write(folder, "master_L.rejection", FrameType.Light, 60, 300, stars: true);

        var scan = await StackingPipeline.ScanFramesAsync(folder, outputDir: null, includeIntegrations: false, includeSuspectedCloud: false, reassigned: default, ct);

        scan.Frames.Select(frame => Path.GetFileName(frame.Path)).ShouldBe(["light_0.fits"]);
        scan.RejectionMapsSkipped.ShouldBe(1);
    }

    [Fact(Timeout = 60_000)]
    public async Task AMapSidecarUnderTheOutputFolderIsNotCountedAsIgnored()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        var outputDir = Path.Combine(folder, "out");
        Write(folder, "light_0", FrameType.Light, 60, 300, stars: true);
        Write(folder, "master_L.rejection", FrameType.Light, 60, 300, stars: true);
        Write(outputDir, "master_R.rejection", FrameType.Light, 60, 300, stars: true);

        var scan = await StackingPipeline.ScanFramesAsync(folder, outputDir, includeIntegrations: false, includeSuspectedCloud: false, reassigned: default, ct);

        scan.Frames.Select(frame => Path.GetFileName(frame.Path)).ShouldBe(["light_0.fits"]);
        scan.RejectionMapsSkipped.ShouldBe(1);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("")]
    [InlineData("/")]
    public async Task AFolderWhoseNameBeginsWithTheOutputFoldersIsStillScanned(string trailing)
    {
        // The stack of 2026-12-01: -o .../sculptor-0912-1017 beside the data in .../sculptor-0912-1017-src scanned 0 FITS
        // and integrated nothing, since every frame's path began with the output folder's.
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        Write(folder, "light_0", FrameType.Light, 60, 300, stars: true);
        Write(Path.Combine(folder, "M42-src"), "light_1", FrameType.Light, 60, 300, stars: true);
        Write(Path.Combine(folder, "M42"), "master_M42", FrameType.Light, 60, 300, stars: true);

        var scan = await StackingPipeline.ScanFramesAsync(folder, outputDir: Path.Combine(folder, "M42") + trailing, includeIntegrations: false,
            includeSuspectedCloud: false, reassigned: default, ct);

        scan.Frames.Select(frame => Path.GetFileName(frame.Path)).Order().ShouldBe(["light_0.fits", "light_1.fits"]);
    }

    [Fact(Timeout = 120_000)]
    public async Task AReassignmentIsSavedChangesTheStackKeyAndIsTakenByTheScan()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        Write(folder, "light_0", FrameType.Light, 60, 300, stars: true);
        Write(folder, "odd", FrameType.None, 2, 2000);
        var made = await WorkbenchProjects.NewAsync(folder, ct);
        made.Refusal.ShouldBeNull();
        File.Exists(Path.Combine(folder, "workdir", "project.json")).ShouldBeTrue();
        var runner = new WorkbenchRunner(WorkbenchFixtures.CaptureCatalog());
        var workdir = WorkbenchProjects.WorkdirOf(folder);
        var before = (await runner.StatusAsync(workdir, cancellationToken: ct)).Images[0].Steps.Single(static step => step.Operation == StackOperation.Id).Key;
        // An empty key on both sides would compare unequal to nothing: the stack step must be planned at all (every step before it known).
        before.ShouldNotBeEmpty("the stack step is planned");

        var done = await WorkbenchProjects.ReassignAsync(folder, "odd.fits", FrameType.Bias, ct);

        done.Refusal.ShouldBeNull();
        done.Reassigned.Select(each => each.Format()).ShouldBe(["odd.fits=bias"]);
        (await WorkbenchProjects.ReassignmentsAsync(folder, ct)).Select(each => each.Format()).ShouldBe(["odd.fits=bias"]);
        var after = (await runner.StatusAsync(workdir, cancellationToken: ct)).Images[0].Steps.Single(static step => step.Operation == StackOperation.Id).Key;
        after.ShouldNotBe(before, "the stack step's key holds the reassignment");

        var reassigned = await CaptureDetection.DetectAsync(folder, new CaptureDetectionOptions { GuessKindFromPixels = true, Reassigned = done.Reassigned }, ct);
        var odd = reassigned.Files.Single(file => file.Place == "odd.fits");
        (odd.Kind, odd.Reassigned, odd.Unsure).ShouldBe((FrameType.Bias, true, false));
        odd.Why.ShouldStartWith("set by you (detected: Flat");

        var scan = await StackingPipeline.ScanFramesAsync(folder, null, false, false, done.Reassigned, ct);
        scan.Frames.Single(frame => Path.GetFileName(frame.Path) == "odd.fits").FrameType.ShouldBe(FrameType.Bias);

        // Taken back: the detection stands and the key is the first one.
        (await WorkbenchProjects.ReassignAsync(folder, "odd.fits", null, ct)).Refusal.ShouldBeNull();
        (await runner.StatusAsync(workdir, cancellationToken: ct)).Images[0].Steps.Single(static step => step.Operation == StackOperation.Id).Key.ShouldBe(before);

        // Refused in words.
        (await WorkbenchProjects.ReassignAsync(folder, "nothing.fits", FrameType.Dark, ct)).Refusal.ShouldNotBeNull().ShouldContain("not a file of the capture");
        (await WorkbenchProjects.ReassignAsync(folder, "odd.fits", FrameType.Focus, ct)).Refusal.ShouldNotBeNull().ShouldContain("no kind of frame");
    }

    [Fact(Timeout = 60_000)]
    public async Task AnInventoryReadsNoPixelsAndAFileLeftOpenIsKindUnknownUntilThePixelsAreAskedFor()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        for (var i = 0; i < 3; i++)
        {
            Write(folder, $"light_{i}", FrameType.Light, 60, 300, target: "M31", stars: true);
        }

        Write(folder, "mystery", FrameType.None, 2, 2000);

        // A fake reader counts every read of pixels; the headers are read by the scan, which never reads the data block.
        var reads = 0;
        var fake = new CaptureDetectionOptions { PixelReader = _ => { reads++; return null; } };
        var inventory = await CaptureDetection.DetectAsync(folder, fake, ct);

        reads.ShouldBe(0, "no pixel is read for the inventory: no grade and no guess");
        var unknown = inventory.Files.Single(file => file.Place == "mystery.fits");
        unknown.KindUnknown.ShouldBeTrue();
        unknown.Kind.ShouldBe(FrameType.None);
        unknown.Unsure.ShouldBeTrue();
        unknown.Why.ShouldContain("kind unknown");
        inventory.Groups.ShouldContain(group => group.Kind == DetectedGroupKind.NeedsALook);

        var asked = new CaptureDetectionOptions { GuessKindFromPixels = true, PixelReader = _ => { reads++; return null; } };
        await CaptureDetection.DetectAsync(folder, asked, ct);
        reads.ShouldBe(1, "only the one file the cards and the folder leave open is read, and only when asked");
    }

    [Fact(Timeout = 60_000)]
    public async Task ALightsGroupIsAnObjectAndAFolderOfTwoObjectsIsTwoGroupsWithTheirNights()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        for (var i = 0; i < 2; i++)
        {
            Write(folder, $"b_{i}", FrameType.Light, 60, 300, target: "M33", stars: true);
            Write(folder, $"a_{i}", FrameType.Light, 60, 300, target: "M31", stars: true);
        }

        var detected = await CaptureDetection.DetectAsync(folder, null, ct);

        var lights = detected.Groups.Where(group => group.Kind == DetectedGroupKind.Lights).ToArray();
        lights.Select(static group => group.ObjectName).ShouldBe(["M31", "M33"], "grouped by object first");
        lights.ShouldAllBe(group => group.Files.Length == 2 && group.Nights == 1 && group.Detail.Contains("1 night"));
        lights.ShouldAllBe(group => group.Files.All(file => file.ObjectName == group.ObjectName));
    }

    [Fact(Timeout = 60_000)]
    public async Task TheHeaderWalkReportsHowFarItIsAndEndsOnTheTotal()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        for (var i = 0; i < 4; i++)
        {
            Write(folder, $"light_{i}", FrameType.Light, 60, 300, target: "M31");
        }

        var seen = new System.Collections.Generic.List<CaptureReadProgress>();
        await CaptureDetection.DetectAsync(folder, new CaptureDetectionOptions { Progress = new Immediate(seen) }, ct);

        seen.ShouldNotBeEmpty();
        seen.ShouldAllBe(each => each.Total == 4);
        seen.Last().ShouldBe(new CaptureReadProgress(4, 4));
        seen.Select(static each => each.Read).ShouldBe(seen.Select(static each => each.Read).Order().ToArray());
    }

    private sealed class Immediate(System.Collections.Generic.List<CaptureReadProgress> seen) : IProgress<CaptureReadProgress>
    {
        public void Report(CaptureReadProgress value) => seen.Add(value);
    }

    [Fact(Timeout = 60_000)]
    public async Task ACancelledReadEndsAtOnceAndGradingReadsEachLightOnceThroughTheOneJudge()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = NewCapture();
        for (var i = 0; i < 5; i++)
        {
            Write(folder, $"light_{i}", FrameType.Light, 60, 300, target: "M31", stars: true);
        }

        using var cancelled = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(ct);
        await cancelled.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await CaptureDetection.DetectAsync(folder, null, cancelled.Token));

        var detected = await CaptureDetection.DetectAsync(folder, null, ct);
        var reads = 0;
        var grades = await CaptureDetection.GradeAsync(detected, new CaptureGradingOptions { MaxParallel = 2, PixelReader = _ => { System.Threading.Interlocked.Increment(ref reads); return null; } }, ct);
        reads.ShouldBe(5, "each light is read once, and graded nowhere else");
        grades.ShouldBeEmpty("a light that could not be read has no grade");
    }

    // Ten lights of each of two groups that the grade's own key cannot tell apart (one exposure and filter, two gains): the
    // brighter gain's frames score ten times the dimmer's.
    private static (string Group, string Place, LightGrade Grade)[] TwoGroupsOfLights()
    {
        var key = new LightGradeKey(64, 64, SensorType.Monochrome, "", "10P", 60_000, 1);
        return
        [
            .. Enumerable.Range(0, 10).Select(i => ("gain 100", $"high_{i}.fits", new LightGrade(key, new FrameMetrics(2f, 2.2f, 0.1f, 1000), 100f + i))),
            .. Enumerable.Range(0, 10).Select(i => ("gain 0", $"low_{i}.fits", new LightGrade(key, new FrameMetrics(2f, 2.2f, 0.1f, 100), 10f + i * 0.1f))),
        ];
    }

    [Fact]
    public void EachLightGroupIsGradedAgainstItsOwnLightsAndNotAnothers()
    {
        var verdicts = CaptureDetection.VerdictsByGroup(TwoGroupsOfLights());

        verdicts.Count.ShouldBe(20);
        for (var i = 0; i < 10; i++)
        {
            verdicts[$"low_{i}.fits"].Share.ShouldBeGreaterThan(0.9f, "the dimmer group's frames are read against the dimmer group's best");
            verdicts[$"high_{i}.fits"].Share.ShouldBeGreaterThan(0.9f);
        }

        // The same lights read as one group would put every dim frame far below the bright group's best: what grading per group prevents.
        var mixed = CaptureDetection.VerdictsByGroup(TwoGroupsOfLights().Select(static each => ("one", each.Place, each.Grade)));
        mixed["low_9.fits"].Share.ShouldBeLessThan(0.5f);
    }

    [Theory]
    [InlineData(3, 48, 3)]
    [InlineData(48, 48, 48)]
    [InlineData(100, 48, 34)]
    [InlineData(5, 0, 0)]
    public void ASmallGroupIsSampledAsWellAsALargeOne(int count, int max, int expected)
    {
        var indices = CaptureDetection.SampledIndices(count, max).ToList();

        indices.Count.ShouldBe(expected);
        indices.Count.ShouldBeLessThanOrEqualTo(Math.Max(max, 0));
        if (expected > 0)
        {
            indices[0].ShouldBe(0);
        }
    }
}
