using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using TianWen.Lib.Devices;

namespace TianWen.UI.Abstractions;

/// <summary>One thing the Session tab sets of a telescope's main camera.</summary>
public enum CameraSettingKind
{
    Setpoint,
    Gain,
    Offset,
}

/// <summary>What the Session tab shows of one of a camera's settings.</summary>
/// <param name="Text">The value, in brackets where nobody set one here.</param>
/// <param name="Hint">What it does to a run, or where the value in brackets comes from.</param>
/// <param name="IsSet">Whether somebody set it; one nobody did is dimmed.</param>
/// <param name="CanChange">Whether the camera has it to set at all.</param>
public readonly record struct ShownCameraSetting(string Text, string Hint, bool IsSet, bool CanChange = true);

/// <summary>
/// How the setpoint, the gain and the offset of a camera are shown, stepped and typed on the Session tab: one rule for the window, for the
/// terminal and for the summary beside its form.
/// </summary>
/// <remarks>
/// <b>A gain or an offset nobody set stays unset</b>, and the tab says in brackets what the run will find: a run changes only what somebody asked
/// for, since another gain needs darks of its own. Stepping below the lowest value takes a setting back, and so does an empty field.
/// </remarks>
public static class CameraSettingsForm
{
    /// <summary>What a value that is neither set, nor in the profile, nor read off the camera is called.</summary>
    public const string CamerasOwn = "Camera's own";

    /// <summary>The settings in the order they are shown; <see cref="Has"/> says which of them a camera has.</summary>
    public static ImmutableArray<CameraSettingKind> Kinds { get; } = [CameraSettingKind.Setpoint, CameraSettingKind.Gain, CameraSettingKind.Offset];

    /// <summary>Whether the tab has a row for it: no setpoint without a cooler, and no offset for a camera whose gains are names, a DSLR.</summary>
    public static bool Has(PerOtaCameraSettings camera, CameraSettingKind kind) => kind switch
    {
        CameraSettingKind.Setpoint => camera.HasCooling,
        CameraSettingKind.Offset => !camera.UsesGainMode,
        _ => true,
    };

    /// <summary>Whether it is a number to type, not a name to step to.</summary>
    public static bool CanType(PerOtaCameraSettings camera, CameraSettingKind kind, CameraReading? now)
        => NamesOf(camera, kind, now).Count is 0;

    /// <summary>
    /// The names a setting's values go by, none where they are numbers: the gains a camera is listed with (a Canon's), else the names it gives once it is
    /// connected, as a DSLR does through its ASCOM driver.
    /// </summary>
    private static IReadOnlyList<string> NamesOf(PerOtaCameraSettings camera, CameraSettingKind kind, CameraReading? now) => kind switch
    {
        CameraSettingKind.Gain when camera.UsesGainMode => camera.GainModes,
        CameraSettingKind.Gain when now is { GainModes: { IsDefaultOrEmpty: false } names } => names,
        CameraSettingKind.Offset when now is { OffsetModes: { IsDefaultOrEmpty: false } names } => names,
        _ => [],
    };

    /// <summary>What was set here; null where nothing was.</summary>
    public static int? ValueOf(PerOtaCameraSettings camera, CameraSettingKind kind) => kind switch
    {
        CameraSettingKind.Setpoint => camera.SetpointTempC,
        CameraSettingKind.Gain => camera.Gain,
        _ => camera.Offset,
    };

    /// <summary>How far a press takes it; with Shift every setting moves by one.</summary>
    public static int StepOf(PerOtaCameraSettings camera, CameraSettingKind kind, CameraReading? now) => RangeOf(camera, kind, now).Step;

    /// <summary>What the row says. <paramref name="now"/> is the camera's present reading, null while it is not connected.</summary>
    public static ShownCameraSetting Show(PerOtaCameraSettings camera, CameraSettingKind kind, CameraReading? now)
    {
        if (kind is CameraSettingKind.Setpoint)
        {
            return new ShownCameraSetting($"{camera.SetpointTempC}\u00b0C", "The run cools the sensor to this. Double-click to type a temperature.", IsSet: true);
        }

        var name = NameOf(kind);
        if (kind is CameraSettingKind.Gain ? now is { UsesGainValue: false, UsesGainMode: false } : now is { OffsetMin: null })
        {
            return new ShownCameraSetting("None", $"This camera has no {name} to set.", IsSet: false, CanChange: false);
        }

        var how = !CanType(camera, kind, now) ? ""
            : StepOf(camera, kind, now) is > 1 and var step ? $" Steps by {step}, with Shift by 1; double-click to type."
            : " Double-click to type.";
        if (ValueOf(camera, kind) is { } set)
        {
            return new ShownCameraSetting(Words(camera, kind, set, now), $"The run takes its frames at this {name}, so they need darks taken at it.{how}", IsSet: true);
        }
        if (ProfileValueOf(camera, kind) is { } stated)
        {
            return new ShownCameraSetting($"({Words(camera, kind, stated, now)})", $"Not set here: the run uses the {name} the profile keeps for this camera.{how}", IsSet: false);
        }
        return PresentValueOf(kind, now) is { } present
            ? new ShownCameraSetting($"({Words(camera, kind, present, now)})", $"Not set: the run keeps the {name} the camera is at now.{how}", IsSet: false)
            : new ShownCameraSetting(CamerasOwn, $"Not set: the run keeps the {name} it finds the camera at.{how}", IsSet: false);
    }

    /// <summary>
    /// One press of − or +. A value nobody set moves off the one in brackets, so the first press is seen to do something; below the lowest value
    /// there is only the camera's own.
    /// </summary>
    public static PerOtaCameraSettings Step(PerOtaCameraSettings camera, CameraSettingKind kind, bool up, bool fine, CameraReading? now)
    {
        var (least, most, coarse) = RangeOf(camera, kind, now);
        var step = up ? (fine ? 1 : coarse) : -(fine ? 1 : coarse);
        if (ValueOf(camera, kind) is { } value)
        {
            return !up && value <= least && kind is not CameraSettingKind.Setpoint
                ? With(camera, kind, null)
                : With(camera, kind, Math.Clamp(value + step, least, most));
        }
        if ((ProfileValueOf(camera, kind) ?? PresentValueOf(kind, now)) is { } shown)
        {
            return !up && shown <= least ? camera : With(camera, kind, Math.Clamp(shown + step, least, most));
        }
        return up ? With(camera, kind, least) : camera;
    }

    /// <summary>Whether a press of − or + would change anything.</summary>
    public static bool CanStep(PerOtaCameraSettings camera, CameraSettingKind kind, bool up, CameraReading? now)
        => Step(camera, kind, up, fine: true, now) != camera;

    /// <summary>
    /// What a typed <paramref name="text"/> makes of it: nothing typed takes the setting back, a number is held in the camera's range where that is
    /// known, and anything else changes nothing.
    /// </summary>
    public static PerOtaCameraSettings Type(PerOtaCameraSettings camera, CameraSettingKind kind, string text, CameraReading? now)
    {
        var typed = text.AsSpan().Trim();
        if (typed.IsEmpty)
        {
            return Reset(camera, kind);
        }
        if (kind is CameraSettingKind.Setpoint)
        {
            typed = typed.TrimEnd("cC\u00b0 ");
        }
        if (!int.TryParse(typed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
        {
            return camera;
        }
        var (least, most, _) = RangeOf(camera, kind, now);
        return With(camera, kind, Math.Clamp(value, least, most));
    }

    /// <summary>Takes a setting back: a gain and an offset to what the run finds, the setpoint to its default.</summary>
    public static PerOtaCameraSettings Reset(PerOtaCameraSettings camera, CameraSettingKind kind) => With(camera, kind, null);

    /// <summary>The settings with <paramref name="value"/> for one of them, as <see cref="ValueOf"/> answers it.</summary>
    public static PerOtaCameraSettings With(PerOtaCameraSettings camera, CameraSettingKind kind, int? value) => kind switch
    {
        CameraSettingKind.Setpoint => camera with { SetpointTempC = (sbyte)(value ?? PerOtaCameraSettings.DefaultSetpointTempC) },
        CameraSettingKind.Gain => camera with { Gain = value },
        _ => camera with { Offset = value },
    };

    private static string NameOf(CameraSettingKind kind) => kind is CameraSettingKind.Gain ? "gain" : "offset";

    private static int? ProfileValueOf(PerOtaCameraSettings camera, CameraSettingKind kind) => kind switch
    {
        CameraSettingKind.Gain => camera.Camera?.ProfileGain,
        CameraSettingKind.Offset => camera.Camera?.ProfileOffset,
        _ => null,
    };

    private static int? PresentValueOf(CameraSettingKind kind, CameraReading? now) => kind switch
    {
        CameraSettingKind.Gain => now?.KnownGain,
        CameraSettingKind.Offset => now?.Offset,
        _ => null,
    };

    /// <summary>
    /// The values it can take and how far a press goes. The camera's own range where it is connected and says one; without one any number is
    /// taken, since a gain can go to 570 or to 10000, and the run refuses in words what the camera does not take.
    /// </summary>
    private static (int Least, int Most, int Step) RangeOf(PerOtaCameraSettings camera, CameraSettingKind kind, CameraReading? now) => kind switch
    {
        CameraSettingKind.Setpoint => (-40, 30, 1),
        _ when NamesOf(camera, kind, now) is { Count: > 0 } names => (0, names.Count - 1, 1),
        CameraSettingKind.Gain when now is { UsesGainValue: true } reading && reading.GainMax > reading.GainMin
            => (reading.GainMin, reading.GainMax, StepOver(reading.GainMax - reading.GainMin)),
        CameraSettingKind.Offset when now is { OffsetMin: { } least, OffsetMax: { } most } && most > least
            => (least, most, StepOver(most - least)),
        _ => (0, short.MaxValue, 10),
    };

    private static int StepOver(int range) => range switch
    {
        <= 20 => 1,
        <= 1000 => 10,
        _ => 100,
    };

    private static string Words(PerOtaCameraSettings camera, CameraSettingKind kind, int value, CameraReading? now)
        => CanType(camera, kind, now) ? value.ToString(CultureInfo.InvariantCulture)
            : NamesOf(camera, kind, now) is var names && value >= 0 && value < names.Count ? names[value]
            : $"Mode {value}";
}
