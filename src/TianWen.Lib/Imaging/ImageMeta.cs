using System;
using System.Collections.Immutable;
using System.Text.Json.Serialization;
using TianWen.Lib.Geometry;
using TianWen.Lib.Astrometry;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Metadata associated with a captured astronomical image.
/// <para>
/// <b>FITS header semantics (OFFSET / PEDESTAL / BLKLEVEL):</b>
/// </para>
/// <list type="bullet">
/// <item>
/// <term>Offset (FITS: OFFSET, BLKLEVEL)</term>
/// <description>Camera register setting: an integer value configured on the camera electronics
/// to bias the ADC output above zero. This is a capture-time setting, not a post-processing value.
/// Community consensus (NINA, SGP, SharpCap): OFFSET and BLKLEVEL both refer to this camera register.
/// Stored in <see cref="Offset"/>; -1 means unknown.</description>
/// </item>
/// <item>
/// <term>Pedestal (FITS: PEDESTAL)</term>
/// <description>ADU value added after calibration to prevent negative pixel values (used by
/// MaximDL, PixInsight). This is stored separately on <see cref="Image"/> as the <c>pedestal</c>
/// constructor parameter, not on <see cref="ImageMeta"/>, because it is a data-level concern
/// rather than a capture-time setting.</description>
/// </item>
/// <item>
/// <term>BZERO</term>
/// <description>FITS data encoding shift (e.g. 32768 for unsigned 16-bit stored as signed).
/// Handled transparently during FITS read/write and is unrelated to either offset or pedestal.</description>
/// </item>
/// </list>
/// </summary>
/// <param name="Instrument">Camera or sensor name (FITS: INSTRUME).</param>
/// <param name="ExposureStartTime">UTC start time of the exposure (FITS: DATE-OBS).</param>
/// <param name="ExposureDuration">Exposure duration (FITS: EXPTIME, EXPOSURE).</param>
/// <param name="FrameType">Frame type: Light, Dark, Flat, Bias, etc. (FITS: IMAGETYP, FRAMETYP).</param>
/// <param name="Telescope">Telescope or optical assembly name (FITS: TELESCOP).</param>
/// <param name="PixelSizeX">Pixel width in micrometers of ONE UNBINNED PHOTOSITE, so the pitch of a
/// binned pixel is this times <see cref="BinX"/>. The FITS card is in the other convention: <c>XPIXSZ</c>
/// "includes binning if any" (MaxIm DL, N.I.N.A., SharpCap, which says so in the card's own comment),
/// so the one parse divides it by <c>XBINNING</c> and the one writer multiplies back. TianWen wrote the
/// photosite pitch into the card until 2026-09-23, which put every binned frame it captured at half
/// its true pitch for any other reader.</param>
/// <param name="PixelSizeY">Pixel height in micrometers of one unbinned photosite (FITS: <c>YPIXSZ</c>,
/// which includes binning; see <paramref name="PixelSizeX"/>).</param>
/// <param name="FocalLength">Effective focal length in mm (FITS: FOCALLEN). -1 if unknown.</param>
/// <param name="DeclaredPixelScale">The image scale in arcsec/px that the FILE stated
/// (FITS: PIXSCALE, or SCALE), NaN when it stated none. Kept separate from
/// <see cref="DerivedPixelScale"/> on purpose: <see cref="FocalLength"/> is whatever a human typed
/// into a capture profile and is only ever a hint, so a frame that declares its own scale is the
/// better source. Note the two are in different conventions -- this one is the ACTUAL image scale
/// and therefore already includes binning, while <see cref="DerivedPixelScale"/> is per unbinned
/// photosite; do not substitute one for the other without accounting for <c>BinX</c>.</param>
/// <param name="FocusPos">Focuser position in steps (FITS: FOCUSPOS, FOCPOS), negative ones included.
/// <see cref="Devices.FocuserPositions.None"/> if there is none, never -1, which is a position (#1764).</param>
/// <param name="Filter">Active filter during capture (FITS: FILTCLAS, coarse; FILTER, full name via <see cref="Imaging.Filter.FilterNameForFits"/>).</param>
/// <param name="BinX">Horizontal binning factor (FITS: XBINNING).</param>
/// <param name="BinY">Vertical binning factor (FITS: YBINNING).</param>
/// <param name="CCDTemperature">Measured sensor temperature in Celsius (FITS: CCD-TEMP). NaN if unavailable.</param>
/// <param name="SensorType">Sensor type: Monochrome, RGGB, Color, etc. (FITS: BAYERPAT, COLORTYP, CFAIMAGE).</param>
/// <param name="BayerOffsetX">Bayer pattern X offset (FITS: XBAYROFF, legacy read fallback BAYOFFX).</param>
/// <param name="BayerOffsetY">Bayer pattern Y offset (FITS: YBAYROFF, legacy read fallback BAYOFFY).</param>
/// <param name="RowOrder">Pixel row order: TopDown or BottomUp (FITS: ROWORDER).</param>
/// <param name="Latitude">Observatory latitude in decimal degrees (FITS: SITELAT). NaN if unknown.</param>
/// <param name="Longitude">Observatory longitude in decimal degrees (FITS: SITELONG). NaN if unknown.</param>
/// <param name="Airmass">The air mass the CAPTURE software wrote (FITS: AIRMASS), NaN when the card is
/// absent. Read back as a cross-check only: TianWen derives its own air mass from the epoch, the site
/// and the target (<c>SiteContext.Airmass</c>), and a header value is whatever the capture software
/// believed at whatever instant it evaluated it, so the two are compared, never substituted.</param>
/// <param name="ColourCalibration">The white balance this frame was calibrated with, and where it came
/// from (FITS: <c>WBSOURCE</c>, <c>WBRED</c>, <c>WBGREEN</c>, <c>WBBLUE</c>). Null when the frame states
/// no calibration.
///
/// <para>It is stamped because a STAR-REMOVED plate cannot re-derive it: SPCC fits against catalogue
/// stars, so a starless comet layer has nothing to fit and must INHERIT the star layer's calibration or
/// the two cannot be combined. Only the white balance travels -- background neutralisation stays
/// per-plate, computed from a plate's own pixels, because grafting one plate's bg-neut onto another
/// whose background differs double-corrects it into a colour cast.</para></param>
/// <param name="SiteElevation">Observatory elevation above mean sea level in metres (FITS:
/// SITEELEV). NaN if unknown. Carried because a TOPOCENTRIC ephemeris is stated for a place, not
/// a planet: <see cref="Astrometry.Comets.HorizonsObserverSource"/> puts it in SITE_COORD. Its own
/// contribution is tiny -- 120 m against Earth's radius moves a diurnal parallax of ~3 px by less
/// than a thousandth of a pixel -- but the query asks for it, so reading it beats passing a zero
/// that looks like a measurement.</param>
/// <param name="ObjectName">Target object name, e.g. "M42" (FITS: OBJECT). Empty if unset.</param>
/// <param name="Gain">Camera gain register setting (FITS: GAIN). -1 if unknown.</param>
/// <param name="Offset">Camera offset/black-level register setting (FITS: OFFSET, BLKLEVEL). -1 if unknown.
/// See class-level remarks for OFFSET vs PEDESTAL distinction.</param>
/// <param name="Iso">Camera ISO sensitivity, the consumer-camera analogue of <paramref name="Gain"/>, read from
/// EXIF on a raw import (there is no FITS card for it). -1 if unknown. It is NOT folded into
/// <paramref name="Gain"/>: that is a <see cref="short"/> sized for a sensor gain register, and ISO 51200 does
/// not fit in one.</param>
/// <param name="SetCCDTemperature">Requested cooler setpoint in Celsius (FITS: SET-TEMP). NaN if unavailable.</param>
/// <param name="TargetRA">Target right ascension in hours (FITS: OBJCTRA, RA). NaN if unknown.</param>
/// <param name="TargetDec">Target declination in degrees (FITS: OBJCTDEC, DEC). NaN if unknown.</param>
/// <param name="ElectronsPerADU">Electrons per ADU (system gain) (FITS: EGAIN). NaN if unknown.</param>
/// <param name="SWCreator">Software that created the image (FITS: SWCREATE). Empty if unset.</param>
/// <param name="SWModifier">Software that last MODIFIED the image (FITS: SWMODIFY). Empty if unset.
///
/// <para>Read but deliberately never written from here -- the enhancement layer owns that card and
/// stamps it through the write-extras path. It is read because it is the ONLY TianWen fingerprint on
/// a derived file whose source was foreign: an <c>image sharpen</c> of a N.I.N.A. sub keeps
/// <c>SWCREATE='N.I.N.A. ...'</c>, so a scan that reads only SWCREATE re-ingests our own starless
/// plate as a fresh light.</para></param>
/// <param name="Aperture">Effective objective aperture diameter in mm (FITS: APTDIA). -1 if unknown.</param>
/// <param name="SensorModel">Sensor die model, e.g. "IMX533" (FITS: SENSOR). Empty if unknown.</param>
/// <param name="PierSide">Mount pointing state at exposure time (FITS: PIERSIDE).
/// <see cref="Devices.PointingState.Unknown"/> when the header is missing or unparseable.
/// Used by the stacking pipeline's optional pre/post-flip split (lights from
/// different pier sides see mirrored optical aberrations + flipped Bayer offsets,
/// so integrating them in separate groups is sometimes useful for diagnostics).</param>
/// <param name="SensorFullScaleAdu">The sensor's fixed ADC full-scale ADU (e.g. 16383 for a 14-bit
/// CMOS sensor) at capture time -- DISTINCT from <see cref="Image.MaxValue"/> / <see cref="Channel.MaxValue"/>,
/// which is the actual peak pixel OBSERVED in this specific frame and varies frame to frame with scene
/// brightness, seeing, hot pixels, etc. Populated from <see cref="Devices.ICameraDriver.MaxADU"/> for
/// live camera captures; null when the sensor's true full-scale isn't known (file imports, calibration
/// masters, debayer/stacking output, ...). A consumer that needs a STABLE ADU-to-[0,1] conversion across
/// frames (e.g. the planetary live-stack accumulator, <see cref="Planetary.LiveCameraFrameStream"/>)
/// should use this instead of <see cref="Image.MaxValue"/>; a consumer that wants to auto-stretch a
/// single frame to its own dynamic range should keep using MaxValue.</param>
/// <summary>How a frame's colour was calibrated, and to what.</summary>
/// <param name="R">Red multiplier.</param>
/// <param name="G">Green multiplier.</param>
/// <param name="B">Blue multiplier.</param>
/// <param name="Source">Where the triple came from. Kept because the two are not equally trustworthy and
/// a consumer inheriting a calibration deserves to know which it got. An enum, not the card's string: it is a
/// value that cannot be null, so a calibration's JSON never ends in one (#1356, dotnet/runtime#110450).</param>
/// <param name="Applied">Whether the triple is already IN the pixels (FITS <c>WBAPPLD</c>), so a renderer shows the frame
/// with no white balance of its own and nothing re-solves one. Set on an enhanced master whose broadband SPCC was applied
/// to the linear data before the enhance (<see cref="Image.WithWhiteBalanceApplied"/>); the triple stays for provenance and
/// for a layer that inherits it. False (the default, and an absent card) means the triple is a display multiplier still to
/// apply, which is what every unenhanced master carries.</param>
public readonly record struct ColourCalibration(float R, float G, float B, ColourCalibrationSource Source, bool Applied = false)
{
    /// <summary>
    /// What a triple measured from stars holds to be white (FITS <c>WBWHITE</c>). The gains alone do not say it, and another white is other
    /// gains for the same stars (<see cref="ColorCalibration.Tycho2ColorCalibration.WithWhite"/>).
    /// </summary>
    public ColourWhite White { get; init; }

    /// <summary>The triple as the renderer's white-balance multiplier.</summary>
    public (float R, float G, float B) Gains => (R, G, B);

    /// <summary>The FITS card that says a triple is already in the pixels (<see cref="Applied"/>).</summary>
    public const string AppliedCard = "WBAPPLD";

    /// <summary>The FITS <c>WBSOURCE</c> card's value for <paramref name="source"/>: <c>SPCC</c> or <c>SKYBG</c>.</summary>
    public static string CardOf(ColourCalibrationSource source) => source switch
    {
        ColourCalibrationSource.SkyBackground => "SKYBG",
        _ => "SPCC",
    };

    /// <summary>
    /// The source a <c>WBSOURCE</c> card names. <c>SKYBG</c> is the sky-background fallback; anything else, an absent card
    /// included, is SPCC, as an absent card has always read: the cards are TianWen's own and nothing else writes them.
    /// </summary>
    public static ColourCalibrationSource FromCard(string? card) =>
        string.Equals(card?.Trim(), "SKYBG", StringComparison.OrdinalIgnoreCase)
            ? ColourCalibrationSource.SkyBackground
            : ColourCalibrationSource.Spcc;
}

/// <summary>
/// How a frame's white balance was derived (FITS <c>WBSOURCE</c>, through <see cref="ColourCalibration.CardOf"/>). Its JSON names
/// are the card's, so the image metadata a frame carries (<c>FrameWire</c>, written with enum names) reads as it did while the
/// source was the card's string.
/// </summary>
public enum ColourCalibrationSource
{
    /// <summary>The photometric fit against catalogue stars (<c>SPCC</c>).</summary>
    [JsonStringEnumMemberName("SPCC")]
    Spcc,

    /// <summary>The sky-background fallback, used when SPCC could not converge (<c>SKYBG</c>).</summary>
    [JsonStringEnumMemberName("SKYBG")]
    SkyBackground,
}

/// <summary>How well this ONE frame was guided, measured over its OWN exposure window.</summary>
/// <remarks>
/// Not a rolling session average: the question a consumer asks of a sub is "was THIS one smeared", so
/// the window is <c>[ExposureStartTime, +ExposureDuration]</c> and nothing else. Samples taken while
/// the guider was settling or dithering are deliberately INCLUDED when they fall inside the window --
/// if the guider had not settled while the shutter was open then the sub really is affected, and a
/// number that hides that is worse than no number.
/// <para>Arcseconds throughout, because pixels cannot be interpreted without the guide scope's plate
/// scale, which the light frame's header does not carry.</para>
/// <para><b>Nothing else in the wild writes these cards.</b> A survey of the reference archive found
/// zero guiding keywords across N.I.N.A.- and SharpCap-authored lights, so there was no convention to
/// follow and these are ours.</para>
/// </remarks>
/// <param name="RmsTotal">Total RMS error (FITS: GUIDERMS), <c>sqrt(rmsRa^2 + rmsDec^2)</c>.</param>
/// <param name="RmsRa">RMS of the RA error (FITS: GUIRMSRA).</param>
/// <param name="RmsDec">RMS of the Dec error (FITS: GUIRMSDE).</param>
/// <param name="Peak">Largest single radial excursion in the window (FITS: GUIDEPK). Carried because
/// RMS hides exactly the failure a sub is most often ruined by: one gust, one cable snag. A high peak
/// against a low RMS is that signature, and averaging is what erases it.</param>
/// <param name="SampleCount">Guide samples the statistics were computed from (FITS: GUIDEN). Present so
/// an RMS derived from two samples is distinguishable from one derived from a hundred -- a short sub or a
/// slow guide camera both produce the former.</param>
public readonly record struct GuidingStats(
    float RmsTotal,
    float RmsRa,
    float RmsDec,
    float Peak,
    int SampleCount);

public record struct ImageMeta(
    string Instrument,
    DateTimeOffset ExposureStartTime,
    TimeSpan ExposureDuration,
    FrameType FrameType,
    string Telescope,
    float PixelSizeX,
    float PixelSizeY,
    int FocalLength,
    int FocusPos,
    Filter Filter,
    int BinX,
    int BinY,
    float CCDTemperature,
    SensorType SensorType,
    int BayerOffsetX,
    int BayerOffsetY,
    RowOrder RowOrder,
    float Latitude,
    float Longitude,
    string ObjectName = "",
    short Gain = -1,
    int Offset = -1,
    float SetCCDTemperature = float.NaN,
    double TargetRA = double.NaN,
    double TargetDec = double.NaN,
    float ElectronsPerADU = float.NaN,
    string SWCreator = "",
    string SWModifier = "",
    int Aperture = -1,
    string SensorModel = "",
    Devices.PointingState PierSide = Devices.PointingState.Unknown,
    float? SensorFullScaleAdu = null,
    int Iso = -1,
    float DeclaredPixelScale = float.NaN,
    float SiteElevation = float.NaN,
    ColourCalibration? ColourCalibration = null,
    GuidingStats? Guiding = null,
    float Airmass = float.NaN,
    string Observer = ""
)
{
    /// <summary>
    /// Optional 9-float camera-RGB to sRGB colour matrix (row-major). When
    /// non-null, the render pipeline multiplies this against the WB-corrected
    /// camera-RGB pixel to land in linear sRGB primaries before stretch and
    /// gamma. Null = identity (pass-through), the default for FITS / TIFF /
    /// unknown sensors. Populated by importers that have a per-model matrix
    /// available: e.g. the CR2 import path resolves via
    /// <see cref="FilterCurveDatabase.TryComputeCameraToSrgbMatrix"/>
    /// (spectral derivation from SASP curves) and falls back to
    /// <c>FC.SDK.Raw.CanonCameraProfiles.ResolveProfile(...)?.ComputeRgbCam()</c>
    /// (dcraw factory table). Generated by <see cref="CameraColorMatrix.CamXyzToRgbCam"/>.
    /// </summary>
    public float[]? CameraToSrgbMatrix { get; init; } = null;

    /// <summary>
    /// True when this frame's FITS IMAGETYP / FRAMETYP denoted an already-integrated MASTER
    /// calibration frame (e.g. N.I.N.A. "MASTERDARK", Astro Pixel Processor master), as opposed to
    /// a raw sub. <see cref="FrameType"/> already carries the underlying type (a "MASTERDARK" reads
    /// as <see cref="Imaging.FrameType.Dark"/>); this flag preserves the master-vs-raw distinction
    /// that the type alone loses. The dataset builder and the stacking pipeline use it to take a
    /// foreign master as it is (a single-file group needs no &gt;=2-raw median rebuild) and never to
    /// combine it with raw subs. Default false.
    /// </summary>
    public bool IsMaster { get; init; } = false;

    /// <summary>
    /// What the file's frame-type card (<c>FRAMETYP</c>, <c>IMAGETYP</c>, <c>CALFRAME</c> or <c>FRAME</c>) says, where that names no kind of frame known here
    /// (<c>BADPIXELMAP</c>, <c>SNAPSHOT</c>): <see cref="FrameType"/> is then <see cref="Imaging.FrameType.None"/>, as it is for a file with no
    /// such card, and this tells the two apart. A file that has said it is something else is never taken for what its folder is called.
    /// Null where the card is absent, empty, or was understood.
    /// </summary>
    public string? UnknownFrameType { get; init; } = null;

    /// <summary>
    /// The corrections this frame's own header says were already applied to it (<c>CALSTAT</c>, read by
    /// <see cref="Calibration.PreCalibration.Parse"/>): a light that carries them is never calibrated
    /// again for them, by the dataset bake or by <c>tianwen stack</c> (#466). Default none.
    /// </summary>
    public Calibration.CalibrationApplied PreCalibrated { get; init; } = Calibration.CalibrationApplied.None;

    /// <summary>
    /// Which frame this is since the camera was opened, 0 for the first. <c>-1</c> when the driver
    /// does not track it, which is not the same as 0.
    /// </summary>
    /// <remarks>
    /// <para><b>The first frames after a camera open are not like the rest, and nothing downstream
    /// could previously tell which they were.</b> Measured on a QHY178M 2026-09-16, powered and held
    /// at +6 C: within a run the bias is superb, a standard deviation of 0.0 to 1.1 ADU over about
    /// 230 frames with one run byte-identical across 58 consecutive frames, but the first one or two
    /// frames after an open sit at a different level, and the level a run settles to is NOT
    /// reproducible between opens (16, 20, 40, 44 and 52 all seen at identical gain, offset and
    /// temperature). A capture-side throwaway does not fix it, because there is no stable level to
    /// aim at.</para>
    /// <para>So the driver records WHICH frame this was and leaves the decision to whoever holds the
    /// whole sequence: a dark integrator can reject the first frames, a light path can flag them, a
    /// quality gate can refuse sequence 0. It also makes the effect falsifiable in the archive rather
    /// than only live, since the card travels to disk.</para>
    /// <para><b>It is a <see cref="long"/> because a planetary capture makes an ordinal cheap to
    /// exhaust.</b> A deep-sky night is a few hundred frames, but a lucky-imaging run is video rate:
    /// at 200 fps an <see cref="int"/> lasts about four months of continuous capture, and a counter
    /// that wraps silently is worse than no counter at all, since a wrapped value still reads as a
    /// valid ordinal. Eight bytes per frame buys the question never being asked.</para>
    /// <para>See <see cref="FrameCounterSource"/> for the half of this that decides whether a GAP in
    /// the sequence is evidence of a dropped frame or merely an artefact of how it was counted.</para>
    /// </remarks>
    public long FrameSequence { get; init; } = -1;

    /// <summary>
    /// Whether <see cref="FrameSequence"/> was counted by the driver or read from the camera
    /// (FITS: <c>SEQSRC</c>, <c>'SW'</c> or <c>'HW'</c>).
    /// </summary>
    /// <remarks>
    /// A dropped-frame count is only derivable from <see cref="FrameCounterSource.Hardware"/>, so a
    /// consumer that subtracts consecutive sequence numbers must read this first. Stamped together
    /// with the number and never inferred from it.
    /// </remarks>
    public FrameCounterSource FrameCounterSource { get; init; } = FrameCounterSource.None;

    /// <summary>
    /// What this image's values are worth in the counts they were taken in: the factor a straight-line rescale put on
    /// them (<see cref="LinearFit"/>'s slope), so an image put on another channel's scale still says how a count of it
    /// relates to a count of a third (<see cref="NarrowbandCombination.LineToBroadband"/>). Null is 1, the image as it was
    /// taken; FITS card <c>FLUXSCAL</c>.
    /// </summary>
    /// <remarks>
    /// Nullable rather than defaulted to 1 because this is a record struct: <c>new ImageMeta()</c> ignores an initialiser
    /// and would read 0. It is what lets one step of a combination run by itself and the next read its result: a red
    /// master fitted onto green and written out keeps the slope the H-alpha's addition to it needs.
    /// </remarks>
    public double? FluxScale { get; init; }

    /// <summary>
    /// This image's samples are on a unit scale, 1.0 its full scale, whatever its peak: a highlight may stand above 1.0
    /// and the image is still not ADU. FITS card <c>UNITREF</c>, ours. <see cref="Image.IsUnitReferred"/> reads it before it
    /// falls back to judging the scale by the peak (<see cref="Image.HasUnitScalePeak"/>).
    /// </summary>
    /// <remarks>
    /// <para><b>Why the file has to say it (#2504).</b> A deblur keeps a sharpened star's light: BlurXTerminator lifted
    /// 10P/Tempel 2's brightest star about 3.5 times, so a master peaking at 0.855 came back peaking at 2.995. Judged by
    /// its peak that file was ADU, so its histogram, its background and its star list came out empty, and every step after
    /// it in a chain divided the frame by 2.995. The peak cannot tell a lifted star from ADU; only the producer knows.</para>
    /// <para><b>Who says it.</b> The deblur, the one routine that can lift a highlight past 2.0 on its input's unit scale,
    /// says it of its result (<c>NarrowbandCombination.DeblurAsync</c>). Every step after it reads the card into this and
    /// carries its input's metadata onto its result, so the result says it too. So does a drizzle whose frames were not normalised, as a
    /// dataset's master is (<c>IntegratedMaster</c>): it divides by the first frame's full scale or peak, and the brightest star of the
    /// others may stand more than twice as high. An image that neither made says nothing, and its peak decides. A rescale clears it (<see cref="Rescale"/>): after one, 1.0 is no longer the full
    /// scale, and the peak decides again.</para>
    /// <para><b>A model still takes <c>[0, 1]</c>.</b> GraXpert's and TianWen's ONNX models refuse a peak above 1.5, so a
    /// declared image above 1.0 reaches one divided by its peak (<see cref="Image.ModelRangeDivisor"/>): the gradient step
    /// multiplies the result back, the enhance pipeline (<c>SharpenPipeline.ProcessAsync</c>, every route) runs on the
    /// divided image as it did before (#2504) and reports the divisor in its result, which a writer multiplies back (#2804).</para>
    /// <para><b>Not <c>SATURATE</c>.</b> That card says where saturation is, and a lifted star above 1.0 is not saturated:
    /// a reader that leaves out stars above <c>SATURATE</c> would leave out exactly the stars a deblur kept.</para>
    /// </remarks>
    public bool UnitReferred { get; init; }

    /// <summary>
    /// How many times quieter an enhance left this image than its input (the mean noise in over the noise out, compounding
    /// over earlier enhances), null for an image no enhance has touched; FITS card <c>NOISERED</c>. A stretch sizes its
    /// black point by the noise, and the noise of a denoised frame is a fraction of the data's real depth, so every auto
    /// stretch multiplies the frame's measured noise back by this (<see cref="StretchSolver.ComputeStretchUniforms"/>'s
    /// <c>noiseScale</c>): one rule for the viewer, a reopened file and the CLI.
    /// </summary>
    /// <remarks>Nullable rather than defaulted to 1, for the reason <see cref="FluxScale"/> is.</remarks>
    public double? NoiseReduction { get; init; }

    /// <summary>
    /// How a picture of this frame is to get its colours, as the person chose it when the master was stacked; FITS card <c>COLOURS</c>
    /// (<see cref="PictureColoursExtensions.Card"/>). <see cref="PictureColours.Auto"/> where nothing was chosen. Every step after the stack
    /// carries it on, so an enhanced master opens as its raw one does.
    /// </summary>
    public PictureColours Colours { get; init; }

    /// <summary>
    /// Whether the two emission lines of a colour camera's picture have been taken apart, so that each colour holds its own line and none of the
    /// other's (<see cref="Image.WithLinesApart"/>, #535); FITS card <c>LINESEP</c> (<see cref="LineLeak.Card"/>). It is done once, and a step that
    /// wants it done can say so.
    /// </summary>
    public bool LinesApart { get; init; }

    /// <summary>
    /// The <see cref="NoiseReduction"/> an image carries after a step took its noise from <paramref name="before"/> to
    /// <paramref name="after"/> (<see cref="Image.EstimateNoiseProfile"/>, each the mean over its channels), compounding over
    /// <paramref name="earlier"/>, the step's input's own; never below 1, so a step that adds noise (a deblur) leaves it as
    /// it was. Null when either side has no noise to read and nothing earlier was recorded. The ONE rule for the enhance
    /// program and every verb that runs an enhancer on its own (<c>image denoise</c>): a plate denoised outside the program
    /// and not stamped was read by every auto stretch as that much cleaner data and stretched that much harder.
    /// </summary>
    public static double? CompoundNoiseReduction(ImmutableArray<float> before, ImmutableArray<float> after, double? earlier)
    {
        var (b, a) = (MeanNoise(before), MeanNoise(after));
        return b > 0 && a > 0 ? Math.Max(1.0, b / a) * (earlier ?? 1.0) : earlier;
    }

    private static double MeanNoise(ImmutableArray<float> profile)
    {
        if (profile.IsDefaultOrEmpty)
        {
            return 0;
        }
        var sum = 0.0;
        foreach (var sigma in profile)
        {
            sum += sigma;
        }
        return sum / profile.Length;
    }

    /// <summary>
    /// The frame's PICTURE, as the IRAF <c>DATASEC</c> card declares it: the sub-rectangle of the
    /// raster that carries light, 0-based with an exclusive width (<see cref="FitsSection"/> owns the
    /// conversion). Null when the file declares none, which is the common case and means "the whole
    /// raster", NOT "unknown".
    /// </summary>
    /// <remarks>
    /// <b>This is metadata and the raster is left whole.</b> A frame that was captured with its
    /// shielded columns in it carries them, and they are worth keeping: <see cref="BiasSection"/>
    /// points at them. Cropping is a decision for a consumer, the way
    /// <c>CanonRawFile.ActiveArea</c> is applied by <c>Image.TryReadCanonRaw</c> rather than by
    /// FC.SDK.Raw. See <c>docs/plans/sensor-active-area.md</c>.
    /// </remarks>
    public PixelRect? DataSection { get; init; } = null;

    /// <summary>
    /// Where the image sits on its stack's reference frame and what it was registered on (<c>ALIGNMNT</c>, <c>CANVASX0</c>/<c>CANVASY0</c>,
    /// <c>REFFRAME</c>; <see cref="Stacking.AlignmentProvenance"/>), read from the header by <c>ParseImageMetaFromHeader</c> and written back
    /// by <c>WriteToFitsFile</c>, so every step that keeps its input's metadata keeps where the plate sits (#2568: two branches of one comet
    /// stack are blended by these cards). A step that moves the pixels moves the origin (<see cref="Stacking.AlignmentProvenance.ForCrop"/>).
    /// Null where the header has no <c>ALIGNMNT</c>. Not in the image JSON: it is a property of a file on a canvas, never of a frame on the wire.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Stacking.AlignmentProvenance? Alignment { get; init; } = null;

    /// <summary>
    /// The rectangle of a stack's canvas that every one of its frames reaches, as the <c>STACKSEC</c> card states it: 0-based with an
    /// exclusive width here, an IRAF section string in the file (<see cref="FitsSection"/>). Null for a single frame, for a picture
    /// composed of several stacks, and for a master written before the card.
    /// </summary>
    /// <remarks>
    /// The crop of a master goes by it (<see cref="Image.CoverageCropRectangle"/>), because a coverage plane cannot say it: the plane counts the
    /// frames that were USED at a pixel, and a stack leaves a frame out of a whole part of the picture where its sky stands off the others'
    /// (<c>SkyClip</c>, #2815). That part is no edge of the picture, and read as one it cost a master nine tenths of itself (#2952). A step that
    /// moves the pixels moves the rectangle. Of a mosaic (<see cref="Stacking.AlignmentProvenance.IsMosaic"/>), which has no part that every light
    /// reaches, it is all of it. Not in the image JSON, for the reason <see cref="Alignment"/> is not.
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public PixelRect? StackSection { get; init; } = null;

    /// <summary>
    /// The usable shielded strip, as the IRAF <c>BIASSEC</c> card declares it, 0-based with an
    /// exclusive width. Null when the file declares none.
    /// </summary>
    /// <remarks>
    /// <b>It is the MEASURED usable strip, not the whole discarded margin.</b> The columns between a
    /// shielded region and the picture are typically lit but only partly masked, so they belong to
    /// neither and a consumer that takes "everything outside DATASEC" gets a contaminated reference.
    /// <b>And what a CMOS body exposes here is optically black PHOTOSITES, which integrate dark
    /// current like every other pixel</b>, so a level taken in it is bias plus mean dark, never a
    /// dark frame's substitute.
    /// </remarks>
    public PixelRect? BiasSection { get; init; } = null;

    /// <summary>
    /// The camera's readout mode by its vendor's name (FITS: <c>READOUTM</c>, N.I.N.A.'s card), such as a QHY294PROC's
    /// "11M MODE" or "47M MODE"; null when the camera has a single mode or the file does not say. A mode can change the
    /// photosite, the frame and how the colour filter is read out, so frames of two modes are not one population.
    /// </summary>
    public string? ReadoutMode { get; init; } = null;

    /// <summary>
    /// The saturation a planetary colour balance took this frame to (FITS: the balance's <c>CBALSAT</c> card,
    /// <see cref="Planetary.PlanetaryColourBalance"/>, #1212), null for a frame no balance touched (<see cref="IsColourBalanced"/>). Null,
    /// not NaN: <c>new ImageMeta { ... }</c> on this record struct runs no property initialiser, so a NaN default read 0, balanced.
    /// </summary>
    /// <remarks>
    /// Set by <see cref="Planetary.PlanetaryColourBalance.Apply"/> on the image it makes, read back by the one header parse, and written
    /// by the one FITS writer whatever its caller passes: written only through the balance's own cards (<c>ColourBalance.HeaderCards</c>),
    /// a balanced master that <c>planetary sharpen</c>, compose, derotate or an <c>image</c> verb wrote went out unmarked and came back
    /// with a black point a channel, the navy sky of #1229 (#1411).
    /// </remarks>
    public double? ColourBalanceSaturation { get; init; }

    /// <summary>
    /// Whether a planetary colour balance took each channel's sky off this frame (<see cref="ColourBalanceSaturation"/>), so its sky sits at
    /// zero in every channel while its noise is wider where the balance's gain is larger. The planetary stretch then takes one black point
    /// for all three channels (#1229).
    /// </summary>
    public readonly bool IsColourBalanced => ColourBalanceSaturation is not null;

    /// <summary>
    /// How sharp a planetary stack is, read on its own limb before any turn (FITS <c>LIMBEDGE</c>, #1349): its edge's transfer at 0.1 cycles a
    /// pixel against its limb fit's sharp model (<see cref="Planetary.PlanetaryFinestBand.StackEdge"/>), both normalised on the disk, so neither
    /// a gain nor a sky moves it. Set by a compose's registration, read back by the one header parse and written by the one FITS writer, so
    /// the steps' verbs carry it; null where none was read. A join band by band picks a filter's sharpest stack by it: the band 2 energy it
    /// picked by before read a burst at another gain, scaled 1.40 times, as the sharpest.
    /// </summary>
    public double? LimbEdge { get; init; }

    /// <summary>
    /// The f-number the file states (FITS: FOCRATIO); null where it states none. It is what the capture program was told, which says nothing of a lens that was stopped down by hand:
    /// <see cref="Calibration.FocalRatio"/> weighs it against the folder's name.
    /// </summary>
    public double? StatedFRatio { get; init; }

    /// <summary>
    /// Rescales the scale-dependent metadata by the same factor applied to the pixel values, keeping
    /// the invariant that <see cref="SensorFullScaleAdu"/> is always in the SAME units as the pixel
    /// data (mirroring how <see cref="Image.Pedestal"/> travels through every rescale). After a
    /// divide-by-full-scale normalisation it lands at 1.0 -- still meaningful: a pixel at 1.0 is
    /// saturated, a frame peaking at 0.5 sits at half well. Single implementation shared by
    /// <see cref="Image"/>'s rescale paths and <see cref="Planetary.LiveCameraFrameStream"/> --
    /// a re-inlined copy at any consumer drifts the moment this logic changes.
    /// <para>A rescale also clears <see cref="UnitReferred"/>: the samples are no longer on the scale whose full scale
    /// was 1.0 (a unit image multiplied out to ADU, or divided by its own peak), so the peak decides again.</para>
    /// </summary>
    internal readonly ImageMeta Rescale(float pixelScaleFactor)
    {
        var rescaled = SensorFullScaleAdu is { } adu
            ? this with { SensorFullScaleAdu = adu * pixelScaleFactor }
            : this;
        return pixelScaleFactor != 1f && rescaled.UnitReferred ? rescaled with { UnitReferred = false } : rescaled;
    }

    /// <summary>
    /// Pixel scale in arcsec/pixel of one UNBINNED photosite, derived from pixel size and focal length.
    /// Returns NaN if either value is unavailable. Not the scale of a binned frame's pixels, which is
    /// <see cref="DerivedImageScale"/>.
    /// </summary>
    public readonly double DerivedPixelScale =>
        Astrometry.CoordinateUtils.PixelScaleArcsec(PixelSizeX, FocalLength);

    /// <summary>
    /// The scale in arcsec/pixel of the frame's OWN pixels, derived from the photosite pitch times
    /// <see cref="BinX"/> and the focal length: the quantity <see cref="DeclaredPixelScale"/> states,
    /// and what <c>PIXSCALE</c> is written from. NaN when the pitch, the focal length or the binning is
    /// unknown.
    /// </summary>
    /// <remarks>
    /// The writer used to stamp <c>PIXSCALE</c> from <see cref="DerivedPixelScale"/>, while every
    /// reader takes <c>PIXSCALE</c> as the frame's own scale and prefers it over anything derived, so a
    /// binned frame read back as BinX times finer than it is and handed that to the plate solver.
    /// </remarks>
    public readonly double DerivedImageScale => BinX > 0
        ? Astrometry.CoordinateUtils.PixelScaleArcsec(PixelSizeX * BinX, FocalLength)
        : double.NaN;

    /// <summary>
    /// F-ratio derived from <see cref="FocalLength"/> and <see cref="Aperture"/>
    /// (FITS: FOCRATIO). NaN if either is unknown.
    /// </summary>
    public readonly double DerivedFRatio =>
        FocalLength > 0 && Aperture > 0
            ? (double)FocalLength / Aperture
            : double.NaN;

    /// <summary>
    /// Aperture collecting area in cm^2 derived from <see cref="Aperture"/>
    /// (FITS: APTAREA). NaN if aperture is unknown. Treats the aperture as an
    /// unobstructed circle; refractors and reflectors with central obstruction
    /// are slightly over-reported, which is the common FITS convention.
    /// </summary>
    public readonly double DerivedApertureAreaCm2 =>
        Aperture > 0
            ? Math.PI * 0.25 * (Aperture / 10.0) * (Aperture / 10.0)
            : double.NaN;
}
