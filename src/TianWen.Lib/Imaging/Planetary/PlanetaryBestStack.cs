using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging.Optics;

namespace TianWen.Lib.Imaging.Planetary;

/// <summary>
/// What the best stack of a recorded capture is made with: the planet (its de-rotation and the derived sharpening's limb fit), the
/// telescope's pupil (the derived sharpening's diffraction), and, left at their defaults, the measured best of everything else.
/// </summary>
/// <param name="Planet">The planet, from the capture's name (<see cref="PlanetaryCaptureName"/>) or the user; null when neither says.</param>
/// <param name="Telescope">The telescope's pupil (<see cref="PlanetaryBestStack.PupilFor"/>); null sharpens by the preset with the limb kept.</param>
public sealed record PlanetaryBestStackOptions(CatalogIndex? Planet, Pupil? Telescope)
{
    /// <summary>The batch stack's options; its de-rotation is set from <see cref="Planet"/> unless one is given here.</summary>
    public PlanetaryStackOptions Stack { get; init; } = new PlanetaryStackOptions();

    /// <summary>Each channel's effective wavelength, nm; empty for 550 on a mono capture and 610, 530, 460 on a colour one.</summary>
    public ImmutableArray<double> WavelengthsNm { get; init; } = [];

    /// <summary>The limb fix the derived sharpening applies; null for <see cref="PlanetarySharpenOptions.Fix"/>'s default.</summary>
    public PlanetaryLimbFix? Fix { get; init; }

    /// <summary>
    /// The saturation a colour master of Jupiter or Saturn is balanced at (<see cref="PlanetaryColourBalance"/>, #1212, #1235); null leaves its colours
    /// as the camera recorded them.
    /// </summary>
    public double? ColourSaturation { get; init; } = PlanetaryColourBalance.DefaultSaturation;

    /// <summary>
    /// Whether that balance goes through the camera's own colour matrix, found by the master's INSTRUME
    /// (<see cref="PlanetaryColourBalance.CameraColourAsync"/>, #1279 rule E; the owner, 2026-10-12): the default. Off is the balance before,
    /// a gain a channel alone; a camera the curves do not know is balanced without one either way.
    /// </summary>
    public bool CameraMatrix { get; init; } = true;

    /// <summary>
    /// How far past the truth bands 2 and 3 are sharpened (<see cref="PlanetarySharpenOptions.Strength"/>, #1251): one, the default, is the
    /// derived sharpening at the truth; a capture's own post sits at about 1.5 to 2.
    /// </summary>
    public double Strength { get; init; } = 1;

    /// <summary>
    /// Sharpen a colour master's luminance once and keep the stack's own colour (<see cref="PlanetarySharpenOptions.LuminanceOnly"/>, #1295):
    /// an option, since on the colour twins it left the colour further from the truth than sharpening each channel, while on a real capture it
    /// takes away the teal fringe between Saturn's globe and its inner ring.
    /// </summary>
    public bool LuminanceOnly { get; init; }

    /// <summary>
    /// What the derived gains restore toward (<see cref="PlanetarySharpenOptions.Target"/>, #1366): by default the aperture where the master
    /// resolves the telescope and the telescope elsewhere (<see cref="PlanetarySharpenTarget.Auto"/>, #1632), or either by name.
    /// </summary>
    public PlanetarySharpenTarget Target { get; init; }

    /// <summary>
    /// The strengths whose gains the run also fits, kept with the master as it was sharpened, before its colour balance
    /// (<see cref="PlanetaryBestStackResult.Layer"/>, #1314): a viewer shows the run's master at each of them without deriving again.
    /// Empty, the default, keeps none.
    /// </summary>
    public ImmutableArray<double> FitStops { get; init; } = [];
}

/// <summary>The best stack of a capture: the stack as integrated (linear) and as sharpened, and how it was sharpened, in words.</summary>
public sealed record PlanetaryBestStackResult(PlanetaryStackResult Stack, Image Sharpened, string HowSharpened)
{
    /// <summary>The colour balance both masters were given (<see cref="PlanetaryColourBalance"/>), null when none was.</summary>
    public ColourBalance? Balance { get; init; }

    /// <summary>
    /// What a viewer's sharpening layer shows the run through (#1314), when <see cref="PlanetaryBestStackOptions.FitStops"/> asked for it
    /// and the gains were derived: the master as it was sharpened, before its colour balance, and the derivation the run made of it, its
    /// gains at every stop and the limb with the balance. Null otherwise. The caller owns its master.
    /// </summary>
    public BestStackLayer? Layer { get; init; }

    /// <summary>The colour balance in words, or why there was none.</summary>
    public string HowBalanced { get; init; } = "";
}

/// <summary>
/// The enhanced pipeline's batch stack and sharpening as ONE routine (#1159, docs/plans/planetary-restoration.md, "The enhanced
/// pipeline"): <c>tianwen planetary stack</c> and the GUI's "Best stack" of a recorded capture both run it, so the two cannot drift.
/// The alignment-point stack at the measured defaults (<see cref="PlanetaryStackOptions"/>), de-rotated once the planet's turn moves
/// its disk's middle a pixel, then sharpened by gains derived through the limb's edge (<see cref="PlanetarySharpening"/>) when the
/// planet, the capture's time and the telescope are known, else by the preset.
/// </summary>
public static class PlanetaryBestStack
{
    /// <summary>A turn smaller than this, the disk's middle moved over the run, is not worth de-rotating unasked.</summary>
    public const double TurnWorthDerotatingPx = 1;

    /// <summary>
    /// The de-rotation a capture of <paramref name="planet"/> gets: every run when <paramref name="always"/>, else once its turn moves
    /// the disk's middle <see cref="TurnWorthDerotatingPx"/>; null for a planet with no rotation model (or none named). Saturn's globe
    /// turns under rings that stay where they lie (S5, #1234). Mars only when asked (#1436): on the EdgeHD 11's 9-minute capture the
    /// stack not de-rotated read 0.01 to 0.02 closer to the post in every band's correlation than the one de-rotated.
    /// </summary>
    public static PlanetaryDerotationOptions? DerotationFor(CatalogIndex? planet, bool always = false)
        => planet is { } turning && PhysicalEphemeris.SupportsPlanetaryStacking(turning) && (always || turning is not CatalogIndex.Mars)
            ? new PlanetaryDerotationOptions(turning) { MinimumTurnPx = always ? 0 : TurnWorthDerotatingPx }
            : null;

    /// <summary>
    /// A telescope's pupil from what a profile says of it: the aperture, and the central obstruction its design usually has
    /// (the owner's choice of 2026-10-02: a Newtonian 0.25 with its four-vane spider, a Schmidt or Maksutov Cassegrain 0.33, a
    /// Newtonian-Cassegrain 0.3, a RASA 0.4, a refractor, an astrograph or an unknown design none). Null with no aperture.
    /// </summary>
    public static Pupil? PupilFor(int? apertureMm, OpticalDesign design)
    {
        if (apertureMm is not { } mm || mm <= 0)
        {
            return null;
        }
        var diameter = mm / 1000.0;
        return design switch
        {
            OpticalDesign.Newtonian => new Pupil(diameter, ObstructionRatio: 0.25, Vanes: 4, VaneWidthM: 0.001),
            OpticalDesign.NewtonianCassegrain => new Pupil(diameter, ObstructionRatio: 0.3),
            OpticalDesign.SCT or OpticalDesign.Cassegrain => new Pupil(diameter, ObstructionRatio: 0.33),
            OpticalDesign.RASA => new Pupil(diameter, ObstructionRatio: 0.4),
            _ => new Pupil(diameter),
        };
    }

    /// <summary>
    /// The pupil a capture's header names (#1179): a TianWen recording writes its OTA's aperture and design in the SER header's
    /// Telescope field (<see cref="PlanetaryCaptureName.TelescopeField"/>); null where the field names no aperture.
    /// </summary>
    public static Pupil? PupilOf(string? telescopeField)
    {
        var (apertureMm, design) = PlanetaryCaptureName.Telescope(telescopeField);
        return PupilFor(apertureMm, design);
    }

    /// <summary>
    /// The stack of <paramref name="stream"/> by <paramref name="options"/>, sharpened, with the stage it is in and how far through it
    /// reported to <paramref name="progress"/> (#1879): Stacking by the frames loaded against those it will load (a de-rotated run's
    /// limb-fit loads counted), then Derotating, Finishing, Sharpening and BalancingColour as each starts; the last stage ends at 1.
    /// Writing is the caller's. The caller owns both images of the result.
    /// </summary>
    public static async Task<PlanetaryBestStackResult> RunAsync(IPlanetaryFrameStream stream, PlanetaryBestStackOptions options,
        IProgress<PlanetaryStackProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var stackOptions = options.Stack.Derotation is null ? options.Stack with { Derotation = DerotationFor(options.Planet) } : options.Stack;
        stackOptions = stackOptions with { Planet = stackOptions.Planet ?? options.Planet };
        var frames = stream.FrameCount;
        using var counted = new ProgressFrameStream(stream, ExpectedLoads(frames, stackOptions),
            stackOptions.Derotation is null ? 0 : QuarterLoads(frames) + 2 * QuarterLoads(frames / 4), KeepLoads(frames, stackOptions), progress);
        var result = await new LuckyImagingStacker().StackAsync(counted, stackOptions, counted, cancellationToken).ConfigureAwait(false);
        // The master is handed on with the result; only a sharpening that throws leaves it here to release.
        var handedOn = false;
        try
        {
            progress?.Report(new PlanetaryStackProgress(PlanetaryStackStage.Sharpening, 0));
            var (sharpened, how, derived) = SharpenCore(result.Master, options.Planet, result.Epoch, options.Telescope, options.WavelengthsNm,
                options.Fix, options.Strength, options.LuminanceOnly, options.FitStops, options.Target);
            var lastStage = PlanetaryStackStage.Sharpening;
            if (options.ColourSaturation is not null)
            {
                lastStage = PlanetaryStackStage.BalancingColour;
                progress?.Report(new PlanetaryStackProgress(lastStage, 0));
            }
            // The balance comes after the sharpening, which reads each channel's edge through that channel's own diffraction: the
            // saturation mixes the channels.
            var camera = options.CameraMatrix && options.ColourSaturation is not null && result.Master.ChannelCount == 3
                ? await PlanetaryColourBalance.CameraColourAsync(result.Master.ImageMeta.Instrument, cancellationToken).ConfigureAwait(false)
                : null;
            var (balance, howBalanced) = options.ColourSaturation is { } saturation
                ? PlanetaryColourBalance.For(result.Master, options.Planet, result.Epoch, saturation, camera, cancellationToken: cancellationToken)
                : (null, "colours left as captured");
            if (balance is not null && camera is null && options.CameraMatrix)
            {
                howBalanced = $"{howBalanced} ({PlanetaryColourBalance.WithoutMatrix(result.Master.ImageMeta.Instrument)})";
            }
            // The layer re-sharpens the master as it was sharpened here, and draws the balance last, as this run gives it (#1314).
            var layer = derived is var (sharpening, sharpenedWith, pupil) && !options.FitStops.IsDefaultOrEmpty && sharpening.Limb is not null
                ? new BestStackLayer(result.Master.Clone(), LayerOf(sharpening, sharpenedWith, pupil, balance, channels: null, options.Strength))
                : null;
            if (balance is not null)
            {
                var (balancedMaster, balancedSharpened) = (balance.Apply(result.Master), balance.Apply(sharpened));
                result.Master.Release();
                sharpened.Release();
                (result, sharpened) = (result with { Master = balancedMaster }, balancedSharpened);
            }
            handedOn = true;
            progress?.Report(new PlanetaryStackProgress(lastStage, 1));
            return new PlanetaryBestStackResult(result, sharpened, how) { Balance = balance, HowBalanced = howBalanced, Layer = layer };
        }
        finally
        {
            if (!handedOn)
            {
                result.Master.Release();
            }
        }
    }

    /// <summary>
    /// <paramref name="master"/> sharpened as the pipeline sharpens it: by gains derived through the limb's edge when the planet (one
    /// with a rotation model: Jupiter, or Saturn read around its rings since S4, #1184), the instant it shows (<paramref name="epoch"/>,
    /// else its own DATE-OBS and EXPTIME's middle) and the telescope are known and its limb fits; by
    /// <see cref="WaveletSharpenOptions.PlanetaryDefault"/> with the limb kept as stacked when only the telescope is missing; by the preset
    /// alone when the planet or the time is unknown or the limb does not fit. The words say which, and why. A <paramref name="strength"/> past
    /// one takes bands 2 and 3 past the truth (<see cref="PlanetarySharpenOptions.Strength"/>, #1251), and <paramref name="luminanceOnly"/>
    /// sharpens a colour master's luminance once, keeping the stack's colour (<see cref="PlanetarySharpenOptions.LuminanceOnly"/>, #1295);
    /// <paramref name="target"/> is what the derived gains restore toward (#1366). <paramref name="channelLimb"/>, <paramref name="limbDarkening"/>
    /// and <paramref name="heldMinnaertK"/> are what a colour master's channels are read against and how the limb fit takes Minnaert's k
    /// (#1498, <see cref="PlanetarySharpenOptions.ChannelLimb"/>, <see cref="PlanetarySharpenOptions.HeldMinnaertK"/>), and <paramref name="edgeReach"/>
    /// how far the kernel is read off the limb's edge before its physics carries it (<see cref="PlanetarySharpenOptions.EdgeReach"/>);
    /// <paramref name="plateScaleArcsec"/>, the master's plate scale, holds the limb fit's radius at it (<see cref="PlanetarySharpenOptions.PlateScaleArcsec"/>,
    /// #1498); <paramref name="gainsModel"/> takes each channel's gains from a learned model where the master lies inside what it was fitted on
    /// (<see cref="PlanetarySharpenOptions.GainsModel"/>, #1552). The caller owns the image.
    /// </summary>
    public static (Image Sharpened, string How) Sharpen(Image master, CatalogIndex? planet, DateTimeOffset? epoch, Pupil? telescope,
        ImmutableArray<double> wavelengthsNm = default, PlanetaryLimbFix? fix = null, double strength = 1, bool luminanceOnly = false,
        PlanetarySharpenTarget target = PlanetarySharpenTarget.Auto, PlanetaryChannelLimb channelLimb = PlanetaryChannelLimb.Shared,
        PlanetaryLimbDarkening limbDarkening = PlanetaryLimbDarkening.Fitted, ImmutableArray<double> heldMinnaertK = default, double? edgeReach = null,
        double? plateScaleArcsec = null, PlanetaryGainsModel? gainsModel = null)
    {
        var (sharpened, how, _) = SharpenCore(master, planet, epoch, telescope, wavelengthsNm, fix, strength, luminanceOnly, [], target, channelLimb,
            limbDarkening, heldMinnaertK, edgeReach, plateScaleArcsec, gainsModel);
        return (sharpened, how);
    }

    // Sharpen, and where the gains were derived the result and the options it was made with, for a viewer's layer (#1314).
    private static (Image Sharpened, string How, (PlanetarySharpenResult Result, PlanetarySharpenOptions Options, Pupil Pupil)? Derived) SharpenCore(
        Image master, CatalogIndex? planet, DateTimeOffset? epoch, Pupil? telescope, ImmutableArray<double> wavelengthsNm, PlanetaryLimbFix? fix,
        double strength, bool luminanceOnly, ImmutableArray<double> fitStops, PlanetarySharpenTarget target,
        PlanetaryChannelLimb channelLimb = PlanetaryChannelLimb.Shared, PlanetaryLimbDarkening limbDarkening = PlanetaryLimbDarkening.Fitted,
        ImmutableArray<double> heldMinnaertK = default, double? edgeReach = null, double? plateScaleArcsec = null, PlanetaryGainsModel? gainsModel = null)
    {
        if (SharpenOptionsFor(master, planet, epoch, telescope, wavelengthsNm) is not { } options)
        {
            return (WaveletSharpen.Sharpen(master, PresetAt(strength)),
                $"PlanetaryDefault{StrengthWords(strength)}: the sharpening is derived only for a named Mars, Jupiter or Saturn with frame times", null);
        }
        options = options with
        {
            Strength = strength,
            LuminanceOnly = luminanceOnly,
            FitStops = fitStops.IsDefault ? [] : fitStops,
            Target = target,
            ChannelLimb = channelLimb,
            LimbDarkening = limbDarkening,
            HeldMinnaertK = heldMinnaertK.IsDefault ? [] : heldMinnaertK,
            EdgeReach = edgeReach,
            PlateScaleArcsec = plateScaleArcsec,
            GainsModel = gainsModel,
        };
        if (fix is { } chosen)
        {
            options = options with { Fix = chosen };
        }
        if (PlanetarySharpening.Sharpen(master, options) is not { } result)
        {
            return (WaveletSharpen.Sharpen(master, PresetAt(strength)),
                $"PlanetaryDefault{StrengthWords(strength)}: the planet's limb could not be fitted, so the sharpening cannot be derived", null);
        }
        var inv = CultureInfo.InvariantCulture;
        return (result.Sharpened, result.Derived
            ? string.Create(inv, $"gains {string.Join(", ", result.Gains.Select(g => g.ToString("0.00", inv)))} derived through the limb's edge{TargetWords(result.Target)}{StrengthWords(strength)}{(luminanceOnly && master.ChannelCount == 3 ? " on the luminance, the stack's colour kept" : "")}, {Describe(result.Fix)}{(result.LearnedInWords() is { } learned ? $"; {learned}" : "")}")
            : $"PlanetaryDefault{StrengthWords(strength)} with the limb kept as stacked; the telescope's aperture gives the derived sharpening",
            result.Derived && options.Pupil is { } pupil ? (result, options, pupil) : null);
    }

    // What a derived sharpening hands a live view: the first channel's gains at the strength asked, every channel's at each stop, and the
    // limb with the colour balance and the colours' reading it was made with, worded as a derivation (#1314).
    private static DerivedGains LayerOf(PlanetarySharpenResult result, PlanetarySharpenOptions options, Pupil pupil, ColourBalance? balance,
        PlanetaryChannelAlignmentResult? channels, double strength)
    {
        var lead = string.Create(CultureInfo.InvariantCulture,
            $"derived for {options.Planet} through a {pupil.DiameterM * 1000:0} mm pupil at {options.WavelengthsNm[0]:0} nm{TargetWords(result.Target)}");
        var tail = (channels is null ? "" : $"; {channels.Describe()}") + (balance is null ? "" : $"; {balance.Describe()}");
        return new DerivedGains([.. result.Gains.Select(g => (float)g)], $"{lead}{StrengthWords(strength)}{tail}", result.Limb?.WithColour(balance, channels))
        {
            Stops = result.Stops,
            Lead = lead,
            Tail = tail,
        };
    }

    // The preset with bands 2 and 3 at a strength, by the one rule (PlanetarySharpening.Strengthened).
    private static WaveletSharpenOptions PresetAt(double strength)
    {
        var preset = WaveletSharpenOptions.PlanetaryDefault;
        return strength == 1
            ? preset
            : preset with { Gains = [.. PlanetarySharpening.Strengthened([.. preset.Gains.Select(g => (double)g)], strength).Select(g => (float)g)] };
    }

    // The target in words, where the telescope was undone too (#1632).
    internal static string TargetWords(PlanetarySharpenTarget target)
        => target is PlanetarySharpenTarget.Aperture ? " toward the aperture (the telescope's diffraction undone)" : "";

    // A strength in words, where it is not the truth's.
    internal static string StrengthWords(double strength)
        => strength == 1 ? "" : string.Create(CultureInfo.InvariantCulture, $" at strength {strength:0.##} past the truth (bands 2 and 3)");

    /// <summary>
    /// The gains <see cref="Sharpen"/> would derive for <paramref name="master"/>, finest scale first, for a live view's wavelet sliders
    /// to sharpen every later master with (<see cref="SliderOptions"/>), and the limb it drew, which those masters are drawn outside of as
    /// the batch draws it (<see cref="PlanetaryLiveLimb"/>, #1201): the derivation is the slow part (its cost moves with the master's size, the planet and the machine), the gains and the limb are
    /// cheap to apply. Empty, with no limb and the reason in words, where nothing is derived: no telescope, no planet with a rotation
    /// model, no time, or a limb that does not fit. A colour master's red and blue planes are first moved onto green by their limbs, as
    /// the batch moves its master's (<see cref="PlanetaryChannelAlignment"/>), and the gains and the balance read on it so moved: the limb
    /// carries that reading, which every later master is moved by (<see cref="PlanetaryLiveLimb.Channels"/>, #1202). Its gains are its first
    /// channel's, and the limb carries the colour balance the batch would give it at <paramref name="colourSaturation"/>
    /// (<see cref="PlanetaryLiveLimb.Balance"/>, #1212; null leaves the colours as captured). A <paramref name="strength"/> past one seeds bands
    /// 2 and 3 past the truth (<see cref="PlanetarySharpenOptions.Strength"/>, #1251), as the batch sharpens at it. The gains at every one of
    /// <paramref name="stops"/> are fitted in the same derivation (<see cref="DerivedGains.Stops"/>, #1314), so a viewer switches between them
    /// without deriving again. The balance goes through <paramref name="camera"/>'s matrix when one is given, as the batch's does
    /// (<see cref="PlanetaryBestStackOptions.CameraMatrix"/>, #1279).
    /// </summary>
    public static DerivedGains DeriveGains(Image master, CatalogIndex? planet, DateTimeOffset? epoch, Pupil? telescope,
        ImmutableArray<double> wavelengthsNm = default, double? colourSaturation = PlanetaryColourBalance.DefaultSaturation, double strength = 1,
        ImmutableArray<double> stops = default, CameraColour? camera = null, IProgress<PlanetaryStackProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(master);
        if (telescope is not { } pupil)
        {
            return new DerivedGains([], "the gains are derived only for a telescope: give its aperture", null);
        }
        // The gains and the limb do not depend on the limb fix, which only the batch sharpening applies; floored is the cheapest to make.
        if (SharpenOptionsFor(master, planet, epoch, telescope, wavelengthsNm) is not { } options)
        {
            return new DerivedGains([], "the gains are derived only for a named Mars, Jupiter or Saturn with frame times", null);
        }
        // A live master's colours lie where the atmosphere's dispersion put them, 6.4 px red to blue on 2022-10-09 (#1202): moved onto
        // green here as the batch moves its master's, read once and given to every later master.
        // Finishing is the stage whose words cover the channels' limb fits (PlanetaryStackStage.Finishing); a mono master has none to report.
        if (master.ChannelCount == 3)
        {
            progress?.Report(new PlanetaryStackProgress(PlanetaryStackStage.Finishing, 0));
        }
        var (aligned, channels) = master.ChannelCount == 3
            ? PlanetaryChannelAlignment.Align(master, PlanetaryFrameLayout.Rgb, PlanetaryChannelAlignment.LimbOptionsFor(options.Planet, options.When))
            : (master, null);
        try
        {
            progress?.Report(new PlanetaryStackProgress(PlanetaryStackStage.Sharpening, 0));
            if (PlanetarySharpening.Sharpen(aligned, options with { Fix = PlanetaryLimbFix.Floored, Strength = strength, FitStops = stops.IsDefault ? [] : stops })
                is not { } result)
            {
                return new DerivedGains([], "the planet's limb could not be fitted", null);
            }
            try
            {
                var inv = CultureInfo.InvariantCulture;
                if (!result.Derived || result.Gains.IsDefaultOrEmpty)
                {
                    return new DerivedGains([], "the gains could not be derived", null);
                }
                // The colour balance the batch gives a master of this planet (#1212), read once here and given to every master drawn.
                if (aligned.ChannelCount == 3 && colourSaturation is not null)
                {
                    progress?.Report(new PlanetaryStackProgress(PlanetaryStackStage.BalancingColour, 0));
                }
                var balance = aligned.ChannelCount == 3 && colourSaturation is { } saturation
                    ? PlanetaryColourBalance.For(aligned, options.Planet, options.When, saturation, camera).Balance
                    : null;
                return LayerOf(result, options, pupil, balance, channels, strength);
            }
            finally
            {
                result.Sharpened.Release();
            }
        }
        finally
        {
            // Applied is exactly when Align made a new image; otherwise it handed the master back.
            if (channels is { Applied: true })
            {
                aligned.Release();
            }
        }
    }

    /// <summary>
    /// A live view's wavelet sliders set to derived <paramref name="gains"/>: the same a trous gains as the derived sharpening, no
    /// denoise (the derivation weighed the noise already), each channel held at its darkest level and NOT clamped at its peak: the derived
    /// sharpening keeps what it lifts past the stack's brightest pixel, and a ceiling there cut a Best view at strength 1.5 by 0.27 of the
    /// disk's level from the batch (#1314; at the truth the lift had stayed under the peak). Outside the limb a master is then drawn by the
    /// limb the derivation kept (<see cref="PlanetaryLiveLimb.Draw"/>, #1201), which holds the inside at the sky. One builder, so the GUI's
    /// sliders and <c>planetary sharpen --sliders</c>, which measures them, sharpen alike.
    /// </summary>
    public static WaveletSharpenOptions SliderOptions(ImmutableArray<float> gains)
        => new WaveletSharpenOptions { Gains = gains, HoldAtDarkest = true, Clamp = false };

    /// <summary>
    /// The instant <paramref name="master"/> shows its planet at: the run's <paramref name="epoch"/> when it was de-rotated to one, else
    /// the middle of its own DATE-OBS and EXPTIME, else null.
    /// </summary>
    public static DateTimeOffset? InstantOf(Image master, DateTimeOffset? epoch)
    {
        var meta = master.ImageMeta;
        return epoch ?? (meta.ExposureStartTime.Year > 1 ? meta.ExposureStartTime + (meta.ExposureDuration / 2) : null);
    }

    // The derived sharpening's options for a master, or null where it cannot be derived: no planet with a rotation model, or no
    // instant (InstantOf). Its wavelengths default to 550 nm on a mono master and 610, 530, 460 on a colour one.
    private static PlanetarySharpenOptions? SharpenOptionsFor(Image master, CatalogIndex? planet, DateTimeOffset? epoch, Pupil? telescope,
        ImmutableArray<double> wavelengthsNm)
    {
        if (planet is not { } body || !PhysicalEphemeris.SupportsPlanetaryStacking(body) || InstantOf(master, epoch) is not { } instant)
        {
            return null;
        }
        ImmutableArray<double> wavelengths = !wavelengthsNm.IsDefaultOrEmpty ? wavelengthsNm : master.ChannelCount == 3 ? [610, 530, 460] : [550];
        return new PlanetarySharpenOptions(body, instant, telescope) { WavelengthsNm = wavelengths };
    }

    /// <summary>
    /// Where a best stack of <paramref name="baseName"/> is written in <paramref name="outputDir"/>: the linear master and the sharpened
    /// one, under the names <c>planetary stack</c> gives them (<paramref name="prefix"/> its <c>--label</c>).
    /// </summary>
    public static (string Master, string Sharpened) OutputPaths(string outputDir, string baseName, string prefix = "")
        => (System.IO.Path.Combine(outputDir, $"{prefix}master_{baseName}.fits"), System.IO.Path.Combine(outputDir, $"{prefix}master_{baseName}_sharpened.fits"));

    /// <summary>A limb fix in words.</summary>
    public static string Describe(PlanetaryLimbFix fix) => fix switch
    {
        PlanetaryLimbFix.LimbChannel => "the limb as its own channel",
        PlanetaryLimbFix.Floored => "floored at the sky",
        PlanetaryLimbFix.Feathered => "feathered at the limb",
        PlanetaryLimbFix.Bounded => "bounded by the stack outside the limb but for its moons",
        PlanetaryLimbFix.HeldOutside => "the stack as it is outside the limb but for its moons",
        PlanetaryLimbFix.ModelFloor => "bounded outside the limb, at or above the glow the planet's model keeps",
        PlanetaryLimbFix.Blended => "bounded at the limb, blended to the stack by 1.1 radii",
        PlanetaryLimbFix.ModelGlow => "outside the limb the glow the planet's model keeps, none of the sharpening",
        PlanetaryLimbFix.ModelOutside => "outside the limb the planet's model through the pupil",
        PlanetaryLimbFix.GlowSwapped => "outside the limb the stack with the seeing glow swapped for the pupil's",
        PlanetaryLimbFix.ModelFeathered => "outside the limb the planet's model through the pupil, feathered to the stack far out",
        PlanetaryLimbFix.ModelToFrame => "outside the limb the planet's model through the pupil to the frame's edge, its faint moons as stacked",
        _ => "plain",
    };

    // The frames the alignment-point stack loads: every frame graded, the reference's best frames stacked, the kept frames folded, and
    // for a de-rotated run the limb fits' own: the quarter stack the disk is fitted on and the two the north is decided by
    // (LuckyImagingStacker's QuarterStackAsync keeps one frame in a hundred, 5 to 200). A run that is not turned enough, or whose north
    // is given, loads fewer: the stacker says once its reference is settled, and the count is exact from then (KeepLoads).
    private static long ExpectedLoads(int frames, PlanetaryStackOptions options)
        => frames + Math.Min(options.ReferenceFrames, frames) + KeepLoads(frames, options)
            + (options.Derotation is null ? 0 : QuarterLoads(frames) + 2 * QuarterLoads(frames / 4));

    private static long KeepLoads(int frames, PlanetaryStackOptions options) => (long)Math.Ceiling(frames * options.KeepFraction);

    private static int QuarterLoads(int framesInQuarter) => Math.Min(framesInQuarter, Math.Clamp(framesInQuarter / 100, 5, 200));

    // The stream the stack reads, counting its loads into a progress, and the stage the stacker says it is in.
    private sealed class ProgressFrameStream(IPlanetaryFrameStream inner, long expected, long derotationLoads, long keepLoads,
        IProgress<PlanetaryStackProgress>? progress) : IPlanetaryFrameStream, IProgress<PlanetaryStackStage>
    {
        private long _loads;
        private long _expected = expected;
        private long _derotationStartedAt;
        private int _stage = (int)PlanetaryStackStage.Stacking;
        private int _stackingPercent;
        private int _lastKey = -1;
        private bool _derotated;

        // Stacking's percent never falls, whatever the estimate does when the stacker settles the true count.
        private int StackingPercent()
        {
            var now = (int)Math.Min(99, Interlocked.Read(ref _loads) * 100 / Math.Max(1, Interlocked.Read(ref _expected)));
            int seen;
            do
            {
                seen = Volatile.Read(ref _stackingPercent);
                if (now <= seen)
                {
                    return seen;
                }
            }
            while (Interlocked.CompareExchange(ref _stackingPercent, now, seen) != seen);
            return now;
        }

        private void ReportIfChanged(PlanetaryStackStage stage, int percent)
        {
            var key = (int)stage * 1000 + percent;
            if (progress is { } report && Interlocked.Exchange(ref _lastKey, key) != key)
            {
                report.Report(new PlanetaryStackProgress(stage, percent / 100.0));
            }
        }

        void IProgress<PlanetaryStackStage>.Report(PlanetaryStackStage stage)
        {
            switch (stage)
            {
                case PlanetaryStackStage.Derotating:
                    _derotated = true;
                    Interlocked.Exchange(ref _derotationStartedAt, Interlocked.Read(ref _loads));
                    Volatile.Write(ref _stage, (int)stage);
                    ReportIfChanged(stage, 0);
                    break;
                case PlanetaryStackStage.Stacking:
                    if (_derotated)
                    {
                        ReportIfChanged(PlanetaryStackStage.Derotating, 100);
                    }
                    // Every load but the fold's is made, so the count is known exactly from here.
                    Interlocked.Exchange(ref _expected, Interlocked.Read(ref _loads) + keepLoads);
                    Volatile.Write(ref _stage, (int)stage);
                    ReportIfChanged(stage, StackingPercent());
                    break;
                default:
                    ReportIfChanged(PlanetaryStackStage.Stacking, 100);
                    Volatile.Write(ref _stage, (int)stage);
                    ReportIfChanged(stage, 0);
                    break;
            }
        }

        public int FrameCount => inner.FrameCount;
        public int Width => inner.Width;
        public int Height => inner.Height;
        public PlanetaryFrameLayout Layout => inner.Layout;
        public bool HasTimestamps => inner.HasTimestamps;
        public DateTimeOffset? TimestampOf(int index) => inner.TimestampOf(index);
        public string? Camera => inner.Camera;

        public ValueTask<Image> LoadAsync(int index, CancellationToken cancellationToken = default)
        {
            var loads = Interlocked.Increment(ref _loads);
            if (progress is not null)
            {
                // A percent at a time, and never a stage's end: that is reported as the next stage starts.
                if (Volatile.Read(ref _stage) == (int)PlanetaryStackStage.Derotating)
                {
                    var done = (loads - Interlocked.Read(ref _derotationStartedAt)) * 100 / Math.Max(1, derotationLoads);
                    ReportIfChanged(PlanetaryStackStage.Derotating, (int)Math.Clamp(done, 0, 99));
                }
                else if (Volatile.Read(ref _stage) == (int)PlanetaryStackStage.Stacking)
                {
                    ReportIfChanged(PlanetaryStackStage.Stacking, StackingPercent());
                }
            }
            return inner.LoadAsync(index, cancellationToken);
        }

        // The stream belongs to the caller.
        public void Dispose()
        {
        }
    }
}

/// <summary>
/// What <see cref="PlanetaryBestStack.DeriveGains"/> derived for a master: the first channel's gains at the strength asked, finest first, how
/// they were derived in words (or why none were), and the limb a live view draws every later master's outside of; and the gains at each
/// stop fitted in the same derivation (#1314).
/// </summary>
public sealed record DerivedGains(ImmutableArray<float> Gains, string How, PlanetaryLiveLimb? Limb)
{
    /// <summary>The gains at each stop asked (<see cref="PlanetarySharpenOptions.FitStops"/>), in its order; empty where none were.</summary>
    public ImmutableArray<GainStop> Stops { get; init; } = [];

    // How, split about the strength's words, so it can be said at another stop.
    internal string? Lead { get; init; }
    internal string Tail { get; init; } = "";

    /// <summary>The gains at the stop <paramref name="strength"/>, as the dials take them; empty where it is not one of <see cref="Stops"/>.</summary>
    public ImmutableArray<float> GainsAt(double strength)
    {
        foreach (var stop in Stops)
        {
            if (stop.Strength == strength)
            {
                return [.. stop.Gains.Select(g => (float)g)];
            }
        }
        return [];
    }

    /// <summary>
    /// Every channel's gains at the stop <paramref name="strength"/>, as the layer sharpens each channel (#1314): a colour master's channels
    /// each derive their own, through their own diffraction, as the batch sharpens them. Empty where it is not one of <see cref="Stops"/>.
    /// </summary>
    public ImmutableArray<ImmutableArray<float>> ChannelGainsAt(double strength)
    {
        foreach (var stop in Stops)
        {
            if (stop.Strength == strength)
            {
                return [.. stop.Channels.Select(channel => ImmutableArray.CreateRange(channel.Select(g => (float)g)))];
            }
        }
        return [];
    }

    /// <summary><see cref="How"/>, but at the stop <paramref name="strength"/>.</summary>
    public string HowAt(double strength)
    {
        return Lead is null ? How : $"{Lead}{PlanetaryBestStack.StrengthWords(strength)}{Tail}";
    }
}

/// <summary>
/// A best stack as a viewer's sharpening layer shows it (#1314): the master as it was sharpened, before its colour balance, which the
/// caller owns, and the run's own derivation of it (every channel's gains at every stop, and the limb with the balance), so no Derive is
/// needed to switch its stops.
/// </summary>
public sealed record BestStackLayer(Image Master, DerivedGains Derived);
