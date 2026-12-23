using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;

namespace TianWen.Hosting.Dto;

/// <summary>
/// What a run keeps the main camera of one telescope at (<see cref="TelescopeCameraSettings"/>). A field left out is not asked for: the
/// setpoint is then the run's, and gain and offset are the ones the profile keeps for the camera, else what the camera stands at.
/// </summary>
public sealed class SessionCameraSettingsDto
{
    /// <summary>Which telescope of the profile, from 0.</summary>
    public required int OtaIndex { get; init; }
    public double? SetpointTemperature { get; init; }
    public SetpointTempKind? SetpointKind { get; init; }
    /// <summary>In the camera's own numbers, or the place of a gain in its list of names (a Canon's ISO).</summary>
    public int? Gain { get; init; }
    public int? Offset { get; init; }

    public TelescopeCameraSettings ToSettings() => new TelescopeCameraSettings(
        OtaIndex,
        SetpointTemperature is { } setpoint ? new SetpointTemp((sbyte)setpoint, SetpointKind ?? SetpointTempKind.Normal) : null,
        Gain,
        Offset);

    public static SessionCameraSettingsDto FromSettings(TelescopeCameraSettings settings) => new SessionCameraSettingsDto
    {
        OtaIndex = settings.TelescopeIndex,
        SetpointTemperature = settings.Setpoint?.TempC,
        SetpointKind = settings.Setpoint?.Kind,
        Gain = settings.Gain,
        Offset = settings.Offset,
    };
}
