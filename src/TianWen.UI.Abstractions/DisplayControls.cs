using System;
using System.Collections.Generic;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The display controls as the USER set them, snapshotted so each half of the split can say what it
/// is showing.
/// </summary>
/// <remarks>
/// <para>Deliberately not <see cref="DisplayRendition"/>. A rendition holds DERIVED uniforms, and they
/// are coupled: <c>ComputeStretchUniforms</c> scales the per-channel stats by white balance before
/// deriving shadows/midtones/rescale, so moving WB also moves the stretch numbers. Reading a rendition
/// would therefore report "white balance AND stretch" when only WB was touched, and the same goes for
/// the normalise scale and pedestal. Only the inputs the user actually set can name what the user
/// actually did.</para>
/// <para>Values, not preset indices, and the same values the toolbar buttons display -- because the
/// label has to be readable next to the button it refers to, and two presets that resolve to the same
/// numbers render identically, so calling them different would name a difference no eye can find.</para>
/// <para>Every dial that a <see cref="DisplayRendition"/> holds is here, for a pinned half keeps each of them: one that is left out reads "Live (same)" over two halves
/// that differ by it. What both halves draw alike is not: the channel on show, the demosaic, a planet's sharpening, the crop.</para>
/// </remarks>
public readonly record struct DisplayControls(
    StretchMode StretchMode,
    StretchParameters StretchParameters,
    float CurvesBoost,
    int CurvesMode,
    float HdrAmount,
    bool ColorCalibrationEnabled,
    bool BackgroundNeutralizationEnabled,
    BackgroundNeutralizationMethod BackgroundNeutralizationMethod,
    float BackgroundNeutralizationStrength,
    (float R, float G, float B) ManualWhiteBalance,
    ColourWhite? CalibrationWhite,
    bool BackgroundReduceEnabled,
    float BackgroundSkyLevel,
    float HdrKnee,
    float FinishContrast,
    float FinishSaturation,
    float DustAmount,
    float StarStretch,
    StarStretchMethod StarMethod,
    float StarAmount,
    float StarSaturation)
{
    /// <summary>How many controls a label names before collapsing the rest into a count.</summary>
    public const int MaxNamedControls = 2;

    /// <summary>
    /// What a freshly opened viewer shows, which is the baseline each half is described against.
    /// </summary>
    /// <remarks>
    /// Must track <see cref="ViewerState"/>'s own property initialisers -- which is why the stretch
    /// mode reads <see cref="ViewerActions.DefaultStretchMode"/> rather than naming one. NOT <c>default</c>: an
    /// all-zero struct claims a white balance of (0,0,0) and a background-neutralisation strength of
    /// zero, neither of which any viewer has ever displayed, so every snapshot would report controls
    /// the user never touched.
    /// </remarks>
    public static readonly DisplayControls Defaults = new DisplayControls(
        ViewerActions.DefaultStretchMode,
        StretchParameters.Default,
        0f,
        1,
        0f,
        true,
        true,
        BackgroundNeutralizationMethod.MinPivot,
        1f,
        (1f, 1f, 1f),
        null,
        true,
        ViewerState.DefaultBackgroundSkyLevel,
        0.8f,
        0f,
        1f,
        0f,
        StarSplit.StarCurve,
        StarStretchMethod.Arcsinh,
        ScreenedStars.DefaultAmount,
        StarSplit.StarSaturation);

    public static DisplayControls FromState(ViewerState state)
    {
        var controls = AsSet(state);
        return state.ChannelView is ChannelView.Composite ? controls : controls.OfOneColour();
    }

    /// <summary>These controls as one colour of the picture by itself is drawn with them: without dust lanes, as the rendition has it. A pin taken in colour is read through this too.</summary>
    public DisplayControls OfOneColour() => this with { DustAmount = 0f };

    private static DisplayControls AsSet(ViewerState state) => new DisplayControls(
        state.StretchMode,
        state.StretchParameters,
        state.CurvesBoost,
        state.CurvesMode,
        state.HdrAmount,
        state.ColorCalibrationEnabled,
        state.BackgroundNeutralizationEnabled,
        state.BackgroundNeutralizationMethod,
        state.BackgroundNeutralizationStrength,
        state.ManualWhiteBalance,
        state.CalibrationWhite,
        state.BackgroundReduceEnabled,
        state.BackgroundSkyLevel,
        state.HdrKnee,
        state.FinishContrast,
        state.FinishSaturation,
        state.DustAmount,
        state.StarStretch,
        state.StarMethod,
        state.StarAmount,
        state.StarSaturation);

    /// <summary>One user-facing control, in the order a label names them.</summary>
    private enum Slot
    {
        StretchMode,
        StretchParameters,
        Curves,
        Hdr,
        Calibration,
        BackgroundNeutralization,
        WhiteBalance,
        BackgroundReduce,
        Contrast,
        Saturation,
        DustLanes,
        Stars,
        StarColour,
    }

    private static readonly Slot[] SlotOrder =
    [
        Slot.StretchMode,
        Slot.StretchParameters,
        Slot.Curves,
        Slot.Hdr,
        Slot.Calibration,
        Slot.BackgroundNeutralization,
        Slot.WhiteBalance,
        Slot.BackgroundReduce,
        Slot.Contrast,
        Slot.Saturation,
        Slot.DustLanes,
        Slot.Stars,
        Slot.StarColour,
    ];

    /// <summary>
    /// How this snapshot's <paramref name="slot"/> reads, or null when it sits at its default.
    /// </summary>
    /// <remarks>
    /// Worded like the toolbar button, because the button is what the user pressed. Null for a default
    /// is what keeps a label to the few controls that were actually touched instead of reciting all
    /// of them every frame.
    /// </remarks>
    private string? Describe(Slot slot) => slot switch
    {
        Slot.StretchMode when StretchMode != Defaults.StretchMode => StretchMode.DisplayName,
        Slot.StretchParameters when !StretchParameters.Equals(Defaults.StretchParameters) =>
            $"Stretch {StretchParameters}",
        // The curve mode only reaches the pixels through the boost, so at zero boost it is invisible
        // and naming it would point at a difference the picture cannot show.
        // The mode is named only when it is not the default (the spline), like every other control.
        Slot.Curves when CurvesBoost > 0f =>
            CurvesMode == Defaults.CurvesMode
                ? $"Boost {UiFormat.Percent0(CurvesBoost)}"
                : $"Boost {UiFormat.Percent0(CurvesBoost)} {(CurvesMode == 0 ? "power" : "spline")}",
        // So is its knee at zero amount.
        Slot.Hdr when HdrAmount > 0f => HdrKnee == Defaults.HdrKnee ? $"Soft clip {HdrAmount:F1}" : $"Soft clip {HdrAmount:F1} from {HdrKnee:F2}",
        // A toggle is named when it differs from its DEFAULT, whichever way that is (Toggle): the calibration and the
        // neutralisation are on by default, so it is switching them OFF that is named.
        Slot.Calibration when ColorCalibrationEnabled && CalibrationWhite is { } white => $"White is {white.Name}",
        Slot.Calibration => Toggle(ColorCalibrationEnabled, Defaults.ColorCalibrationEnabled, "Calibrate"),
        Slot.BackgroundNeutralization when BackgroundNeutralizationEnabled
            && (BackgroundNeutralizationMethod != Defaults.BackgroundNeutralizationMethod || BackgroundNeutralizationStrength < 0.9999f) =>
            NeutralisationName(BackgroundNeutralizationMethod, BackgroundNeutralizationStrength),
        Slot.BackgroundNeutralization => Toggle(BackgroundNeutralizationEnabled, Defaults.BackgroundNeutralizationEnabled, "NeutBg"),
        Slot.WhiteBalance when ManualWhiteBalance != Defaults.ManualWhiteBalance =>
            $"WB {ManualWhiteBalance.R:F2}/{ManualWhiteBalance.G:F2}/{ManualWhiteBalance.B:F2}",
        Slot.BackgroundReduce when BackgroundReduceEnabled && BackgroundSkyLevel != Defaults.BackgroundSkyLevel => $"Sky at {UiFormat.Percent0(BackgroundSkyLevel)}",
        Slot.BackgroundReduce => Toggle(BackgroundReduceEnabled, Defaults.BackgroundReduceEnabled, "Reduce"),
        Slot.Contrast when FinishContrast > 0f => $"Contrast {UiFormat.Percent0(FinishContrast)}",
        Slot.Saturation when FinishSaturation != Defaults.FinishSaturation => $"Saturation {UiFormat.Percent0(FinishSaturation)}",
        Slot.DustLanes when DustAmount > 0f => $"Dust lanes {UiFormat.Percent0(DustAmount)}",
        // Each of the two ways to stretch a split's stars keeps its own dial, and only the chosen one's reaches the pixels.
        Slot.Stars when StarMethod is StarStretchMethod.StarStretch => $"Star Stretch {StarAmount:0.00}",
        Slot.Stars when StarStretch != Defaults.StarStretch => $"Stars {StarStretch:0}",
        Slot.StarColour when StarSaturation != Defaults.StarSaturation => $"Star colour {UiFormat.Percent0(StarSaturation)}",
        _ => null,
    };

    /// <summary>A toggle named only when it is not at its default: "No X" when switched off from on, X when on from off.</summary>
    private static string? Toggle(bool on, bool defaultOn, string name) => on == defaultOn ? null : on ? name : "No " + name;

    /// <summary>
    /// How a slot reads when it goes BACK to its default, for the live half's delta: a mode or a parameter pair by its
    /// default value, a toggle by its default state ("No Boost", or "Calibrate" for one that is on by default).
    /// </summary>
    private static string DefaultName(Slot slot) => slot switch
    {
        Slot.StretchMode => Defaults.StretchMode.DisplayName,
        Slot.StretchParameters => $"Stretch {Defaults.StretchParameters}",
        Slot.Curves => "No Boost",
        Slot.Hdr => "No Soft clip",
        Slot.Calibration => Defaults.ColorCalibrationEnabled ? "Calibrate" : "No Calibrate",
        Slot.BackgroundNeutralization => Defaults.BackgroundNeutralizationEnabled
            ? NeutralisationName(Defaults.BackgroundNeutralizationMethod, Defaults.BackgroundNeutralizationStrength)
            : "No NeutBg",
        Slot.WhiteBalance => "No WB",
        Slot.BackgroundReduce => Defaults.BackgroundReduceEnabled ? $"Sky at {UiFormat.Percent0(Defaults.BackgroundSkyLevel)}" : "No Reduce",
        Slot.Contrast => "No Contrast",
        Slot.Saturation => $"Saturation {UiFormat.Percent0(Defaults.FinishSaturation)}",
        Slot.DustLanes => "No Dust lanes",
        Slot.Stars => $"Stars {Defaults.StarStretch:0}",
        _ => $"Star colour {UiFormat.Percent0(Defaults.StarSaturation)}",
    };

    private static string NeutralisationName(BackgroundNeutralizationMethod method, float strength)
        => strength >= 0.9999f ? $"NeutBg {method.ShortName}" : $"NeutBg {method.ShortName} {UiFormat.Percent0(strength)}";

    /// <summary>
    /// Names what this snapshot has that is not a default, CONTESTED controls first.
    /// </summary>
    /// <remarks>
    /// This is the PINNED half's label: the reference the other half is read against, so it states
    /// its own settings in full rather than a delta. Contested first because the truncation below is
    /// what the reader actually loses, and a control both halves share is context while a control
    /// they disagree about is the whole reason the split is open. In plain declaration order the
    /// shared ones can fill the quota and collapse the contested one into "+1", which is exactly the
    /// case that made this worth fixing.
    /// </remarks>
    private string SelfLabel(string prefix, in DisplayControls other, List<string> scratch)
    {
        scratch.Clear();

        foreach (var slot in SlotOrder)
        {
            if (Describe(slot) is { } text && !Same(other, slot))
            {
                scratch.Add(text);
            }
        }

        foreach (var slot in SlotOrder)
        {
            if (Describe(slot) is { } text && Same(other, slot))
            {
                scratch.Add(text);
            }
        }

        return Join(prefix, scratch);
    }

    /// <summary>
    /// Names only what the live controls ADD, REMOVE or change relative to <paramref name="pinned"/>.
    /// </summary>
    /// <remarks>
    /// <para>A delta, not a self-description, because the pinned half beside it already states the
    /// baseline in full -- repeating it would make the reader compare two long lists to find the one
    /// token that moved.</para>
    /// <para>Directional, which is the part a plain difference list cannot express. Naming the control
    /// alone reads as an attribute of whichever half carries the label: pin with a boost, turn it off,
    /// and a bare "Boost" sits over the half that no longer has any.</para>
    /// <para>A switched-off control reads "No Boost", NOT "-Boost 25%". A minus in front of a
    /// percentage reads as a quantity -- boost reduced BY 25%, or a negative boost -- which is a
    /// different claim from the one being made, and the pinned half states the lost value one word
    /// across the divider anyway. A changed value needs no marker at all; the new number IS the
    /// statement.</para>
    /// </remarks>
    private string DeltaLabel(string prefix, in DisplayControls pinned, List<string> scratch)
    {
        scratch.Clear();

        foreach (var slot in SlotOrder)
        {
            var mine = Describe(slot);
            var theirs = pinned.Describe(slot);
            if (string.Equals(mine, theirs, StringComparison.Ordinal))
            {
                continue;
            }

            scratch.Add((mine, theirs) switch
            {
                // A slot switched off from a default that is ON reads as itself ("No NeutBg"), never as an addition.
                ({ } added, null) => added.StartsWith("No ", StringComparison.Ordinal) ? added : "+" + added,
                (null, _) => DefaultName(slot),
                ({ } changed, _) => changed,
            });
        }

        return Join(prefix, scratch);
    }

    private bool Same(in DisplayControls other, Slot slot)
        => string.Equals(Describe(slot), other.Describe(slot), StringComparison.Ordinal);

    private static string Join(string prefix, List<string> parts)
    {
        if (parts.Count == 0)
        {
            return prefix;
        }

        if (parts.Count <= MaxNamedControls)
        {
            return $"{prefix}: {string.Join(", ", parts)}";
        }

        var named = string.Join(", ", parts.GetRange(0, MaxNamedControls));
        return $"{prefix}: {named} +{parts.Count - MaxNamedControls}";
    }

    /// <summary>
    /// The two half labels: what the pin holds, and what the live controls changed since.
    /// </summary>
    /// <remarks>
    /// "Live (same)" rather than an empty delta when the two agree. Two identical halves with a line
    /// between them is the one state that reads as the feature being broken, so it has to be said
    /// outright.
    /// </remarks>
    public static (string Left, string Right) Labels(
        in DisplayControls pinned, in DisplayControls live, List<string> scratch)
    {
        var left = pinned.SelfLabel("Pinned", live, scratch);
        var right = pinned.Equals(live) ? "Live (same)" : live.DeltaLabel("Live", pinned, scratch);
        return (left, right);
    }
}

/// <summary>
/// User-facing names for the display-control enums, worded like the toolbar buttons the labels sit
/// beside. Extension members so a call site reads as the value naming itself.
/// </summary>
internal static class DisplayControlNames
{
    extension(StretchMode mode)
    {
        /// <summary>
        /// The name a split label shows. <see cref="StretchMode.None"/> reads "Linear": "None" names
        /// the implementation (no transfer function applied), while what the reader is looking at is
        /// the linear rendition -- "Live: +None" reads as "nothing differs", the opposite of what the
        /// label exists to say.
        /// </summary>
        public string DisplayName => mode == StretchMode.None ? "Linear" : mode.ToString();
    }

    extension(BackgroundNeutralizationMethod method)
    {
        /// <summary>The one-word form the NeutBg button uses.</summary>
        public string ShortName => method switch
        {
            BackgroundNeutralizationMethod.GreenPivot => "Green",
            BackgroundNeutralizationMethod.MinPivot => "Min",
            _ => "Mean",
        };
    }
}
