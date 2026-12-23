using System;
using System.Collections.Generic;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The Session tab's settings of one telescope's main camera: what the camera is, and what a run is asked to keep it at. Never changed in place,
/// since a discovery or a profile the node pushed lays them all out again while the screen draws them:
/// <see cref="SessionTabState.ChangeCamera"/> puts a new one where the old one was.
/// </summary>
public sealed record class PerOtaCameraSettings
{
    /// <summary>The setpoint a camera has until somebody sets one.</summary>
    public const sbyte DefaultSetpointTempC = -10;

    /// <summary>OTA name from the profile (e.g. "Telescope #0").</summary>
    public required string OtaName { get; init; }

    /// <summary>Focal length in mm.</summary>
    public required int FocalLength { get; init; }

    /// <summary>Aperture in mm (null if not specified).</summary>
    public int? Aperture { get; init; }

    /// <summary>f-ratio computed from focal length / aperture. NaN if aperture unknown.</summary>
    public double FRatio => Aperture is > 0 ? (double)FocalLength / Aperture.Value : double.NaN;

    /// <summary>The camera's address in the profile, which carries the gain and offset the profile keeps for it; null when none is stated.</summary>
    public Uri? Camera { get; init; }

    /// <summary>Whether this camera supports CCD cooling. False for DSLRs.</summary>
    public bool HasCooling { get; init; } = true;

    /// <summary>CCD cooling setpoint in °C for this session.</summary>
    public sbyte SetpointTempC { get; init; } = DefaultSetpointTempC;

    /// <summary>
    /// The gain a run is asked to keep the camera at, or the place of one in <see cref="GainModes"/>. Null until somebody sets one here: the run
    /// then keeps the one the profile states for the camera, else the one the camera stands at. It used to be 120 for everybody, which no run
    /// was ever sent, so a night's frames could be at any other gain than the tab showed.
    /// </summary>
    public int? Gain { get; init; }

    /// <summary>The offset, as <see cref="Gain"/> the gain.</summary>
    public int? Offset { get; init; }

    /// <summary>The names of the camera's gains, for one that takes a name and no number (a Canon's ISO); empty for any other.</summary>
    public IReadOnlyList<string> GainModes { get; init; } = [];

    /// <summary>Whether this camera uses named gain modes instead of numeric values.</summary>
    public bool UsesGainMode => GainModes.Count > 0;
}
