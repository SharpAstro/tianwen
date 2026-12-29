using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Stacking;
using Xunit;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests;

/// <summary>
/// A session's resume fingerprint covers the calibration it CHOSE, not the whole library: removing
/// another camera's damaged darks (2026-09-24, which invalidated 58 finished sessions of other cameras
/// under the library-wide digest) leaves it valid, while a change to its own calibration, or a set it
/// would now choose instead, makes it stale.
/// </summary>
public sealed class CalibrationDigestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "caldigest-" + Guid.NewGuid().ToString("N")[..8]);

    public CalibrationDigestTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private FrameInfo Frame(string name, FrameType type, string camera, double exposureSec, float tempC, DateTimeOffset when)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[64]);
        var meta = new ImageMeta(
            Instrument: camera,
            ExposureStartTime: when,
            ExposureDuration: TimeSpan.FromSeconds(exposureSec),
            FrameType: type,
            Telescope: "T",
            PixelSizeX: 3.76f,
            PixelSizeY: 3.76f,
            FocalLength: 135,
            FocusPos: FocuserPositions.None,
            Filter: Filter.None,
            BinX: 1,
            BinY: 1,
            CCDTemperature: tempC,
            SensorType: SensorType.RGGB,
            BayerOffsetX: 0,
            BayerOffsetY: 0,
            RowOrder: RowOrder.TopDown,
            Latitude: float.NaN,
            Longitude: float.NaN,
            Gain: 100,
            Offset: 20);
        return new FrameInfo(path, 100, 100, 1, BitDepth.Int16, meta);
    }

    private static readonly DateTimeOffset Night = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

    private (ImagingSession Session, List<FrameInfo> Library) Archive()
    {
        var lights = Enumerable.Range(0, 3)
            .Select(i => Frame($"light_{i}.fits", FrameType.Light, "Camera A", 60, -10, Night.AddMinutes(i)))
            .ToImmutableArray();
        var session = new ImagingSession(_dir, "night", "Camera A", "M 42", "", lights);
        var library = new List<FrameInfo>
        {
            Frame("a_dark_0.fits", FrameType.Dark, "Camera A", 60, -10, Night.AddDays(-2)),
            Frame("a_dark_1.fits", FrameType.Dark, "Camera A", 60, -10, Night.AddDays(-2).AddMinutes(2)),
            Frame("b_dark_0.fits", FrameType.Dark, "Camera B", 200, 17, Night.AddDays(-5)),
            Frame("b_dark_1.fits", FrameType.Dark, "Camera B", 200, 17, Night.AddDays(-5).AddMinutes(4)),
        };
        return (session, library);
    }

    private static string Digest(ImagingSession session, IEnumerable<FrameInfo> library)
        => DatasetSessionLedger.CalibrationDigest(
            CalibrationResolver.Choose(session, CalibrationResolver.GroupCalibration(library)));

    [Fact]
    public void RemovingAnotherCamerasCalibration_LeavesTheSessionValid()
    {
        var (session, library) = Archive();
        var before = Digest(session, library);
        CalibrationResolver.Choose(session, CalibrationResolver.GroupCalibration(library)).Dark
            .ShouldNotBeNull().Frames.ShouldAllBe(f => f.Meta.Instrument == "Camera A");

        // The 2026-09-24 case: another camera's darks deleted from the library.
        var without = library.Where(f => f.Meta.Instrument != "Camera B").ToList();
        Digest(session, without).ShouldBe(before);
    }

    [Fact]
    public void AChangeToItsOwnChosenCalibration_MakesTheSessionStale()
    {
        var (session, library) = Archive();
        var before = Digest(session, library);
        File.WriteAllBytes(library[1].Path, new byte[128]);
        Digest(session, library).ShouldNotBe(before, "a frame of the chosen dark grew");
    }

    // No dark at the lights' exposure (#453): the camera's own that is about twice as hot says which photosites are, whatever another camera has nearer to it.
    [Fact]
    public void ASessionThatNoDarkFits_NamesTheOneItsHotPhotositesAreReadOff()
    {
        var (session, library) = Archive();
        CalibrationResolver.Choose(session, CalibrationResolver.GroupCalibration(library)).DefectDark.ShouldBeNull("it has a dark of its own");

        List<FrameInfo> Pair(string name, string camera, double seconds, float temperature, DateTimeOffset at)
            => [Frame($"{name}_0.fits", FrameType.Dark, camera, seconds, temperature, at), Frame($"{name}_1.fits", FrameType.Dark, camera, seconds, temperature, at.AddMinutes(5))];
        List<FrameInfo> others =
        [
            .. Pair("b_60", "Camera B", 60, -10, Night), .. Pair("a_4", "Camera A", 4, -10, Night), .. Pair("a_240", "Camera A", 240, -10, Night.AddYears(-2)), .. Pair("a_240_warm", "Camera A", 240, 20, Night),
        ];
        var choice = CalibrationResolver.Choose(session, CalibrationResolver.GroupCalibration(others));
        choice.Dark.ShouldBeNull();
        choice.DefectDark.ShouldNotBeNull().Frames.ShouldAllBe(static f => Path.GetFileName(f.Path).StartsWith("a_240_", StringComparison.Ordinal) && f.Meta.CCDTemperature < 0f);

        // It is in the session's digest, and a dark it does not read is not.
        var before = Digest(session, others);
        Digest(session, others.Where(static f => !Path.GetFileName(f.Path).StartsWith("a_4", StringComparison.Ordinal))).ShouldBe(before);
        File.WriteAllBytes(choice.DefectDark.Frames[0].Path, new byte[128]);
        Digest(session, others).ShouldNotBe(before);

        CalibrationResolver.Choose(session, CalibrationResolver.GroupCalibration(Pair("b_60", "Camera B", 60, -10, Night))).DefectDark.ShouldBeNull("another camera's hot photosites are not this one's");
    }

    // A photosite goes bad from one day to the next (#453): the dark before the lights cannot know it, the next one does.
    [Fact]
    public void TheMapOfHotPhotosites_AlsoAsksADarkTakenAfterTheNight()
    {
        var (session, library) = Archive();
        List<FrameInfo> Pair(string name, string camera, DateTimeOffset at, double seconds = 60, float temperature = -10)
            => [Frame($"{name}_0.fits", FrameType.Dark, camera, seconds, temperature, at), Frame($"{name}_1.fits", FrameType.Dark, camera, seconds, temperature, at.AddMinutes(5))];
        static bool IsOf(CalibrationResolver.CalGroup group, string name) => group.Frames.All(f => Path.GetFileName(f.Path).StartsWith(name, StringComparison.Ordinal));

        List<FrameInfo> old = [.. Pair("a_before", "Camera A", Night.AddDays(-90)), .. Pair("a_long_before", "Camera A", Night.AddDays(-800)), .. Pair("b_after", "Camera B", Night.AddDays(10)),
            .. Pair("a_short_after", "Camera A", Night.AddDays(10), seconds: 1), .. Pair("a_warm_after", "Camera A", Night.AddDays(10), temperature: 25)];
        var alone = CalibrationResolver.Choose(session, CalibrationResolver.GroupCalibration(old));
        IsOf(alone.Dark.ShouldNotBeNull(), "a_before").ShouldBeTrue();
        alone.DefectDarkAcross.ShouldBeNull("a dark older still knows no more, another camera's photosites are not this one's, and one of a sixtieth of the heat or of far more is no map of these lights");
        // The stack a person runs refuses them too.
        ChooseForStack(session, CalibrationResolver.GroupCalibration(old)).DefectDarkAcross.ShouldBe(-1);

        // Beside a dark taken after the night, one from before it holds nothing the later one lacks.
        var reversed = CalibrationResolver.GroupCalibration([.. Pair("a_after", "Camera A", Night.AddDays(10)), .. Pair("a_before", "Camera A", Night.AddDays(-400))]);
        var afterwards = CalibrationResolver.Choose(session, reversed);
        IsOf(afterwards.Dark.ShouldNotBeNull(), "a_after").ShouldBeTrue();
        afterwards.DefectDarkAcross.ShouldBeNull();
        ChooseForStack(session, reversed).DefectDarkAcross.ShouldBe(-1);

        List<FrameInfo> later = [.. Pair("a_after", "Camera A", Night.AddDays(120)), .. Pair("a_long_after", "Camera A", Night.AddDays(900))];
        List<FrameInfo> both = [.. old, .. later];
        var groups = CalibrationResolver.GroupCalibration(both);
        var choice = CalibrationResolver.Choose(session, groups);
        IsOf(choice.Dark.ShouldNotBeNull(), "a_before").ShouldBeTrue();
        choice.DefectDark.ShouldBeNull();
        IsOf(choice.DefectDarkAcross.ShouldNotBeNull(), "a_after").ShouldBeTrue();
        choice.DefectDarkSlugs.ShouldBe(choice.DefectDarkAcross.Key.Slug());

        // The stack a person runs chooses the same.
        var darks = groups[FrameType.Dark];
        var stack = ChooseForStack(session, groups);
        darks[stack.Dark].ShouldBeSameAs(choice.Dark);
        stack.DefectDark.ShouldBe(-1);
        darks[stack.DefectDarkAcross].ShouldBeSameAs(choice.DefectDarkAcross);

        // A dark of two days before knows the sensor as the lights saw it.
        CalibrationResolver.Choose(session, CalibrationResolver.GroupCalibration([.. library, .. later])).DefectDarkAcross.ShouldBeNull();

        // It is in the session's digest.
        var before = Digest(session, both);
        File.WriteAllBytes(choice.DefectDarkAcross.Frames[0].Path, new byte[128]);
        Digest(session, both).ShouldNotBe(before);
    }

    private static GroupCalibrationChoice ChooseForStack(ImagingSession session, IReadOnlyDictionary<FrameType, List<CalibrationResolver.CalGroup>> groups)
        => StackCalibration.ChooseFor(session.Lights, MasterGroupKey.FromFrame(session.Lights[0]),
            [.. groups[FrameType.Dark].Select(static g => new MasterSet(g.Key, new CalibrationEpochs.CalibrationSet(g.EpochStart, g.EpochEnd, g.Key.TemperatureC, [.. g.Frames], g.EpochSuffix), "dark.fits"))],
            [], [], requireGainMatch: true);

    [Fact]
    public void ANewSetItWouldChoose_MakesTheSessionStale_AndOneItWouldNot_DoesNot()
    {
        var (session, library) = Archive();
        var before = Digest(session, library);

        // Another camera's library growing is not this session's business.
        var unrelated = library.Append(Frame("b_dark_2.fits", FrameType.Dark, "Camera B", 60, -10, Night)).ToList();
        Digest(session, unrelated).ShouldBe(before);

        // A same-camera dark set shot the night of the lights, two days nearer than the one in use:
        // the resolver now chooses it, so the session's calibration changed.
        var nearer = library
            .Append(Frame("a_dark_night_0.fits", FrameType.Dark, "Camera A", 60, -10, Night.AddHours(3)))
            .Append(Frame("a_dark_night_1.fits", FrameType.Dark, "Camera A", 60, -10, Night.AddHours(3).AddMinutes(2)))
            .ToList();
        var chosen = CalibrationResolver.Choose(session, CalibrationResolver.GroupCalibration(nearer)).Dark.ShouldNotBeNull();
        chosen.Frames.ShouldContain(f => Path.GetFileName(f.Path).StartsWith("a_dark_night", StringComparison.Ordinal),
            "the precondition: the nearer set is the one chosen");
        Digest(session, nearer).ShouldNotBe(before);
    }

    [Fact]
    public void ASessionWhoseFlatsOffsetIsAFinishedMaster_IsMadeAgain()
    {
        // Such a flat kept its offset, the finished master being left out unread; the frames chosen are the same, so the digest has to say it.
        var frame = Frame("MDF-IG.fits", FrameType.DarkFlat, "Camera A", 1, -10, Night);
        var path = Path.Combine(_dir, "gone.fits");
        var pedestal = new CalibrationResolver.CalGroup(MasterGroupKey.FromFrame(frame), CalibrationResolver.CalTrain.Camera(frame),
            [frame with { Path = path }], IsMaster: true);

        // The digest as it was: a file that is not there hashes as missing, so it is the same on every run.
        var before = new System.IO.Hashing.XxHash128();
        before.Append(System.Text.Encoding.UTF8.GetBytes(
            $"dark:none\nflat:none\nflat-pedestal:{pedestal.Key.Slug()}{pedestal.Train.SlugSuffix()}|master:True\n{path}|missing\ndark-bias:none\n"));

        DatasetSessionLedger.CalibrationDigest(new CalibrationResolver.CalibrationChoice(null, null, pedestal, null))
            .ShouldNotBe(ContentDigest.Format(before.GetCurrentHash()));
    }

    [Fact]
    public void TheLibraryWideDigestItReplaced_WouldHaveInvalidatedTheSession()
    {
        // What the ledger used to do, stated so the difference is on record: any calibration frame
        // anywhere moving changed every session's fingerprint.
        var (session, library) = Archive();
        var digestAll = LibraryWide(library);
        var digestWithout = LibraryWide(library.Where(f => f.Meta.Instrument != "Camera B"));
        digestWithout.ShouldNotBe(digestAll);
        Digest(session, library).ShouldBe(Digest(session, library.Where(f => f.Meta.Instrument != "Camera B")));

        static string LibraryWide(IEnumerable<FrameInfo> frames)
            => string.Join("|", frames.Select(f => f.Path).Order(StringComparer.Ordinal));
    }
}
