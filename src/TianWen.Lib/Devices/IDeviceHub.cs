using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Devices;

/// <summary>
/// Singleton service that owns device driver instances across the application lifetime.
/// Combines URI→DeviceBase factory resolution (previously <c>IDeviceUriRegistry</c>) with
/// connect/disconnect lifecycle management. Sessions borrow connected drivers from the hub
/// instead of creating their own.
/// </summary>
public interface IDeviceHub : IAsyncDisposable
{
    // ── URI → DeviceBase factory (absorbed from IDeviceUriRegistry) ──

    /// <summary>
    /// Resolves a persisted device URI into a <see cref="DeviceBase"/> instance
    /// using registered keyed factories.
    /// </summary>
    bool TryGetDeviceFromUri(Uri uri, [NotNullWhen(true)] out DeviceBase? device);

    // ── Driver lifecycle ──

    /// <summary>
    /// Returns the hub's connected driver for <paramref name="device"/>, connecting one first when there is none.
    /// <para>
    /// A driver the hub holds that went DOWN (a serial glitch mid-night, a run's <c>Finalise</c> disconnecting it), or whose
    /// connection is gone (<see cref="IDeviceDriver.ConnectionLost"/>, but not under a run, which opens it itself), is
    /// RECONNECTED, the same instance, while the device's URI is unchanged: a run still holds that instance, and a new
    /// one would be a second driver on the device (#806). Only a changed URI under the same key builds a new driver,
    /// releasing the old one, and never while a run leases the device: the run keeps its instance. That case exists only
    /// for a family whose key survives a re-plug (a camera's serial, Alpaca's unique id, an LX200/OnStep mount's
    /// UUID); a port-qualified id (Skywatcher, SkyGuider Pro, a mount without a UUID) is a new key on a new port.
    /// </para>
    /// <para>
    /// One connect, adoption or disconnect of a device runs at a time, so two at once leave one driver and hand both
    /// callers that one.
    /// </para>
    /// </summary>
    ValueTask<IDeviceDriver> ConnectAsync(DeviceBase device, CancellationToken cancellationToken = default);

    /// <summary>
    /// Connects <paramref name="driver"/>, an instance its caller built for <paramref name="device"/>, and keeps
    /// it as the hub's driver for the device; returns it. When the hub already holds a CONNECTED driver for the
    /// device it returns that one instead and leaves <paramref name="driver"/> alone, still the caller's.
    /// <para>
    /// How a run's drivers come to live in the hub (P0b item 11 of docs/plans/hardware-in-the-server.md,
    /// #752). A session builds its setup before anything connects, so its wrappers hold drivers of their own;
    /// handing the hub THOSE instances, rather than having it build second ones, leaves one driver per device
    /// for the device plane, the limit watcher and <c>/devices</c> alike, with anything its caller configured
    /// on it intact. A failed connect leaves the driver the caller's, undisposed.
    /// </para>
    /// </summary>
    ValueTask<IDeviceDriver> AdoptAsync(DeviceBase device, IDeviceDriver driver, CancellationToken cancellationToken = default);

    /// <summary>
    /// Disconnects and disposes the driver for the given device URI,
    /// removing it from the hub.
    /// <para>
    /// <b>Refuses a device a run currently owns</b> (see <see cref="TryAcquireLease"/>) by throwing
    /// <see cref="DeviceLeasedException"/>, unless <paramref name="force"/> is set. Callers with a user
    /// to talk to should ask <see cref="DeviceOwnershipGate.Evaluate"/> first and show the verdict --
    /// the exception is the backstop for a caller that did not. <paramref name="force"/> exists for
    /// process shutdown, where the drivers must come down regardless of who thought they owned them.
    /// </para>
    /// </summary>
    ValueTask DisconnectAsync(Uri deviceUri, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tries to retrieve a connected driver of type <typeparamref name="T"/>
    /// for the given device URI.
    /// </summary>
    bool TryGetConnectedDriver<T>(Uri deviceUri, [NotNullWhen(true)] out T? driver) where T : class, IDeviceDriver;

    /// <summary>
    /// Returns a snapshot of all currently connected devices and their drivers. A device whose driver went
    /// down outside the hub is not in it, although the hub keeps the entry until something connects that
    /// device again: every run ends that way, since <c>Finalise</c> disconnects the mount and the guider
    /// through the drivers the hub holds.
    /// </summary>
    IReadOnlyList<(Uri DeviceUri, IDeviceDriver Driver)> ConnectedDevices { get; }

    /// <summary>
    /// Whether a device with the given URI is currently connected in the hub.
    /// </summary>
    bool IsConnected(Uri deviceUri);

    /// <summary>
    /// Whether a connected camera at the given URI has its cooler actively running
    /// (cooler on and CCD temperature significantly below ambient).
    /// </summary>
    ValueTask<bool> IsCoolingAsync(Uri deviceUri, CancellationToken cancellationToken = default);

    // ── Ownership ──

    /// <summary>
    /// Claims <paramref name="deviceUri"/> for <paramref name="ownerLabel"/> until the returned handle is
    /// disposed. Returns false when another owner already holds it.
    /// <para>
    /// This is what makes "sessions borrow connected drivers from the hub" an enforced fact rather than a
    /// convention: while the claim stands, <see cref="DisconnectAsync"/> refuses and
    /// <see cref="DeviceOwnershipGate"/> tells every other surface to keep its hands off. Reads are
    /// unaffected -- a lease never blocks telemetry.
    /// </para>
    /// <para>
    /// Prefer <see cref="DeviceLeaseSet.Acquire"/> when claiming a whole rig: it is all-or-nothing, so a
    /// run that loses one device does not end up half-owning the others.
    /// </para>
    /// </summary>
    bool TryAcquireLease(Uri deviceUri, string ownerLabel, [NotNullWhen(true)] out IDisposable? lease);

    /// <summary>Who currently owns <paramref name="deviceUri"/>, if anyone.</summary>
    bool TryGetLease(Uri deviceUri, out DeviceLease lease);

    /// <summary>A snapshot of every live claim.</summary>
    IReadOnlyList<DeviceLease> Leases { get; }

    // ── Cooler intent ──

    /// <summary>
    /// Records what the cooler of the camera at <paramref name="cameraUri"/> is being asked to do: the target of a
    /// cool-down, a warm-up in progress, or off (<see cref="CoolerIntent"/>). What a node re-establishes after it
    /// crashed, which the camera's own state cannot tell it mid-ramp (the crash journal, P1 of
    /// docs/plans/hardware-in-the-server.md, #917). Whatever commands a cooler records it: a session's ramp, the
    /// hub's warm-up, a device plane's command. Forgotten when the camera disconnects through the hub.
    /// </summary>
    void SetCoolerIntent(Uri cameraUri, CoolerIntent intent);

    /// <summary>What the cooler of the camera at <paramref name="cameraUri"/> was last asked to do, if anything asked.</summary>
    bool TryGetCoolerIntent(Uri cameraUri, out CoolerIntent intent);

    /// <summary>
    /// Records the sensor temperature a cool-down of the camera at <paramref name="cameraUri"/> started from, taken with
    /// its cooler off, and whether it had settled (<see cref="SensorAmbientReading"/>). Kept beside the cooler intent
    /// but apart from it, so recording it never disturbs the intent's own change detection. A newer cool-down from a
    /// cooler that is off replaces it; a cool-down from a cooler already on records nothing, so the reading of the
    /// cool-down before stays. Forgotten when the camera disconnects through the hub. Raises
    /// <see cref="CoolerIntentChanged"/> when it changes, so the crash journal carries it.
    /// </summary>
    void SetPreCoolReading(Uri cameraUri, SensorAmbientReading reading);

    /// <summary>The sensor reading the camera at <paramref name="cameraUri"/> last cooled down from, if one was taken.</summary>
    bool TryGetPreCoolReading(Uri cameraUri, out SensorAmbientReading reading);

    /// <summary>Fired when a camera's recorded <see cref="CoolerIntent"/> or pre-cool reading changes.</summary>
    event EventHandler? CoolerIntentChanged;

    /// <summary>
    /// Fired when a device is connected or disconnected via the hub.
    /// </summary>
    event EventHandler<DeviceConnectedEventArgs>? DeviceStateChanged;
}
