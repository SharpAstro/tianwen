using System;
using System.Collections.Generic;
using TianWen.Lib.Geometry;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using DIR.Lib;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Planetary;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Devices;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Observable state of the FITS viewer. Mutated by input handlers,
/// read by the display backend during rendering.
/// </summary>
public sealed class ViewerState
{
    /// <summary>
    /// A popover closes from three places the consumer does not see -- Escape, the backdrop, and the
    /// engine standing it down when its anchor stops being painted -- so the repaint is hung on the
    /// transition itself rather than restated at each of them. That event exists for exactly this: a
    /// reader polling <see cref="PopoverState.IsOpen"/> would have to remember last frame's value to
    /// notice a close.
    /// </summary>
    public ViewerState()
    {
        TonePopover.Closed += () => NeedsRedraw = true;
        WhiteBalancePopover.Closed += () => NeedsRedraw = true;
        BackgroundPopover.Closed += () => NeedsRedraw = true;
        PalettePopover.Closed += () => NeedsRedraw = true;
        EnhancePopover.Closed += () => NeedsRedraw = true;
    }

    public StretchMode StretchMode { get; set; } = ViewerActions.DefaultStretchMode;

    /// <summary>
    /// The stretch the linear toggle (T) left, and goes back to (<see cref="ViewerActions.ToggleStretch"/>). A SER opens linear
    /// with <see cref="StretchMode.Planetary"/> here, so STF turns on the planetary stretch, never the deep-sky default (#1440).
    /// </summary>
    public StretchMode StretchModeBeforeLinear { get; set; } = ViewerActions.DefaultStretchMode;

    /// <summary>
    /// The stretch the mode button names: the one in effect, or while the stretch is off, the one STF turns on. Never
    /// <see cref="StretchMode.None"/>, which is the STF button's state, not a mode (#1440).
    /// </summary>
    public StretchMode StretchModeOn => StretchMode is StretchMode.None ? StretchModeBeforeLinear : StretchMode;
    public StretchParameters StretchParameters { get; set; } = StretchParameters.Default;
    public ChannelView ChannelView { get; set; } = ChannelView.Composite;
    public DebayerAlgorithm DebayerAlgorithm { get; set; } = ViewerActions.DefaultDebayerAlgorithm;
    public bool ShowInfoPanel { get; set; } = true;

    /// <summary>
    /// The info strip's Statistics section as the user last set it with its heading: <c>true</c> open, <c>false</c>
    /// rolled up, <c>null</c> (the default) decided by the room the strip has. Unpinned, the table opens whenever it fits
    /// beside everything else the strip shows, with the room the Cursor readout takes kept free even while the pointer is
    /// off the picture, so the table does not come and go as the pointer crosses the frame edge.
    /// </summary>
    /// <remarks>
    /// A pin is dropped as soon as the room agrees with it (the strip renderer does that), so it lasts exactly as long as
    /// it overrides something: rolled up in a short window and then the window enlarged, the section follows the room
    /// again. A pin that only restates what the room already decides is no choice at all.
    /// </remarks>
    public bool? InfoPanelStatisticsPinned { get; set; }

    /// <summary>
    /// Every frame graded so far, by its full path (<see cref="LightGrading"/>): written by star detection off the render
    /// thread as each loaded frame's stars arrive, read by the file list and the info strip per frame. One atomic swap
    /// per write (<see cref="RecordFrameGrade"/>), so a reader takes a snapshot and never sees half of one.
    /// </summary>
    public ImmutableDictionary<string, LightGrade> FrameGrades => Volatile.Read(ref _frameGrades);

    private ImmutableDictionary<string, LightGrade> _frameGrades =
        ImmutableDictionary.Create<string, LightGrade>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The clear nights of the rigs seen so far (#1976), which a run's cloud is judged against when its own baselines are
    /// implausible. Default (not asked) until the references are loaded, when a verdict is exactly the run-relative one.
    /// </summary>
    public ImmutableArray<LightGradeReference> GradeReferences { get => _gradeReferences; set => _gradeReferences = value; }

    // An ImmutableArray is one reference wide, so a plain read or write of it is atomic; Volatile wants a reference type.
    private ImmutableArray<LightGradeReference> _gradeReferences;

    /// <summary>
    /// The stored expected-sky models (#1974) a light's veil is read against before the folder's own night: loaded off the render
    /// thread once per folder opened and swapped in whole. Default (not loaded) reads as none, so the night fits itself.
    /// </summary>
    public ImmutableArray<ExpectedSkyEntry> ExpectedSky { get => _expectedSky; set => _expectedSky = value; }

    private ImmutableArray<ExpectedSkyEntry> _expectedSky;

    /// <summary>Records (or replaces) the grade of the frame at <paramref name="path"/>.</summary>
    public void RecordFrameGrade(string path, LightGrade grade)
        => ImmutableInterlocked.AddOrUpdate(ref _frameGrades, Path.GetFullPath(path), grade, (_, _) => grade);

    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Old, string New)> _frameRenames = new();

    /// <summary>
    /// Says a file was renamed under the viewer (a thumbs mark), for <see cref="ViewerController"/> to carry the state it keys on a
    /// path (the display memory's key, the pre-enhance path and document) to the new name.
    /// </summary>
    public void RecordFrameRename(string oldPath, string newPath) => _frameRenames.Enqueue((oldPath, newPath));

    internal bool TryTakeFrameRename(out string oldPath, out string newPath)
    {
        var got = _frameRenames.TryDequeue(out var pair);
        (oldPath, newPath) = got ? pair : (string.Empty, string.Empty);
        return got;
    }

    /// <summary>Carries a frame's grade to its new name after a rename (a thumbs mark), in one swap like every write.</summary>
    public void RenameFrameGrade(string oldPath, string newPath)
    {
        var from = Path.GetFullPath(oldPath);
        var to = Path.GetFullPath(newPath);
        ImmutableDictionary<string, LightGrade> before, after;
        do
        {
            before = Volatile.Read(ref _frameGrades);
            if (!before.TryGetValue(from, out var grade))
            {
                return;
            }
            after = before.Remove(from).SetItem(to, grade);
        }
        while (Interlocked.CompareExchange(ref _frameGrades, after, before) != before);
    }

    /// <summary>The grade of the file-list entry <paramref name="fileName"/> in the folder on show, if it has one.</summary>
    public LightGrade? GradeOf(string fileName)
        => CurrentFolder is { Length: > 0 } folder
           && FrameGrades.TryGetValue(Path.GetFullPath(Path.Combine(folder, fileName)), out var grade)
            ? grade
            : null;

    /// <summary>
    /// The white-balance popover (the R / G / B sliders, Auto and Reset, under the toolbar's
    /// <see cref="ToolbarAction.WhiteBalance"/> button). Behaves as a menu on exactly the terms
    /// <see cref="TonePopover"/> does, and for the same reason: both are
    /// <see cref="Layout.Builder.Popover"/> nodes.
    /// </summary>
    public PopoverState WhiteBalancePopover { get; } = new();

    /// <summary>
    /// The tone popover (the curves boost, the highlight soft clip, and the display HDR that is
    /// neither, under the toolbar's <see cref="ToolbarAction.Tone"/> button).
    /// </summary>
    /// <remarks>
    /// A <see cref="PopoverState"/> rather than a bool, because the five things "open" used to imply
    /// -- the backdrop that dismisses, the placement, the Escape route, the pointer claim and a line
    /// in each host's press dispatcher -- belong to <see cref="Layout.Builder.Popover"/> now, and this
    /// is what it is handed. It is also the only writer of the flag, which is what gives the close
    /// transition somewhere to be observed.
    /// </remarks>
    public PopoverState TonePopover { get; } = new();

    /// <summary>
    /// The Background popover (the sky's neutralisation and the background reduce, under the toolbar's
    /// <see cref="ToolbarAction.BackgroundNeutralize"/> button), a menu on the same terms as <see cref="TonePopover"/>.
    /// </summary>
    public PopoverState BackgroundPopover { get; } = new();

    /// <summary>
    /// The popover with the picture in every palette for two lines (<see cref="LinePalette"/>), opened from the menu of the toolbar's
    /// <see cref="ToolbarAction.StretchLink"/> button and hung under it, on the same terms as <see cref="TonePopover"/>.
    /// </summary>
    public PopoverState PalettePopover { get; } = new();

    /// <summary>The background reduce's default sky level, a share of the display range: 0.11 is where the owner's first
    /// choice (0.55 of a sky the default target puts at 0.2) took it, which on the enhanced Sculptor master was 27, 30, 25 of
    /// 255 against the Wikipedia lead image's 25, 27, 30.</summary>
    public const float DefaultBackgroundSkyLevel = 0.11f;

    /// <summary>
    /// The curve's strength, 0 (off, the default) up to 1.5. In spline mode, how far each value moves toward the S-curve, 1
    /// the curve itself (<see cref="TianWen.Lib.Imaging.Image.ApplyCurveLut(float, System.ReadOnlySpan{float}, float)"/>); in
    /// boost mode, the power-law's amount. The shader used to apply the spline at ANY boost, zero included, while the popover
    /// said zero was off; zero is off in both modes now, and the strength is the user's to set (the owner, 2026-10-23).
    /// </summary>
    public float CurvesBoost { get; set; }

    /// <summary>Curve mode: 0 = power-law boost, 1 = Fritsch-Carlson spline LUT, the default (the owner's choice,
    /// 2026-10-23). It reaches the pixels only through <see cref="CurvesBoost"/>, so at zero boost either shows nothing.</summary>
    public int CurvesMode { get; set; } = 1;

    /// <summary>33 Fritsch-Carlson knots for the spline LUT (see <see cref="StretchUniforms.CurveData"/>). Starts on
    /// <see cref="SplineSCurve"/>, the spline being the default mode: a spline with no knots is a lookup table of zeros,
    /// a black picture.</summary>
    public ImmutableArray<float> CurveData { get; set; } = SplineSCurve;

    /// <summary>The spline mode's S-curve: shadows lifted, the mids kept, the highlights compressed.</summary>
    public static ImmutableArray<float> SplineSCurve { get; } =
        new FritschCarlsonSpline([(0f, 0f), (0.15f, 0.22f), (0.4f, 0.5f), (0.7f, 0.72f), (1f, 1f)]).ComputeKnots33();

    /// <summary>Index into <see cref="CurvesBoostPresets"/>.</summary>
    public int CurvesBoostIndex { get; set; }

    /// <summary>Available curves boost presets.</summary>
    public static readonly float[] CurvesBoostPresets = [0f, 0.25f, 0.50f, 1.0f, 1.5f];

    /// <summary>HDR compression amount (0.0 = off). Applied in the display shader.</summary>
    public float HdrAmount { get; set; }

    /// <summary>HDR knee point: values above this are compressed.</summary>
    public float HdrKnee { get; set; } = 0.8f;

    /// <summary>Index into <see cref="HdrPresets"/>.</summary>
    public int HdrPresetIndex { get; set; }

    /// <summary>Available HDR presets: (amount, knee).</summary>
    public static readonly (float Amount, float Knee)[] HdrPresets =
    [
        (0f, 0.8f),
        (0.5f, 0.85f),
        (1.0f, 0.8f),
        (1.5f, 0.75f),
        (2.0f, 0.7f),
    ];

    /// <summary>Current mouse position in image coordinates (0-based), or <c>null</c> if outside.</summary>
    public (int X, int Y)? CursorImagePosition { get; set; }

    /// <summary>Pixel info at the current cursor position.</summary>
    public PixelInfo? CursorPixelInfo { get; set; }

    /// <summary>
    /// The catalogued object a click selected, or null. Persists until it is dismissed -- a click on
    /// empty sky, Escape, or a new document.
    /// </summary>
    /// <remarks>
    /// <para>Deliberately NOT derived from the pointer: a hover answer would be a different feature
    /// (it disappears the moment you move to act on it), and the whole point of a selection is that
    /// the floating panel and the atlas link have something stable to act on.</para>
    /// <para><b>The same payload the atlas's own selection carries, not a second record.</b> A
    /// dedicated <c>ViewerObjectSelection</c> (name/designation/RA/Dec) used to sit beside this, and
    /// every one of its fields duplicated one already on <see cref="SkyMapInfoPanelData"/> -- which
    /// is what the floating panel needs anyway (Alt/Az, rise/transit/set, brightness), baked in ONCE
    /// at the click through <c>ImageRendererBase.BuildSelectionPanelData</c> at the frame's CAPTURE
    /// instant, never re-solved off a live clock a still image has no use for.</para>
    /// </remarks>
    public SkyMapInfoPanelData? SelectedObject
    {
        get;
        set
        {
            field = value;
            if (value is not null)
            {
                SelectedStar = null;
            }
        }
    }

    /// <summary>
    /// The DETECTED star a tap selected (#708), or null. Mutually exclusive with
    /// <see cref="SelectedObject"/>: setting either to a value clears the other, and clearing one
    /// leaves the other alone. Resolved by <c>StarList.NearestAt</c> in image pixels, so it is the
    /// star's own measurement and not a catalogue entry.
    /// </summary>
    public ImagedStar? SelectedStar
    {
        get;
        set
        {
            field = value;
            if (value is not null)
            {
                SelectedObject = null;
            }
        }
    }

    /// <summary>
    /// What a click at the pointer would select: the object under the hover wash. The "different
    /// feature" the remark above keeps out of <see cref="SelectedObject"/>, and deliberately its
    /// own property: a HIGHLIGHT that disappears the moment the pointer moves on, never a selection.
    /// </summary>
    /// <remarks>
    /// The same payload as the selection because the same solver rings both
    /// (<c>ImageRendererBase.SolveObjectRing</c>): the wash is the ring a click here would draw,
    /// filled, which is what makes hover and click one answer rather than two hit tests that
    /// disagree (the atlas's rule, <c>SkyMapTab.Hover</c>). Resolved through the click's own chain,
    /// at most once per painted frame. Cleared by a zoom or a pan, because the pointer has not been
    /// re-tested against the view that moved under it.
    /// </remarks>
    public SkyMapInfoPanelData? HoverObject { get; set; }

    /// <summary>Whether a plate solve is currently in progress.</summary>
    public bool IsPlateSolving { get; set; }

    /// <summary>Whether an AI enhance pass is currently running. Set on the render thread when the
    /// enhance is kicked, cleared on the render thread when the result is applied (or it fails).
    /// Drives the toolbar button's "Enhancing N%" label + active highlight.</summary>
    public bool IsEnhancing { get; set; }

    /// <summary>
    /// Cancel was pressed on the running enhance and the run has not let go yet: the Enhance popover's busy button folds its Stop
    /// away and reads Cancelling…. Set by the press that cancels, cleared with <see cref="IsEnhancing"/> when the run ends.
    /// </summary>
    public bool IsCancellingEnhance { get; set; }

    /// <summary>
    /// Whether an enhanced result is currently being displayed, so the Enhance button is a TOGGLE
    /// rather than a one-shot.
    /// </summary>
    /// <remarks>
    /// Without this a second press ran the pipeline again on its own output -- deblurring an already
    /// deblurred image and denoising an already denoised one -- with nothing in the UI to say so,
    /// since the button read identically on both presses. As a toggle that is unreachable: the second
    /// press means "off".
    /// </remarks>
    public bool IsEnhanced { get; set; }

    /// <summary>Progress of the in-flight enhance pass in [0, 100]. Updated from the background
    /// enhance task via the SharpenPipeline progress sink; only meaningful while <see cref="IsEnhancing"/>.</summary>
    public float EnhanceProgressPct { get; set; }

    /// <summary>
    /// The steps of the enhance running or last run, as the Enhance popover lists them (<see cref="EnhanceChoices.Rows"/>): empty
    /// from the press that starts a run until the run has shaped its program. Written by the run's own thread, replaced whole.
    /// </summary>
    public ImmutableArray<string> EnhanceRunSteps { get; set; } = [];

    /// <summary>
    /// How many of <see cref="EnhanceRunSteps"/> the running enhance has finished; the one after them is the step running. Written
    /// by the run's progress, like <see cref="EnhanceProgressPct"/>; only meaningful while <see cref="IsEnhancing"/>.
    /// </summary>
    public int EnhanceStepsDone { get; set; }

    /// <summary>Preferred AI enhancer backend for the next enhance, snapshotted into an
    /// <see cref="EnhanceOptions"/> per click. Auto = RC-Astro when present + licensed, else the in-house
    /// model where the role has one.
    /// Chosen in the Enhance popover (<see cref="EnhancePopover"/>), among <see cref="EnhanceChoices"/>.</summary>
    public EnhanceBackend PreferredEnhanceBackend { get; set; } = EnhanceBackend.Auto;

    /// <summary>
    /// The Enhance popover (the AI program for a deep-sky frame, the sharpening for a planet, under the toolbar's
    /// <see cref="ToolbarAction.Enhance"/> button). A <see cref="Layout.Builder.Popover"/> node, a menu on the terms
    /// <see cref="WhiteBalancePopover"/> is.
    /// </summary>
    public PopoverState EnhancePopover { get; } = new();

    /// <summary>
    /// Which half of the Enhance popover shows: the planetary sharpening where this is a SER, the live stack or a
    /// planetary master, the deep-sky AI program otherwise. The ONE rule, replacing the info strip's two conditions
    /// (<c>ShowStacked || SequencePath is not null || IsPlanetaryMaster</c> for the telescope controls, and
    /// <c>ShowStacked || ShowBest || IsPlanetaryMaster</c> for the dials), because the deep-sky models do not serve a
    /// planetary frame and neither half shares the popover with the other.
    /// </summary>
    public bool EnhancesAsPlanet => ShowStacked || ShowAuto || SequencePath is not null || IsPlanetaryMaster;

    /// <summary>
    /// The backends that serve the frame on show, each with the program it would run (null until the controller has
    /// asked, which it does off the render thread once the popover is open). Replaced whole, never edited.
    /// </summary>
    public ImmutableArray<EnhanceChoice> EnhanceChoices { get; set; }

    /// <summary>Whether the WCS coordinate grid overlay is visible.</summary>
    public bool ShowGrid { get; set; }

    /// <summary>Whether deep-sky object overlays (galaxy ellipses, markers, labels) are visible.</summary>
    public bool ShowOverlays { get; set; }

    /// <summary>
    /// Whether the sky the frame was taken from is drawn BEHIND it -- star field, constellations,
    /// milky way, planets and (given a site and an instant) the horizon, with the photograph
    /// composited on top at its solved place. Needs a host that supplied a sky map to draw with; a
    /// host that did not simply draws nothing extra.
    /// </summary>
    /// <remarks>
    /// <b>Intent, not capability, and independent of <see cref="OverlayLevel"/>.</b> This says the
    /// sky is wanted; whether it can be drawn is the renderer's own <c>SkyBackdropActive</c>, which
    /// also demands a map, a clock, a catalog and a solved frame. Keeping the two apart is what lets
    /// an unsolved frame remember the request and honour it the moment a solve lands, and it is why
    /// this is no longer written by <see cref="ViewerActions.ApplyOverlayLevel"/>: the ladder
    /// annotates the photograph, and this puts a second view behind it.
    /// </remarks>
    public bool ShowSkyBackdrop { get; set; }

    /// <summary>
    /// The annotation ladder's current rung, DERIVED from the two layer flags rather than stored
    /// beside them, so a layer key that flips one on its own cannot leave the button describing a
    /// state the screen does not show. The highest active layer names the rung, the rungs being
    /// cumulative. The sky backdrop is deliberately NOT part of this -- see
    /// <see cref="ViewerOverlayLevel"/>.
    /// </summary>
    public ViewerOverlayLevel OverlayLevel => ShowOverlays
        ? ViewerOverlayLevel.Objects
        : ShowGrid
            ? ViewerOverlayLevel.Grid
            : ViewerOverlayLevel.None;

    /// <summary>
    /// Whether the document's colour calibration is shown (and an enhance puts it into the pixels). ON by default: a
    /// document's calibration is a fit made here or the one its file states, so a master stacked with SPCC opens as the
    /// CLI renders it; a frame with no calibration shows none either way.
    /// </summary>
    public bool ColorCalibrationEnabled { get; set; } = true;

    /// <summary>
    /// What the calibration is to hold to be white, as the person chose it in the colour popover; null (the default) leaves each file its own:
    /// the white it states, else the one its filter asks for (<see cref="ColourWhite.For"/>). The balance itself is the document's, which is
    /// brought to it (<see cref="AstroImageDocument.ChangeWhiteAsync"/>).
    /// </summary>
    public ColourWhite? CalibrationWhite { get; set; }

    /// <summary>
    /// The Tone popover's masked contrast against the background, 0 (off) to 1 (<see cref="StretchUniforms.FinishContrast"/>):
    /// the Affinity masked contrast boost, the sky and star cores left alone. The CLI's <c>image render --contrast-boost</c>
    /// is the same stage.
    /// </summary>
    public float FinishContrast { get; set; }

    /// <summary>
    /// The Tone popover's masked saturation, 1 (off) and up (<see cref="StretchUniforms.FinishSaturation"/>), through the
    /// same mask so the background's noise takes no colour. The CLI's <c>image render --saturation</c> is the same stage.
    /// </summary>
    public float FinishSaturation { get; set; } = 1f;

    /// <summary>
    /// The Tone popover's dust lanes: how much darker the picture's dark structures are drawn, 0 (off) and up, at 1 a lane comes out about twice as deep (<see cref="StretchUniforms.DustAmount"/>). The
    /// workbench's step <c>darken-dust</c> does the same to a picture that is written, and the CLI's <c>image render --dust-lanes</c> is the same stage.
    /// </summary>
    public float DustAmount { get; set; }

    /// <summary>
    /// The Tone popover's Stars dial: the stretch factor a star split's stars are drawn with, PixInsight's ArcsinhStretch's
    /// (<see cref="StarSplit.StarCurve"/>, <see cref="StarSplit.BetaFor"/>, <see cref="ScreenedStars"/>), apart from every
    /// other lever, and <c>image render --star-stretch</c>. A frame with no split ignores it.
    /// </summary>
    public float StarStretch { get; set; } = StarSplit.StarCurve;

    /// <summary>The Tone popover's Stars choice: the arcsinh (<see cref="StarStretch"/>, the default) or SETI's Star Stretch
    /// (<see cref="StarAmount"/>). Each keeps its own value, so switching back finds it where it was.</summary>
    public StarStretchMethod StarMethod { get; set; }

    /// <summary>The Star Stretch's amount, SETI's slider (<see cref="ScreenedStars.DefaultAmount"/>, from
    /// <see cref="StarSplit.MinAmount"/> to <see cref="StarSplit.MaxAmount"/>).</summary>
    public float StarAmount { get; set; } = ScreenedStars.DefaultAmount;

    /// <summary>
    /// The Tone popover's Star colour dial: how far a star split's stretched stars are pushed from their luminance
    /// (<see cref="ScreenedStars"/>), apart from the picture's own Saturation. A frame with no split ignores it.
    /// </summary>
    public float StarSaturation { get; set; } = StarSplit.StarSaturation;

    /// <summary>
    /// Whether background neutralization (pivot1 mode) is active. ON by default, as the headless render always neutralises
    /// (<c>MasterPreviewRenderer</c>, min pivot after the white balance): a white balance levels the STARS, not the sky behind
    /// them, so a calibrated frame shown Linked with its sky left coloured puts one channel's background below the shared
    /// shadow point. After a denoise has shrunk the noise that channel clipped to zero: the enhanced L-Quad Sculptor master,
    /// its SPCC triple in the pixels and its sky R 0.0029 / G 0.0073 / B 0.0104, rendered as a flat cyan field here while the
    /// CLI rendered it neutral.
    /// </summary>
    public bool BackgroundNeutralizationEnabled { get; set; } = true;

    /// <summary>Chosen pivot algorithm for background neutralization. MinPivot = fix the darkest channel and scale the
    /// rest up (the default, the headless render's), Mean = balanced photographic average, GreenPivot = fix green and scale
    /// R/B. Switching method is cheap: results cache per document in
    /// <see cref="AstroImageDocument.ComputeBackgroundNeutralization"/>.</summary>
    public BackgroundNeutralizationMethod BackgroundNeutralizationMethod { get; set; } = BackgroundNeutralizationMethod.MinPivot;

    /// <summary>Strength of the background-neutralization effect, 0..1. Acts as a
    /// CPU-side lerp toward identity on the cached gain before the GPU uniform is
    /// written: no pixel work, no extra shader uniform. 1.0 = full effect.</summary>
    public float BackgroundNeutralizationStrength { get; set; } = 1f;

    /// <summary>
    /// Whether the background reduce runs (<see cref="StretchUniforms.BackgroundSky"/>): the stretched sky curved down,
    /// bright structure kept, the CLI's <c>--dual-stretch</c> reduce. ON by default, the owner's choice: a sky left where
    /// the stretch put it read as a grey veil on the enhanced Sculptor master.
    /// </summary>
    public bool BackgroundReduceEnabled { get; set; } = true;

    /// <summary>Where the reduce takes the sky, a share of the display range: the Background popover's dial. A sky the
    /// stretch already puts at or below it is left alone.</summary>
    public float BackgroundSkyLevel { get; set; } = DefaultBackgroundSkyLevel;

    /// <summary>
    /// The sky level the render is given: the dial's while the reduce is on, 1 (off) otherwise, and off under a planet's
    /// stretch (<see cref="StretchMode.Planetary"/>), which already puts the sky at black: reducing it is a deep-sky step, and
    /// on a planet it only made the picture follow the sky estimate (a save of the same master moved by 1e-4 when its
    /// statistics came from another basis).
    /// </summary>
    public float BackgroundSky => BackgroundReduceEnabled && !BackgroundReduceStandsDown ? BackgroundSkyLevel : 1f;

    /// <summary>Whether the reduce stands down whatever its switch says: under a planet's stretch.</summary>
    public bool BackgroundReduceStandsDown => StretchMode is StretchMode.Planetary;

    /// <summary>Manual per-channel white-balance multipliers. (1,1,1) = neutral. Applied <i>on top of</i>
    /// any auto color calibration (Tycho-2 / SPCC): the renderer composes this with
    /// <see cref="AstroImageDocument.ColorCalibration"/> when computing the stretch uniforms, so the auto
    /// WB stays in effect and these sliders nudge it. Lives on the shared <see cref="ViewerState"/>, so the
    /// adjustment applies to any colour source (FITS / TIFF / SER) and the GUI viewer tab inherits it too.
    /// Recompute is cheap (uniforms from cached stats, no pixel pass), so only <see cref="NeedsRedraw"/> is
    /// set on change, never <see cref="NeedsTextureUpdate"/>.</summary>
    public (float R, float G, float B) ManualWhiteBalance { get; set; } = (1f, 1f, 1f);

    /// <summary>
    /// The manual triple as it stood before an automatic calibration took over, so switching the
    /// calibration back off can restore it. Null whenever no calibration is holding the manual slot.
    ///
    /// This exists because the two slots are NOT independent: the pipeline multiplies them
    /// (auto x manual), so an absolute star-photometry answer has to clear the relative one or the
    /// image is corrected twice. Clearing it is right; forgetting it was not -- turning the
    /// calibration off then left the sliders at 1.00 with the user's own adjustment gone for good.
    /// </summary>
    public (float R, float G, float B)? ManualWhiteBalanceBeforeCalibration { get; set; }

    /// <summary>Whether the star overlay is on: a ring round every star found, ticks about every catalogued one (#2206).</summary>
    public bool ShowStarOverlay { get; set; }

    /// <summary>
    /// Whether the frame's stars are being looked for right now (<see cref="ViewerController.TickStarMarks"/>), which the overlay's
    /// legend says. The controller's to set: a host with no controller behind it looks for none, and its legend says nothing of it.
    /// </summary>
    public bool IsFindingStarMarks { get; set; }

    /// <summary>Whether the histogram overlay is visible in the upper-right corner.</summary>
    public bool ShowHistogram { get; set; } = true;

    /// <summary>Whether the histogram uses log scale. Auto-set when stretch mode changes; user can override.</summary>
    public bool HistogramLogScale { get; set; } = true;

    /// <summary>Status message to display (e.g. "Plate solving...", "Stretching...").</summary>
    public string? StatusMessage { get; set; }

    /// <summary>A thumbs mark whose rename is still running off the draw thread; null when none (<see cref="ViewerActions.StartMarkFrame"/>).</summary>
    public ViewerActions.PendingMark? PendingMark;

    /// <summary>Whether the image pipeline needs to be reprocessed.</summary>
    public bool NeedsReprocess { get; set; } = true;

    /// <summary>Whether the display texture needs to be re-uploaded.</summary>
    public bool NeedsTextureUpdate { get; set; } = true;

    /// <summary>
    /// Drop the toolbar + status-bar chrome from the layout and skip rendering them, so the image fills the
    /// whole content region. Used by an embedded live preview (Live Session / guide cam / polar-align) that
    /// wants only the image + overlays, never the standalone-viewer chrome. Overlays (WCS annotation, grid,
    /// stars) and the info panel / histogram are governed by their own flags and unaffected.
    /// </summary>
    public bool HideChrome { get; set; }

    /// <summary>
    /// Whether the selected object's picture is open large over the photograph. Set by a click on the
    /// selection panel's thumbnail, cleared by Escape, by the scrim, and when the selection goes.
    /// </summary>
    public bool PictureExpanded { get; set; }

    /// <summary>
    /// Freeze the display stretch statistics: while set, a live source reuses its cached median/MAD instead of
    /// rescanning each frame, so the stretch does not re-fire on every exposure. A polar-align correctness
    /// requirement (keeps the field visually stable across the slow refine exposures); a one-shot recompute
    /// fires on the off -&gt; on edge. Honoured by <see cref="LiveFramePreviewSource"/>.
    /// </summary>
    public bool FreezeStretchStats { get; set; }

    /// <summary>
    /// Which camera/OTA index an embedded multi-OTA live preview shows (0-based); -1 = auto (first
    /// available). Unused by the standalone file viewer (single source).
    /// </summary>
    public int SelectedCameraIndex { get; set; } = -1;

    /// <summary>Whether the debayer menu is open.</summary>
    public bool ShowDebayerMenu { get; set; }

    /// <summary>Whether the stretch factor dropdown is open.</summary>
    public bool ShowStretchFactorMenu { get; set; }

    /// <summary>
    /// Shared dropdown overlay for toolbar selectors (stretch mode, channel,
    /// debayer, stretch params, curves boost, HDR). Only one dropdown can be
    /// open at a time, so a single state instance is sufficient. Opened by
    /// left-clicking the corresponding toolbar button; rendered last in
    /// <see cref="ImageRendererBase{TSurface}.Render"/> so its clickables win
    /// hit-test z-order (paint order = z-order).
    /// </summary>
    public DropdownMenuState<string> ToolbarDropdown { get; } = new();

    /// <summary>Index into <see cref="StretchParameters.Presets"/> for the selected stretch preset.</summary>
    public int StretchPresetIndex { get; set; } = 0; // Presets[0] IS StretchParameters.Default

    /// <summary>Whether to automatically fit the image to the viewport.</summary>
    public bool ZoomToFit { get; set; } = true;

    /// <summary>
    /// Set while a blink is suspended by Space being HELD, so that releasing it resumes.
    /// </summary>
    /// <remarks>
    /// A tap of Space stops a blink and a HOLD only suspends it, and the two have to be told apart from
    /// the same key. The evidence is the platform's own auto-repeat: a tap produces none, a held key
    /// produces a stream, so the first repeat is what promotes the press from "stopped it" to "is holding
    /// it". No timer and no clock reading is involved.
    /// <para>
    /// It fails SAFE. SDL sends no key-up when the window loses focus mid-hold, so a lost release leaves
    /// the blink STOPPED, which is visible and one press away from running again, rather than running
    /// with nothing able to stop it. Any fresh Space press clears it, so a stale flag cannot outlive the
    /// press that set it.
    /// </para>
    /// </remarks>
    public bool BlinkResumeOnRelease { get; set; }

    /// <summary>Zoom as actual display scale: 1.0 = 100% (1 image pixel = 1 screen pixel).</summary>
    public float Zoom { get; set; } = 1.0f;

    /// <summary>Pan offset in screen pixels. The pan-drag gesture itself lives on the renderer's
    /// DIR.Lib <c>PanZoomController</c>; only the resulting offset is written back here.</summary>
    public (float X, float Y) PanOffset { get; set; }

    // --- Frame playback (multi-frame sources: SER planetary video; later a live camera stream) ---

    /// <summary>True when the active source is a multi-frame sequence -- gates the transport bar.</summary>
    public bool IsSequence { get; set; }

    /// <summary>
    /// A sequence with no recording behind it: the camera streaming (the GUI's Planetary mode). Its newest frame is always the
    /// one on show, so the transport offers nothing to play, pause or scrub (#1716).
    /// </summary>
    public bool IsLiveCapture => IsSequence && SequencePath is null;

    /// <summary>Total frames in the active sequence (1 for a still image).</summary>
    public int FrameCount { get; set; } = 1;

    /// <summary>Currently displayed frame index.</summary>
    public int FrameIndex { get; set; }

    /// <summary>Whether sequence playback is running.</summary>
    public bool IsPlaying { get; set; }

    /// <summary>Display/playback rate in frames per second -- the rate frames are actually shown at,
    /// capped to a viewable value (the screen can't show hundreds of fps). User-adjustable.</summary>
    public float PlaybackFps { get; set; } = 30f;

    /// <summary>The source's nominal (capture) frame rate from its timestamps, shown in the transport as
    /// info; null when unknown / not a sequence. Distinct from <see cref="PlaybackFps"/>: a planetary
    /// capture's nominal rate is often hundreds of fps, far above any viewable display rate.</summary>
    public float? SourceFps { get; set; }

    /// <summary>
    /// A one-shot seek request (scrub / step / Home / End). Set by the UI; consumed once by
    /// <see cref="SequencePlayer.Tick"/>, which decodes the target off the render thread. Nullable so a
    /// request and "frame 0" are distinguishable. Decoupling via this field keeps the renderer / input
    /// handlers from reaching into the player's timing state.
    /// </summary>
    public int? RequestedFrame { get; set; }

    /// <summary>
    /// When true, a multi-frame source is shown as a <b>live rolling-window stack</b> (lucky imaging)
    /// instead of the raw frame. Only meaningful for a SER sequence with a live-stack source available;
    /// the controller keeps showing the raw frame until the first master is built. Toggled from the
    /// transport bar / the <c>K</c> key. The raw playhead keeps advancing underneath, so the stacked view
    /// follows the current frame.
    /// </summary>
    public bool ShowStacked { get; set; }

    /// <summary>
    /// The planet a still on show names in its <c>OBJECT</c> (<see cref="TianWen.Lib.Imaging.Planetary.PlanetaryCaptureName.Named"/>),
    /// a planetary master opened as a file, or null for any other frame and for a SER (#1314). Such a master gets the sharpening layer
    /// the stacked view has: the planet and telescope, the dials, Derive and its stops.
    /// </summary>
    public TianWen.Lib.Astrometry.Catalogs.CatalogIndex? MasterPlanet { get; set; }

    /// <summary>The planetary master's file (<see cref="MasterPlanet"/>), whose name may give a mono master's filter; null with it.</summary>
    public string? MasterPath { get; set; }

    /// <summary>Whether the still on show is a planetary master (<see cref="MasterPlanet"/>), which the sharpening layer works over.</summary>
    public bool IsPlanetaryMaster => MasterPlanet is not null;

    /// <summary>
    /// Whether what is on show is the sharpening layer's: the stacked view's masters, or a planetary master's once its sharpening is on
    /// (#1314). A master with its sharpening off is shown as the file holds it.
    /// </summary>
    public bool SharpenLayerOnShow => ShowStacked || ShowAuto || (IsPlanetaryMaster && WaveletSharpenEnabled);

    /// <summary>
    /// The Auto view of a SER (#1314 part 2; the Best view folded into it, #817): the whole capture identified
    /// (<c>PlanetaryIdentification</c>, the panel's planet and filter taken first where they are chosen and its telescope where it was set
    /// on this capture) and stacked by the routine <c>planetary stack --auto</c> runs, its master behind the same sharpening layer. Asked
    /// for, it runs once in the background, the view under it (Frames or Live) staying on show until it ends; its result is kept for the
    /// capture, so switching back to it is instant.
    /// </summary>
    public bool ShowAuto { get; set; }

    /// <summary>
    /// What the Auto view's run identified the capture as (A4, #1391): the planet, the filter and the telescope, each with where it was
    /// read, which the panel shows. Null until the run ends, and for another capture.
    /// </summary>
    public TianWen.Lib.Imaging.Planetary.PlanetaryIdentity? AutoIdentity { get; set; }

    /// <summary>The frames the Auto run kept of those it graded, which the info strip shows beside <see cref="AutoIdentity"/>; null until the run ends, and for another capture.</summary>
    public (int Kept, int Graded)? AutoFrames { get; set; }

    /// <summary>A SER's view as the transport's switch shows it: the frames, the live rolling stack, or the Auto stack.</summary>
    public PlanetaryView PlanetaryView => ShowAuto ? PlanetaryView.Auto : ShowStacked ? PlanetaryView.Live : PlanetaryView.Frames;

    /// <summary>
    /// A SER's view chosen (the transport's switch, K, Shift+K): Frames and Live leave the Auto stack running and keep its result; Auto
    /// asks for one when there is none (<see cref="AutoViewRequested"/>).
    /// </summary>
    public void ChoosePlanetaryView(PlanetaryView view)
    {
        switch (view)
        {
            case PlanetaryView.Frames:
                (ShowStacked, ShowAuto) = (false, false);
                break;
            case PlanetaryView.Live:
                (ShowStacked, ShowAuto) = (true, false);
                break;
            case PlanetaryView.Auto:
                ShowAuto = true;
                AutoViewRequested = true;
                break;
        }
        WaveletDirty = true;
        NeedsTextureUpdate = true;
        NeedsRedraw = true;
    }

    // --- Wavelet sharpening (the live stacked view and a planetary master) ---

    /// <summary>Whether multi-scale wavelet sharpening is applied to the live stacked master. Off = the
    /// stacked view is the pure quality-weighted mean (denoised, not sharpened).</summary>
    public bool WaveletSharpenEnabled { get; set; }

    /// <summary>Per-a-trous-layer sharpening gains, finest scale first (the Registax 6-layer convention).
    /// 1.0 = neutral. Adjusted by the info-panel wavelet sliders; pushed to the live stack source on change.
    /// Defaults to the validated planetary curve so enabling gives a good look immediately.</summary>
    public ImmutableArray<float> WaveletGains { get; set; } = WaveletSharpenOptions.PlanetaryDefault.Gains;


    /// <summary>Set when the wavelet parameters change so the controller re-pushes them to the live stack
    /// source (which re-sharpens the cached master off-thread, no re-stack). Cleared once pushed.</summary>
    public bool WaveletDirty { get; set; }

    /// <summary>
    /// Builds the live-stack wavelet-sharpen options from the panel sliders, or <c>null</c> when sharpening
    /// is disabled. The single source for every live-stack driver (the <c>tianwen-fits</c>
    /// <c>ViewerController</c> and the GUI planetary capture controller), so they can never sharpen
    /// differently. Reuses the validated planetary fine-scale denoise thresholds so amplified gains don't
    /// pull up limb / sensor grain.
    /// </summary>
    public WaveletSharpenOptions? BuildWaveletOptions()
    {
        // Derived gains sharpen as the derived sharpening does (no denoise, held at the darkest): measured equal to it on every twin.
        if (WaveletSharpenEnabled && WaveletDerived)
        {
            var options = TianWen.Lib.Imaging.Planetary.PlanetaryBestStack.SliderOptions(WaveletGains);
            // While the dials hold the derivation's own gains at the stop on show, each channel takes its own, as the batch sharpens it
            // (#1314): one set for every channel left a colour master's green 3.0e-3 and blue 5.5e-3 of the disk's level from the batch.
            // Dials moved by hand give every channel what they hold.
            if (DerivedWaveletGains is { } derived
                && derived.GainsAt(PlanetaryStrength) is { IsDefaultOrEmpty: false } first && first.SequenceEqual(WaveletGains)
                && derived.ChannelGainsAt(PlanetaryStrength) is { Length: > 1 } channels)
            {
                options = options with { ChannelGains = channels };
            }
            return options;
        }
        if (WaveletSharpenEnabled)
        {
            return new WaveletSharpenOptions
            {
                Gains = WaveletGains,
                DenoiseThresholds = WaveletSharpenOptions.PlanetaryDefault.DenoiseThresholds,
            };
        }
        return null;
    }

    /// <summary>
    /// Whether <see cref="WaveletGains"/> came from a derivation (the Derive button: the gains the derived sharpening would use for the
    /// master on show, docs/plans/planetary-restoration.md, "The live view's derived sharpening"). Derived gains sharpen with no denoise and
    /// held at the darkest level, as the batch's floored sharpening does; Reset puts the preset back and clears it. Moving a slider keeps it.
    /// </summary>
    public bool WaveletDerived { get; set; }

    /// <summary>
    /// The limb the last derivation fitted, kept so that every later master is drawn outside the limb as the batch draws it, whatever the
    /// dials (<see cref="TianWen.Lib.Imaging.Planetary.PlanetaryLiveLimb"/>, #1201). It belongs to the capture, not to the gains, so Reset
    /// keeps it and another file or capture start clears it. Null before any derivation.
    /// </summary>
    public TianWen.Lib.Imaging.Planetary.PlanetaryLiveLimb? WaveletLimb { get; set; }

    /// <summary>
    /// The last derivation, with every stop's gains in it (<see cref="TianWen.Lib.Imaging.Planetary.PlanetarySharpening.StrengthStops"/>,
    /// #1314): a stop chosen after it switches the dials to that stop's gains at once (<see cref="ChooseStrength"/>), no derivation run.
    /// Cleared with <see cref="WaveletDerived"/> by Reset, and with <see cref="WaveletLimb"/> by another file or capture.
    /// </summary>
    public TianWen.Lib.Imaging.Planetary.DerivedGains? DerivedWaveletGains { get; set; }

    /// <summary>The wavelet dials' range with no derivation to widen it: what a preset's gains fit in.</summary>
    public const float WaveletDialMax = 10f;

    /// <summary>
    /// The range the wavelet dials span (#1435): 0 to <see cref="WaveletDialMax"/>, widened to whole numbers holding every gain the last
    /// derivation gave at any stop (<see cref="DerivedWaveletGains"/>), so a derived gain past ten or below zero (12.7 and -1.4 on a 12-inch
    /// Jupiter) sits where it is on its dial rather than pinned at an end, and a press there gives it back rather than a clamp. It follows the
    /// derivation alone, never the gains on the dials, so it cannot move under a drag.
    /// </summary>
    public (float Min, float Max) WaveletDialRange
    {
        get
        {
            var (min, max) = (0f, WaveletDialMax);
            if (DerivedWaveletGains is { } derived)
            {
                foreach (var gain in derived.Gains)
                {
                    (min, max) = (MathF.Min(min, gain), MathF.Max(max, gain));
                }
                foreach (var stop in derived.Stops)
                {
                    foreach (var gain in stop.Gains)
                    {
                        (min, max) = (MathF.Min(min, (float)gain), MathF.Max(max, (float)gain));
                    }
                }
            }
            return (MathF.Floor(min), MathF.Ceiling(max));
        }
    }

    /// <summary>
    /// The panel's strength stop (<see cref="PlanetaryStrength"/>): the next Best stack and Derive take it, and where a derivation's gains
    /// are on the dials they switch to that stop's at once (#1314).
    /// </summary>
    public void ChooseStrength(double strength)
    {
        PlanetaryStrength = strength;
        if (WaveletDerived && DerivedWaveletGains is { } derived && !derived.GainsAt(strength).IsDefaultOrEmpty)
        {
            ShowDerivedAt(derived, strength);
        }
        NeedsRedraw = true;
    }

    /// <summary>
    /// <paramref name="derived"/>'s gains at the stop <paramref name="strength"/> on the dials, the derivation and its limb kept for the next
    /// stop: the one way a derivation reaches the dials, from Derive's result and from a stop chosen after it (<see cref="ChooseStrength"/>;
    /// the audit on #1343 found the two written out apart). A stop the derivation holds no gains for shows its gains as derived.
    /// </summary>
    public void ShowDerivedAt(TianWen.Lib.Imaging.Planetary.DerivedGains derived, double strength)
    {
        var atStop = derived.GainsAt(strength);
        WaveletGains = atStop.IsDefaultOrEmpty ? derived.Gains : atStop;
        WaveletDerived = true;
        WaveletLimb = derived.Limb;
        DerivedWaveletGains = derived;
        WaveletSharpenEnabled = true;
        WaveletDirty = true;
        WaveletDeriveNote = $"Gains {(atStop.IsDefaultOrEmpty ? derived.How : derived.HowAt(strength))}";
    }

    /// <summary>
    /// Forgets the derivation and the limb it read, which belong to the capture or the master they were read on (#1201, #1314): another
    /// file, or a capture start, drops them. <paramref name="switchOff"/> also clears the derived mark, its note and the sharpening, which a
    /// planetary master opened as a file starts without; a SER's dials stay as they stand. One reset for every opening (the audit on #1343
    /// found two that disagreed without a word on why).
    /// </summary>
    public void ForgetDerivation(bool switchOff)
    {
        WaveletLimb = null;
        DerivedWaveletGains = null;
        if (switchOff)
        {
            WaveletDerived = false;
            WaveletDeriveNote = null;
            WaveletSharpenEnabled = false;
        }
        WaveletDirty = true;
    }

    /// <summary>Set by the Derive button; the controller starts a derivation over the master on show, or ignores it while one runs, and clears it.</summary>
    public bool WaveletDeriveRequested { get; set; }

    /// <summary>True while a derivation runs, in the background. Written by the controller.</summary>
    public bool WaveletDeriving { get; set; }

    /// <summary>The clock reading <see cref="WaveletDerivation"/> was given when it started the derivation running; null when none runs.</summary>
    public DateTimeOffset? WaveletDeriveStarted { get; set; }

    /// <summary>Time the running derivation has taken, as of the last whole second shown; written by the controller's tick.</summary>
    public TimeSpan WaveletDeriveElapsed { get; set; }

    // The stage the running derivation reports, as a PlanetaryStackStage's value; -1 before its first report. Written from the derivation's
    // thread and read by the render thread, one int, so a Volatile hand-off needs no lock.
    private int _waveletDeriveStage = -1;

    /// <summary>The stage the running derivation is in (<see cref="PlanetaryStackProgress.Words"/> names it), or null before its first report.</summary>
    public TianWen.Lib.Imaging.Planetary.PlanetaryStackStage? WaveletDeriveStage
    {
        get => Volatile.Read(ref _waveletDeriveStage) is var v and >= 0 ? (TianWen.Lib.Imaging.Planetary.PlanetaryStackStage)v : null;
        set => Volatile.Write(ref _waveletDeriveStage, value is { } stage ? (int)stage : -1);
    }

    /// <summary>What the last derivation did, in words: what the gains were derived for, or why none were. Null before any, and after Reset.</summary>
    public string? WaveletDeriveNote { get; set; }

    /// <summary>
    /// The info strip's one line on the live rolling stack on show: which raw frame its picture was built at and how long ago
    /// (<see cref="InfoPanelData.LiveStackBuiltLine"/>). Null while another view is on show or no master exists. Written by the
    /// controller's playback tick, only when its wording changes, so the strip needs no clock of its own.
    /// </summary>
    public string? LiveStackBuiltLine { get; set; }

    // --- Auto stack (a recorded capture identified and stacked whole, as planetary stack --auto stacks it, #1159, #817) ---

    /// <summary>The SER the sequence on screen was opened from; null for any other file. What the Auto stack stacks.</summary>
    public string? SequencePath { get; set; }

    /// <summary>
    /// The camera <see cref="SequencePath"/> was taken with (<see cref="TianWen.Lib.Imaging.Planetary.PlanetaryIdentification.CameraOf"/>),
    /// which a telescope set in the panel is remembered for (A4, #1391); null when the capture names none.
    /// </summary>
    public string? SequenceCamera { get; set; }

    /// <summary>Set by Shift+K; the controller cancels the Auto stack running, or shows the Auto view (asking for one), and clears it.</summary>
    public bool AutoStackRequested { get; set; }

    /// <summary>
    /// Set by choosing the Auto view; the controller starts its stack when the capture has none yet and none runs, and clears it. It never
    /// cancels one (#1314 part 2).
    /// </summary>
    public bool AutoViewRequested { get; set; }

    /// <summary>The Auto stack's progress, 0 to 1, or null when none runs. Written by the controller each tick.</summary>
    public double? AutoStackProgress { get; set; }

    /// <summary>The stage the running Auto stack is in (#1879), or null when none runs. Written by the controller each tick beside <see cref="AutoStackProgress"/>.</summary>
    public PlanetaryStackStage? AutoStackStage { get; set; }

    /// <summary>
    /// The Full segment's words: "Full" while none runs, else the stage's short word (<see cref="PlanetaryStackProgress.ShortWords"/>), with the
    /// percent only for a stage that has one. Every label this can return is in <see cref="AutoSegmentLabels"/>.
    /// </summary>
    public string AutoSegmentLabel => AutoStackStage is { } stage
        ? PlanetaryStackProgress.HasPercent(stage)
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{PlanetaryStackProgress.ShortWords(stage)} {(AutoStackProgress ?? 0) * 100:0}%")
            : PlanetaryStackProgress.ShortWords(stage)
        : "Full";

    /// <summary>The widest each stage's label gets, which the view switch sizes its segments to so a running stack never moves the scrub track.</summary>
    public static IEnumerable<string> AutoSegmentLabels { get; } =
    [
        "Full",
        .. Enum.GetValues<PlanetaryStackStage>().Select(s => PlanetaryStackProgress.HasPercent(s)
            ? PlanetaryStackProgress.ShortWords(s) + " 100%"
            : PlanetaryStackProgress.ShortWords(s)),
    ];

    /// <summary>The one wording of the status bar's line while the Auto view shows the raw frame because its stack is not built yet (#1875).</summary>
    public const string AutoShowsFramesWording = "Showing the frames while the Full stack runs";

    /// <summary>
    /// True while the Auto view is chosen and this capture's Auto master does not exist yet, so the raw frame at the held playhead is
    /// on show, never a previous stack (#1875). Written by the controller each tick; the status bar says <see cref="AutoShowsFramesWording"/>.
    /// </summary>
    public bool AutoShowsFrames { get; set; }

    /// <summary>
    /// The telescope's aperture, mm, stepped through <see cref="PlanetaryApertures"/> in the planet and telescope panel: the derived sharpening's
    /// diffraction needs it. Null for no telescope, which sharpens by the preset with the limb kept.
    /// </summary>
    public int? PlanetaryApertureMm { get; set; }

    /// <summary>Set when the panel's telescope changes, so the host saves it (<see cref="PlanetaryTelescopePersistence"/>); cleared once saved.</summary>
    public bool PlanetaryTelescopeChanged { get; set; }

    /// <summary>
    /// Whether the panel's telescope was set on the capture on show (#817): then the Auto stack takes it as given. Otherwise the capture's
    /// own word comes first (its header, its capture program's settings, its file and folder names, the telescope remembered for its
    /// camera) and the panel's, the viewer's last, only where nothing names one. Cleared when another capture opens.
    /// </summary>
    public bool PlanetaryTelescopeSetHere { get; set; }

    /// <summary>The apertures the panel steps through, mm: the common amateur ones from a 60 mm refractor to a 20 inch reflector.</summary>
    public static readonly int[] PlanetaryApertures = [60, 70, 80, 90, 102, 115, 127, 150, 180, 203, 235, 254, 279, 305, 356, 400, 457, 508];

    /// <summary>The next aperture up (<paramref name="up"/>) or down from <see cref="PlanetaryApertureMm"/>; below the smallest is none.</summary>
    public int? SteppedAperture(bool up)
    {
        var current = PlanetaryApertureMm;
        if (up)
        {
            foreach (var mm in PlanetaryApertures)
            {
                if (current is not { } at || mm > at)
                {
                    return mm;
                }
            }
            return current;
        }
        int? below = null;
        foreach (var mm in PlanetaryApertures)
        {
            if (current is { } at && mm < at)
            {
                below = mm;
            }
        }
        return below;
    }

    /// <summary>The telescope's design, whose usual central obstruction the derived sharpening assumes (<see cref="TianWen.Lib.Imaging.Planetary.PlanetaryBestStack.PupilFor"/>).</summary>
    public OpticalDesign PlanetaryDesign { get; set; } = OpticalDesign.Newtonian;

    /// <summary>
    /// The planet the Auto stack is given, or null to read it from the capture (<see cref="TianWen.Lib.Imaging.Planetary.PlanetaryIdentification"/>).
    /// The derived sharpening needs it: a capture whose name gives none fell back to the preset, which barely sharpened and ringed
    /// below the sky at the limb (reported 2026-10-02 on a twin named "calibrated"). Kept while the viewer runs, not saved.
    /// </summary>
    public TianWen.Lib.Astrometry.Catalogs.CatalogIndex? PlanetaryBody { get; set; }

    /// <summary>
    /// The filter a MONO capture was taken through, as its effective wavelength in nm, or null to read it from the capture
    /// (<see cref="TianWen.Lib.Imaging.Planetary.PlanetaryIdentification"/>), else broadband: the sharpening's
    /// diffraction scales with it (on the red twin 650 nm left 0.670 of error, 550 nm 0.771). A colour capture is sharpened per
    /// channel and takes no filter.
    /// </summary>
    public double? PlanetaryFilterNm { get; set; }

    /// <summary>
    /// How far past the truth the derived sharpening takes the mid scales, bands 2 and 3
    /// (<see cref="TianWen.Lib.Imaging.Planetary.PlanetarySharpenOptions.Strength"/>, #1251): 1, the truth, unless the panel's choice
    /// says otherwise; a capture's own post sits at about 1.5 to 2.5. The Auto stack and Derive read it as they start. Kept while the
    /// viewer runs, not saved, so every launch starts at the truth (the owner's call: the truth by default, more as an option).
    /// </summary>
    public double PlanetaryStrength { get; set; } = 1;

    /// <summary>
    /// The colour balance's saturation (#1880): <see cref="TianWen.Lib.Imaging.Planetary.PlanetaryColourBalance.DefaultSaturation"/>, the
    /// measured one, unless the panel's stop says <see cref="TianWen.Lib.Imaging.Planetary.PlanetaryColourBalance.EyeSaturation"/>. The
    /// Auto stack and Derive read it as they start (a stop chosen after a Derive applies at the next one: the balance sits in the derived
    /// limb, not in the stops' gains). Kept while the viewer runs, not saved, as <see cref="PlanetaryStrength"/> is.
    /// </summary>
    public double PlanetaryColourSaturation { get; set; } = TianWen.Lib.Imaging.Planetary.PlanetaryColourBalance.DefaultSaturation;

    /// <summary>The panel's balance saturation stop (<see cref="PlanetaryColourSaturation"/>): taken by the next Auto stack and Derive.</summary>
    public void ChooseColourSaturation(double saturation)
    {
        PlanetaryColourSaturation = saturation;
        NeedsRedraw = true;
    }

    /// <summary>
    /// The colour look on a balanced master of Jupiter or Saturn (<see cref="TianWen.Lib.Imaging.Planetary.PlanetaryColourLook"/>, #1277),
    /// or null to show it in true colour, as balanced, the default. A RENDERING over the linear master, never written into it: the live stacked view draws
    /// it on each master, a master on show is replaced on screen by its looked copy and given back on "True colour", and the file stays
    /// linear. Kept while the viewer runs, not saved, as <see cref="PlanetaryStrength"/> is.
    /// </summary>
    public TianWen.Lib.Imaging.Planetary.ColourLook? PlanetaryLook { get; set; }

    /// <summary>Why the look cannot go on the master on show (no planet, mono, not balanced, no limb), or null; said under the choice.</summary>
    public string? PlanetaryLookNote { get; set; }

    /// <summary>Selectable playback rates (fps) cycled by the transport speed control / Up-Down keys.</summary>
    public static readonly float[] PlaybackRates = [1f, 5f, 10f, 15f, 24f, 30f, 50f, 75f, 100f, 150f, 200f];

    // --- File list sidebar ---

    /// <summary>Current folder path being browsed.</summary>
    public string? CurrentFolder { get; set; }

    /// <summary>List of image filenames (name only) in the current folder.</summary>
    public List<string> ImageFileNames { get; set; } = new List<string>();

    /// <summary>Index of the currently loaded file in <see cref="ImageFileNames"/>, or -1 if none.</summary>
    public int SelectedFileIndex { get; set; } = -1;

    /// <summary>
    /// The part of the image the viewer is showing, in IMAGE pixels, or null for all of it. Set by the
    /// auto-crop action from <see cref="Image.LargestCoveredRectangle"/>.
    /// </summary>
    /// <remarks>
    /// <para><b>A view crop, not a document one.</b> No pixel moves and nothing is discarded: the same
    /// image is drawn and the parts outside this rectangle are clipped away, so the readout still reports
    /// the frame's own coordinates and a plate solve still runs on the whole frame. Turning it off is one
    /// press.</para>
    /// <para>Ignored when it does not fit the image currently loaded, which is what makes it safe to keep
    /// across a file step: a folder of masters off one rig shares its canvas ring, and a frame of another
    /// size simply shows in full rather than needing the crop cleared by whoever changed the document.</para>
    /// </remarks>
    public PixelRect? DisplayCrop { get; set; }

    /// <summary>
    /// The crop to show, or null for none: <see cref="DisplayCrop"/> when it is set and fits the frame.
    /// </summary>
    /// <remarks>
    /// One rule in one place, because three consumers ask it: the renderer's placement, and both save
    /// paths. A crop that does not fit the frame is IGNORED rather than clamped or cleared, which is
    /// what lets one survive a step to the next file. A folder of masters off one rig shares its canvas
    /// ring, and a frame of another size simply shows in full.
    /// </remarks>
    public static PixelRect? ResolveDisplayCrop(PixelRect? crop, int imageWidth, int imageHeight)
        => crop is { Width: > 0, Height: > 0 } c
            && c.X >= 0 && c.Y >= 0
            && c.Right <= imageWidth && c.Bottom <= imageHeight
            ? c
            : null;

    /// <summary>Whether the file list sidebar is visible.</summary>
    public bool ShowFileList { get; set; } = true;

    /// <summary>One-shot requested top file-list index, set by ScanFolder and applied to the renderer's
    /// scroll controller once after the next layout (then cleared). The continuous scroll offset lives in
    /// the controller, not here, so the trackpad wheel accumulator is never reset frame-to-frame.</summary>
    public int? PendingFileListScrollTop { get; set; }

    /// <summary>
    /// One-shot request to bring a file-list row into view, set by <see cref="ViewerActions.SelectFile"/>
    /// when the selection MOVES and consumed once by the next paint.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="PendingFileListScrollTop"/> because it asks a different question: that one
    /// places the list at a top index, this one asks for the least scroll that makes a row visible
    /// (<c>ListScrollController.EnsureVisible</c>), and is a no-op while the row already is. Both are
    /// one-shots for the same reason: applied every frame instead, the list would drag itself back to the
    /// loaded file and the wheel could never leave it. Blink, arrow stepping and the snap back to the
    /// display anchor all move the selection without a click, and before this the list simply stayed
    /// where it was while the picture changed.
    /// </remarks>
    public int? PendingFileListEnsureVisible { get; set; }

    /// <summary>User-adjusted file list panel width in DPI-independent units. Default 300px;
    /// the actual rendered width is this value multiplied by the DPI scale. Clamped to
    /// <see cref="FileListWidthBaseMin"/>..<see cref="FileListWidthBaseMax"/> when set.</summary>
    public float FileListWidthBase
    {
        get => _fileListWidthBase;
        set => _fileListWidthBase = Math.Clamp(value, FileListWidthBaseMin, FileListWidthBaseMax);
    }
    private float _fileListWidthBase = 300f;

    public const float FileListWidthBaseMin = 180f;
    public const float FileListWidthBaseMax = 900f;

    /// <summary>
    /// True while the user is dragging the file list resize handle: set and cleared by the divider's own resize (the
    /// Split drags itself, DIR.Lib 11.18, #1489), and read for the divider's active colour alone. Nothing steers the
    /// drag through it.
    /// </summary>
    public bool IsResizingFileList { get; set; }

    /// <summary>Set by UI to request loading a different file. Consumed by the app loop.</summary>
    public string? RequestedFilePath { get; set; }

    // --- Blink comparison over the file list (docs/plans/viewer-prerelease-fixes.md, P19) ---

    /// <summary>
    /// Show every comparable frame of the folder with the display mapping of the frame the run started
    /// on, instead of solving a fresh auto-stretch per file (<c>Ctrl+H</c>).
    /// </summary>
    /// <remarks>
    /// <para><b>Off by default, and a blink does not turn it on.</b> It shipped on, on the argument
    /// that stepping through subs of one field is what the file list is for and a per-frame re-solve
    /// makes the sequence flicker. Measured on a night that started under a light-pollution dome and
    /// left it, the hold did the opposite of what a per-sub inspection wants: the curve solved on the
    /// first, brightest sky put every later sub -- darker sky, same galaxy -- through the same numbers,
    /// so the target DIMMED as the conditions improved. A click in the file list is not a comparison,
    /// it is "show me this frame", and a blink is the software clicking for you: N.I.N.A. and
    /// PixInsight both auto-stretch per frame there. The hold is the one explicit choice to carry more.</para>
    /// <para>What is carried WITHOUT the hold is the colour calibration alone -- the per-run answer a
    /// click wants without asking (<see cref="AstroImageDocument.DisplayAnchor"/>). What "comparable"
    /// means, and why the anchor is a document rather than a snapshot, is in <see cref="DisplayCarry"/>.</para>
    /// </remarks>
    public bool CarryDisplayAcrossFrames { get; set; }

    /// <summary>
    /// True while the file list is auto-advancing as a blink comparison -- the SER transport's
    /// play/pause pointed at the file list. Cleared when a frame arrives that the anchor cannot
    /// describe, because a blink through frames of different fields compares nothing.
    /// </summary>
    public bool IsBlinking { get; set; }

    /// <summary>
    /// Blink rate in files per second. Slow by default: a blink comparator works by giving the eye
    /// long enough to settle on each frame, and the point is what MOVED between two of them, not
    /// motion. Clamped by the ticker, so a stored value can never wedge it.
    /// </summary>
    public float BlinkFps { get; set; } = 2f;

    /// <summary>
    /// Which way the blink walks the file list: +1 forward, -1 backward (<c>Shift+Space</c>). Only the
    /// SIGN is read, so nothing downstream has to trust the magnitude.
    /// </summary>
    public int BlinkStep { get; set; } = 1;

    // --- Toolbar hover ---

    /// <summary>Screen position of the mouse cursor, updated each frame.</summary>
    public (float X, float Y) MouseScreenPosition { get; set; }

    // --- Before/after split (docs/plans/before-after-slider.md) ---

    /// <summary>
    /// Divider position as a fraction (0..1) of the image area's width, or <c>null</c> when the
    /// before/after split is off. The renderer clamps it so neither half can collapse to nothing.
    /// </summary>
    public float? SplitFraction { get; set; }

    /// <summary>What the split's left half shows.</summary>
    public SplitCompare SplitCompare { get; set; } = SplitCompare.PinnedSettings;

    /// <summary>
    /// The pinned display settings the split compares against in
    /// <see cref="SplitCompare.PinnedSettings"/> mode, or <c>null</c> when nothing is pinned.
    /// </summary>
    public DisplayRendition? PinnedRendition { get; set; }

    /// <summary>
    /// One-shot request to pin the CURRENT display settings, consumed by the next render. A one-shot
    /// rather than a direct assignment because the live <see cref="StretchUniforms"/> are solved per
    /// frame during rendering and are not stored here -- so an input handler has nothing to copy.
    /// Same convention as <see cref="RequestedFrame"/>.
    /// </summary>
    public bool PinRenditionRequested { get; set; }

    /// <summary>
    /// One-shot request to retain the current image textures as the split's "before" pixels, consumed
    /// by the next <c>UploadDocumentTextures</c> -- which is the one choke point where textures change,
    /// and therefore the only place the retention can happen before they are overwritten.
    /// </summary>
    public bool RetainBeforePixelsRequested { get; set; }

    /// <summary>
    /// Bumped every time the DISPLAYED source is replaced (a file opened, a sequence swapped, an
    /// enhance applied). Retained before-pixels record the generation they belong to, so a stale
    /// comparison becomes unrepresentable rather than something every swap path has to remember to
    /// clear -- there are eight such paths, and two of them already forget to reset
    /// <see cref="ShowStacked"/>.
    /// </summary>
    public int SourceGeneration { get; private set; }

    /// <summary>
    /// Records that the displayed source has been replaced. Call from wherever the swap is adopted
    /// (never from the request), so a superseded or failed load does not invalidate a still-valid
    /// comparison.
    /// </summary>
    public void NotifySourceReplaced() => SourceGeneration++;

    /// <summary>
    /// Set to true when the UI needs to be redrawn. Cleared after each render, but for a raise that landed on another thread while that frame was drawn (a
    /// picture's pixels read, an enhance done), which an idle window would otherwise show with the next move of the mouse (<see cref="RedrawFlag"/>).
    /// </summary>
    public bool NeedsRedraw { get => Redraw.IsRaised; set => Redraw.Set(value); }

    /// <summary>The flag behind <see cref="NeedsRedraw"/>, which the host's <see cref="FrameDemand"/> begins and clears with each frame.</summary>
    internal RedrawFlag Redraw { get; } = new RedrawFlag(raised: true);

    /// <summary>
    /// A copy of everything that decides how the IMAGE looks, with the window taken out of it: no
    /// chrome, no file list, no histogram or info panel, no A/B divider, and the view sitting at 1:1
    /// with no pan. Feed it to a renderer whose surface is the size of the image and screen
    /// coordinates become image coordinates, which is what
    /// <see cref="AnnotatedRasterExport"/> renders the annotated save with.
    /// </summary>
    /// <remarks>
    /// <para><b>A copy rather than a temporary mutation, because the export does not run on the render
    /// thread.</b> Flipping these on the live instance and putting them back would be a data race with
    /// whatever frame is in flight, and the window would visibly jump to 1:1 for the duration.</para>
    ///
    /// <para><b>What is copied here IS the display contract.</b> A new setting that changes the
    /// rendered pixels or the overlays belongs in this list; one that changes the window does not.
    /// Omitting a display setting makes the saved file differ from the screen in exactly that one
    /// respect, silently, so add it here in the same edit that adds the property.</para>
    ///
    /// <para><b><see cref="DisplayCrop"/> is the one deliberate exception, and must NOT be added.</b>
    /// It reaches the annotated file, but by cropping the finished raster in
    /// <c>AnnotatedRasterExport</c> rather than by travelling in this state. Two reasons, and both
    /// break quietly if it is put here. The overlays are placed from the document's WCS, which is in
    /// FULL-frame pixel coordinates, so the render has to happen at full size for a marker to land on
    /// the star it names. And the exporter's own <c>RenderImageQuad</c> blits the pixels 1:1 on the
    /// stated assumption that the surface IS the image, ignoring the quad geometry entirely, so the
    /// offset placement a crop produces would move the annotations while leaving the picture where it
    /// was. Carried here it would also crop twice.</para>
    /// </remarks>
    public ViewerState ForAnnotatedExport() => new ViewerState
    {
        // The stretch, and everything feeding it.
        StretchMode = StretchMode,
        StretchParameters = StretchParameters,
        ChannelView = ChannelView,
        DebayerAlgorithm = DebayerAlgorithm,
        ColorCalibrationEnabled = ColorCalibrationEnabled,
        CalibrationWhite = CalibrationWhite,
        BackgroundNeutralizationEnabled = BackgroundNeutralizationEnabled,
        BackgroundNeutralizationMethod = BackgroundNeutralizationMethod,
        BackgroundNeutralizationStrength = BackgroundNeutralizationStrength,
        BackgroundReduceEnabled = BackgroundReduceEnabled,
        BackgroundSkyLevel = BackgroundSkyLevel,
        ManualWhiteBalance = ManualWhiteBalance,

        // The post-stretch dials.
        CurvesBoost = CurvesBoost,
        CurvesMode = CurvesMode,
        CurveData = CurveData,
        HdrAmount = HdrAmount,
        HdrKnee = HdrKnee,
        FinishContrast = FinishContrast,
        FinishSaturation = FinishSaturation,
        DustAmount = DustAmount,
        StarStretch = StarStretch,
        StarSaturation = StarSaturation,
        StarMethod = StarMethod,
        StarAmount = StarAmount,
        WaveletSharpenEnabled = WaveletSharpenEnabled,
        WaveletGains = WaveletGains,
        WaveletDerived = WaveletDerived,
        WaveletLimb = WaveletLimb,

        // The overlays -- the whole reason this export exists.
        ShowGrid = ShowGrid,
        ShowOverlays = ShowOverlays,
        ShowStarOverlay = ShowStarOverlay,

        // The sky behind, deliberately NOT carried. The export is the frame at zoom 1 with no pan, so
        // the photograph covers every pixel of the raster and a backdrop could only ever be invisible
        // -- and the surface it renders onto is a CPU raster with no sky pipeline to draw one with.
        ShowSkyBackdrop = false,

        // The window, removed. Zoom 1 with no pan is what makes the surface and the image one
        // coordinate space; the rest is chrome that has no meaning in a file.
        Zoom = 1f,
        ZoomToFit = false,
        PanOffset = (0f, 0f),
        HideChrome = true,
        ShowFileList = false,
        ShowInfoPanel = false,
        ShowHistogram = false,
        IsSequence = false,
        SplitFraction = null,

        // No GPU textures to upload (the exporter renders the pixels itself), and no pointer, so
        // nothing resolves a hover state against a window that is not there.
        NeedsTextureUpdate = false,
        MouseScreenPosition = (-1f, -1f),
    };
}

/// <summary>
/// A SER's view (#1314 part 2): its frames as recorded, the live rolling stack about the playhead, or the whole capture identified and
/// stacked as AUTO does it (A4, #1391), the panel's choices taken first where they are made (the Best view folded in, #817).
/// </summary>
public enum PlanetaryView
{
    Frames,
    Live,
    Auto,
}
