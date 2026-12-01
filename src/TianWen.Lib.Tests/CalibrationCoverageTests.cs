using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using nom.tam.fits;
using nom.tam.util;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Calibrate's inspection, headless (#1644), on synthetic headers in memory: the master a lights group takes is the one
/// <see cref="CalibrationResolver.Choose"/> picks, said with its reasons in words, a missing dark or flat said with what fixes it, a master already
/// in the masters folder said to be built, and a light's CALSTAT honoured. No pixel is read.
/// </summary>
public sealed class CalibrationCoverageTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static readonly DateTimeOffset Night = new(2026, 11, 20, 21, 0, 0, TimeSpan.Zero);

    private static FrameInfo Frame(FrameType type, string folder, int index, double exposure, int temperature = -10, int gain = 121, string filter = "", string calStat = "", int days = 0)
    {
        var meta = new ImageMeta(
            Instrument: "Synth Cam",
            ExposureStartTime: Night.AddDays(days).AddMinutes(index),
            ExposureDuration: TimeSpan.FromSeconds(exposure),
            FrameType: type,
            Telescope: "Scope",
            PixelSizeX: 3.76f,
            PixelSizeY: 3.76f,
            FocalLength: 400,
            FocusPos: FocuserPositions.None,
            Filter: filter.Length == 0 ? Filter.None : Filter.Luminance,
            BinX: 1,
            BinY: 1,
            CCDTemperature: temperature,
            SensorType: SensorType.Monochrome,
            BayerOffsetX: 0,
            BayerOffsetY: 0,
            RowOrder: RowOrder.TopDown,
            Latitude: float.NaN,
            Longitude: float.NaN)
        { Gain = (short)gain, ObjectName = "M 33", PreCalibrated = PreCalibration.Parse(calStat) };
        return new FrameInfo($"C:/cap/{folder}/{type}_{index:00}.fits", 100, 100, 1, BitDepth.Float32, meta);
    }

    private static IEnumerable<FrameInfo> Set(FrameType type, string folder, int count, double exposure, int temperature = -10, int gain = 121, string filter = "", int days = 0)
        => Enumerable.Range(0, count).Select(i => Frame(type, folder, i, exposure, temperature, gain, filter, days: days));

    private static List<FrameInfo> Lights(string calStat = "")
        => [.. Enumerable.Range(0, 5).Select(i => Frame(FrameType.Light, "Lights", i, 60, filter: "L", calStat: calStat))];

    private static LightGroupCalibration Group(IEnumerable<FrameInfo> frames, string? mastersFolder = null)
        => CalibrationInspector.Inspect([.. frames], mastersFolder).Groups.ShouldHaveSingleItem();

    [Fact]
    public void TheMasterIsTheOneChooseTakesAndItsReasonsAreInWords()
    {
        var frames = Lights().Concat(Set(FrameType.Dark, "Darks gain 121", 4, 60)).Concat(Set(FrameType.Dark, "Darks gain 212", 4, 60, gain: 212))
            .Concat(Set(FrameType.Dark, "Darks 120 s", 4, 120)).Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "L")).ToList();

        var group = Group(frames);

        // The same pick as the resolver's own, never a second matcher.
        var session = new ImagingSession(string.Empty, string.Empty, "Synth Cam", "M 33", string.Empty, [.. frames.Where(static f => f.FrameType == FrameType.Light)]);
        var chosen = CalibrationResolver.Choose(session, CalibrationResolver.GroupCalibration(frames));
        var dark = group.Of(CalibrationRole.Dark);
        dark.Paths.Order().ShouldBe(chosen.Dark.ShouldNotBeNull().Frames.Select(static f => f.Path).Order());
        dark.State.ShouldBe(CalibrationState.ToBuild);
        dark.Frames.ShouldBe(4);
        dark.Reasons.ShouldContain("gain 121 as the lights");
        dark.Reasons.ShouldContain("−10 °C as the lights");
        dark.Reasons.ShouldContain("exposure 60 s as the lights");
        dark.Reasons.ShouldContain(static reason => reason.StartsWith("shot ", StringComparison.Ordinal));
        dark.Summary.ShouldContain("built when the stack runs");
        group.Of(CalibrationRole.Flat).Reasons.ShouldContain(static reason => reason.StartsWith("filter L", StringComparison.Ordinal) && reason.EndsWith(" as the lights", StringComparison.Ordinal));
        group.Of(CalibrationRole.DarkBias).State.ShouldBe(CalibrationState.NotNeeded);
    }

    [Fact]
    public void ADarkOfAnotherExposureIsScaledAndSaysItNeedsABias()
    {
        var withBias = Lights().Concat(Set(FrameType.Dark, "Darks", 4, 120)).Concat(Set(FrameType.Bias, "Bias", 4, 0)).ToList();
        var scaled = Group(withBias);
        scaled.Of(CalibrationRole.Dark).Reasons.ShouldContain(static reason => reason.Contains("scaled by 0.5", StringComparison.Ordinal));
        var bias = scaled.Of(CalibrationRole.DarkBias);
        bias.State.ShouldBe(CalibrationState.ToBuild);
        bias.Reasons.ShouldContain(static reason => reason.Contains("separates its offset from its thermal signal", StringComparison.Ordinal));

        var withoutBias = Group(Lights().Concat(Set(FrameType.Dark, "Darks", 4, 120)));
        var missing = withoutBias.Of(CalibrationRole.DarkBias);
        missing.State.ShouldBe(CalibrationState.Missing);
        missing.Summary.ShouldContain("goes on unscaled");
        missing.Fix.ShouldContain("Shoot darks at 60 s");
    }

    [Fact]
    public void AMissingFlatIsSaidWithWhatFixesIt()
    {
        var group = Group(Lights().Concat(Set(FrameType.Dark, "Darks", 4, 60)));

        var flat = group.Of(CalibrationRole.Flat);
        flat.State.ShouldBe(CalibrationState.Missing);
        flat.IsChosen.ShouldBeFalse();
        flat.Summary.ShouldContain("no flat for L");
        flat.Fix.ShouldContain("Shoot flats for L");
        group.Summary.ShouldBe("takes dark; no flat");
        group.Missing.Select(static pick => pick.Role).ShouldBe([CalibrationRole.Flat]);
    }

    [Fact]
    public void ADarkNoneOfTheSetsFitsIsMissingAndNamesWhatThereIs()
    {
        // The only dark is another gain, which the stack's strict gain gate refuses.
        var group = Group(Lights().Concat(Set(FrameType.Dark, "Darks", 4, 60, gain: 212)));

        var dark = group.Of(CalibrationRole.Dark);
        dark.State.ShouldBe(CalibrationState.Missing);
        dark.Summary.ShouldContain("none of the 1 dark set(s) fits");
        dark.Summary.ShouldContain("gain 212");
        dark.Fix.ShouldContain("gain 121");
        dark.Fix.ShouldContain("near −10 °C");

        var none = Group(Lights());
        none.Of(CalibrationRole.Dark).Summary.ShouldContain("no darks were shot");
    }

    [Fact]
    public void AFlatOfAnotherFilterIsNotTakenAndTheFlatNearestTheLightsWins()
    {
        // Same optics proven by the cards; the nearer night wins.
        var frames = Lights().Concat(Set(FrameType.Dark, "Darks", 4, 60)).Concat(Set(FrameType.Flat, "Flats near", 4, 2, filter: "L", days: 1))
            .Concat(Set(FrameType.Flat, "Flats far", 4, 2, filter: "L", days: 40)).ToList();

        var flat = Group(frames).Of(CalibrationRole.Flat);

        flat.State.ShouldBe(CalibrationState.ToBuild);
        flat.Paths.ShouldAllBe(static path => path.Contains("Flats near", StringComparison.Ordinal));
        flat.Reasons.ShouldContain("shot a day from the lights");
        flat.Reasons.ShouldContain(static reason => reason.Contains("the cards show the same optics", StringComparison.Ordinal));
        flat.Reasons.ShouldContain("4 frames in one run");
    }

    [Fact]
    public void AFlatTakesItsOffsetFromABias()
    {
        var group = Group(Lights().Concat(Set(FrameType.Dark, "Darks", 4, 60)).Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "L")).Concat(Set(FrameType.Bias, "Bias", 4, 0)));

        var pedestal = group.Of(CalibrationRole.FlatPedestal);

        pedestal.State.ShouldBe(CalibrationState.ToBuild);
        pedestal.Reasons.ShouldContain(static reason => reason.StartsWith("a bias", StringComparison.Ordinal));
        Group(Lights().Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "L"))).Of(CalibrationRole.FlatPedestal).State.ShouldBe(CalibrationState.Missing);
    }

    [Fact]
    public void AMasterAlreadyInTheMastersFolderIsSaidToBeBuiltAndOnlyForTheSameFrames()
    {
        var frames = Lights().Concat(Set(FrameType.Dark, "Darks", 4, 60)).ToList();
        var folder = _folders.Create("masters-").FullName;
        var darkSet = CalibrationResolver.GroupCalibration(frames)[FrameType.Dark].Single();
        var path = Path.Combine(folder, CalibrationInspector.MasterFileName(darkSet, string.Empty));

        // A file of the right name that declares other frames is not the master: the stack rebuilds it.
        WriteMaster(path, "0000000000000000", 4);
        Group(frames, folder).Of(CalibrationRole.Dark).State.ShouldBe(CalibrationState.ToBuild);

        WriteMaster(path, MasterFrameBuilder.InputSetFingerprint(darkSet.Frames), darkSet.Frames.Length);
        var cached = Group(frames, folder).Of(CalibrationRole.Dark);
        cached.State.ShouldBe(CalibrationState.Cached);
        cached.Summary.ShouldContain("already built");
        // No masters folder yet: built when the stack runs.
        Group(frames).Of(CalibrationRole.Dark).State.ShouldBe(CalibrationState.ToBuild);
    }

    private static void WriteMaster(string path, string fingerprint, int count)
    {
        var fits = new Fits();
        var hdu = FitsFactory.HDUFactory(new float[4, 4]);
        hdu.Header.AddValue(MasterFrameBuilder.InputSetFingerprintCard, fingerprint, "");
        hdu.Header.AddValue(MasterFrameBuilder.InputCountCard, count, "");
        fits.AddHDU(hdu);
        using var file = new BufferedFile(path, FileAccess.ReadWrite, FileShare.Read, 16 * 2880);
        fits.Write(file);
        file.Flush();
    }

    [Fact]
    public void ALightWhoseCalstatSaysTheDarkIsAppliedTakesNoDarkAndSaysWhy()
    {
        var library = Set(FrameType.Dark, "Darks", 4, 60).Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "L")).ToList();

        var dark = Group(Lights("D").Concat(library));

        var darkPick = dark.Of(CalibrationRole.Dark);
        darkPick.State.ShouldBe(CalibrationState.PreCalibrated);
        darkPick.Summary.ShouldContain("CALSTAT says the dark is already subtracted (D)");
        dark.Of(CalibrationRole.Flat).IsChosen.ShouldBeTrue();
        dark.PreCalibrated.ShouldBe("D");

        var all = Group(Lights("BDF").Concat(library));
        all.Picks.Count(static pick => pick.IsChosen).ShouldBe(0);
        all.Missing.ShouldBeEmpty("a correction the lights already carry is not a missing one");
        all.Summary.ShouldContain("lights already calibrated (BDF)");
    }

    [Fact]
    public void ACalibrationFrameSaysWhichLightGroupsTakeItAndTheVerbPrintsTheReasons()
    {
        var frames = Lights().Concat(Set(FrameType.Dark, "Darks", 4, 60)).Concat(Set(FrameType.Dark, "Darks gain 212", 4, 60, gain: 212)).ToList();
        var inspection = CalibrationInspector.Inspect(frames);

        var taken = inspection.TakenBy(frames.First(static f => f.Path.Contains("Darks/", StringComparison.Ordinal)).Path);
        taken.ShouldHaveSingleItem().Pick.Role.ShouldBe(CalibrationRole.Dark);
        inspection.TakenBy(frames.First(static f => f.Path.Contains("gain 212", StringComparison.Ordinal)).Path).ShouldBeEmpty("a dark no group takes is said to be taken by none");

        var lines = inspection.Describe().ToList();
        lines[0].ShouldContain("M 33");
        lines.ShouldContain("    because gain 121 as the lights");
        lines.ShouldContain(static line => line.StartsWith("    fix: Shoot flats", StringComparison.Ordinal));
    }
}
