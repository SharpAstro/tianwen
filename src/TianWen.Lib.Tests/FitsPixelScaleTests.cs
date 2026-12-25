using nom.tam.fits;
using nom.tam.util;
using Shouldly;
using System;
using TianWen.Lib.Geometry;
using System.Threading.Tasks;
using System.IO;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Enhancement;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Where a frame's PIXEL SCALE comes from, and the single metadata parse that decides it.
///
/// <para><c>FOCALLEN</c> is only ever a hint: it carries whatever was typed into a capture profile and
/// nothing validates it. On the 10P/Tempel 2 set it read 205 mm for a 202.5 mm rig -- a 1.2% error the
/// plate solver then had to work against, and one the solver itself detected, recovering 202.4 mm from
/// the stars alone. So a frame that STATES its own scale is the better source, and
/// <see cref="Image.GetImageDim"/> prefers it.</para>
///
/// <para>It could not, before: <c>PIXSCALE</c> was parsed into a local by the pixel-read path and
/// dropped on the floor, and the header-only path never parsed it at all, so a declared scale was
/// unreachable however you opened the file. That is one symptom of a larger defect these tests also
/// pin -- the two read paths were SEPARATE COPIES of the same ~35-card parse, and had drifted.</para>
/// </summary>
[Collection("Imaging")]
public class FitsPixelScaleTests
{
    private static ImageMeta Meta(int focalLength, float declaredPixelScale, TimeSpan? exposure = null,
        float latitude = float.NaN, float longitude = float.NaN, float siteElevation = float.NaN,
        ColourCalibration? colourCalibration = null, float pixelSize = 4.63f, int bin = 1)
        => new(
            Instrument: "Test Camera",
            ExposureStartTime: new DateTimeOffset(2026, 8, 16, 10, 53, 18, TimeSpan.Zero),
            ExposureDuration: exposure ?? TimeSpan.FromSeconds(60),
            FrameType: FrameType.Light,
            Telescope: "SV 545 f4.5",
            PixelSizeX: pixelSize,
            PixelSizeY: pixelSize,
            FocalLength: focalLength,
            FocusPos: -1,
            Filter: Filter.None,
            BinX: bin,
            BinY: bin,
            CCDTemperature: float.NaN,
            SensorType: SensorType.Monochrome,
            BayerOffsetX: 0,
            BayerOffsetY: 0,
            RowOrder: RowOrder.TopDown,
            Latitude: latitude,
            Longitude: longitude,
            DeclaredPixelScale: declaredPixelScale,
            SiteElevation: siteElevation,
            ColourCalibration: colourCalibration);

    private static Image ImageWith(ImageMeta meta)
        => new([new float[8, 8]], BitDepth.Int16, maxValue: 100f, minValue: 0f, pedestal: 0f, meta);

    [Fact]
    public void ADeclaredScaleWinsOverTheOneDerivedFromFocalLength()
    {
        // The real numbers from the 10P set: the profile said 205 mm, the solve said 4.7172"/px.
        // Deriving from 205 mm and 4.63 um gives 4.6586, so the two are distinguishable by more than
        // rounding -- which is the point, since a test where they agree would pass either way.
        var declared = ImageWith(Meta(focalLength: 205, declaredPixelScale: 4.7172f)).GetImageDim();

        declared.ShouldNotBeNull();
        declared.Value.PixelScale.ShouldBe(4.7172, tolerance: 1e-4);
    }

    [Fact]
    public void WithNoDeclaredScaleTheFocalLengthIsStillUsedAsTheHint()
    {
        // The fallback is not a leftover: pixel size plus focal length is all most frames ever carry,
        // and an approximate hint is what lets the solver bound its search at all. Only a frame that
        // knows better gets to override it.
        var derived = ImageWith(Meta(focalLength: 205, declaredPixelScale: float.NaN)).GetImageDim();

        derived.ShouldNotBeNull();
        derived.Value.PixelScale.ShouldBe(4.6586, tolerance: 1e-3);
    }

    [Fact]
    public void WithNeitherScaleNorFocalLengthThereIsNoAnswerRatherThanAGuess()
    {
        ImageWith(Meta(focalLength: -1, declaredPixelScale: float.NaN)).GetImageDim().ShouldBeNull();
    }

    /// <summary>
    /// A frame that already carries a solved CD matrix knows its scale, even with no scale header.
    /// </summary>
    /// <remarks>
    /// <para>This is the state EVERY master TianWen writes is in: a full CD matrix and no
    /// <c>FOCALLEN</c>. The header-only overload answers null for it, which is correct for what it can
    /// see and wrong for the frame, and a solver handed that null refuses before detecting a single
    /// star -- measured at 3 ms on a 6248x4176 LDN 1089 master whose own header stated
    /// 1.3814 arcsec/px. That is why "cannot solve our own stacker's output" keeps coming back.</para>
    /// <para>Ordering matters as much as the fallback: a declared PIXSCALE must still win, or a frame
    /// that states its scale would be overridden by a WCS that may be stale.</para>
    /// </remarks>
    [Fact]
    public void AFrameWithOnlyACdMatrixStillKnowsItsScale()
    {
        var image = ImageWith(Meta(focalLength: -1, declaredPixelScale: float.NaN));
        image.GetImageDim().ShouldBeNull("premise: the headers alone cannot answer");

        // 1.3814"/px, as a CD matrix rotated ~91.8 degrees -- the LDN 1089 master's own geometry, so
        // the scale has to come out of the determinant rather than off a diagonal term.
        var scaleDeg = 1.3814 / 3600.0;
        var theta = 91.76 * Math.PI / 180.0;
        var wcs = new WCS(CenterRA: 20.555, CenterDec: 63.4572)
        {
            CRPix1 = 4,
            CRPix2 = 4,
            CD1_1 = -scaleDeg * Math.Cos(theta),
            CD1_2 = -scaleDeg * Math.Sin(theta),
            CD2_1 = scaleDeg * Math.Sin(theta),
            CD2_2 = -scaleDeg * Math.Cos(theta),
        };

        wcs.HasCDMatrix.ShouldBeTrue();
        var fromWcs = image.GetImageDim(wcs);
        fromWcs.ShouldNotBeNull();
        fromWcs.Value.PixelScale.ShouldBe(1.3814, tolerance: 1e-3);

        // And a declared scale still wins over it.
        var declared = ImageWith(Meta(focalLength: -1, declaredPixelScale: 2.5f)).GetImageDim(wcs);
        declared.ShouldNotBeNull();
        declared.Value.PixelScale.ShouldBe(2.5, tolerance: 1e-4);
    }

    [Fact]
    public void TheTwoReadPathsAgreeOnEveryMetadataField()
    {
        // The regression that matters most here, and the one that made the PIXSCALE bug possible.
        // TryReadFitsFile and TryReadFitsHeader were separate copies of the same parse; whenever one
        // learned a card the other did not, a file meant two different things depending on which
        // function opened it -- and the header-only path is what the calibration scan uses, so the
        // divergence lands on which dark calibrates what. Comparing the whole record rather than the
        // fields I happen to suspect is deliberate: a future card added to one path alone fails here
        // without anyone remembering to extend the assertion.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "two-read-paths.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(fitsPath);

        Image.TryReadFitsFile(fitsPath, out var viaPixels).ShouldBeTrue();
        Image.TryReadFitsHeader(fitsPath, out var viaHeader).ShouldBeTrue();

        viaHeader.Meta.ShouldBe(viaPixels!.ImageMeta);
    }

    [Fact]
    public void TheSectionsSurviveTheRoundTripAndAreAbsentWhenTheFrameDeclaresNone()
    {
        // The QHY294 shape: 24 shielded columns down the left, the picture beside them. Written as
        // 1-based inclusive cards and read back as the 0-based rectangles they went in as; both read
        // paths share one parse, so TheTwoReadPathsAgreeOnEveryMetadataField covers the pair from
        // here on without anyone extending it.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var withSections = Path.Combine(testDir, "sections.fits");
        var data = new PixelRect(24, 0, 4176, 2795);
        var bias = new PixelRect(0, 0, 24, 2795);
        var reached = new PixelRect(31, 12, 4100, 2700);
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN) with
        {
            DataSection = data,
            BiasSection = bias,
            StackSection = reached,
        }).WriteToFitsFile(withSections);

        Image.TryReadFitsHeader(withSections, out var read).ShouldBeTrue();
        read.Meta.DataSection.ShouldBe(data);
        read.Meta.BiasSection.ShouldBe(bias);
        read.Meta.StackSection.ShouldBe(reached);

        // Absent is the common case and must stay null rather than becoming the whole raster: the
        // cards are what tell a cropped frame from an uncropped one, so a default would erase the
        // distinction they exist for.
        var without = Path.Combine(testDir, "no-sections.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(without);

        Image.TryReadFitsHeader(without, out var plain).ShouldBeTrue();
        plain.Meta.DataSection.ShouldBeNull();
        plain.Meta.BiasSection.ShouldBeNull();
        plain.Meta.StackSection.ShouldBeNull();
    }

    [Fact]
    public void TheReadoutModeSurvivesTheRoundTripAndReadsNinasCard()
    {
        // READOUTM is N.I.N.A.'s card, so ours and a N.I.N.A. frame read the same; absent is no mode, never an empty one.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var withMode = Path.Combine(testDir, "readoutm.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN) with { ReadoutMode = "47M MODE" }).WriteToFitsFile(withMode);

        Image.TryReadFitsHeader(withMode, out var read).ShouldBeTrue();
        read.Meta.ReadoutMode.ShouldBe("47M MODE");
        Image.TryReadFitsFile(withMode, out var full).ShouldBeTrue();
        full.ImageMeta.ReadoutMode.ShouldBe("47M MODE");
        full.Release();

        var without = Path.Combine(testDir, "no-readoutm.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(without);
        Image.TryReadFitsHeader(without, out var plain).ShouldBeTrue();
        plain.Meta.ReadoutMode.ShouldBeNull();

        AddCards(without, ("READOUTM", "11M MODE"));
        Image.TryReadFitsHeader(without, out var nina).ShouldBeTrue();
        nina.Meta.ReadoutMode.ShouldBe("11M MODE");
    }

    [Theory]
    [InlineData(1441)]
    [InlineData(-559)]
    [InlineData(-1)]
    [InlineData(FocuserPositions.None)]
    public void AFocusPositionSurvivesTheRoundTripBelowZeroToo(int focusPos)
    {
        // A QHY QFOC's counter goes below zero (#1763): FOCUSPOS was written only when non-negative, so a frame
        // taken at -559 lost the card and read back as unknown. -1 is a position too, and "none" is no card, which
        // reads back as none (#1764).
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var path = Path.Combine(testDir, $"focuspos{focusPos}.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN) with { FocusPos = focusPos }).WriteToFitsFile(path);

        Image.TryReadFitsHeader(path, out var read).ShouldBeTrue();
        read.Meta.FocusPos.ShouldBe(focusPos);
    }

    [Fact]
    public void TheFrameSequenceSurvivesTheRoundTripAndAnUnsourcedCountReadsAsTheWeakerClaim()
    {
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var counted = Path.Combine(testDir, "frameseq.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN) with
        {
            FrameSequence = 42,
            FrameCounterSource = FrameCounterSource.Software,
        }).WriteToFitsFile(counted);

        Image.TryReadFitsHeader(counted, out var read).ShouldBeTrue();
        read.Meta.FrameSequence.ShouldBe(42);
        read.Meta.FrameCounterSource.ShouldBe(FrameCounterSource.Software);

        // Absent must stay -1 and None. Defaulting an uncounted frame to 0 would make it look like
        // the FIRST frame after an open, which is precisely the frame a dark integrator is looking
        // for, so the default would manufacture the thing the card exists to identify.
        var uncounted = Path.Combine(testDir, "no-frameseq.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(uncounted);

        Image.TryReadFitsHeader(uncounted, out var plain).ShouldBeTrue();
        plain.Meta.FrameSequence.ShouldBe(-1);
        plain.Meta.FrameCounterSource.ShouldBe(FrameCounterSource.None);

        // A number with no SEQSRC reads as SOFTWARE, never as hardware: only a hardware counter can
        // skip, so "software" leaves a consumer at "cannot tell whether a frame was dropped" while
        // "hardware" would let it conclude none were. The weaker claim is the safe default.
        var unsourced = Path.Combine(testDir, "frameseq-no-source.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(unsourced);
        AddIntegerCards(unsourced, ("FRAMESEQ", 7));

        Image.TryReadFitsHeader(unsourced, out var noSource).ShouldBeTrue();
        noSource.Meta.FrameSequence.ShouldBe(7);
        noSource.Meta.FrameCounterSource.ShouldBe(FrameCounterSource.Software);
    }

    [Fact]
    public void TrimsecStandsInForDatasecOnlyWhenTheFrameDeclaresNoDatasec()
    {
        // Where both exist they can differ, TRIMSEC being what a pipeline chose to keep and DATASEC
        // what the detector says is lit, so the detector's answer wins and TRIMSEC is a fallback.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var path = Path.Combine(testDir, "trimsec.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(path);
        AddCards(path, ("TRIMSEC", "[9:40,3:6]"));

        Image.TryReadFitsHeader(path, out var viaTrim).ShouldBeTrue();
        viaTrim.Meta.DataSection.ShouldBe(new PixelRect(8, 2, 32, 4));

        var both = Path.Combine(testDir, "trimsec-and-datasec.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(both);
        AddCards(both, ("TRIMSEC", "[9:40,3:6]"), ("DATASEC", "[5:36,1:8]"));

        Image.TryReadFitsHeader(both, out var viaData).ShouldBeTrue();
        viaData.Meta.DataSection.ShouldBe(new PixelRect(4, 0, 32, 8));
    }

    [Fact]
    public void AMalformedSectionReadsAsAbsentRatherThanStoppingTheFrame()
    {
        // Somebody else's writer emitting nonsense must not cost us the frame: the pixels are still
        // there and every other card is still true.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var path = Path.Combine(testDir, "bad-section.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(path);
        AddCards(path, ("DATASEC", "[16:1,1:8]"), ("BIASSEC", "not a section"));

        Image.TryReadFitsHeader(path, out var read).ShouldBeTrue();
        read.Meta.DataSection.ShouldBeNull();
        read.Meta.BiasSection.ShouldBeNull();
        read.Meta.FocalLength.ShouldBe(203);
    }

    /// <summary>Adds string cards to an existing FITS file's first image HDU, so a test can pin how a
    /// card written by OTHER software reads without this writer having to be able to emit it.</summary>
    private static void AddCards(string path, params (string Key, string Value)[] cards)
        => MutateFirstImageHeader(path, header =>
        {
            foreach (var (key, value) in cards)
            {
                header.AddValue(key, value, "");
            }
        });

    /// <summary>The same, for cards that must be written as NUMBERS: a numeric card read back as a
    /// string is a different fact, and the integer getters do not coerce one into the other.</summary>
    private static void AddIntegerCards(string path, params (string Key, long Value)[] cards)
        => MutateFirstImageHeader(path, header =>
        {
            foreach (var (key, value) in cards)
            {
                header.AddValue(key, value, "");
            }
        });

    /// <summary>Adds cards from their literal 80-column images, for a card whose exact text matters:
    /// <c>AddValue(key, 80.0, ...)</c> formats the double as <c>80</c>, an integer card, so it cannot
    /// write the float card <c>80.0</c> that other software does.</summary>
    private static void AddLiteralCards(string path, params string[] cardImages)
        => MutateFirstImageHeader(path, header =>
        {
            foreach (var image in cardImages)
            {
                header.AddCard(new HeaderCard(image));
            }
        });

    [Fact]
    public void AFloatApertureCardIsReadAsTheApertureLikeAFloatFocalLength()
    {
        // The card's text is literally "80.0", a float card, which GetIntValue does not coerce (it
        // returns its default, -1): read through the integer getter the aperture was absent.
        var path = Path.Combine(SharedTestData.CreateTempTestOutputDir(), "float-aptdia.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(path);
        AddLiteralCards(path, "APTDIA  =                 80.0 / aperture diameter [mm]");

        Image.TryReadFitsHeader(path, out var read).ShouldBeTrue();
        read.Meta.Aperture.ShouldBe(80);
    }

    private static void MutateFirstImageHeader(string path, Action<Header> mutate)
    {
        // An HDU's image data is tiled lazily off the stream it was read from, so the SOURCE must
        // still be open when the copy is written; and the destination cannot be the same file while
        // it is. Write beside it and move, which satisfies both.
        var staging = path + ".tmp";
        using (var source = new BufferedFile(path, FileAccess.Read, FileShare.Read, 4 * 2880))
        {
            var hdus = new Fits(source).Read();
            mutate(hdus[0].Header);

            var rewritten = new Fits();
            foreach (var hdu in hdus)
            {
                rewritten.AddHDU(hdu);
            }

            using var stream = new BufferedFile(staging, FileAccess.ReadWrite, FileShare.None, 4 * 2880);
            rewritten.Write(stream);
        }

        File.Move(staging, path, overwrite: true);
    }

    [Fact]
    public void TheObservingSiteSurvivesTheRoundTripIncludingItsElevation()
    {
        // A TOPOCENTRIC ephemeris is stated for a PLACE, so comet-aligned registration reads all
        // three site cards back off the frames. SITEELEV was the one with no home in ImageMeta: the
        // header carried it and the Horizons query asked for it, but the read path dropped it, so the
        // query would have been answered at sea level from a frame that knew better.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "observing-site.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN,
                latitude: -37.876389f, longitude: 145.178056f, siteElevation: 120f))
            .WriteToFitsFile(fitsPath);

        Image.TryReadFitsFile(fitsPath, out var viaPixels).ShouldBeTrue();
        Image.TryReadFitsHeader(fitsPath, out var viaHeader).ShouldBeTrue();

        viaPixels!.ImageMeta.Latitude.ShouldBe(-37.876389f, tolerance: 1e-4f);
        viaPixels.ImageMeta.Longitude.ShouldBe(145.178056f, tolerance: 1e-4f);
        viaPixels.ImageMeta.SiteElevation.ShouldBe(120f, tolerance: 1e-3f);
        viaHeader.Meta.SiteElevation.ShouldBe(120f, tolerance: 1e-3f);
    }

    [Fact]
    public void TheColourCalibrationSurvivesTheRoundTripOnBothReadPaths()
    {
        // The whole point of stamping it: a STAR-REMOVED plate cannot re-derive a white balance,
        // because SPCC fits against catalogue stars and a starless frame has none. So a comet layer
        // must read the star layer's calibration off the file or the two cannot be combined.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "colour-cal.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN,
                colourCalibration: new ColourCalibration(1.522f, 1.0f, 1.776f, ColourCalibrationSource.Spcc)))
            .WriteToFitsFile(fitsPath);

        Image.TryReadFitsFile(fitsPath, out var viaPixels).ShouldBeTrue();
        Image.TryReadFitsHeader(fitsPath, out var viaHeader).ShouldBeTrue();

        var wb = viaPixels!.ImageMeta.ColourCalibration.ShouldNotBeNull();
        wb.R.ShouldBe(1.522f, tolerance: 1e-4f);
        wb.G.ShouldBe(1.0f, tolerance: 1e-4f);
        wb.B.ShouldBe(1.776f, tolerance: 1e-4f);
        wb.Source.ShouldBe(ColourCalibrationSource.Spcc);
        viaHeader.Meta.ColourCalibration.ShouldBe(viaPixels.ImageMeta.ColourCalibration);
    }

    [Fact]
    public void APartialWhiteBalanceIsNoWhiteBalanceAtAll()
    {
        // A missing channel is worse than a missing calibration: a consumer would apply two channels
        // of somebody else's white balance and leave the third at unity, which is a colour cast that
        // looks like data. All four cards or none.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "partial-wb.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN,
                colourCalibration: new ColourCalibration(1.522f, 1.0f, 1.776f, ColourCalibrationSource.Spcc)))
            .WriteToFitsFile(fitsPath);
        RenameCard(fitsPath, "WBBLUE", "WBBLUEX");

        Image.TryReadFitsFile(fitsPath, out var reread).ShouldBeTrue();

        reread!.ImageMeta.ColourCalibration.ShouldBeNull();
    }

    [Fact]
    public void AFrameThatStatesNoCalibrationReadsAsNone()
    {
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "no-wb.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(fitsPath);

        Image.TryReadFitsFile(fitsPath, out var reread).ShouldBeTrue();

        reread!.ImageMeta.ColourCalibration.ShouldBeNull();
    }

    [Fact]
    public void AStarRemovedSubIsRecognisedAsOursByItsSWMODIFYCard()
    {
        // The provenance scan reads SWCREATE, and a DERIVED file inherits its source's: running
        // `image sharpen` over a N.I.N.A. sub leaves SWCREATE='N.I.N.A. ...' and no STACK_N, so both
        // of the older checks look straight past it and the next scan re-ingests our own starless
        // plate as a fresh light. Building a comet layer removes stars from 135 lights, which drops
        // 135 such files beside the originals -- the folder then stacks 270 frames and reports 135.
        // This actually happened while testing star removal on this data set.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "starless-sub.fits");
        var foreignSource = Meta(focalLength: 203, declaredPixelScale: float.NaN) with
        {
            SWCreator = "N.I.N.A. 3.2.0.9001 (x64)",
        };
        ImageWith(foreignSource).WriteToFitsFile(fitsPath, null, SharpenPipeline.SwModifyHeader());

        Image.TryReadFitsHeader(fitsPath, out var info).ShouldBeTrue();
        info.ShouldNotBeNull();
        info.Meta.SWModifier.ShouldBe(SharpenPipeline.SoftwareModifier);

        // SWCREATE alone still says "foreign", which is exactly the trap.
        IntegrationFitsWriter.IsTianWenProduct(info.Meta.SWCreator).ShouldBeFalse();
        // Reading both cards is what makes the file recognisable.
        IntegrationFitsWriter.IsTianWenProduct(info.Meta.SWCreator, info.Meta.SWModifier).ShouldBeTrue();
    }

    [Fact]
    public async Task AProcessedProductIsRecognisedFromTheFRAMECardWhenThereIsNoIMAGETYP()
    {
        // Astro Pixel Processor writes FRAME, not IMAGETYP, and a channel composite of its
        // (Sag_Triplet_OIII-HOO_1.fits) carries NO IMAGETYP, no STACK_N, no NUMFRAME and EXPTIME=0.
        // Read only the cards we used to read, such a file is a light with a zero-second exposure --
        // which then picks its dark through MasterGroupKey. FRAME is the one card that says what it
        // actually is.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "app-composite.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(fitsPath);
        // Our writer emits both of the usual cards, so hide them to reproduce APP's header shape.
        RenameCard(fitsPath, "IMAGETYP", "XIMAGETY");
        RenameCard(fitsPath, "FRAMETYP", "XFRAMETY");
        await FitsHeaderEditor.SetStringCardAsync(fitsPath, "FRAME", "Other/Processed",
            apply: true, cancellationToken: TestContext.Current.CancellationToken);

        Image.TryReadFitsHeader(fitsPath, out var info).ShouldBeTrue();
        info.ShouldNotBeNull();

        info.Meta.FrameType.ShouldBe(FrameType.Processed);
        // Which is the whole point: it is NOT a light, so the scan never ingests it.
        info.Meta.FrameType.ShouldNotBe(FrameType.Light);
    }

    [Theory]
    [InlineData("Other/Processed")]
    [InlineData("Other")]
    [InlineData("Processed")]
    public void APPsProcessedVocabularyAllMapsToProcessed(string frameCard)
    {
        // The value carries a SLASH, which is also the FITS comment separator -- a reader that splits
        // on it before extracting the quoted string truncates "Other/Processed" to "Other" and the
        // match silently fails. Both spellings are accepted so it does not matter which arrives.
        FrameTypeEx.FromFITSValue(frameCard).ShouldBe(FrameType.Processed);
    }

    [Fact]
    public void AnUnstatedElevationStaysUnknownRatherThanBecomingSeaLevel()
    {
        // Zero is a perfectly plausible elevation, so defaulting to zero is indistinguishable from a
        // measurement of zero. What to do with the absence is the CONSUMER's policy -- the Horizons
        // query treats it as sea level, deliberately, because it costs under a thousandth of a pixel
        // -- and that policy must not be baked into the file or the read.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "no-elevation.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(fitsPath);

        Image.TryReadFitsFile(fitsPath, out var reread).ShouldBeTrue();

        float.IsNaN(reread!.ImageMeta.SiteElevation).ShouldBeTrue();
    }

    [Fact]
    public void AWrittenScaleSurvivesTheRoundTripAndReachesTheSolverHint()
    {
        // WriteToFitsFile emits SCALE and PIXSCALE from the focal length, so reading our own output
        // back must recover a declared scale rather than silently re-deriving one. 203 mm with 4.63 um
        // is 4.7044"/px.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "declared-scale.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN)).WriteToFitsFile(fitsPath);

        Image.TryReadFitsFile(fitsPath, out var reread).ShouldBeTrue();

        reread!.ImageMeta.DeclaredPixelScale.ShouldBe(4.7044f, tolerance: 1e-3f);
        reread.GetImageDim()!.Value.PixelScale.ShouldBe(4.7044, tolerance: 1e-3);
    }

    /// <summary>
    /// A binned frame's pixel cards are in the BINNED convention on disk and the photosite one in
    /// memory, and a round trip lands back where it started.
    /// </summary>
    /// <remarks>
    /// The real frame this came from: a Player One Uranus-C (IMX585, 2.9 um) at bin 2, captured by
    /// TianWen 9.0 on 2026-09-22 with <c>XPIXSZ = 2.9</c> beside <c>XBINNING = 2</c>. SharpCap wrote
    /// 5.8 for the same body at bin 2 and says why in the card's comment ("includes binning if any").
    /// The writer also stamped <c>PIXSCALE</c> per photosite, and since a declared scale wins over
    /// anything derived, our own bin-2 light read back at half its scale: 3.323 arcsec/px at 180 mm
    /// where the frame is 6.646. A bin-1 fixture cannot see either defect, which is why every earlier
    /// scale test passed.
    /// </remarks>
    [Fact]
    public void ABinnedFrameWritesItsCardsIncludingBinningAndReadsBackToThePhotosite()
    {
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "bin2-round-trip.fits");
        ImageWith(Meta(focalLength: 180, declaredPixelScale: float.NaN, pixelSize: 2.9f, bin: 2))
            .WriteToFitsFile(fitsPath);

        // 206.265 * 5.8 / 180. The per-photosite figure is half of it, so the two cannot be confused.
        const double binnedScale = 6.6463;
        var header = ReadFirstImageHeader(fitsPath);
        header.GetFloatValue("XPIXSZ", float.NaN).ShouldBe(5.8f, tolerance: 1e-4f);
        header.GetFloatValue("YPIXSZ", float.NaN).ShouldBe(5.8f, tolerance: 1e-4f);
        header.GetIntValue("XBINNING", -1).ShouldBe(2);
        header.GetDoubleValue("PIXSCALE", double.NaN).ShouldBe(binnedScale, tolerance: 1e-3);

        Image.TryReadFitsFile(fitsPath, out var viaPixels).ShouldBeTrue();
        Image.TryReadFitsHeader(fitsPath, out var viaHeader).ShouldBeTrue();
        var meta = viaPixels!.ImageMeta;
        meta.PixelSizeX.ShouldBe(2.9f, tolerance: 1e-4f);
        meta.PixelSizeY.ShouldBe(2.9f, tolerance: 1e-4f);
        meta.BinX.ShouldBe(2);
        viaPixels.GetImageDim()!.Value.PixelScale.ShouldBe(binnedScale, tolerance: 1e-3);
        viaHeader.Meta.ShouldBe(meta);
    }

    /// <summary>
    /// Another program's binned frame, which states no scale, derives the right one from its pitch.
    /// </summary>
    /// <remarks>
    /// The shape of every SharpCap and N.I.N.A. binned light: <c>XPIXSZ</c> already doubled, no
    /// <c>PIXSCALE</c>. Reading the card as the photosite and then multiplying by <c>XBINNING</c> counted
    /// the binning twice: 13.29 arcsec/px where the cards say 6.65. The 237 bin-2 lights of the
    /// 2023-08-03 Lagoon-and-Trifid session are this shape, and they also show the limit of the fix:
    /// ASTAP solves them at 8.660 arcsec/px from either hint, so that night's train was about 138 mm
    /// and its <c>FOCALLEN = 180</c> is wrong. Counting the binning once removes the pitch error only;
    /// a wrong focal length stays a wrong hint, which is why a declared (solved) scale wins.
    /// </remarks>
    [Fact]
    public void AForeignBinnedFrameWithNoDeclaredScaleCountsItsBinningOnce()
    {
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "bin2-foreign.fits");
        ImageWith(Meta(focalLength: 180, declaredPixelScale: float.NaN, pixelSize: 2.9f, bin: 2))
            .WriteToFitsFile(fitsPath);
        // Hide both scale cards, and state the pitch as SharpCap does rather than as our writer does,
        // so only XPIXSZ = 5.8, XBINNING = 2 and FOCALLEN = 180 are left, exactly the SharpCap frame.
        // Relying on our writer for the 5.8 would let a writer and reader wrong in the SAME way pass.
        RenameCard(fitsPath, "PIXSCALE", "XPIXSCAL");
        RenameCard(fitsPath, "SCALE", "XSCALE");
        MutateFirstImageHeader(fitsPath, header =>
        {
            header.RemoveCard("XPIXSZ");
            header.AddValue("XPIXSZ", 5.8, "microns, includes binning if any");
        });

        Image.TryReadFitsFile(fitsPath, out var reread).ShouldBeTrue();

        float.IsNaN(reread!.ImageMeta.DeclaredPixelScale).ShouldBeTrue("premise: the frame states no scale");
        reread.ImageMeta.PixelSizeX.ShouldBe(2.9f, tolerance: 1e-4f);
        reread.GetImageDim()!.Value.PixelScale.ShouldBe(6.6463, tolerance: 1e-3);
    }

    [Fact]
    public void DownsamplingAFrameThatDeclaresItsScaleScalesTheDeclarationToo()
    {
        // GetImageDim prefers a declared scale, so a Downsample that updated only the pixel pitch went
        // on reporting the full-resolution scale for any frame that stated one.
        var small = ImageWith(Meta(focalLength: 203, declaredPixelScale: 2.5f)).Downsample(2);

        small.GetImageDim()!.Value.PixelScale.ShouldBe(5.0, tolerance: 1e-4);
    }

    private static Header ReadFirstImageHeader(string path)
    {
        using var source = new BufferedFile(path, FileAccess.Read, FileShare.Read, 4 * 2880);
        return new Fits(source).ReadHDU().Header;
    }

    [Fact]
    public void AnExposureCardIsReadWhenExptimeIsAbsent()
    {
        // EXPTIME and EXPOSURE are both in the wild for the same quantity. The fallback list read
        // { EXPTIME, EXPTIME, 0 } in BOTH copies of the parse, so EXPOSURE was dead everywhere and a
        // frame carrying only that card read as a ZERO-second exposure -- which is not inert, because
        // exposure is part of MasterGroupKey and so decides which dark calibrates what.
        var testDir = SharedTestData.CreateTempTestOutputDir();
        var fitsPath = Path.Combine(testDir, "exposure-only.fits");
        ImageWith(Meta(focalLength: 203, declaredPixelScale: float.NaN, exposure: TimeSpan.FromSeconds(42)))
            .WriteToFitsFile(fitsPath);
        // Our own writer only ever emits EXPTIME, so the case has to be built by RENAMING the card:
        // stripping it would leave a frame with no exposure at all, which tests something else and
        // would pass whether or not EXPOSURE is read.
        RenameCard(fitsPath, "EXPTIME", "EXPOSURE");

        Image.TryReadFitsFile(fitsPath, out var viaPixels).ShouldBeTrue();
        Image.TryReadFitsHeader(fitsPath, out var viaHeader).ShouldBeTrue();

        viaPixels!.ImageMeta.ExposureDuration.ShouldBe(TimeSpan.FromSeconds(42));
        viaHeader.Meta.ExposureDuration.ShouldBe(TimeSpan.FromSeconds(42));
    }

    /// <summary>
    /// Rewrites one card's 8-byte keyword field in place, so a frame written with EXPTIME can be made
    /// to carry EXPOSURE instead. Both names are exactly 8 bytes, so the card keeps its length and the
    /// data stays where it is.
    /// </summary>
    private static void RenameCard(string path, string from, string to)
    {
        const int Card = 80, KeywordBytes = 8;
        var bytes = File.ReadAllBytes(path);
        for (var i = 0; i + Card <= bytes.Length; i += Card)
        {
            var name = System.Text.Encoding.ASCII.GetString(bytes, i, KeywordBytes).TrimEnd();
            if (name == "END")
            {
                break;
            }
            if (name == from)
            {
                var replacement = to.PadRight(KeywordBytes);
                System.Text.Encoding.ASCII.GetBytes(replacement, 0, KeywordBytes, bytes, i);
                File.WriteAllBytes(path, bytes);
                return;
            }
        }
        throw new InvalidOperationException($"no {from} card to rename -- the fixture no longer sets up the case");
    }
}
