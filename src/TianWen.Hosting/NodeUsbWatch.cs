using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SharpAstro.Usb;
using TianWen.Hosting.Dto;
using TianWen.Hosting.WebSocket;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Usb;
using TianWen.Lib.Sequencing;

namespace TianWen.Hosting;

/// <summary>
/// Watches this computer's USB for as long as the node runs (#1745). Every arrival and removal is a line in the log and a
/// <c>USB-CHANGED</c> event. What happened in one go is one line, a hub that reset and not the six devices on it, and where it hit a device
/// the node uses it is one note in the feed. <see cref="UsbHistory"/> holds it all, and a run reads it there beside a device's fault.
/// </summary>
/// <remarks>
/// The loop is the only writer of the history. A change on the bus, the timer that ends an incident and a device that connected all come to
/// it through one inbox.
/// </remarks>
internal sealed class NodeUsbWatch(IUsbBus bus, UsbHistory history, IDeviceHub hub, IHostedSession hosted, EventHub events, IExternal external,
    ITimeProvider timeProvider, ILogger<NodeUsbWatch> logger) : BackgroundService
{
    /// <summary>How long the watch waits after it broke before it begins again.</summary>
    private static readonly TimeSpan BeginAgainAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long after a note that a device dropped off and came back the next ones are only counted, as a desktop alert's repeats are: a
    /// hub with a bad cable resets every few seconds. That one is gone, or back after that, is said every time.
    /// </summary>
    internal static readonly TimeSpan RepeatsHeldBack = TimeSpan.FromMinutes(5);

    // By device: when the last note said it dropped off and came back, and how often it did since without one. The loop's alone.
    private readonly Dictionary<string, (DateTimeOffset SaidAt, int HeldBack)> _drops = new(DeviceUriExtensions.DeviceKeyComparer);
    private bool _isFirstLook = true;
    private bool _hasSaidItBroke;

    /// <summary>Whether this system tells what comes and goes on its USB.</summary>
    public bool IsWatching => bus.IsSupported;

    /// <summary>The arrivals and removals of late, the newest last, as the wire carries them.</summary>
    public UsbChangeDto[] Changes => [.. history.Events.Select(ToDto)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!bus.IsSupported)
        {
            logger.LogInformation("USB is not watched: this system does not tell what comes and goes on it. A device that drops off shows by its own errors only.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await WatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Whatever it was: an exception that leaves a hosted service takes the node down, and the night with it.
                logger.Log(_hasSaidItBroke ? LogLevel.Debug : LogLevel.Warning, ex, "The watch on USB broke and begins again in {Wait}.", BeginAgainAfter);
                _hasSaidItBroke = true;
            }

            try
            {
                await timeProvider.SleepAsync(BeginAgainAfter, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>One watch, until the bus reports no more. A null in the inbox asks for a look and brings no change.</summary>
    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        var inbox = Channel.CreateUnbounded<UsbBusChange?>(new UnboundedChannelOptions { SingleReader = true });
        _isFirstLook = true;

        // A device that has just connected has its port, whatever its driver took to start.
        void OnDeviceStateChanged(object? sender, DeviceConnectedEventArgs e)
        {
            if (e.Connected)
            {
                inbox.Writer.TryWrite(null);
            }
        }

        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var due = timeProvider.CreateTimer(static state => (state as ChannelWriter<UsbBusChange?>)?.TryWrite(null), inbox.Writer,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        hub.DeviceStateChanged += OnDeviceStateChanged;
        var reading = ReadBusAsync(inbox.Writer, ending.Token);
        try
        {
            await foreach (var change in inbox.Reader.ReadAllAsync(cancellationToken))
            {
                if (change is null)
                {
                    Look();
                }
                else
                {
                    Take(change);
                }

                if (history.NextDue is { } next)
                {
                    var wait = next - timeProvider.GetUtcNow();
                    due.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
                }
            }
        }
        finally
        {
            hub.DeviceStateChanged -= OnDeviceStateChanged;
            await ending.CancelAsync();
            await reading;
        }
    }

    /// <summary>Hands what the bus reports to the loop, and its end, with what ended it. Never throws.</summary>
    private async Task ReadBusAsync(ChannelWriter<UsbBusChange?> inbox, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var change in bus.WatchAsync(cancellationToken))
            {
                inbox.TryWrite(change);
            }
            inbox.TryComplete();
        }
        catch (Exception ex)
        {
            inbox.TryComplete(ex);
        }
    }

    /// <summary>One change: kept, written down and sent.</summary>
    internal void Take(UsbBusChange change)
    {
        if (_isFirstLook)
        {
            _isFirstLook = false;
            _hasSaidItBroke = false;
            var hubs = change.Attached.Count(static device => device.IsHub);
            logger.LogInformation("Watching USB: {Devices} device(s) on {Hubs} hub(s) attached.", change.Attached.Count - hubs, hubs);
            history.TakePorts(external.ListSerialPorts());
        }

        if (history.Take(change, InUse) is not { } kept)
        {
            return;
        }

        var device = kept.Device;
        logger.LogDebug("USB {Change} at {At:O}: {Device}, {Ids}, {InstanceId}, {Place}{SerialPort}", kept.HasArrived ? "arrival" : "removal", kept.At,
            device.DisplayName, Ids(device), device.InstanceId, PlaceOf(kept), kept.SerialPort is { } port ? $", {port}" : "");
        events.Broadcast(BroadcastEvents.UsbChanged(ToDto(kept)));
    }

    /// <summary>One look at what is over by now, with the serial ports as they are: a device that arrived is named by its own.</summary>
    internal void Look()
    {
        history.TakePorts(external.ListSerialPorts());
        foreach (var report in history.Settle(InUse()))
        {
            logger.Log(report.Note is { Severity: NotificationSeverity.Warning } ? LogLevel.Warning : LogLevel.Information, "At {At:O}: {What}", report.At, report.Line);
            if (report.Note is { } note && Worded(note, report.Devices) is { } message)
            {
                var dto = new NotificationDto { Severity = note.Severity.ToString(), Kind = note.Kind.ToString(), Message = message, TimestampUtc = timeProvider.GetUtcNow() };
                hosted.AddNotification(dto);
                events.Broadcast(BroadcastEvents.Notification(dto));
            }
        }
    }

    /// <summary>The note's words, or null for one of a kind with one just given (<see cref="RepeatsHeldBack"/>).</summary>
    private string? Worded(SessionNote note, IReadOnlyCollection<string> devices)
    {
        if (note.Kind is not NoteKind.UsbDeviceDropped)
        {
            return note.Message;
        }

        var now = timeProvider.GetUtcNow();
        if (devices.All(device => _drops.TryGetValue(device, out var said) && now - said.SaidAt < RepeatsHeldBack))
        {
            foreach (var device in devices)
            {
                _drops[device] = _drops[device] with { HeldBack = _drops[device].HeldBack + 1 };
            }
            return null;
        }

        var heldBack = devices.Max(device => _drops.GetValueOrDefault(device).HeldBack);
        foreach (var device in devices)
        {
            _drops[device] = (now, 0);
        }
        return heldBack == 0 ? note.Message : $"{note.Message} ({heldBack} similar held back)";
    }

    /// <summary>What the node is using: what it has connected, and what a run holds, connected or not.</summary>
    private IReadOnlyList<DeviceBase> InUse()
    {
        var devices = new List<DeviceBase>();
        foreach (var uri in hub.ConnectedDevices.Select(static connected => connected.DeviceUri).Concat(hub.Leases.Select(static lease => lease.DeviceUri))
            .DistinctBy(static uri => uri.DeviceKey, DeviceUriExtensions.DeviceKeyComparer))
        {
            if (hub.TryGetDeviceFromUri(uri, out var device))
            {
                devices.Add(device);
            }
        }
        return devices;
    }

    private static UsbChangeDto ToDto(UsbEvent change) => new UsbChangeDto
    {
        AtUtc = change.At,
        Arrived = change.HasArrived,
        Product = change.Device.Product,
        VendorId = Hex(change.Device.VendorId),
        ProductId = Hex(change.Device.ProductId),
        IsHub = change.Device.IsHub,
        Location = change.Device.LocationPath,
        SerialPort = change.SerialPort,
        Hub = change.Hub is { } hub
            ? new UsbHubDto { Product = hub.Product, VendorId = Hex(hub.VendorId), ProductId = Hex(hub.ProductId), Location = hub.LocationPath }
            : null,
    };

    private static string PlaceOf(UsbEvent change)
        => (change.Hub is { } hub ? $"in port {change.Device.Port} of {hub.DisplayName} ({Ids(hub)})" : "a hub of the computer's own")
            + (change.Device.LocationPath is { } location ? $", at {location}" : "");

    private static string Ids(UsbDevice device) => $"{Hex(device.VendorId) ?? "none"}:{Hex(device.ProductId) ?? "none"}";

    private static string? Hex(ushort? id) => id?.ToString("x4", CultureInfo.InvariantCulture);
}
