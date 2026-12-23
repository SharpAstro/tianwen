using TianWen.Lib.Devices;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// What a run is asked to keep the main camera of one telescope at. A value is null where nobody asked for one: the setpoint is then the
/// run's own (<see cref="SessionConfiguration.SetpointCCDTemperature"/>), and gain and offset are the ones the profile keeps for the camera,
/// else whatever the camera stands at when the run starts.
/// </summary>
/// <param name="TelescopeIndex">Which telescope, by its place in the rig, from 0.</param>
/// <param name="Setpoint">The sensor's temperature; null for the run's.</param>
/// <param name="Gain">The gain in the camera's own numbers, or the place of one in its list of names (a Canon's ISO); null for no gain asked.</param>
/// <param name="Offset">The offset, as the gain; null for no offset asked.</param>
public readonly record struct TelescopeCameraSettings(int TelescopeIndex, SetpointTemp? Setpoint = null, int? Gain = null, int? Offset = null);
