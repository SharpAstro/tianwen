using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Calibrate's inspection, headless (#1644). The master a lights group takes is the one the STACK takes (<see cref="StackCalibration"/>, which
/// <see cref="StackingPipeline"/> runs on), never the dataset bake's: the in-memory tests read the words on synthetic headers, and the stack tests
/// run the real pipeline on small FITS captures where the bake's rule and the stack's differ (a dark of half the exposure, lights at two
/// temperatures, no dark at all) or where there is a choice to get wrong (a warm flat of the night against a cold one weeks old, another filter's flat,
/// dark flats against a bias, another program's finished masters) and assert the inspection names the masters the stack's own log names.
/// </summary>
public sealed class CalibrationCoverageTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static readonly DateTimeOffset Night = new(2026, 11, 20, 21, 0, 0, TimeSpan.Zero);

    private static Filter FilterOf(string filter) => filter switch
    {
        "" => Filter.None,
        "L" => Filter.Luminance,
        "Ha" => Filter.HydrogenAlpha,
        "OIII" => Filter.OxygenIII,
        _ => throw new ArgumentOutOfRangeException(nameof(filter)),
    };

    private static ImageMeta Meta(FrameType type, int index, double exposure, int temperature, int gain, string filter, int days, string calStat = "")
        => new()
        {
            Instrument = "Synth Cam",
            ExposureStartTime = Night.AddDays(days).AddMinutes(index),
            ExposureDuration = TimeSpan.FromSeconds(exposure),
            FrameType = type,
            Telescope = "Scope",
            PixelSizeX = 3.76f,
            PixelSizeY = 3.76f,
            FocalLength = 400,
            FocusPos = FocuserPositions.None,
            Filter = FilterOf(filter),
            BinX = 1,
            BinY = 1,
            CCDTemperature = temperature,
            SensorType = SensorType.Monochrome,
            RowOrder = RowOrder.TopDown,
            Latitude = float.NaN,
            Longitude = float.NaN,
            Gain = (short)gain,
            Offset = 25,
            ObjectName = type == FrameType.Light ? "M 33" : string.Empty,
            PreCalibrated = PreCalibration.Parse(calStat),
        };

    private static FrameInfo Frame(FrameType type, string folder, int index, double exposure, int temperature = -10, int gain = 121, string filter = "", string calStat = "", int days = 0)
        => new($"C:/cap/{folder}/{type}_{index:00}.fits", 100, 100, 1, BitDepth.Float32, Meta(type, index, exposure, temperature, gain, filter, days, calStat));

    private static IEnumerable<FrameInfo> Set(FrameType type, string folder, int count, double exposure, int temperature = -10, int gain = 121, string filter = "", int days = 0)
        => Enumerable.Range(0, count).Select(i => Frame(type, folder, i, exposure, temperature, gain, filter, days: days));

    private static List<FrameInfo> Lights(string calStat = "", string filter = "L", int temperature = -10)
        => [.. Enumerable.Range(0, 5).Select(i => Frame(FrameType.Light, $"Lights {temperature}", i, 60, temperature, filter: filter, calStat: calStat))];

    private static LightGroupCalibration Group(IEnumerable<FrameInfo> frames)
        => CalibrationInspector.Inspect([.. frames]).Groups.ShouldHaveSingleItem();

    [Fact]
    public void TheDarkIsTheStacksAndItsReasonsAreInWords()
    {
        var frames = Lights().Concat(Set(FrameType.Dark, "Darks gain 121", 4, 60)).Concat(Set(FrameType.Dark, "Darks gain 212", 4, 60, gain: 212))
            .Concat(Set(FrameType.Dark, "Darks 120 s", 4, 120)).Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "L")).ToList();

        var group = Group(frames);

        var dark = group.Of(CalibrationRole.Dark);
        dark.Paths.ShouldAllBe(static path => path.Contains("Darks gain 121", StringComparison.Ordinal));
        dark.State.ShouldBe(CalibrationState.ToBuild);
        dark.Frames.ShouldBe(4);
        dark.Reasons.ShouldContain("gain 121 as the lights");
        dark.Reasons.ShouldContain("−10 °C as the lights");
        dark.Reasons.ShouldContain("exposure 60 s as the lights");
        dark.Reasons.ShouldContain(static reason => reason.StartsWith("shot ", StringComparison.Ordinal));
        dark.Summary.ShouldContain("built when the stack runs");
        group.Of(CalibrationRole.Flat).Reasons.ShouldContain(static reason => reason.StartsWith("filter L", StringComparison.Ordinal) && reason.EndsWith(" as the lights", StringComparison.Ordinal));
        var bias = group.Of(CalibrationRole.Bias);
        bias.State.ShouldBe(CalibrationState.NotNeeded);
        bias.Summary.ShouldContain("the dark carries the offset");
    }

    [Fact]
    public void ADarkOfHalfTheExposureGoesOnUnscaledAndSaysSo()
    {
        var group = Group(Lights().Concat(Set(FrameType.Dark, "Darks", 4, 30)).Concat(Set(FrameType.Bias, "Bias", 4, 0)));

        var dark = group.Of(CalibrationRole.Dark);
        dark.IsChosen.ShouldBeTrue();
        dark.Reasons.ShouldContain(static reason => reason.Contains("it is not scaled", StringComparison.Ordinal) && reason.Contains("50 %", StringComparison.Ordinal));
        dark.Reasons.ShouldNotContain(static reason => reason.Contains("scaled by", StringComparison.Ordinal));
        group.Of(CalibrationRole.Bias).State.ShouldBe(CalibrationState.NotNeeded, "the stack takes no bias beside a dark");
    }

    [Fact]
    public void WithNoDarkTheBiasStandsInAndWithNeitherTheGroupIsToldWhatFixesIt()
    {
        var withBias = Group(Lights().Concat(Set(FrameType.Bias, "Bias", 4, 0)).Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "L")));

        var bias = withBias.Of(CalibrationRole.Bias);
        bias.State.ShouldBe(CalibrationState.ToBuild);
        bias.Paths.ShouldAllBe(static path => path.Contains("/Bias/", StringComparison.Ordinal));
        bias.Reasons.ShouldContain("no dark fits the lights, so the bias takes their offset out before the flat divides");
        withBias.Summary.ShouldBe("takes flat, flat offset, bias; no dark");

        var neither = Group(Lights().Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "L")));
        var missing = neither.Of(CalibrationRole.Bias);
        missing.State.ShouldBe(CalibrationState.Missing);
        missing.Summary.ShouldContain("draws its own shape on the sky as a gradient");
        missing.Fix.ShouldContain("Shoot darks at the lights' exposure, or a bias");
    }

    [Fact]
    public void AMissingFlatIsSaidWithWhatFixesIt()
    {
        var group = Group(Lights().Concat(Set(FrameType.Dark, "Darks", 4, 60)));

        var flat = group.Of(CalibrationRole.Flat);
        flat.State.ShouldBe(CalibrationState.Missing);
        flat.IsChosen.ShouldBeFalse();
        flat.Summary.ShouldContain("no flat for L");
        flat.Summary.ShouldContain("no flats were shot");
        flat.Fix.ShouldContain("Shoot flats for L");
        group.Summary.ShouldBe("takes dark; no flat");
        group.Missing.Select(static pick => pick.Role).ShouldBe([CalibrationRole.Flat]);
    }

    [Fact]
    public void AFlatOfAnotherFilterIsTakenByNoLights_AndThatIsSaidWithItsFix()
    {
        var group = Group(Lights(filter: "Ha").Concat(Set(FrameType.Dark, "Darks", 4, 60)).Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "OIII")).Concat(Set(FrameType.Bias, "Bias", 4, 0)));

        var flat = group.Of(CalibrationRole.Flat);
        flat.State.ShouldBe(CalibrationState.Missing, "the stack refuses it, as the bake does");
        flat.Summary.ShouldBe("no flat for H-Alpha: the flats here are for OIII, and another filter's dust and shading are not the lights'");
        flat.Fix.ShouldStartWith("Shoot flats for H-Alpha on this optical train");
        flat.Fix.ShouldContain("If that is the same filter under another name");
        group.NeedsAttention.ShouldHaveSingleItem().Role.ShouldBe(CalibrationRole.Flat);
        group.Summary.ShouldBe("takes dark; no flat");

        // Flats of the right filter that cannot be taken for another reason are not said to be another filter's.
        var others = Group(Lights(filter: "Ha").Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "Ha").Select(static flat => flat with { Width = 50 })));
        others.Of(CalibrationRole.Flat).Summary.ShouldContain("none of the 1 flat set(s) is of the lights' camera and frame size");
        others.Of(CalibrationRole.Flat).Fix.ShouldNotContain("under another name");
    }

    [Fact]
    public void AFlatOfAnotherTelescopeIsSaidWithItsFix_AndOneThatStatesNoFilterIsTakenToFit()
    {
        static FrameInfo Through(FrameInfo flat, string telescope, int focalLength) => flat with { Meta = flat.Meta with { Telescope = telescope, FocalLength = focalLength } };

        var other = Group(Lights().Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "L").Select(static flat => Through(flat, "Refractor", 700)))).Of(CalibrationRole.Flat);
        other.Reasons.ShouldContain("through Refractor at 700 mm, not the lights' Scope at 400 mm: no flat of their telescope fits, so the stack divides by this one");
        other.Fix.ShouldContain("Shoot flats for L");
        other.Fix.ShouldContain("through Scope at 400 mm");
        other.NeedsAttention.ShouldBeTrue();

        var own = Group(Lights().Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "L"))).Of(CalibrationRole.Flat);
        own.Reasons.ShouldContain("through Scope at 400 mm as the lights");
        own.Fix.ShouldBeEmpty();

        // What says nothing is no other filter's and no other telescope's: nothing a person must act on.
        var silent = Group(Lights().Concat(Set(FrameType.Flat, "Flats", 4, 2).Select(static flat => Through(flat, "", -1)))).Of(CalibrationRole.Flat);
        silent.Reasons.ShouldContain(static reason => reason.StartsWith("filter not stated on the flat, so it is taken to be the lights'", StringComparison.Ordinal));
        silent.Reasons.ShouldContain("telescope not stated on one side, so it is taken to match");
        silent.Fix.ShouldBeEmpty();
        silent.NeedsAttention.ShouldBeFalse();
    }

    [Fact]
    public void AFlatIsSaidByItsDaysFromTheLightsAndNeverByItsTemperature()
    {
        // The night's own, shot with the cooler off, beside a cold set of three weeks before.
        var warm = Group(Lights().Concat(Set(FrameType.Flat, "Night", 4, 2, temperature: 22, filter: "L")).Concat(Set(FrameType.Flat, "Old", 4, 2, filter: "L", days: -21))).Of(CalibrationRole.Flat);
        warm.Paths.ShouldAllBe(static path => path.Contains("/Night/", StringComparison.Ordinal));
        warm.Reasons.ShouldContain("shot with the lights");
        warm.Reasons.ShouldNotContain(static reason => reason.Contains("°C", StringComparison.Ordinal));

        // One group of two nights takes one flat, and is told how far it lies from the other's lights.
        IEnumerable<FrameInfo> later = Enumerable.Range(0, 3).Select(static i => Frame(FrameType.Light, "Later", i, 60, filter: "L", days: 20));
        var twoNights = Group(Lights().Concat(later).Concat(Set(FrameType.Flat, "Night", 4, 2, filter: "L")).Concat(Set(FrameType.Flat, "Later flats", 4, 3, filter: "L", days: 20))).Of(CalibrationRole.Flat);
        twoNights.Paths.ShouldAllBe(static path => path.Contains("/Night/", StringComparison.Ordinal), "five of the eight lights are of that night");
        twoNights.Reasons.ShouldContain("shot with the lights of one night; others are up to 20 days away");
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

        Group(Lights()).Of(CalibrationRole.Dark).Summary.ShouldContain("no darks were shot");
        Group(Lights().Concat(Set(FrameType.Dark, "Darks", 1, 60))).Of(CalibrationRole.Dark).Summary.ShouldContain("the darks make no set of two frames or more");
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
    public void LightsAtTwoTemperaturesAreTwoGroupsEachWithItsOwnDarkAndATooSmallGroupIsSaidToBeLeftOut()
    {
        var frames = Lights(temperature: -10).Concat(Lights(temperature: -12))
            .Concat(Set(FrameType.Dark, "Darks -10", 4, 60, temperature: -10)).Concat(Set(FrameType.Dark, "Darks -12", 4, 60, temperature: -12))
            .Concat([Frame(FrameType.Light, "Lights -5", 0, 60, -5, filter: "L")]).ToList();

        var inspection = CalibrationInspector.Inspect(frames);

        inspection.Groups.Length.ShouldBe(2, "the stack splits lights per rounded degree");
        inspection.Groups.Select(static group => group.Of(CalibrationRole.Dark).Name).Order().ShouldBe(["60 s · −10 °C · gain 121", "60 s · −12 °C · gain 121"]);
        inspection.Groups.Select(static group => group.Heading).Distinct().Count().ShouldBe(2, "two groups of one heading are told apart");
        inspection.LeftOut.ShouldHaveSingleItem().ShouldContain("1 light(s), left out of the stack");
    }

    [Fact]
    public void ALightWhoseCalstatSaysTheDarkIsAppliedTakesNoDarkAndSaysWhy()
    {
        var library = Set(FrameType.Dark, "Darks", 4, 60).Concat(Set(FrameType.Flat, "Flats", 4, 2, filter: "L")).Concat(Set(FrameType.Bias, "Bias", 4, 0)).ToList();

        var dark = Group(Lights("D").Concat(library));

        var darkPick = dark.Of(CalibrationRole.Dark);
        darkPick.State.ShouldBe(CalibrationState.PreCalibrated);
        darkPick.Summary.ShouldContain("CALSTAT says the dark is already subtracted (D)");
        dark.Of(CalibrationRole.Flat).IsChosen.ShouldBeTrue();
        dark.Of(CalibrationRole.Bias).State.ShouldBe(CalibrationState.PreCalibrated, "with the dark out there is no offset left for a bias to take");
        dark.PreCalibrated.ShouldBe("D");

        var all = Group(Lights("BDF").Concat(library));
        all.Picks.Where(static pick => pick.Role != CalibrationRole.FlatPedestal).Count(static pick => pick.IsChosen).ShouldBe(0);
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

    // ---- The stack's own pick, read off its log, against the inspection's ----

    public static TheoryData<string> Captures() => ["another filter's flat", "another program's flat of another filter", "a warm flat of the night against a cold one weeks old", "a dark of half the exposure", "lights at two temperatures", "no dark, a bias",
        "warm flats with dark flats a degree off and a bias at their own", "another program's masters"];

    // Writes a capture whose calibration the bake's rule (CalibrationResolver.Choose) and the stack's would answer differently, or where there is a choice to get wrong.
    private static void WriteCapture(string root, string capture)
    {
        switch (capture)
        {
            case "another filter's flat":
                // Neither divides by it; until 2026-12-29 the stack did.
                WriteSet(root, "LIGHT", FrameType.Light, 5, 60, -10, "Ha");
                WriteSet(root, "DARK", FrameType.Dark, 3, 60, -10);
                WriteSet(root, "FLAT", FrameType.Flat, 3, 2, -10, "OIII");
                break;
            case "another program's flat of another filter":
                WriteSet(root, "LIGHT", FrameType.Light, 5, 60, -10, "Ha");
                WriteSet(root, "DARK", FrameType.Dark, 3, 60, -10);
                WriteSet(root, "MASTER", FrameType.Flat, 1, 2, -10, "OIII", finished: true);
                break;
            case "a warm flat of the night against a cold one weeks old":
                // Both rank by days first (CalibrationResolver.FlatRank); until 2026-12-29 the stack took the cold one.
                WriteSet(root, "LIGHT", FrameType.Light, 5, 60, -10, "L");
                WriteSet(root, "FLAT/night", FrameType.Flat, 3, 2, 5, "L");
                WriteSet(root, "FLAT/old", FrameType.Flat, 3, 2, -10, "L", days: -18);
                WriteSet(root, "BIAS", FrameType.Bias, 3, 0, -10);
                break;
            case "a dark of half the exposure":
                // Choose scales it with a bias; the stack takes it as it is.
                WriteSet(root, "LIGHT", FrameType.Light, 5, 60, -10, "L");
                WriteSet(root, "DARK", FrameType.Dark, 3, 30, -10);
                WriteSet(root, "BIAS", FrameType.Bias, 3, 0, -10);
                break;
            case "lights at two temperatures":
                // Choose matches one session on its median; the stack splits per degree and matches each.
                WriteSet(root, "LIGHT/cold", FrameType.Light, 5, 60, -12, "L");
                WriteSet(root, "LIGHT/warm", FrameType.Light, 5, 60, -10, "L");
                WriteSet(root, "DARK/cold", FrameType.Dark, 3, 60, -12);
                WriteSet(root, "DARK/warm", FrameType.Dark, 3, 60, -10);
                break;
            case "warm flats with dark flats a degree off and a bias at their own":
                WriteSet(root, "LIGHT", FrameType.Light, 5, 60, -10, "L");
                WriteSet(root, "FLAT", FrameType.Flat, 3, 2, 22, "L");
                WriteSet(root, "DARKFLAT", FrameType.DarkFlat, 3, 2, 21);
                WriteSet(root, "BIAS", FrameType.Bias, 3, 0, 22);
                break;
            case "another program's masters":
                WriteSet(root, "LIGHT", FrameType.Light, 5, 60, -10, "L");
                WriteSet(root, "MASTER", FrameType.Dark, 1, 60, -10, finished: true);
                WriteSet(root, "MASTER", FrameType.Flat, 1, 2, 22, "L", finished: true);
                // Raw flats of another month, colder: the finished one is of the night.
                WriteSet(root, "FLAT", FrameType.Flat, 3, 2, -10, "L", days: -30);
                break;
            default:
                // Choose takes no bias for the lights; the stack lets one stand in for the missing dark.
                WriteSet(root, "LIGHT", FrameType.Light, 5, 60, -10, "L");
                WriteSet(root, "FLAT", FrameType.Flat, 3, 2, -10, "L");
                WriteSet(root, "BIAS", FrameType.Bias, 3, 0, -10);
                break;
        }
    }

    private static void WriteSet(string root, string folder, FrameType type, int count, double exposure, int temperature, string filter = "", int days = 0, bool finished = false)
    {
        var dir = Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(dir);
        for (var i = 0; i < count; i++)
        {
            const int Width = 48, Height = 32;
            var level = type switch { FrameType.Flat => 2000f, FrameType.Light => 600f, FrameType.Dark => 320f, _ => 300f };
            var pixels = new float[Height, Width];
            var random = new Random((int)type * 1000 + temperature * 10 + i);
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    pixels[y, x] = level + (float)random.NextDouble() * 8f;
                }
            }

            new Image(data: [pixels], bitDepth: BitDepth.Int16, maxValue: 4095f, minValue: 0f, pedestal: 0f, imageMeta: Meta(type, i, exposure, temperature, 121, filter, days))
                .WriteToFitsFile(Path.Combine(dir, $"{type}_{temperature}_{i:00}.fits"), null, finished ? FinishedCards(type) : null);
        }
    }

    // The cards that make a frame another program's master, as N.I.N.A.'s users have them from Astro Pixel Processor.
    private static Dictionary<string, (object Value, string Comment)> FinishedCards(FrameType type)
        => new[] { "FRAMETYP", "IMAGETYP" }.ToDictionary(static card => card, card => ((object)$"MASTER{type.ToString().ToUpperInvariant()}", string.Empty));

    // What the stack took for each group, as its log names it: the dark, the flat, the bias standing in, and the flat's pedestal.
    private static Dictionary<string, (string Dark, string Flat, string Bias)> StackPicks(string[] messages)
    {
        var picks = new Dictionary<string, (string Dark, string Flat, string Bias)>(StringComparer.Ordinal);
        string? group = null;
        foreach (var message in messages)
        {
            if (Regex.Match(message, @"^=== Light group: (\S+) \(") is { Success: true } heading)
            {
                group = heading.Groups[1].Value;
                picks[group] = ("NONE", "NONE", "-");
            }
            else if (group is not null && Regex.Match(message, @"^\s+(dark|flat|bias) master: (\S+)") is { Success: true } line)
            {
                var (dark, flat, bias) = picks[group];
                picks[group] = line.Groups[1].Value switch
                {
                    "dark" => (line.Groups[2].Value, flat, bias),
                    "flat" => (dark, line.Groups[2].Value, bias),
                    _ => (dark, flat, line.Groups[2].Value),
                };
            }
        }

        return picks;
    }

    // Each flat master's pedestal as the stack's log names it: the pedestal line is said while the flat is built, before the line that names its file.
    private static Dictionary<string, string> StackPedestals(string[] messages)
    {
        var pedestals = new Dictionary<string, string>(StringComparer.Ordinal);
        string? pending = null;
        foreach (var message in messages)
        {
            if (Regex.Match(message, @"^\s+flat pedestal: (\S+)") is { Success: true } pedestal)
            {
                pending = pedestal.Groups[1].Value;
            }
            else if (pending is not null && Regex.Match(message, @"^\s+built (master_\S+\.fits)") is { Success: true } built)
            {
                pedestals[built.Groups[1].Value] = pending;
                pending = null;
            }
        }

        return pedestals;
    }

    private static string SlugOrNone(CalibrationPick pick) => pick.IsChosen ? pick.MasterSlug : "NONE";

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Captures))]
    public async Task TheInspectionNamesTheMastersTheStackTakes(string capture)
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        Directory.Delete(workspace.LightsDir);
        WriteCapture(workspace.RootDir, capture);
        var options = new StackingOptions(workspace.RootDir, workspace.OutputDir);
        var log = new RecordingLogger();

        await foreach (var _ in new StackingPipeline(options, log, catalogDb: null).RunAsync(ct))
        {
        }

        var stack = StackPicks(log.Messages);
        var scan = await StackingPipeline.ScanFramesAsync(workspace.RootDir, workspace.OutputDir, false, false, [], ct);
        var inspection = CalibrationInspector.Inspect(scan.Frames, options, finished: scan.Masters);
        foreach (var line in inspection.Describe())
        {
            output.WriteLine(line);
        }

        inspection.Groups.Select(static group => group.Slug).Order().ShouldBe(stack.Keys.Order(), "the inspection's groups are the groups the stack stacked");
        foreach (var group in inspection.Groups)
        {
            var (dark, flat, bias) = stack[group.Slug];
            SlugOrNone(group.Of(CalibrationRole.Dark)).ShouldBe(dark, $"{capture}: the dark of {group.Slug}");
            SlugOrNone(group.Of(CalibrationRole.Flat)).ShouldBe(flat, $"{capture}: the flat of {group.Slug}");
            var biasPick = group.Of(CalibrationRole.Bias);
            (biasPick.State == CalibrationState.NotNeeded ? "-" : SlugOrNone(biasPick)).ShouldBe(bias, $"{capture}: the bias of {group.Slug}");
            if (group.Of(CalibrationRole.Flat) is { IsChosen: true } chosenFlat && group.Of(CalibrationRole.FlatPedestal).State != CalibrationState.NotNeeded)
            {
                var pedestals = StackPedestals(log.Messages);
                var flatFile = pedestals.Keys.Single(file => file.StartsWith("master_" + chosenFlat.MasterSlug, StringComparison.Ordinal));
                SlugOrNone(group.Of(CalibrationRole.FlatPedestal)).ShouldBe(pedestals[flatFile], $"{capture}: the flat pedestal of {group.Slug}");
            }
        }

        // The choice itself, where there is one to get wrong.
        switch (capture)
        {
            case "another filter's flat" or "another program's flat of another filter":
                inspection.Groups.Single().Of(CalibrationRole.Flat).IsMissing.ShouldBeTrue();
                log.Messages.ShouldContain(static message => message.Contains("no flat for the lights' filter (HydrogenAlpha)", StringComparison.Ordinal)
                    && message.Contains("the flats here are for OxygenIII", StringComparison.Ordinal)
                    && message.Contains("--expect <old name> --overwrite-existing", StringComparison.Ordinal), "a night that goes without its flat says so, why, and how to rename a filter");
                break;
            case "a warm flat of the night against a cold one weeks old":
                inspection.Groups.Single().Of(CalibrationRole.Flat).Name.ShouldContain("5 °C");
                break;
            case "warm flats with dark flats a degree off and a bias at their own":
                inspection.Groups.Single().Of(CalibrationRole.FlatPedestal).MasterSlug.ShouldStartWith("darkflat");
                break;
            case "another program's masters":
                var finished = inspection.Groups.Single();
                foreach (var role in new[] { CalibrationRole.Dark, CalibrationRole.Flat })
                {
                    finished.Of(role).Paths.ShouldHaveSingleItem().ShouldContain("MASTER", Case.Sensitive);
                }

                break;
        }

        // The masters the stack just built are in its masters folder, under the names the inspection asks for.
        var built = CalibrationInspector.Inspect(scan.Frames, options, Path.Combine(workspace.OutputDir, "masters"), scan.Masters);
        built.Groups.SelectMany(static group => group.Picks).Where(static pick => pick.MasterSlug.Length > 0)
            .ShouldAllBe(static pick => pick.State == CalibrationState.Cached, "every master the stack built is said to be in the masters folder");
        CalibrationInspector.Inspect(scan.Frames, options, _folders.Create("empty-").FullName, scan.Masters).Groups.SelectMany(static group => group.Picks)
            .ShouldAllBe(static pick => pick.State != CalibrationState.Cached, "a folder without them says each is built when the stack runs");
    }
}
