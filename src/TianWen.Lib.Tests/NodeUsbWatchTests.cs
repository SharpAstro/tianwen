using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SharpAstro.Usb;
using Shouldly;
using TianWen.Hosting;
using TianWen.Hosting.Dto;
using TianWen.Hosting.WebSocket;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Discovery;
using TianWen.Lib.Devices.Usb;
using TianWen.Lib.Devices.ZWO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The node's watch over its computer's USB (#1745, <see cref="NodeUsbWatch"/>): each change in the log and on the wire, what happened as one line
/// and one note, and a watch that nothing on the bus can end. The first tests hand it a change or a look at a time; the last ones run its loop,
/// on a scripted bus and a fake clock.
/// </summary>
public class NodeUsbWatchTests
{
    private static readonly UsbDevice Hub = FakeUsbTree.Hub(2);
    private static readonly UsbDevice CameraUsb = FakeUsbTree.In(Hub, 1, 0x03C3, 0x294A, "ASI294MC Pro");
    private static readonly UsbDevice WheelUsb = FakeUsbTree.In(Hub, 2, 0x03C3, 0x1F01, "ZWO EFW");
    private static readonly UsbDevice PhoneUsb = FakeUsbTree.In(FakeUsbTree.Root, 3, 0x05AC, 0x12A8, null, serialNumber: "00008120-000A1D") with { SystemName = "Somebody's Phone" };

    private static readonly DeviceBase Camera = new ZWODevice(DeviceType.Camera, "1a2b3c4d", "ZWO ASI294MC Pro");
    private static readonly DeviceBase Wheel = new ZWODevice(DeviceType.FilterWheel, "5e6f7a8b", "ZWO EFW");

    /// <summary>A node with its camera and its filter wheel connected, both on one hub.</summary>
    private sealed class Rig
    {
        public readonly FakeTimeProviderWrapper Clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 12, 24, 21, 0, 0, TimeSpan.Zero));
        public readonly FakeUsbTree Usb;
        public readonly ScriptedUsbBus Bus;
        public readonly IDeviceHub Devices = Substitute.For<IDeviceHub>();
        public readonly IExternal Computer = Substitute.For<IExternal>();
        public readonly RecordingLogger Log = new RecordingLogger();
        public readonly EventHub Events;
        public readonly UsbHistory History;
        public readonly NodeUsbWatch Watch;

        /// <summary>The computer's serial ports.</summary>
        public ListedSerialPort[] Ports = [];

        /// <summary>The notes the node has been given, in order.</summary>
        public readonly Channel<NotificationDto> Notes = Channel.CreateUnbounded<NotificationDto>();

        /// <summary>Ends an item for each time the computer's serial ports were read.</summary>
        public readonly Channel<int> PortReads = Channel.CreateUnbounded<int>();

        public Rig(ScriptedUsbBus? bus = null)
        {
            Usb = new FakeUsbTree(Clock);
            Bus = bus ?? new ScriptedUsbBus();
            History = new UsbHistory(Clock);
            Events = new EventHub(queueCapacity: 64, sendTimeout: TimeSpan.FromMinutes(5), Clock);
            Connected(Camera, Wheel);
            Leased();
            Devices.TryGetDeviceFromUri(Arg.Any<Uri>(), out Arg.Any<DeviceBase?>()).Returns(static call =>
            {
                call[1] = call.ArgAt<Uri>(0) == Camera.DeviceUri ? Camera : Wheel;
                return true;
            });
            Computer.ListSerialPorts().Returns(_ =>
            {
                // Read before it is told: the test may give the computer other ports as soon as it hears of this.
                var ports = Ports;
                PortReads.Writer.TryWrite(1);
                return ports;
            });
            var node = Substitute.For<IHostedSession>();
            node.When(static n => n.AddNotification(Arg.Any<NotificationDto>())).Do(call => Notes.Writer.TryWrite(call.ArgAt<NotificationDto>(0)));
            var logging = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(Log));
            Watch = new NodeUsbWatch(Bus, History, Devices, node, Events, Computer, Clock, logging.CreateLogger<NodeUsbWatch>());
        }

        public void Connected(params DeviceBase[] devices)
            => Devices.ConnectedDevices.Returns([.. devices.Select(static device => (device.DeviceUri, Substitute.For<IDeviceDriver>()))]);

        public void Leased(params DeviceBase[] devices)
            => Devices.Leases.Returns([.. devices.Select(static device => new DeviceLease(device.DeviceUri, "the imaging session"))]);

        public UsbBusChange[] AtFirst() => Usb.Present(FakeUsbTree.Root, Hub, CameraUsb, WheelUsb);

        public void Take(params UsbBusChange[] changes)
        {
            foreach (var change in changes)
            {
                Watch.Take(change);
            }
        }

        /// <summary>Waits until whatever is open is over, and looks, as the timer has the loop do.</summary>
        public void LookWhenDue()
        {
            var due = History.NextDue.ShouldNotBeNull("something is open") - Clock.GetUtcNow();
            Clock.Advance(due > TimeSpan.Zero ? due : TimeSpan.Zero);
            Watch.Look();
        }

        public void ResetTheHub()
        {
            Take(Usb.Leave(CameraUsb, WheelUsb, Hub));
            Clock.Advance(TimeSpan.FromSeconds(2));
            Take(Usb.Arrive(Hub, CameraUsb, WheelUsb));
            LookWhenDue();
        }

        public NotificationDto[] NotesSoFar()
        {
            var notes = new List<NotificationDto>();
            while (Notes.Reader.TryRead(out var note))
            {
                notes.Add(note);
            }
            return [.. notes];
        }
    }

    [Fact]
    public void A_hub_that_resets_is_one_line_and_one_note()
    {
        var rig = new Rig();
        rig.Take(rig.AtFirst());

        rig.ResetTheHub();

        var note = rig.NotesSoFar().ShouldHaveSingleItem();
        note.Message.ShouldBe("A USB hub reset: ZWO ASI294MC Pro and ZWO EFW were gone for 2 s.");
        note.Severity.ShouldBe("Warning");
        note.Kind.ShouldBe("UsbDeviceDropped");
        note.TimestampUtc.ShouldBe(rig.Clock.GetUtcNow());
        rig.Log.At(LogLevel.Information).ShouldBe(["Watching USB: 2 device(s) on 2 hub(s) attached."]);
        rig.Log.At(LogLevel.Warning).ShouldHaveSingleItem()
            .ShouldBe($"At 2026-12-24T21:00:00.0000000+00:00: A USB hub reset: ASI294MC Pro and ZWO EFW were gone for 2 s. The hub: USB2.0 Hub, 05e3:0608, at {Hub.LocationPath}. In use here: ZWO ASI294MC Pro and ZWO EFW.");
        rig.Log.At(LogLevel.Debug).Length.ShouldBe(6, "one for each change, for whoever reads the detail");
    }

    [Fact]
    public void A_changes_own_line_holds_what_tells_it_from_the_next()
    {
        var rig = new Rig();
        rig.Take(rig.AtFirst());

        rig.Take(rig.Usb.Leave(late: TimeSpan.FromSeconds(1), CameraUsb));

        rig.Log.At(LogLevel.Debug).ShouldHaveSingleItem().ShouldBe(
            $"USB removal at 2026-12-24T20:59:59.0000000+00:00: ASI294MC Pro, 03c3:294a, {CameraUsb.InstanceId}, in port 1 of USB2.0 Hub (05e3:0608), at {CameraUsb.LocationPath}");
    }

    [Fact]
    public void What_nobody_uses_is_a_line_without_a_note()
    {
        var rig = new Rig();
        rig.Connected();
        rig.Take(rig.AtFirst());

        rig.ResetTheHub();

        rig.NotesSoFar().ShouldBeEmpty();
        rig.Log.At(LogLevel.Warning).ShouldBeEmpty();
        rig.Log.At(LogLevel.Information).Length.ShouldBe(2);
    }

    /// <summary>A run holds its devices while it reconnects them, which is just when USB has lost them.</summary>
    [Fact]
    public void A_device_a_run_holds_is_in_use_connected_or_not()
    {
        var rig = new Rig();
        rig.Connected(Wheel);
        rig.Leased(Camera, Wheel);
        rig.Take(rig.AtFirst());

        rig.ResetTheHub();

        rig.NotesSoFar().ShouldHaveSingleItem().Message.ShouldBe("A USB hub reset: ZWO EFW and ZWO ASI294MC Pro were gone for 2 s.");
    }

    /// <summary>A hub with a bad cable resets every few seconds. The log has each of them; the feed has the first, and then how many there were.</summary>
    [Fact]
    public void A_hub_that_resets_all_evening_is_said_every_five_minutes()
    {
        var rig = new Rig();
        rig.Take(rig.AtFirst());

        for (var reset = 0; reset < 11; reset++)
        {
            rig.ResetTheHub();
            rig.Clock.Advance(TimeSpan.FromSeconds(26));
        }

        rig.NotesSoFar().Select(static note => note.Message).ShouldBe(
        [
            "A USB hub reset: ZWO ASI294MC Pro and ZWO EFW were gone for 2 s.",
            "A USB hub reset: ZWO ASI294MC Pro and ZWO EFW were gone for 2 s. (9 similar held back)",
        ]);
        rig.Log.At(LogLevel.Warning).Length.ShouldBe(11);
    }

    /// <summary>Only a drop that mended itself is one of many. That a device is gone, or back after that, a person has to know now.</summary>
    [Fact]
    public void One_that_is_gone_is_said_however_often_it_dropped_before()
    {
        var rig = new Rig();
        rig.Take(rig.AtFirst());
        rig.ResetTheHub();

        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.LookWhenDue();
        rig.Take(rig.Usb.Arrive(CameraUsb));
        rig.LookWhenDue();

        rig.NotesSoFar().Select(static note => (note.Kind, note.Severity)).ShouldBe(
            [("UsbDeviceDropped", "Warning"), ("UsbDeviceGone", "Warning"), ("UsbDeviceBack", "Info")]);
    }

    [Fact]
    public void Another_devices_drop_is_not_held_back_with_the_first_ones()
    {
        var rig = new Rig();
        rig.Take(rig.AtFirst());

        foreach (var device in new[] { CameraUsb, WheelUsb, CameraUsb })
        {
            rig.Take(rig.Usb.Leave(device));
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
            rig.Take(rig.Usb.Arrive(device));
            rig.LookWhenDue();
        }

        rig.NotesSoFar().Select(static note => note.Message).ShouldBe(
            ["ZWO ASI294MC Pro dropped off USB and came back after 1 s.", "ZWO EFW dropped off USB and came back after 1 s."]);
    }

    [Fact(Timeout = 30_000)]
    public async Task Each_change_is_sent_as_it_happens()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = new Rig();
        var sent = Channel.CreateUnbounded<string>();
        var socket = Substitute.For<WebSocket>();
        socket.State.Returns(WebSocketState.Open);
        socket.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<WebSocketMessageType>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            sent.Writer.TryWrite(Encoding.UTF8.GetString(call.ArgAt<ReadOnlyMemory<byte>>(0).Span));
            return ValueTask.CompletedTask;
        });
        rig.Events.AddClient(socket);
        rig.Take(rig.AtFirst());

        rig.Take(rig.Usb.Leave(CameraUsb));

        (await ReadAsync()).ShouldBe(new UsbChangeDto
        {
            AtUtc = rig.Clock.GetUtcNow(), Arrived = false, Product = "ASI294MC Pro", VendorId = "03c3", ProductId = "294a", Location = CameraUsb.LocationPath,
            Hub = new UsbHubDto { Product = "USB2.0 Hub", VendorId = "05e3", ProductId = "0608", Location = Hub.LocationPath },
        });
        rig.Watch.Changes.ShouldHaveSingleItem("what was attached at the start is no change");

        async Task<UsbChangeDto> ReadAsync()
        {
            var envelope = JsonSerializer.Deserialize(await sent.Reader.ReadAsync(ct), HostingJsonContext.Default.ResponseEnvelopeWebSocketEventDto).ShouldNotBeNull();
            UsbChangeDto.TryFromEvent(envelope.Response.ShouldNotBeNull(), out var change).ShouldBeTrue();
            return change.ShouldNotBeNull();
        }
    }

    /// <summary>
    /// A phone on charge is a USB device too: its serial number, and the name Windows shows for it, which can be its owner's, stay on this
    /// computer.
    /// </summary>
    [Fact]
    public void Nothing_that_names_a_person_goes_out()
    {
        var rig = new Rig();

        rig.Take(rig.Usb.Arrive(PhoneUsb));

        var json = JsonSerializer.Serialize(rig.Watch.Changes, HostingJsonContext.Default.UsbChangeDtoArray);
        json.ShouldContain("12a8", customMessage: "premise: it is the phone");
        json.ShouldNotContain("Somebody");
        json.ShouldNotContain("00008120");
        json.ShouldNotContain(@"USB\\VID");
    }

    [Fact(Timeout = 30_000)]
    public async Task The_loop_says_it_by_itself_once_it_is_over()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = new Rig();
        await rig.Watch.StartAsync(ct);

        rig.Bus.Report(0, rig.AtFirst());
        rig.Bus.Report(0, rig.Usb.Leave(CameraUsb));
        await rig.Clock.WaitForTimerDueWithinAsync(UsbHistory.Quiet, UsbHistory.WaitForReturn, ct, "the end of the time it has to come back");
        rig.Clock.Advance(UsbHistory.WaitForReturn);

        (await rig.Notes.Reader.ReadAsync(ct)).Message.ShouldBe("ZWO ASI294MC Pro dropped off USB and is not back. Check its power and its cable.");
        await rig.Watch.StopAsync(ct);
        rig.Bus.Ended(0).IsCompleted.ShouldBeTrue("nobody reads the bus once the node has stopped");
    }

    /// <summary>A computer that has just woken can refuse to list its devices. The watch says so once and is back a minute later.</summary>
    [Fact(Timeout = 30_000)]
    public async Task A_watch_that_breaks_begins_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = new Rig();
        await rig.Watch.StartAsync(ct);
        rig.Bus.Report(0, rig.AtFirst());
        rig.Bus.Report(0, rig.Usb.Leave(CameraUsb));
        rig.Bus.Break(0, new UsbException("The system refused to list its USB devices."));

        // The clock steps over the minute by itself. The camera was plugged in again meanwhile, and the second watch finds it attached.
        await rig.Bus.Began(1).WaitAsync(ct);
        rig.Bus.Report(1, rig.Usb.Present(CameraUsb));
        await rig.Clock.WaitForTimerDueWithinAsync(TimeSpan.Zero, UsbHistory.Quiet, ct, "the end of what the second watch found");
        rig.Clock.Advance(UsbHistory.Quiet);

        (await rig.Notes.Reader.ReadAsync(ct)).Message.ShouldBe("ZWO ASI294MC Pro dropped off USB and came back after 60 s.");
        rig.Log.At(LogLevel.Warning)[0].ShouldBe("The watch on USB broke and begins again in 00:01:00.");
        await rig.Watch.StopAsync(ct);
    }

    /// <summary>A focuser that has just connected has its port, whatever its driver took to start, so that is when the ports are read again.</summary>
    [Fact(Timeout = 30_000)]
    public async Task A_device_that_connects_has_the_ports_read_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = new Rig();
        await rig.Watch.StartAsync(ct);
        rig.Bus.Report(0, rig.AtFirst());
        await rig.PortReads.Reader.ReadAsync(ct);

        rig.Devices.DeviceStateChanged += Raise.EventWith(new DeviceConnectedEventArgs(connected: false));
        rig.Devices.DeviceStateChanged += Raise.EventWith(new DeviceConnectedEventArgs(connected: true));

        await rig.PortReads.Reader.ReadAsync(ct);
        await rig.Watch.StopAsync(ct);
        rig.PortReads.Reader.TryRead(out _).ShouldBeFalse("a disconnect brings no port");
    }

    /// <summary>
    /// The adapter in the focuser's cable was replaced, and Windows takes a minute to install the new one. The watch reads the ports again by itself, with
    /// nothing else happening on the bus, until it has found the port.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task An_adapter_that_is_slow_to_have_its_port_is_found_all_the_same()
    {
        var ct = TestContext.Current.CancellationToken;
        var broken = FakeUsbTree.In(Hub, 3, 0x1A86, 0x7523, "USB Serial");
        var other = FakeUsbTree.In(Hub, 3, 0x0403, 0x6001, "FT232R USB UART", serialNumber: "A10MOSEF");
        var rig = new Rig { Ports = [FakeUsbTree.PortOf(broken, "COM5")] };
        await rig.Watch.StartAsync(ct);
        rig.Bus.Report(0, rig.Usb.Present(FakeUsbTree.Root, Hub, broken));
        await rig.PortReads.Reader.ReadAsync(ct);
        rig.Ports = [];
        rig.Bus.Report(0, rig.Usb.Leave(broken));
        await rig.Clock.WaitForTimerDueWithinAsync(UsbHistory.Quiet, UsbHistory.WaitForReturn, ct, "the end of the time it has to come back");
        // Later, so that the next look being due later says that the loop has taken it in.
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        rig.Bus.Report(0, rig.Usb.Arrive(other));

        await LookAfterAsync(UsbHistory.PortLooks[0]);
        await LookAfterAsync(UsbHistory.PortLooks[1] - UsbHistory.PortLooks[0]);
        rig.Ports = [FakeUsbTree.PortOf(other, "COM7")];
        await LookAfterAsync(UsbHistory.PortLooks[2] - UsbHistory.PortLooks[1]);
        await rig.Watch.StopAsync(ct);

        rig.Watch.Changes[^1].SerialPort.ShouldBe("COM7");
        rig.History.NextDue.ShouldBeNull("there is nothing to come back for");

        async Task LookAfterAsync(TimeSpan wait)
        {
            await rig.Clock.WaitForTimerDueWithinAsync(wait - TimeSpan.FromSeconds(1), wait, ct, "the next look at the ports");
            rig.Clock.Advance(wait);
            await rig.PortReads.Reader.ReadAsync(ct);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task A_system_that_does_not_tell_is_said_once_and_left_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = new Rig(new ScriptedUsbBus { IsSupported = false });

        await rig.Watch.StartAsync(ct);
        await rig.Watch.ExecuteTask.ShouldNotBeNull().WaitAsync(ct);

        rig.Watch.IsWatching.ShouldBeFalse();
        rig.Bus.Began(0).IsCompleted.ShouldBeFalse();
        rig.Log.At(LogLevel.Information).ShouldHaveSingleItem().ShouldStartWith("USB is not watched");
    }
}
