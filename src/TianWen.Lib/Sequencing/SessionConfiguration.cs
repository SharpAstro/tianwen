using TianWen.Lib.Devices;
using System;
using System.Collections.Immutable;

namespace TianWen.Lib.Sequencing;

/// <param name="CooldownMaxRate">The most the sensor may cool per minute during a ramp, in degrees C per minute (#1839).</param>
/// <param name="WarmupMaxRate">The most the sensor may warm per minute during a ramp, in degrees C per minute (#1839).</param>
public record struct SessionConfiguration(
    SetpointTemp SetpointCCDTemperature,
    double CooldownMaxRate,
    double WarmupMaxRate,
    byte MinHeightAboveHorizon,
    double DitherPixel,
    double SettlePixel,
    int DitherEveryNthFrame,
    TimeSpan SettleTime,
    int GuidingTries,
    double SiteLatitude = double.NaN,
    double SiteLongitude = double.NaN,
    int AutoFocusRange = 200,
    int AutoFocusStepCount = 9,
    float FocusDriftThreshold = 1.07f,
    TimeSpan? MaxWaitForRisingTarget = null,
    bool AlwaysRefocusOnNewTarget = false,
    int BaselineHfdFrameCount = 3,
    TimeSpan? DefaultSubExposure = null,
    FocusFilterStrategy FocusFilterStrategy = FocusFilterStrategy.Auto,
    double MosaicOverlap = 0.2,
    double MosaicMargin = 0.1,
    /// <summary>
    /// How much of a clear sky's starlight a telescope has to see for the run to go on imaging. Imaging pauses when a light shows less than this share
    /// of its baseline's stars and of their light, and goes on once a test frame shows this share of the light again
    /// (<see cref="Imaging.Grading.Starlight"/>). The default <c>0.5</c> is three quarters of a magnitude of cloud, more than the air
    /// alone takes between 60 and 20 degrees of altitude.
    /// </summary>
    float ConditionDeteriorationThreshold = 0.5f,
    /// <summary>
    /// The longest a pause for cloud waits for the sky to clear before the run moves on to the next observation. <c>null</c> =
    /// <see cref="DefaultConditionRecoveryTimeout"/> (10 min). The cloud gate before the first observation holds for as long.
    /// </summary>
    TimeSpan? ConditionRecoveryTimeout = null,
    bool WarmCamerasOnSessionEnd = true,
    /// <summary>
    /// Per-device reconnect-attempt count that trips escalation. When any one
    /// driver's fault counter reaches this threshold, the observation loop
    /// returns <c>ImageLoopNextAction.DeviceUnrecoverable</c> and the session
    /// finalises cleanly. The counter decays by one for every
    /// <c>DeviceFaultDecayFrames</c> successful frames so a bad hour on one
    /// night doesn't poison the next.
    /// </summary>
    int DeviceFaultEscalationThreshold = 5,
    /// <summary>
    /// Number of successful frames before the per-device fault counter decays
    /// by one. Set to <c>0</c> to disable decay (counter only resets on
    /// explicit recovery).
    /// </summary>
    int DeviceFaultDecayFrames = 10,
    /// <summary>
    /// Length of each scout exposure taken by <c>ScoutAndProbeAsync</c> after centering and
    /// before committing to the guider/imaging loop. Long enough to detect ~10 stars with
    /// the wide-field setup (15 s at 200 mm/f/4) but short enough that a wasted scout costs
    /// less than a wasted full-length exposure.
    /// </summary>
    TimeSpan? ScoutExposure = null,
    /// <summary>
    /// Star-count ratio (post-scout / previous-target baseline, exposure-scaled) at or above
    /// which the FOV is considered healthy and imaging proceeds without a nudge test.
    /// </summary>
    float ObstructionStarCountRatioHealthy = 0.7f,
    /// <summary>
    /// Star-count ratio below which the FOV is considered severely degraded. Between this
    /// and <see cref="ObstructionStarCountRatioHealthy"/> the rig runs the altitude-nudge
    /// disambiguation test before deciding obstruction vs. transparency.
    /// </summary>
    float ObstructionStarCountRatioSevere = 0.3f,
    /// <summary>
    /// Multiplier on the half-FOV of the widest OTA used to size the upward altitude nudge
    /// during the obstruction probe. Default <c>1.0</c> = one full half-FOV up.
    /// </summary>
    float ObstructionNudgeRadii = 1.0f,
    /// <summary>
    /// If the trajectory-projected obstruction clear time is within this fraction of the
    /// observation's remaining allocation, the session sleeps until clear instead of
    /// advancing. Default <c>0.2</c> = wait if it'll clear in &lt;= 20% of remaining time.
    /// </summary>
    float ObstructionClearFractionOfRemaining = 0.2f,
    /// <summary>
    /// Minutes <em>before</em> meridian crossing where the OTA / cables / focuser physically
    /// risk hitting the pier. For a target whose slot crosses the meridian no exposure starts from there to the flip, which is due at
    /// HA &gt;= <see cref="MeridianFlipEarliestMinutesAfter"/>; one under way is finished and saved. The mount tracks
    /// on: what stops it is its limits (<see cref="MountLimits"/>). Default <c>0</c>
    /// = no obstruction zone (refractor-on-tripod, side-by-side rigs with clean clearance): imaging goes on up to the flip.
    /// Typical SCT-on-pier values: 5-10 min.
    /// </summary>
    double MeridianFlipObstructionZoneMinutesBefore = 0,
    /// <summary>
    /// Earliest acceptable hour angle (in minutes past meridian) at which a flip may be commanded.
    /// Below this, the loop continues imaging on the east side. Default <c>5</c> min.
    /// </summary>
    double MeridianFlipEarliestMinutesAfter = 5,
    /// <summary>
    /// Latest hour angle (in minutes past meridian) at which a flip is still allowed before the
    /// rig is considered past its tracking limit. Equal to
    /// <see cref="MeridianFlipEarliestMinutesAfter"/> = single fixed flip point; larger = an
    /// opportunistic window in which the flip can happen between exposures. Default <c>10</c> min.
    /// </summary>
    double MeridianFlipLatestMinutesAfter = 10,
    /// <summary>
    /// Backstop for how long the imaging loop defers to the guider recovering a lock in place
    /// (states "Calibrating"/"Settling") before forcing a clean restart. The built-in guider
    /// bounds its own recovery and goes to "Stopped" (raising a guiding error) when it truly
    /// gives up -- at which point the session restarts immediately, without waiting this out.
    /// This grace only covers a pathological never-completing "Settling": normal bounded
    /// recovery resolves to Guiding or Stopped well before it. <c>null</c> = use
    /// <see cref="SessionConfiguration.DefaultGuiderRecoveryGrace"/>. Slow guide cameras
    /// (long guide exposures) legitimately need a longer grace.
    /// </summary>
    TimeSpan? GuiderRecoveryGrace = null,
    /// <summary>
    /// Lead time subtracted from <see cref="ScheduledObservation.Start"/> before the observation
    /// loop begins slewing, so the slew + centering + guider-settle overhead completes close to the
    /// scheduled start and the first light frame lands near <c>Start</c>. <c>null</c> = use
    /// <see cref="SessionConfiguration.DefaultScheduledStartLeadTime"/> (3 min).
    /// Schedules whose observations all share the same (or a past) <c>Start</c> -- the hosted API
    /// and legacy callers -- short-circuit the wait entirely, so this only takes effect for true
    /// future-start schedules produced by the planner.
    /// </summary>
    TimeSpan? ScheduledStartLeadTime = null,
    /// <summary>
    /// Master switch for the first-scout zenith-anchored obstruction oracle + cloud gate. When the
    /// first observation of the night has no same-night baseline, the rough-focus zenith frame is used
    /// to calibrate an expected star count for the target; a large shortfall routes into the nudge test.
    /// </summary>
    bool FirstScoutOracleEnabled = true,
    /// <summary>
    /// Fraction of the (zenith-calibrated, else catalog-floor) expected star count below which the
    /// first scout is considered suspicious and routed into the obstruction nudge test. Deliberately
    /// looser than the same-night <see cref="ObstructionStarCountRatioHealthy"/> because an absolute
    /// expectation is a weaker reference than a same-night baseline.
    /// </summary>
    float OracleFactor = 0.4f,
    /// <summary>
    /// Minimum catalog-predicted star count for the first-scout oracle / zenith gauge to be trusted.
    /// Below this (e.g. a tiny FOV at high galactic latitude) the oracle is skipped and the first
    /// observation is waved through as before -- a handful of expected stars cannot support the test.
    /// </summary>
    int MinOracleStarCount = 10,
    /// <summary>
    /// Zenith detection efficiency (detected / catalog-predicted at the unobstructed zenith) below
    /// which the whole sky is treated as clouded over: the session holds and re-gauges (up to
    /// <see cref="ConditionRecoveryTimeout"/>) instead of imaging into cloud. Zenith can't be blocked,
    /// so a crushed ratio there is transparency, never obstruction.
    /// </summary>
    float CloudGateEfficiencyFloor = 0.15f,
    /// <summary>
    /// When <c>true</c>, an automated panel/calibrator flat block runs at the end of a normally
    /// completed session (after the observation loop, before <c>Finalise</c> warms the cameras, so the
    /// flats are taken at the imaging setpoint temperature). Per OTA: close the cover, turn the
    /// calibrator on, and for each installed filter auto-expose to <see cref="FlatTargetAduFraction"/>
    /// then write <see cref="Imaging.FrameType.Flat"/> frames the stacker's <c>MasterFrameBuilder</c>
    /// consumes automatically. Default OFF; the same routine is exposed as an on-demand method.
    /// Skipped on abort/failure (a user who stopped the session wants a quick shutdown).
    /// </summary>
    bool TakeFlatsOnSessionEnd = false,
    /// <summary>
    /// What to answer a user prompt with when nobody is there to answer it. Defaults to
    /// <see cref="Sequencing.UnattendedPromptResponse.Decline"/> -- see that type for why proceeding is
    /// not a safe default (it asserts a physical act that did not happen). An <b>operator-invoked</b>
    /// run may set <see cref="Sequencing.UnattendedPromptResponse.Proceed"/>, which is how
    /// <c>tianwen flats</c> and <c>POST /api/v1/session/flats</c> keep working for someone who switches
    /// the panel on and walks back inside.
    /// </summary>
    UnattendedPromptResponse UnattendedPromptResponse = UnattendedPromptResponse.Decline,
    /// <summary>Target flat level as a fraction of the sensor ceiling (median ADU / max ADU). Default 0.5 = half full well.</summary>
    double FlatTargetAduFraction = 0.5,
    /// <summary>Half-width of the acceptance band around <see cref="FlatTargetAduFraction"/>. Default 0.05.</summary>
    double FlatAduTolerance = 0.05,
    /// <summary>Maximum metering exposures the auto-exposure routine takes per filter before giving up. Default 6.</summary>
    int FlatMaxBrackets = 6,
    /// <summary>Number of flat frames written per filter once the exposure has converged. Default 15.</summary>
    int FlatsPerFilter = 15,
    /// <summary>First metering exposure. <c>null</c> = <see cref="DefaultFlatInitialExposure"/> (1 s).</summary>
    TimeSpan? FlatInitialExposure = null,
    /// <summary>Shortest flat exposure the solver will use. <c>null</c> = <see cref="DefaultFlatMinExposure"/> (0.1 s).</summary>
    TimeSpan? FlatMinExposure = null,
    /// <summary>Longest flat exposure before the solver fails ("panel too dim"). <c>null</c> = <see cref="DefaultFlatMaxExposure"/> (30 s).</summary>
    TimeSpan? FlatMaxExposure = null,
    /// <summary>
    /// Calibrator panel brightness as a percentage of the driver's <c>MaxBrightness</c> (a coarse
    /// pre-set; exposure does the fine convergence). When <c>MaxBrightness</c> is unknown (-1) the
    /// value is passed through as an absolute brightness. Default 50.
    /// </summary>
    int FlatCalibratorBrightnessPercent = 50,
    /// <summary>
    /// Illumination source for the end-of-session flat block (gated by <see cref="TakeFlatsOnSessionEnd"/>):
    /// <see cref="FlatIlluminationSource.Calibrator"/> (default) runs a controllable panel/flip-flat; with
    /// <see cref="FlatIlluminationSource.TwilightSky"/> the end-of-session block instead shoots
    /// <em>dawn</em> twilight sky-flats (see <see cref="TakeSkyFlatsAtDusk"/> for the evening counterpart).
    /// </summary>
    FlatIlluminationSource FlatSource = FlatIlluminationSource.Calibrator,
    /// <summary>
    /// When <c>true</c>, a <em>dusk</em> (evening) twilight sky-flat run executes at session start -- after
    /// cooling to the imaging setpoint but before the wait-for-dark, while the sky is still in twilight.
    /// Independent of <see cref="TakeFlatsOnSessionEnd"/> so both dusk and dawn flats can be captured in one
    /// session (insurance against a clouded dawn). Always uses the twilight-sky strategy (a dumb panel is
    /// time-independent, so there is no "dusk panel" mode). Default OFF.
    /// </summary>
    bool TakeSkyFlatsAtDusk = false,
    /// <summary>
    /// Hour-angle offset from the meridian toward the anti-solar sky for sky-flat pointing (applied west of
    /// the meridian at dawn, east at dusk, both at Dec = site latitude) to minimise the twilight gradient
    /// across the frame. <c>null</c> = <see cref="DefaultFlatSkyMeridianTilt"/> (1 h ~ 15 deg).
    /// </summary>
    TimeSpan? FlatSkyMeridianTilt = null,
    /// <summary>
    /// Maximum wall-clock duration of a single sky-flat run; bounds the total time spent waiting for the
    /// twilight sky to enter the usable band. <c>null</c> = <see cref="DefaultFlatSkyMaxDuration"/> (25 min).
    /// </summary>
    TimeSpan? FlatSkyMaxDuration = null,
    /// <summary>
    /// Sleep between re-meters while waiting for the twilight sky to ramp into the usable band (a
    /// <see cref="Imaging.Calibration.SkyFlatAction.Wait"/> verdict). <c>null</c> =
    /// <see cref="DefaultFlatSkySettleInterval"/> (20 s).
    /// </summary>
    TimeSpan? FlatSkySettleInterval = null,
    /// <summary>
    /// Solar altitude (degrees) above which the twilight sky is too bright for flats (the bright edge of the
    /// usable window). Used only for the coarse start gate that skips a run whose window has clearly already
    /// passed; the per-frame exposure solver does the fine convergence. Default -3.
    /// </summary>
    double FlatSkySunAltitudeBrightDeg = -3,
    /// <summary>
    /// Solar altitude (degrees) below which the twilight sky is too dark for flats (the dark edge of the
    /// usable window). Used only for the coarse start gate (see <see cref="FlatSkySunAltitudeBrightDeg"/>).
    /// Default -14.
    /// </summary>
    double FlatSkySunAltitudeDarkDeg = -14,
    /// <summary>
    /// Window length (frames per OTA) of the metrics history the focus-drift trend regression
    /// runs over -- the analogue of NINA's <c>AutofocusAfterHFRIncreaseTrigger.SampleSize</c>
    /// (its amount threshold maps to <see cref="FocusDriftThreshold"/>). The history is
    /// re-created on target change and cleared after a drift-triggered refocus, so the fit only
    /// ever sees frames taken at the current focus position. Default 30.
    /// </summary>
    int FocusDriftSampleSize = 30,
    /// <summary>
    /// Minimum number of baseline-comparable samples (same exposure, gain and filter, enough stars) in the
    /// history window before the trend fit is trusted; below this the drift check falls back to
    /// the newest frame's raw HFD (the pre-trend single-frame behaviour). Default 5.
    /// </summary>
    int FocusDriftMinSamples = 5,
    /// <summary>
    /// When <c>true</c>, frames the session captures for a MEASUREMENT and would otherwise discard are
    /// written to disk under <c>&lt;output&gt;/Intermediates/&lt;date&gt;/&lt;filter&gt;/&lt;type&gt;/</c>
    /// instead of being released unseen. Default <c>false</c>, which is the historical behaviour and the
    /// right one for anyone who just wants the night to run.
    ///
    /// <para>Covers, each under its own <see cref="Imaging.FrameType"/> so a consumer never has to read
    /// the path to know what it has:</para>
    /// <list type="bullet">
    /// <item><see cref="Imaging.FrameType.Focus"/> -- every auto-focus V-curve rung plus the
    /// verification exposure at the fitted best focus, one folder per run
    /// (<c>ota&lt;n&gt;_&lt;runStart&gt;/</c>). This is the reason the option exists: a run already
    /// sweeps <see cref="AutoFocusStepCount"/> positions across <see cref="AutoFocusRange"/> steps and
    /// then exposes once more at best focus, so each run is a labelled defocus ladder of ONE field,
    /// minutes apart, under one sky at one temperature, with <c>FOCUSPOS</c> on every frame and the
    /// in-focus anchor at the end. That is paired blurry/sharp data a deconvolution model needs, and
    /// no amount of mining an existing archive recovers it after the fact -- the frames were never
    /// kept.</item>
    /// <item><see cref="Imaging.FrameType.Scout"/> -- the FOV-obstruction probe and nudge-test frames,
    /// which is what answers "why did it think the field was blocked?" the morning after.</item>
    /// </list>
    ///
    /// <para><b>Deliberately NOT covered</b>, so that turning this on can never fill a disk: the
    /// condition-recovery test exposures (<c>Session.Imaging.cs</c>), which poll for as long as cloud
    /// lasts and are unbounded by design; the rough-focus sweep, whose frames are near-duplicates of
    /// the AF ladder's outer rungs; the plate-solve frames; and the flat-metering frames. Each is one
    /// call to <c>WriteIntermediateFrameToFitsFileAsync</c> away if it earns its keep.</para>
    ///
    /// <para>Costs no exposure time -- every frame here is taken either way -- and roughly
    /// <c>AutoFocusStepCount + 1</c> frames per AF run per OTA plus one or two per target.</para>
    /// </summary>
    bool SaveIntermediates = false,
    /// <summary>
    /// When <c>true</c> (the default, as N.I.N.A. does on a sequence start), a run unparks a parked mount itself, at the
    /// moment it first needs to move it: once the wait for dark is over, or before the dusk sky flats when
    /// <see cref="TakeSkyFlatsAtDusk"/> is on. Never earlier, so a mount parked in a small dome stays parked through the
    /// evening wait. When <c>false</c> a parked mount ends the run at its start, with a reason, since unparking is then
    /// the operator's own act. A goto or Home never unparks either way (<c>MountGoto.IsParkedAsync</c>).
    /// </summary>
    bool UnparkMount = true,
    /// <summary>
    /// When <c>true</c> (the default), each light is judged cloud or clear as it lands (<c>LiveCloudJudge</c>, the very
    /// measures the viewer's grade uses). A light judged cloud triggers no focus-drift refocus, feeds no focus trend or
    /// baseline, lets no centring or flip-verification plate solve run, and is saved as <c>MAYBE_CLOUD_</c> so the
    /// stacker leaves it out unless asked (#1977). A clear light resumes all of it. Set <c>false</c> to image through
    /// cloud exactly as before.
    /// </summary>
    bool DetectCloudWhileImaging = true,
    /// <summary>
    /// How long cloud (consecutive lights judged cloud on one OTA) may last before the session treats it as a condition
    /// deterioration: guiding paused, a wait for recovery, and on no recovery the observation is advanced. <c>null</c> =
    /// <see cref="DefaultCloudWaitTimeout"/> (15 min): long enough that a passing cloud does not abandon the target,
    /// short enough that an overcast hour does not burn the whole observation into suspect files.
    /// </summary>
    TimeSpan? CloudWaitTimeout = null,
    /// <summary>
    /// What the main camera of each telescope is kept at (sensor temperature, gain, offset), for the telescopes somebody stated anything
    /// of: ask <see cref="CameraSettingsOf"/> and <see cref="SetpointOf"/>, never this list, which may be unset.
    /// </summary>
    ImmutableArray<TelescopeCameraSettings> CameraSettings = default
)
{
    /// <summary>
    /// Every declared default, with the nine fields that declare none set to the values every host starts
    /// from: -10 °C, 2 °C/min ramp rates, 20° above the horizon, a 5 px dither every third frame settling to
    /// 1 px within 10 s, three guiding tries.
    /// </summary>
    /// <remarks>
    /// <b>Without this constructor <c>new SessionConfiguration()</c> is the struct's zero-initialiser</b>,
    /// and that sets EVERY field to zero, every declared default included: the site 0, 0 (which the
    /// session then syncs to the mount), autofocus 0 steps over a 0 range, no warm-up at the end, 0 flats.
    /// Every session started over the API ran on it (P0b item 10, #752). <c>default(SessionConfiguration)</c>
    /// is still all zeros, which a struct cannot help; never use it for a configuration. Pinned by
    /// <c>SessionConfigurationDefaultsTests</c>.
    /// </remarks>
    public SessionConfiguration() : this(
        SetpointCCDTemperature: new SetpointTemp(-10, SetpointTempKind.Normal),
        CooldownMaxRate: CameraCoolingRamp.DefaultCoolingMaxRateCPerMinute,
        WarmupMaxRate: CameraCoolingRamp.DefaultWarmingMaxRateCPerMinute,
        MinHeightAboveHorizon: 20,
        DitherPixel: 5.0,
        SettlePixel: 1.0,
        DitherEveryNthFrame: 3,
        SettleTime: TimeSpan.FromSeconds(10),
        GuidingTries: 3)
    {
    }

    /// <summary>What was asked for the main camera of telescope <paramref name="telescopeIndex"/>; nothing, where nobody stated anything.</summary>
    public readonly TelescopeCameraSettings CameraSettingsOf(int telescopeIndex)
    {
        if (!CameraSettings.IsDefault)
        {
            foreach (var settings in CameraSettings)
            {
                if (settings.TelescopeIndex == telescopeIndex)
                {
                    return settings;
                }
            }
        }
        return new TelescopeCameraSettings(telescopeIndex);
    }

    /// <summary>The sensor temperature of telescope <paramref name="telescopeIndex"/>: its own, else <see cref="SetpointCCDTemperature"/>.</summary>
    public readonly SetpointTemp SetpointOf(int telescopeIndex) => CameraSettingsOf(telescopeIndex).Setpoint ?? SetpointCCDTemperature;

    /// <summary>Effective default for <see cref="CloudWaitTimeout"/> when unset.</summary>
    public static readonly TimeSpan DefaultCloudWaitTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Effective default for <see cref="ConditionRecoveryTimeout"/> when unset.</summary>
    public static readonly TimeSpan DefaultConditionRecoveryTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Effective default for <see cref="MaxWaitForRisingTarget"/> when unset.</summary>
    public static readonly TimeSpan DefaultMaxWaitForRisingTarget = TimeSpan.FromMinutes(15);

    /// <summary>Effective default for <see cref="GuiderRecoveryGrace"/> when unset.</summary>
    public static readonly TimeSpan DefaultGuiderRecoveryGrace = TimeSpan.FromMinutes(3);

    /// <summary>Effective default for <see cref="ScheduledStartLeadTime"/> when unset.</summary>
    public static readonly TimeSpan DefaultScheduledStartLeadTime = TimeSpan.FromMinutes(3);

    /// <summary>Effective default for <see cref="FlatInitialExposure"/> when unset.</summary>
    public static readonly TimeSpan DefaultFlatInitialExposure = TimeSpan.FromSeconds(1);

    /// <summary>Effective default for <see cref="FlatMinExposure"/> when unset.</summary>
    public static readonly TimeSpan DefaultFlatMinExposure = TimeSpan.FromSeconds(0.1);

    /// <summary>Effective default for <see cref="FlatMaxExposure"/> when unset.</summary>
    public static readonly TimeSpan DefaultFlatMaxExposure = TimeSpan.FromSeconds(30);

    /// <summary>Effective default for <see cref="FlatSkyMeridianTilt"/> when unset (1 h ~ 15 deg of anti-solar tilt).</summary>
    public static readonly TimeSpan DefaultFlatSkyMeridianTilt = TimeSpan.FromHours(1);

    /// <summary>Effective default for <see cref="FlatSkyMaxDuration"/> when unset.</summary>
    public static readonly TimeSpan DefaultFlatSkyMaxDuration = TimeSpan.FromMinutes(25);

    /// <summary>Effective default for <see cref="FlatSkySettleInterval"/> when unset.</summary>
    public static readonly TimeSpan DefaultFlatSkySettleInterval = TimeSpan.FromSeconds(20);
}
