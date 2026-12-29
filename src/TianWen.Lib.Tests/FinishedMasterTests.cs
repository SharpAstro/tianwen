using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using nom.tam.fits;
using nom.tam.util;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Another program's finished calibration masters in <c>tianwen stack</c> (#682). Each is taken as it is, brought to the raw frames' scale and colour
/// pattern, and stands beside the masters we build in the one choice (<see cref="StackCalibration.PlanSets"/>). The files here are written with the
/// cards of Astro Pixel Processor (APP), as read off the owner's archive; what they come to is held against the master we build of the raw frames.
/// </summary>
public sealed class FinishedMasterTests(ITestOutputHelper output) : IDisposable
{
    private const int Size = 32;
    private const float Bias = 800f;
    private static readonly DateTimeOffset Night = new(2026, 5, 18, 0, 0, 0, TimeSpan.Zero);
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    // The offset every frame carries, the warm photosites of a dark, and the shape and the colours of a flat (RGGB).
    private static float DarkAt(int x, int y) => Bias + (((x * 7) + (y * 13)) % 50) + (x % 11 == 3 && y % 7 == 2 ? 900f : 0f);

    private static float ShapeAt(int x, int y) => 1f - (0.2f * (((x - (Size / 2f)) * (x - (Size / 2f))) + ((y - (Size / 2f)) * (y - (Size / 2f)))) / (Size * Size / 2f));

    private static float ColourAt(int x, int y) => (x & 1, y & 1) switch { (0, 0) => 0.45f, (1, 1) => 0.7f, _ => 1f };

    private static float[,] Pixels(Func<int, int, float> at)
    {
        var pixels = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                pixels[y, x] = at(x, y);
            }
        }

        return pixels;
    }

    // Raw frames of the camera, sixteen bits a sample; or a file with another word for its kind.
    private static void WriteRaw(string root, FrameType type, double exposure, Func<int, int, float> at, int count = 3, double days = 0, BitDepth depth = BitDepth.Int16, string? stated = null,
        string target = "M 8")
    {
        var cards = stated is null ? null : new[] { "FRAMETYP", "IMAGETYP" }.ToDictionary(static card => card, card => ((object)stated, string.Empty));
        var folder = Path.Combine(root, type.ToString());
        Directory.CreateDirectory(folder);
        for (var i = 0; i < count; i++)
        {
            var meta = new ImageMeta
            {
                Instrument = "Synth",
                ExposureStartTime = Night.AddDays(days).AddMinutes(i),
                ExposureDuration = TimeSpan.FromSeconds(exposure),
                FrameType = type,
                PixelSizeX = 3.76f,
                PixelSizeY = 3.76f,
                FocalLength = 400,
                BinX = 1,
                BinY = 1,
                CCDTemperature = -5f,
                SensorType = SensorType.RGGB,
                ObjectName = type is FrameType.Light ? target : "",
                Gain = 100,
                Offset = 25,
            };
            new Image(data: [Pixels(at)], bitDepth: depth, maxValue: 65535f, minValue: 0f, pedestal: 0f, imageMeta: meta).WriteToFitsFile(Path.Combine(folder, $"{stated ?? type.ToString()}_{days:0}_{i}.fits"), null, cards);
        }
    }

    // A master as APP writes it: its kind in CALFRAME, no IMAGETYP, no capture date, a gain with a decimal point. From 0 to 1 as floats, or
    // before its version 1.083 the raw frames' numbers in sixteen bits.
    internal static string WriteFinished(string root, string name, string kind, double exposure, Func<int, int, float> at, string pattern = "RGGB", double days = 0, bool sixteenBits = false,
        string instrument = "Synth")
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, name + ".fits");
        var fits = new Fits();
        var pixels = Pixels(at);
        var hdu = FitsFactory.HDUFactory(sixteenBits ? Shorts(pixels) : pixels);
        if (sixteenBits)
        {
            hdu.Header.AddValue("BZERO", 32768.0, "offset data range to that of unsigned short");
            hdu.Header.AddValue("BSCALE", 1.0, "scaling to 16bit");
        }

        hdu.Header.AddValue("DATE", Night.AddDays(days).AddHours(10).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), "creation date of " + kind);
        hdu.Header.AddValue("SOFTWARE", "Astro Pixel Processor by Aries Productions", "software");
        hdu.Header.AddValue("CALFRAME", kind, "");
        hdu.Header.AddValue("INSTRUME", instrument, "");
        hdu.Header.AddValue("CFAIMAGE", pattern, "");
        hdu.Header.AddValue("EXPTIME", exposure, "");
        hdu.Header.AddValue("GAIN", 100.0, "");
        hdu.Header.AddValue("FILTNUM", 1, "");
        hdu.Header.AddValue("FILT-1", "RGB", "");
        if (kind != "BadPixelMap")
        {
            hdu.Header.AddValue("NUMFRAME", 40, "");
        }

        fits.AddHDU(hdu);
        using var file = new BufferedFile(path, FileAccess.ReadWrite, FileShare.Read, 16 * 2880);
        fits.Write(file);
        file.Flush();
        file.Close();
        return path;
    }

    private static short[,] Shorts(float[,] pixels)
    {
        var shorts = new short[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                shorts[y, x] = (short)(MathF.Round(pixels[y, x]) - 32768f);
            }
        }

        return shorts;
    }

    private string NewCapture() => Path.Combine(_folders.Create("finished-").FullName, "night");

    // The masters a run makes ready for a capture, by the kind each is of.
    private async Task<(ILookup<string, Image> Masters, StackingPipeline Run, RecordingLogger Log)> MastersOfAsync(string capture, ImmutableArray<FrameReassignment> reassigned = default)
    {
        var log = new RecordingLogger();
        var outputDir = Path.Combine(capture, "output");
        var run = new StackingPipeline(new StackingOptions(capture, outputDir) { MastersOnly = true, Reassigned = reassigned.IsDefault ? [] : reassigned }, log, catalogDb: null);
        await foreach (var _ in run.RunAsync(TestContext.Current.CancellationToken))
        {
        }

        foreach (var line in log.Messages)
        {
            output.WriteLine(line);
        }

        return (run.Masters.ToLookup(static made => made.Kind, made => Read(Path.Combine(outputDir, "masters", made.File))), run, log);
    }

    private static Image Read(string path)
    {
        Image.TryReadFitsFile(path, out var image).ShouldBeTrue();
        return image.ShouldNotBeNull();
    }

    private static float LargestDifference(Image a, Image b)
    {
        var (one, other) = (a.GetChannelArray(0), b.GetChannelArray(0));
        var largest = 0f;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                largest = MathF.Max(largest, MathF.Abs(one[y, x] - other[y, x]));
            }
        }

        return largest;
    }

    private static async Task<CalibrationInspection> InspectAsync(string capture, ImmutableArray<FrameReassignment> reassigned = default)
    {
        var outputDir = Path.Combine(capture, "output");
        var scan = await StackingPipeline.ScanFramesAsync(capture, outputDir, includeIntegrations: false, includeSuspectedCloud: false, reassigned, TestContext.Current.CancellationToken);
        return CalibrationInspector.Inspect(scan.Frames, new StackingOptions(capture, outputDir), finished: scan.Masters);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EachFinishedMasterIsTheOneWeWouldHaveBuiltOfItsFrames(bool sixteenBits)
    {
        var (raw, finished) = (NewCapture(), NewCapture());
        var dividedBy = sixteenBits ? 1f : 65535f;
        static float Flat(int x, int y) => Bias + (40000f * ShapeAt(x, y) * ColourAt(x, y));
        foreach (var capture in new[] { raw, finished })
        {
            WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        }

        WriteRaw(raw, FrameType.Bias, 0, static (_, _) => Bias);
        WriteRaw(raw, FrameType.Dark, 60, DarkAt);
        WriteRaw(raw, FrameType.Flat, 1, Flat);
        // The other program had taken the offset out of the flat before it combined it.
        WriteFinished(finished, "MD-IG_100.0", "MasterDark", 60, (x, y) => DarkAt(x, y) / dividedBy, sixteenBits: sixteenBits);
        WriteFinished(finished, "MF-IG_100.0", "MasterFlat", 1, (x, y) => (Flat(x, y) - Bias) / dividedBy, sixteenBits: sixteenBits);

        var (ours, _, _) = await MastersOfAsync(raw);
        var (theirs, _, _) = await MastersOfAsync(finished);

        foreach (var (kind, off) in new[] { ("Dark", 0.02f), ("Flat", 1e-4f) })
        {
            var (built, taken) = (ours[kind].ShouldHaveSingleItem(), theirs[kind].ShouldHaveSingleItem());
            LargestDifference(built, taken).ShouldBeLessThan(off, kind);
            taken.ImageMeta.SensorType.ShouldBe(SensorType.RGGB, kind);
        }

        var group = (await InspectAsync(finished)).Groups.ShouldHaveSingleItem();
        group.Summary.ShouldBe("takes dark, flat");
        group.Of(CalibrationRole.FlatPedestal).Summary.ShouldBe("the flat is finished: the program that made it took its offset out");
        var flat = group.Of(CalibrationRole.Flat);
        flat.Paths.ShouldHaveSingleItem().ShouldEndWith("MF-IG_100.0.fits");
        flat.Frames.ShouldBe(40, "as its header counts them");
        flat.Summary.ShouldContain("a finished master of another program, taken as it is when the stack runs");
        flat.Reasons.ShouldContain("40 frames in MF-IG_100.0.fits");
    }

    [Fact(Timeout = 60_000)]
    public async Task AFlatIsReadOnTheColourPatternOfTheFramesItDivides()
    {
        // Three of the owner's flats say GBRG over an RGGB sensor (FinishedMaster.On).
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        WriteFinished(capture, "MF-IG", "MasterFlat", 1, static (x, y) => ColourAt(x, y), pattern: "GBRG");

        var flat = (await MastersOfAsync(capture)).Masters["Flat"].ShouldHaveSingleItem();
        // And the dataset bake reads it so too.
        var scan = await StackingPipeline.ScanFramesAsync(capture, Path.Combine(capture, "output"), includeIntegrations: false, includeSuspectedCloud: false, reassigned: [], TestContext.Current.CancellationToken);
        var baked = await CalibrationResolver.ResolveAsync(new ImagingSession(capture, "night", "Synth", "M 8", "", [.. scan.Frames]), CalibrationResolver.GroupCalibration(scan.Masters),
            new MasterCache(Path.Combine(capture, "output", "bake")), cancellationToken: TestContext.Current.CancellationToken);

        foreach (var (even, by) in new[] { (flat, "the stack"), (baked.ShouldNotBeNull().Flat.ShouldNotBeNull(), "the bake") })
        {
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    even[0, y, x].ShouldBe(1f, 1e-4f, $"an even flat divides nothing, at {x}, {y} in {by}");
                }
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task AFinishedFlatLosesItsDropletsAsOneOfOursDoes_AndKeepsItsDust()
    {
        // Condensation that held still during the flat run is told by its shape, a bright core in a darker ring (FlatDefects). Dust only darkens, and
        // darkens the lights as well.
        static float Flat(int x, int y) => ShapeAt(x, y) * ColourAt(x, y) * ((x, y) switch
        {
            (13 or 14, 13 or 14) => 1.6f,
            (>= 12 and <= 15, >= 12 and <= 15) => 0.4f,
            (22, 9) => 0.5f,
            _ => 1f,
        });
        var (raw, finished) = (NewCapture(), NewCapture());
        foreach (var capture in new[] { raw, finished })
        {
            WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        }

        WriteRaw(raw, FrameType.Bias, 0, static (_, _) => Bias);
        WriteRaw(raw, FrameType.Flat, 1, static (x, y) => Bias + (30000f * Flat(x, y)));
        WriteFinished(finished, "MF-IG", "MasterFlat", 1, static (x, y) => Flat(x, y) / 2f);

        var ours = (await MastersOfAsync(raw)).Masters["Flat"].ShouldHaveSingleItem();
        var (theirs, _, log) = await MastersOfAsync(finished);
        var taken = theirs["Flat"].ShouldHaveSingleItem();

        LargestDifference(ours, taken).ShouldBeLessThan(1e-4f, "one flat, whichever program combined it");
        // Each against a photosite of its own colour beside the defect.
        (taken[0, 13, 13] / taken[0, 13, 17]).ShouldBe(1f, 0.05f, "the droplet's core");
        (taken[0, 12, 13] / taken[0, 10, 13]).ShouldBe(1f, 0.05f, "the droplet's ring");
        (taken[0, 9, 22] / taken[0, 9, 20]).ShouldBe(0.5f, 0.03f, "the dust");
        log.Messages.ShouldContain(static line => line.Contains("16 photosites in 1 groups repaired from their neighbours"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AFinishedBiasStandsInWhereThereIsNoDark_AndIsTheFlatsOffset()
    {
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        WriteRaw(capture, FrameType.Flat, 1, static (x, y) => Bias + (20000f * ShapeAt(x, y)));
        WriteFinished(capture, "MB-IG", "MasterBias", 0, static (_, _) => Bias / 65535f);

        var (masters, _, _) = await MastersOfAsync(capture);

        masters["Bias"].ShouldHaveSingleItem()[0, 5, 5].ShouldBe(Bias, 0.02f);
        var flat = masters["Flat"].ShouldHaveSingleItem();
        (flat[0, 0, 0] / flat[0, Size / 2, Size / 2]).ShouldBe(ShapeAt(0, 0) / ShapeAt(Size / 2, Size / 2), 5e-4f);
        (await InspectAsync(capture)).Groups.ShouldHaveSingleItem().Summary.ShouldBe("takes flat, flat offset, bias; no dark");
    }

    [Fact(Timeout = 60_000)]
    public async Task TwoNightsTakeEachItsOwn_InAFileOfItsOwn()
    {
        // Two flats of one exposure and gain have one configuration, which is what a master's file is named by.
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5, days: 10, target: "M 20");
        WriteFinished(capture, "MF-IG-session_1", "MasterFlat", 1, ShapeAt);
        WriteFinished(capture, "MF-IG-session_2", "MasterFlat", 1, static (_, _) => 0.5f, days: 10);

        var (masters, run, _) = await MastersOfAsync(capture);

        run.Masters.Select(static made => made.File).ShouldBe(["master_flat_1s_nofilter_g100_finished.fits", "master_flat_1s_nofilter_g100_finished-2.fits"], ignoreOrder: true);
        masters["Flat"].Select(static flat => flat[0, 0, 0] < 0.99f).ShouldBe([true, false], ignoreOrder: true);
        (await InspectAsync(capture)).Groups.Select(static group => (group.Heading[..4].Trim(), Path.GetFileName(group.Of(CalibrationRole.Flat).Paths.Single())))
            .ShouldBe([("M 8", "MF-IG-session_1.fits"), ("M 20", "MF-IG-session_2.fits")], ignoreOrder: true);
    }

    [Fact(Timeout = 60_000)]
    public async Task OneThatNothingTakesIsNotRead()
    {
        // The masters another program made of these very frames lie beside them in many a folder: the frames go first.
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        WriteRaw(capture, FrameType.Dark, 60, DarkAt);
        WriteRaw(capture, FrameType.Flat, 1, static (x, y) => Bias + (20000f * ShapeAt(x, y)));
        WriteFinished(capture, "MD-IG", "MasterDark", 60, static (x, y) => DarkAt(x, y) / 65535f);
        WriteFinished(capture, "MF-IG", "MasterFlat", 1, ShapeAt);

        var (_, run, log) = await MastersOfAsync(capture);

        run.Masters.Select(static made => made.File).ShouldAllBe(static file => !file.Contains("finished", StringComparison.Ordinal));
        run.Masters.Count.ShouldBe(2);
        log.Messages.ShouldContain("[scan] 2 finished master(s) of another program (1 Dark, 1 Flat): one that the lights or a flat take is used as it is");
        log.Messages.ShouldNotContain(static line => line.Contains("loaded directly", StringComparison.Ordinal));
    }

    [Fact(Timeout = 60_000)]
    public async Task AFinishedDarkFlatIsTakenOutOfTheRawFlatsItWasShotFor()
    {
        // Flats of a second, shot warm: their dark flat holds the offset and the heat, the bias the offset alone.
        const float Heat = 400f;
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Bias, 0, static (_, _) => Bias);
        WriteRaw(capture, FrameType.Flat, 1, static (x, y) => Bias + Heat + (20000f * ShapeAt(x, y)));
        WriteFinished(capture, "MDF-IG", "MasterDarkFlat", 1, static (_, _) => (Bias + Heat) / 65535f);

        var flat = (await MastersOfAsync(capture)).Masters["Flat"].ShouldHaveSingleItem();

        (flat[0, 0, 0] / flat[0, Size / 2, Size / 2]).ShouldBe(ShapeAt(0, 0) / ShapeAt(Size / 2, Size / 2), 5e-4f);
    }

    [Fact(Timeout = 60_000)]
    public async Task TheBakeTakesAFinishedDarkFlatOutToo_AlsoOfAFlatItHadKeptWithTheOffsetIn()
    {
        const float Heat = 400f;
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        WriteRaw(capture, FrameType.Bias, 0, static (_, _) => Bias);
        WriteRaw(capture, FrameType.Flat, 1, static (x, y) => Bias + Heat + (20000f * ShapeAt(x, y)));
        WriteFinished(capture, "MDF-IG", "MasterDarkFlat", 1, static (_, _) => (Bias + Heat) / 65535f);

        var ct = TestContext.Current.CancellationToken;
        var scan = await StackingPipeline.ScanFramesAsync(capture, Path.Combine(capture, "output"), includeIntegrations: false, includeSuspectedCloud: false, reassigned: [], ct);
        var session = new ImagingSession(capture, "night", "Synth", "M 8", "", [.. scan.Frames.Where(static frame => frame.FrameType == FrameType.Light)]);
        var groups = CalibrationResolver.GroupCalibration([.. scan.Frames, .. scan.Masters]);
        var mastersDir = Path.Combine(capture, "output", "bake");

        async Task<Image> BakedFlatAsync()
            => (await CalibrationResolver.ResolveAsync(session, groups, new MasterCache(mastersDir), cancellationToken: ct)).ShouldNotBeNull().Flat.ShouldNotBeNull();

        static void ShouldHaveNoOffset(Image flat, string which)
            => (flat[0, 0, 0] / flat[0, Size / 2, Size / 2]).ShouldBe(ShapeAt(0, 0) / ShapeAt(Size / 2, Size / 2), 5e-4f, which);

        ShouldHaveNoOffset(await BakedFlatAsync(), "built");

        // What the bake wrote when it could not read that dark flat: the flat with its offset in, under the fingerprint of the same frames.
        var choice = CalibrationResolver.Choose(session, groups);
        var (flats, pedestal) = (choice.Flat.ShouldNotBeNull().Frames, choice.FlatPedestal.ShouldNotBeNull());
        pedestal.IsMaster.ShouldBeTrue("the finished dark flat goes before the bias");
        var kept = await MasterFrameBuilder.BuildFlatMasterAsync(flats, pedestal: null, logger: null, ct);
        var headers = MasterFrameBuilder.ProvenanceHeaders(flats);
        MasterFrameBuilder.AddInputSetCards(headers, MasterFrameBuilder.InputSetFingerprint(flats, pedestal.Frames), flats.Length);
        kept.WriteToFitsFile(Directory.GetFiles(mastersDir, "master_flat*.fits").ShouldHaveSingleItem(), null, headers);

        ShouldHaveNoOffset(await BakedFlatAsync(), "kept from before");
    }

    [Fact(Timeout = 60_000)]
    public async Task ThePersonsWordStandsOverAFinishedMastersOwn()
    {
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        WriteFinished(capture, "MF-IG", "MasterFlat", 1, ShapeAt);
        WriteFinished(capture, "MD-IG", "MasterDark", 60, static (x, y) => DarkAt(x, y) / 65535f);

        (await InspectAsync(capture)).Groups.ShouldHaveSingleItem().Summary.ShouldBe("takes dark, flat");
        // Left out, and called what it is not: neither is anybody's flat any more.
        (await InspectAsync(capture, [new FrameReassignment { Path = "MF-IG.fits", Kind = FrameType.None }])).Groups.ShouldHaveSingleItem().Summary.ShouldBe("takes dark; no flat");
        (await InspectAsync(capture, [new FrameReassignment { Path = "MF-IG.fits", Kind = FrameType.Bias }])).Groups.ShouldHaveSingleItem().Summary.ShouldBe("takes dark; no flat");
        (await MastersOfAsync(capture, [new FrameReassignment { Path = "MF-IG.fits", Kind = FrameType.None }])).Run.Masters.ShouldHaveSingleItem().Kind.ShouldBe("Dark");
    }

    [Fact(Timeout = 60_000)]
    public async Task ABrokenMasterIsNoCandidate_AndTheNextBestIsTaken()
    {
        // The scan reads headers alone, so a file cut off in its pixels is known for what it is only when it is read.
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Bias, 0, static (_, _) => Bias);
        WriteRaw(capture, FrameType.Flat, 1, static (x, y) => Bias + (20000f * ShapeAt(x, y)));
        var darkFlat = WriteFinished(capture, "MDF-IG", "MasterDarkFlat", 1, static (_, _) => Bias / 65535f);
        await File.WriteAllBytesAsync(darkFlat, (await File.ReadAllBytesAsync(darkFlat, TestContext.Current.CancellationToken))[..^2880], TestContext.Current.CancellationToken);

        var (masters, run, log) = await MastersOfAsync(capture);

        run.Masters.Select(static made => made.Kind).Order(StringComparer.Ordinal).ShouldBe(["Bias", "Flat"]);
        log.At(LogLevel.Warning).ShouldContain(static line => line.Contains("MDF-IG.fits could not be read", StringComparison.Ordinal));
        log.Messages.ShouldContain(static line => line.StartsWith("  flat pedestal: bias", StringComparison.Ordinal), "the flat stands on the bias, and says so");
        var flat = masters["Flat"].ShouldHaveSingleItem();
        (flat[0, 0, 0] / flat[0, Size / 2, Size / 2]).ShouldBe(ShapeAt(0, 0) / ShapeAt(Size / 2, Size / 2), 5e-4f);
    }

    [Fact(Timeout = 60_000)]
    public async Task ADarkFromZeroToOneIsNotSubtractedFromFramesOfNoKnownScale()
    {
        // Lights stored as fractions say nothing of the numbers a dark's were divided by, and left as it is it would take nothing off.
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 0.02f, count: 5, depth: BitDepth.Float32);
        WriteFinished(capture, "MD-IG", "MasterDark", 60, static (x, y) => DarkAt(x, y) / 65535f);

        var (_, run, log) = await MastersOfAsync(capture);

        run.Masters.ShouldBeEmpty();
        log.At(LogLevel.Warning).ShouldHaveSingleItem().ShouldContain("MD-IG.fits is normalised to [0,1]");
    }

    [Fact(Timeout = 60_000)]
    public async Task ASecondRunServesWhatTheFirstMadeOfIt_UntilTheFileIsAnother()
    {
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        WriteFinished(capture, "MD-IG", "MasterDark", 60, static (_, _) => 0.0125f);

        (await MastersOfAsync(capture)).Run.Masters.ShouldHaveSingleItem().ShouldBe(new StackingPipeline.MasterMade("Dark", "master_dark_60s_g100_finished.fits", 40, WasThere: false));
        (await MastersOfAsync(capture)).Run.Masters.ShouldHaveSingleItem().WasThere.ShouldBeTrue();
        WriteFinished(capture, "MD-IG", "MasterDark", 60, static (_, _) => 0.025f);
        var (masters, run, _) = await MastersOfAsync(capture);
        run.Masters.ShouldHaveSingleItem().WasThere.ShouldBeFalse("another dark under the same name and date");
        masters["Dark"].ShouldHaveSingleItem()[0, 0, 0].ShouldBe(0.025f * 65535f, 0.1f);
    }

    [Fact(Timeout = 60_000)]
    public async Task AMasterLightAndOurOwnProductsStayOut()
    {
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        // PixInsight's integration of lights carries no count of them; ours of darks, copied here by hand, is known by the program that wrote it.
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 1, stated: "Master Light");
        var other = NewCapture();
        WriteRaw(other, FrameType.Dark, 60, DarkAt);
        await MastersOfAsync(other);
        File.Copy(Directory.GetFiles(Path.Combine(other, "output", "masters")).ShouldHaveSingleItem(), Path.Combine(capture, "ours.fits"));

        var scan = await StackingPipeline.ScanFramesAsync(capture, outputDir: null, includeIntegrations: false, includeSuspectedCloud: false, reassigned: [], TestContext.Current.CancellationToken);

        scan.Masters.ShouldBeEmpty();
        scan.Frames.ShouldAllBe(static frame => frame.FrameType == FrameType.Light);
        scan.Frames.Count.ShouldBe(5);
        scan.IntegrationsSkipped.ShouldBe(2);
    }

    [Fact(Timeout = 60_000)]
    public async Task TheImportPageListsThemApartFromTheRawFrames()
    {
        var capture = NewCapture();
        WriteRaw(capture, FrameType.Light, 60, static (_, _) => 1200f, count: 5);
        WriteRaw(capture, FrameType.Flat, 3, ShapeAt, count: 3);
        WriteFinished(capture, "MF-IG", "MasterFlat", 1, ShapeAt);
        WriteFinished(capture, "MD-IG", "MasterDark", 60, static (x, y) => DarkAt(x, y) / 65535f);
        WriteFinished(capture, "BPM-IG", "BadPixelMap", 60, static (_, _) => 0f);

        var detected = await CaptureDetection.DetectAsync(capture, new CaptureDetectionOptions { GradeLights = false }, TestContext.Current.CancellationToken);

        foreach (var line in CaptureDetection.Describe(detected))
        {
            output.WriteLine(line);
        }

        detected.Notes.ShouldBeEmpty("nothing is left out");
        detected.Groups.Where(static group => group.Kind == DetectedGroupKind.Flats).Select(static group => (group.Detail, group.Files.Length))
            .ShouldBe([("one run", 3), ("finished by another program", 1)], "the raw frames first, whatever the exposure");
        var dark = detected.Groups.Single(static group => group.Kind == DetectedGroupKind.Darks);
        dark.Detail.ShouldBe("60 s · matched to the lights · finished by another program");
        dark.Files.ShouldHaveSingleItem().Why.ShouldBe("finished dark of another program");
        detected.Groups.Single(static group => group.Kind == DetectedGroupKind.Lights).Files.ShouldAllBe(static file => file.Note == null, "they have a dark");
        var map = detected.Files.Single(static file => file.Place == "BPM-IG.fits");
        (map.Kind, map.Unsure).ShouldBe((FrameType.None, false));
        detected.Groups.ShouldNotContain(static group => group.Kind == DetectedGroupKind.NeedsALook);
    }
}
