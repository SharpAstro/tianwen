using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using SharpAstro.Usb;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Ascom;
using TianWen.Lib.Devices.Canon;
using TianWen.Lib.Devices.Discovery;
using TianWen.Lib.Devices.Gemini;
using TianWen.Lib.Devices.QHYCCD;
using TianWen.Lib.Devices.Usb;
using TianWen.Lib.Devices.ZWO;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What comes and goes on USB, folded into what happened (#1745, <see cref="UsbHistory"/>): a hub that resets is one thing to say and not the
/// eight changes it is reported as, a note is given only for a device the node was using, and what a run says beside a device's fault is what
/// happened to that device and nothing it cannot know.
/// </summary>
public class UsbHistoryTests
{
    private static readonly UsbDevice Hub = FakeUsbTree.Hub(2);
    private static readonly UsbDevice CameraUsb = FakeUsbTree.In(Hub, 1, 0x03C3, 0x294A, "ASI294MC Pro");
    private static readonly UsbDevice WheelUsb = FakeUsbTree.In(Hub, 2, 0x03C3, 0x1F01, "ZWO EFW");
    private static readonly UsbDevice FocuserUsb = FakeUsbTree.In(Hub, 3, 0x1A86, 0x7523, "USB Serial");
    private static readonly UsbDevice StickUsb = FakeUsbTree.In(FakeUsbTree.Root, 4, 0x0781, 0x5581, "Ultra", serialNumber: "4C530001");

    private static readonly DeviceBase Camera = new ZWODevice(DeviceType.Camera, "1a2b3c4d", "ZWO ASI294MC Pro");
    private static readonly DeviceBase Wheel = new ZWODevice(DeviceType.FilterWheel, "5e6f7a8b", "ZWO EFW");
    private static readonly DeviceBase Focuser = Gemini("GeminiFocuser_1", "COM5", "Gemini Focuser Pro");

    /// <summary>A serial device as a discovery stores it: by the port it is on.</summary>
    private static DeviceBase Gemini(string id, string port, string name)
        => new GeminiDevice(new Uri($"Focuser://GeminiDevice/{id}?port=serial%3A{port}#{Uri.EscapeDataString(name)}"));

    /// <summary>A node with a camera, a filter wheel and a serial focuser on one hub, watched since before the test began.</summary>
    private sealed class Rig
    {
        public readonly FakeTimeProviderWrapper Clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 12, 24, 21, 0, 0, TimeSpan.Zero));
        public readonly FakeUsbTree Usb;
        public readonly UsbHistory History;
        public IReadOnlyList<DeviceBase> InUse = [Camera, Wheel, Focuser];

        public Rig() : this(Hub, CameraUsb, WheelUsb, FocuserUsb, StickUsb)
        {
        }

        /// <summary>The same with something else plugged in.</summary>
        public Rig(params UsbDevice[] attached)
        {
            Usb = new FakeUsbTree(Clock);
            History = new UsbHistory(Clock);
            Take(Usb.Present([FakeUsbTree.Root, .. attached]));
            History.TakePorts([.. attached.Where(static usb => usb == FocuserUsb).Select(static usb => FakeUsbTree.PortOf(usb, "COM5"))]);
        }

        public UsbEvent?[] Take(params UsbBusChange[] changes) => [.. changes.Select(change => History.Take(change, () => InUse))];

        public void Wait(double seconds) => Clock.Advance(TimeSpan.FromSeconds(seconds));

        /// <summary>Every report until nothing is open any more, each taken when it is due, as the node's watch takes them.</summary>
        public UsbReport[] Reports()
        {
            var reports = new List<UsbReport>();
            for (var look = 0; History.NextDue is { } due && look < 100; look++)
            {
                Clock.Advance(due > Clock.GetUtcNow() ? due - Clock.GetUtcNow() : TimeSpan.Zero);
                History.TakePorts([]); // no port that is not known already
                reports.AddRange(History.Settle(InUse));
            }
            return [.. reports];
        }

        /// <summary>The hub and everything on it go, and come back <paramref name="seconds"/> later, the hub first.</summary>
        public void Reset(double seconds)
        {
            Take(Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, Hub));
            Wait(seconds);
            Take(Usb.Arrive(Hub, CameraUsb, WheelUsb, FocuserUsb));
        }

        public string? Beside(DeviceBase device, double secondsAgo = 120) => History.TroubleOf(device, Clock.GetUtcNow() - TimeSpan.FromSeconds(secondsAgo))?.Said;
    }

    private static readonly string PlaceOfTheHub = $"The hub: USB2.0 Hub, 05e3:0608, at {Hub.LocationPath}.";

    [Fact]
    public void A_hub_that_resets_is_one_line_and_one_note()
    {
        var rig = new Rig();

        rig.Reset(seconds: 2);

        var report = rig.Reports().ShouldHaveSingleItem();
        report.Line.ShouldBe($"A USB hub reset: ASI294MC Pro, ZWO EFW and USB Serial (COM5) were gone for 2 s. {PlaceOfTheHub} In use here: ZWO ASI294MC Pro, ZWO EFW and Gemini Focuser Pro.");
        report.At.ShouldBe(rig.Clock.GetUtcNow() - UsbHistory.Quiet - TimeSpan.FromSeconds(2), "when it began, not when it was said");
        report.Note.ShouldBe(new SessionNote(NotificationSeverity.Warning, "A USB hub reset: ZWO ASI294MC Pro, ZWO EFW and Gemini Focuser Pro were gone for 2 s.", NoteKind.UsbDeviceDropped));
        report.Devices.ShouldBe([Camera.DeviceUri.DeviceKey, Wheel.DeviceUri.DeviceKey, Focuser.DeviceUri.DeviceKey]);
        rig.History.Events.Length.ShouldBe(8, "each of the changes is kept all the same");
    }

    [Fact]
    public void One_that_does_not_come_back_with_its_hub_is_named()
    {
        var rig = new Rig();

        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, Hub));
        rig.Wait(2);
        rig.Take(rig.Usb.Arrive(Hub, CameraUsb, FocuserUsb));

        var report = rig.Reports().ShouldHaveSingleItem();
        report.Note.ShouldBe(new SessionNote(NotificationSeverity.Warning,
            "A USB hub reset: ZWO ASI294MC Pro and Gemini Focuser Pro were gone for 2 s, and ZWO EFW did not come back. Check its power and its cable.", NoteKind.UsbDeviceGone));
    }

    [Fact]
    public void A_hub_that_stays_away_is_what_to_check()
    {
        var rig = new Rig();

        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, Hub));

        var report = rig.Reports().ShouldHaveSingleItem();
        report.Line.ShouldStartWith($"A USB hub left, and ASI294MC Pro, ZWO EFW and USB Serial (COM5) with it. {PlaceOfTheHub}");
        report.Note.ShouldBe(new SessionNote(NotificationSeverity.Warning,
            "A USB hub dropped off, and ZWO ASI294MC Pro, ZWO EFW and Gemini Focuser Pro with it. Check the hub's power and its cable.", NoteKind.UsbDeviceGone));
    }

    /// <summary>Only the hub is back: it has its power again, and what was on it has not.</summary>
    [Fact]
    public void A_hub_that_comes_back_alone_reset()
    {
        var rig = new Rig { InUse = [Camera] };

        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, Hub));
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(Hub));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message
            .ShouldBe("A USB hub reset, and ZWO ASI294MC Pro did not come back. Check its power and its cable.");
    }

    /// <summary>Some hubs switch their ports off and on again without leaving themselves.</summary>
    [Fact]
    public void A_hub_that_stays_while_everything_on_it_goes_reset_its_ports()
    {
        var rig = new Rig();

        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb));
        rig.Wait(3);
        rig.Take(rig.Usb.Arrive(CameraUsb, WheelUsb, FocuserUsb));

        var report = rig.Reports().ShouldHaveSingleItem();
        report.Note.ShouldNotBeNull().Message.ShouldBe("A USB hub reset: ZWO ASI294MC Pro, ZWO EFW and Gemini Focuser Pro were gone for 3 s.");
        report.Line.ShouldContain(PlaceOfTheHub);
    }

    /// <summary>
    /// A USB 3 hub is two hubs to the computer, one for each speed, and what hangs on it is spread over both. It is one reset all the same. The ids
    /// are those of the VIA chip in two power boxes (#1749).
    /// </summary>
    [Fact]
    public void A_USB_3_hub_is_two_hubs_and_one_reset()
    {
        var fast = FakeUsbTree.In(FakeUsbTree.Root, 17, 0x2109, 0x0817, "USB3.0 Hub") with { IsHub = true };
        var slow = FakeUsbTree.In(FakeUsbTree.Root, 1, 0x2109, 0x2817, "USB2.0 Hub") with { IsHub = true };
        var camera = FakeUsbTree.In(fast, 1, 0x03C3, 0x294A, "ASI294MC Pro");
        var wheel = FakeUsbTree.In(slow, 2, 0x03C3, 0x1F01, "ZWO EFW");
        var rig = new Rig(fast, slow, camera, wheel) { InUse = [Camera, Wheel] };

        rig.Take(rig.Usb.Leave(camera, fast));
        rig.Wait(0.4);
        rig.Take(rig.Usb.Leave(wheel, slow));
        rig.Wait(2);
        rig.Take(rig.Usb.Arrive(slow, wheel, fast, camera));

        var report = rig.Reports().ShouldHaveSingleItem();
        report.Note.ShouldNotBeNull().Message.ShouldBe("A USB hub reset: ZWO ASI294MC Pro and ZWO EFW were gone for 2 s.");
        report.Line.ShouldContain($"The hub: USB3.0 Hub, 2109:0817, at {fast.LocationPath}. The hub: USB2.0 Hub, 2109:2817, at {slow.LocationPath}.");
    }

    [Fact]
    public void Two_of_three_on_a_hub_are_not_a_hub_reset()
    {
        var rig = new Rig();

        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb));
        rig.Wait(3);
        rig.Take(rig.Usb.Arrive(CameraUsb, WheelUsb));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("ZWO ASI294MC Pro and ZWO EFW dropped off USB and came back after 3 s.");
    }

    /// <summary>
    /// Everything plugged straight into the computer goes at once: a common supply, or a computer that went to sleep. No hub of anybody's is
    /// to blame, and "the hub's power" would send a person looking for one.
    /// </summary>
    [Fact]
    public void Devices_on_the_computers_own_ports_have_no_hub_to_blame()
    {
        var camera = FakeUsbTree.In(FakeUsbTree.Root, 1, 0x03C3, 0x294A, "ASI294MC Pro");
        var wheel = FakeUsbTree.In(FakeUsbTree.Root, 2, 0x03C3, 0x1F01, "ZWO EFW");
        var rig = new Rig(camera, wheel) { InUse = [Camera, Wheel] };

        rig.Take(rig.Usb.Leave(camera, wheel));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message
            .ShouldBe("ZWO ASI294MC Pro and ZWO EFW dropped off USB and are not back. Check their power and their cables.");
    }

    [Theory]
    [InlineData(4.0, "ZWO ASI294MC Pro dropped off USB and came back after 4 s.", NoteKind.UsbDeviceDropped)]
    [InlineData(0.3, "ZWO ASI294MC Pro dropped off USB and came back after less than 1 s.", NoteKind.UsbDeviceDropped)]
    [InlineData(null, "ZWO ASI294MC Pro dropped off USB and is not back. Check its power and its cable.", NoteKind.UsbDeviceGone)]
    public void A_device_that_drops_off_alone_says_nothing_of_its_hub(double? backAfter, string said, NoteKind kind)
    {
        var rig = new Rig();

        rig.Take(rig.Usb.Leave(CameraUsb));
        if (backAfter is { } seconds)
        {
            rig.Wait(seconds);
            rig.Take(rig.Usb.Arrive(CameraUsb));
        }

        var report = rig.Reports().ShouldHaveSingleItem();
        report.Note.ShouldBe(new SessionNote(NotificationSeverity.Warning, said, kind));
        report.Line.ShouldNotContain("hub");
    }

    /// <summary>Everything on that hub left, which was one camera: that says as little of the hub as it would among others.</summary>
    [Fact]
    public void The_only_device_on_its_hub_says_nothing_of_it_either()
    {
        var rig = new Rig(Hub, CameraUsb) { InUse = [Camera] };

        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(CameraUsb));

        rig.Beside(Camera).ShouldBe("It dropped off USB 1 s earlier and came back.");
        var report = rig.Reports().ShouldHaveSingleItem();
        report.Note.ShouldNotBeNull().Message.ShouldBe("ZWO ASI294MC Pro dropped off USB and came back after 1 s.");
        report.Line.ShouldNotContain("hub");
    }

    /// <summary>What a person plugs in or pulls out is in the log and nowhere else.</summary>
    [Fact]
    public void Nobodys_devices_are_a_line_without_a_note()
    {
        var rig = new Rig();

        rig.Take(rig.Usb.Leave(StickUsb));
        var left = rig.Reports().ShouldHaveSingleItem();
        left.Line.ShouldBe("Ultra left USB.");
        left.Note.ShouldBeNull();
        left.Devices.ShouldBeEmpty();

        var second = FakeUsbTree.In(FakeUsbTree.Root, 5, 0x046D, 0xC52B, "USB Receiver");
        rig.Wait(60);
        rig.Take(rig.Usb.Arrive(second));
        var arrived = rig.Reports().ShouldHaveSingleItem();
        arrived.Line.ShouldBe("USB Receiver arrived on USB.");
        arrived.Note.ShouldBeNull();
    }

    [Fact]
    public void A_hub_plugged_in_with_its_devices_is_named_by_them()
    {
        var rig = new Rig();
        var hub = FakeUsbTree.Hub(6);

        rig.Take(rig.Usb.Arrive(hub, FakeUsbTree.In(hub, 1, 0x046D, 0xC52B, "USB Receiver"), FakeUsbTree.In(hub, 2, 0x0781, 0x5581, "Ultra", serialNumber: "77")));
        rig.Reports().ShouldHaveSingleItem().Line.ShouldBe("USB Receiver and Ultra arrived on USB.");

        rig.Take(rig.Usb.Arrive(FakeUsbTree.Hub(7)));
        rig.Reports().ShouldHaveSingleItem().Line.ShouldBe("USB2.0 Hub arrived on USB.", "a hub with nothing on it is what was plugged in");
    }

    /// <summary>The person has been told that it is gone; that it is back is news too.</summary>
    [Fact]
    public void What_comes_back_later_is_said_when_it_does()
    {
        var rig = new Rig();
        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, Hub));
        rig.Reports().ShouldHaveSingleItem();

        rig.Wait(25);
        rig.Take(rig.Usb.Arrive(Hub, CameraUsb, WheelUsb));
        var late = rig.Reports().ShouldHaveSingleItem();
        late.Note.ShouldBe(new SessionNote(NotificationSeverity.Info, "ZWO ASI294MC Pro and ZWO EFW are back on USB after 35 s. Gemini Focuser Pro still is not.", NoteKind.UsbDeviceBack));
        late.Line.ShouldStartWith("ASI294MC Pro and ZWO EFW are back on USB after 35 s. USB Serial (COM5) still is not.");
        late.At.ShouldBe(rig.Clock.GetUtcNow() - UsbHistory.WaitForReturn, "when they were back");

        rig.Wait(60);
        rig.Take(rig.Usb.Arrive(FocuserUsb));
        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("Gemini Focuser Pro is back on USB after 2 min.");
    }

    /// <summary>Whoever looks for the camera wants to know that its hub has its power again. It is no news of the camera.</summary>
    [Fact]
    public void A_hub_that_comes_back_later_and_alone_is_a_line_and_no_note()
    {
        var rig = new Rig();
        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, Hub));
        rig.Reports();

        rig.Wait(25);
        rig.Take(rig.Usb.Arrive(Hub));

        var late = rig.Reports().ShouldHaveSingleItem();
        late.Line.ShouldBe("USB2.0 Hub is back on USB after 35 s. ASI294MC Pro, ZWO EFW and USB Serial (COM5) still are not.");
        late.Note.ShouldBeNull();
    }

    /// <summary>A hub's devices are not always reported in one go. One that leaves on its own a while later is another matter.</summary>
    [Theory]
    [InlineData(1.0, 1)]
    [InlineData(5.0, 2)]
    public void What_leaves_soon_after_another_left_with_it(double secondsBetween, int incidents)
    {
        var rig = new Rig();

        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.Wait(secondsBetween);
        rig.Take(rig.Usb.Leave(WheelUsb));

        rig.Reports().Length.ShouldBe(incidents);
    }

    /// <summary>A hub's devices come back one by one, each as its driver starts, and it is one story until the last of them has.</summary>
    [Fact]
    public void Nothing_is_said_while_more_is_still_coming_back()
    {
        var rig = new Rig();
        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, Hub));

        rig.Wait(4);
        rig.Take(rig.Usb.Arrive(Hub));
        rig.Wait(4);
        rig.Take(rig.Usb.Arrive(CameraUsb));
        rig.Wait(4);
        rig.Take(rig.Usb.Arrive(WheelUsb));
        rig.History.Settle(rig.InUse).ShouldBeEmpty();
        rig.Wait(4);
        rig.Take(rig.Usb.Arrive(FocuserUsb));
        rig.History.Settle(rig.InUse).ShouldBeEmpty("the last of them is only just back");

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("A USB hub reset: ZWO ASI294MC Pro, ZWO EFW and Gemini Focuser Pro were gone for 16 s.");
    }

    /// <summary>
    /// Windows can record a hub's removal seconds after it was pulled, and a camera's return is timed by its own arrival: the time it was gone is
    /// what lies between those two, not when anybody was told.
    /// </summary>
    [Fact]
    public void The_time_it_was_gone_is_the_systems()
    {
        var rig = new Rig();

        rig.Take(rig.Usb.Leave(late: TimeSpan.FromSeconds(3), CameraUsb));
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(CameraUsb));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("ZWO ASI294MC Pro dropped off USB and came back after 4 s.");
    }

    /// <summary>
    /// A QHY camera is one product until its driver has loaded its firmware, and another after. The USB 2 PoleMaster does that in one socket. The USB 3
    /// miniCam8 starts as a USB 2 device, which is another port of the root hub, though the plug never moved (the ports and names are those of real ones).
    /// </summary>
    private static (UsbDevice Bare, UsbDevice Loaded, DeviceBase Camera) Qhy(bool isUsb3) => isUsb3
        ? (FakeUsbTree.In(FakeUsbTree.Root, 1, 0x1618, 0x0587, "WestBridge "), FakeUsbTree.In(FakeUsbTree.Root, 17, 0x1618, 0x0588, "QHYminiCam8-20250408"),
            new QHYDevice(DeviceType.Camera, "QHYminiCam8M-1a2b", "QHYminiCam8M"))
        : (FakeUsbTree.In(FakeUsbTree.Root, 5, 0x1618, 0x0940, null), FakeUsbTree.In(FakeUsbTree.Root, 5, 0x1618, 0x0941, "QHY-PoleMaster   "),
            new QHYDevice(DeviceType.Camera, "POLEMASTER-3c4d", "POLEMASTER"));

    /// <summary>Its power fails. It comes back without its firmware, leaves once it has it, and is back with it: one drop, however long that takes.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 9)] // by then anything else would have been given up on
    [InlineData(true, 9)]
    public void A_camera_that_loads_its_firmware_is_back_once_it_has_it(bool isUsb3, double secondsToLoad)
    {
        var (bare, loaded, qhy) = Qhy(isUsb3);
        var rig = new Rig(loaded) { InUse = [qhy] };

        rig.Take(rig.Usb.Leave(loaded));
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(bare));
        rig.Beside(qhy).ShouldBe("It dropped off USB 1 s earlier.", "nobody can use it yet");
        rig.Wait(secondsToLoad);
        rig.History.Settle(rig.InUse).ShouldBeEmpty("it is on its way");
        rig.Take(rig.Usb.Leave(bare));
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(loaded));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe($"{qhy.DisplayName} dropped off USB and came back after {secondsToLoad + 2} s.");
        rig.Beside(qhy, secondsAgo: 1000).ShouldBe($"It dropped off USB {secondsToLoad + 4} s earlier and came back.", "one time, not two");
        rig.History.Events.Length.ShouldBe(4, "each of the changes is kept all the same");
    }

    /// <summary>Somebody pulled it out and put it back a while later. The person was told that it is gone, and is told that it is back.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_camera_that_loads_its_firmware_later_is_back_too(bool isUsb3)
    {
        var (bare, loaded, qhy) = Qhy(isUsb3);
        var rig = new Rig(loaded) { InUse = [qhy] };
        rig.Take(rig.Usb.Leave(loaded));
        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Kind.ShouldBe(NoteKind.UsbDeviceGone);

        rig.Wait(20);
        rig.Take(rig.Usb.Arrive(bare));
        rig.Wait(1);
        rig.Take(rig.Usb.Leave(bare));
        rig.Reports().ShouldBeEmpty();
        rig.Beside(qhy).ShouldBe("It dropped off USB 31 s earlier and is not back.");
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(loaded));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldBe(new SessionNote(NotificationSeverity.Info, $"{qhy.DisplayName} is back on USB after 32 s.", NoteKind.UsbDeviceBack));
        rig.Clock.Advance(TimeSpan.FromHours(5));
        rig.Beside(qhy).ShouldBeNull();
    }

    /// <summary>One that is plugged in for the first time is one arrival. What it was for a second is not away ever after, nor in the way of what happens later.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_new_camera_that_loads_its_firmware_arrives_once(bool isUsb3)
    {
        var (bare, loaded, qhy) = Qhy(isUsb3);
        var rig = new Rig { InUse = [] };

        rig.Take(rig.Usb.Arrive(bare));
        rig.Wait(1);
        rig.Take(rig.Usb.Leave(bare));
        rig.Wait(0.5);
        rig.Take(rig.Usb.Arrive(loaded));
        rig.Reports().ShouldHaveSingleItem().Line.ShouldBe($"{loaded.Product} arrived on USB.");

        rig.InUse = [qhy];
        rig.Wait(60);
        rig.Take(rig.Usb.Leave(loaded));
        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldStartWith($"{qhy.DisplayName} dropped off USB and is not back.");
    }

    /// <summary>The removal can be recorded after the camera is there with its firmware: then too nothing has left.</summary>
    [Fact]
    public void What_a_camera_was_before_its_firmware_can_be_seen_to_leave_late()
    {
        var (bare, loaded, qhy) = Qhy(isUsb3: true);
        var rig = new Rig { InUse = [qhy] };

        rig.Take(rig.Usb.Arrive(bare));
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(loaded));
        rig.Wait(1);
        rig.Take(rig.Usb.Leave(bare));

        rig.Reports().ShouldHaveSingleItem().Line.ShouldBe("QHYminiCam8-20250408 arrived on USB.");
        rig.Beside(qhy).ShouldBeNull();
    }

    /// <summary>
    /// A camera that had not loaded its firmware dropped off with the wheel, which was said. It is plugged in again and loads it this time: one arrival,
    /// and of the wheel there is nothing new.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_camera_back_to_load_its_firmware_is_no_news_of_the_others(bool isUsb3)
    {
        var (bare, loaded, _) = Qhy(isUsb3);
        var rig = new Rig(Hub, WheelUsb, bare) { InUse = [Wheel] };
        rig.Take(rig.Usb.Leave(bare, WheelUsb));
        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Kind.ShouldBe(NoteKind.UsbDeviceGone);

        rig.Wait(20);
        rig.Take(rig.Usb.Arrive(bare));
        rig.Wait(1);
        rig.Take(rig.Usb.Leave(bare));
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(loaded));

        var report = rig.Reports().ShouldHaveSingleItem();
        report.Line.ShouldBe($"{loaded.Product} arrived on USB.");
        report.Note.ShouldBeNull();
        rig.History.NextDue.ShouldBeNull("nothing is open any more");
        rig.Beside(Wheel).ShouldBe("It dropped off USB 42 s earlier and is not back.");
    }

    /// <summary>
    /// A camera without a serial number has another instance id in every socket, and one that comes up slower than it was has one too. It is back all
    /// the same: hours later its fault is not the cable that somebody moved.
    /// </summary>
    [Theory]
    [InlineData(4, "ZWO ASI294MC Pro dropped off USB and came back after 4 s.")]
    [InlineData(30, "ZWO ASI294MC Pro is back on USB after 30 s.")]
    public void A_camera_plugged_into_another_socket_is_back(double after, string said)
    {
        var rig = new Rig();
        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.Wait(Math.Min(after, 10));
        rig.History.Settle(rig.InUse);
        rig.Wait(after - Math.Min(after, 10));
        rig.Take(rig.Usb.Arrive(FakeUsbTree.In(FakeUsbTree.Root, 3, 0x03C3, 0x294A, "ASI294MC Pro")));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe(said);
        rig.Beside(Camera).ShouldBe($"It dropped off USB {after + 2} s earlier and came back.");

        rig.Clock.Advance(TimeSpan.FromHours(5));
        rig.Beside(Camera).ShouldBeNull();
        rig.Beside(Camera, secondsAgo: 36_000).ShouldBe("It dropped off USB 5 h 0 min earlier and came back.");
    }

    /// <summary>Two alike on one hub, and one of them ends up in another socket: each is back, whichever is taken for which.</summary>
    [Fact]
    public void Of_two_alike_the_one_in_another_socket_leaves_none_away()
    {
        var twin = FakeUsbTree.In(Hub, 4, 0x03C3, 0x294A, "ASI294MC Pro");
        var moved = FakeUsbTree.In(FakeUsbTree.Root, 3, 0x03C3, 0x294A, "ASI294MC Pro");
        var rig = new Rig(Hub, CameraUsb, twin) { InUse = [Camera] };

        rig.Take(rig.Usb.Leave(CameraUsb, twin, Hub));
        rig.Wait(3);
        rig.Take(rig.Usb.Arrive(moved, Hub, CameraUsb));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("A USB hub reset: ZWO ASI294MC Pro was gone for 3 s.");
    }

    /// <summary>A serial adapter says nothing of what it is in: one like it in another socket may be the focuser, or a flat panel that is new.</summary>
    [Theory]
    [InlineData(3, "Gemini Focuser Pro dropped off USB.")]
    [InlineData(30, "Gemini Focuser Pro dropped off USB and is not back. Check its power and its cable.")]
    public void Of_a_serial_adapter_like_the_one_that_left_nothing_is_claimed(double after, string said)
    {
        var rig = new Rig { InUse = [Focuser] };
        var elsewhere = FakeUsbTree.In(FakeUsbTree.Root, 3, 0x1A86, 0x7523, "USB Serial");
        var reports = new List<UsbReport>();
        rig.Take(rig.Usb.Leave(FocuserUsb));
        rig.Wait(Math.Min(after, 10));
        reports.AddRange(rig.History.Settle(rig.InUse));
        rig.Wait(after - Math.Min(after, 10));

        rig.Take(rig.Usb.Arrive(elsewhere));
        rig.History.TakePorts([FakeUsbTree.PortOf(elsewhere, "COM7")]);
        rig.Beside(Focuser).ShouldBe($"It dropped off USB {after} s earlier.", "whether it is back nobody knows");
        reports.AddRange(rig.Reports());

        reports.Select(static report => report.Note?.Message).OfType<string>().ShouldBe([said]);
        reports[^1].Line.ShouldContain("USB Serial (COM7) arrived on USB.");
        rig.Clock.Advance(TimeSpan.FromHours(5));
        rig.Beside(Focuser).ShouldBeNull("a fault hours after that has another cause");

        // Back in its own socket it is the one that left, whatever was thought of the other.
        rig.Take(rig.Usb.Arrive(FocuserUsb));
        rig.Beside(Focuser).ShouldBe("It dropped off USB 5 h 0 min earlier and came back.");
    }

    /// <summary>The whole hub goes into another socket of the computer. Only the adapter in the focuser does not say whose it is.</summary>
    [Fact]
    public void A_hub_plugged_into_another_socket_brings_back_what_is_on_it()
    {
        var rig = new Rig();
        var moved = FakeUsbTree.Hub(6);
        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, Hub));
        rig.Wait(4);
        rig.Take(rig.Usb.Arrive(moved, FakeUsbTree.In(moved, 1, 0x03C3, 0x294A, "ASI294MC Pro"), FakeUsbTree.In(moved, 2, 0x03C3, 0x1F01, "ZWO EFW"),
            FakeUsbTree.In(moved, 3, 0x1A86, 0x7523, "USB Serial")));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message
            .ShouldBe("A USB hub reset: ZWO ASI294MC Pro and ZWO EFW were gone for 4 s. Gemini Focuser Pro dropped off USB.");
    }

    /// <summary>With a serial number it is that one wherever it is, and on Linux its instance id says nothing of that.</summary>
    [Fact]
    public void A_serial_adapter_with_a_serial_number_is_known_in_any_socket()
    {
        UsbDevice At(string socket, int port) => new UsbDevice(socket)
        {
            VendorId = 0x0403, ProductId = 0x6001, Product = "FT232R USB UART", SerialNumber = "A10MOSEF", ParentInstanceId = FakeUsbTree.Root.InstanceId, Port = port,
            LocationPath = $"/sys/devices/pci0000:00/0000:00:14.0/usb1/{socket}",
        };
        var focuser = Gemini("GeminiFocuser_1", "/dev/ttyUSB0", "Gemini Focuser Pro");
        var rig = new Rig(At("1-3", 3)) { InUse = [focuser] };
        rig.History.TakePorts([FakeUsbTree.PortOf(At("1-3", 3), "/dev/ttyUSB0")]);

        rig.Take(rig.Usb.Leave(At("1-3", 3)));
        rig.Wait(4);
        rig.Take(rig.Usb.Arrive(At("1-4", 4)));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("Gemini Focuser Pro dropped off USB and came back after 4 s.");
    }

    /// <summary>
    /// The adapter in the focuser's cable breaks, and one of another make takes its place. The focuser is on that one now, so an hour later its fault is not
    /// that the old one never came back.
    /// </summary>
    [Fact]
    public void An_adapter_that_was_replaced_is_not_away_for_ever()
    {
        var broken = FakeUsbTree.In(FakeUsbTree.Root, 1, 0x1A86, 0x7523, "USB Serial");
        var other = FakeUsbTree.In(FakeUsbTree.Root, 1, 0x0403, 0x6001, "FT232R USB UART", serialNumber: "A10MOSEF");
        var focuser = Gemini("GeminiFocuser_1", "/dev/ttyUSB0", "Gemini Focuser Pro");
        var rig = new Rig(broken) { InUse = [focuser] };
        rig.History.TakePorts([FakeUsbTree.PortOf(broken, "/dev/ttyUSB0")]);
        rig.Take(rig.Usb.Leave(broken));
        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Kind.ShouldBe(NoteKind.UsbDeviceGone);
        rig.Wait(60);

        rig.Take(rig.Usb.Arrive(other));
        rig.Beside(focuser).ShouldBe("It dropped off USB 70 s earlier and is not back.", "a stick in that socket would be no adapter");
        rig.History.TakePorts([FakeUsbTree.PortOf(other, "/dev/ttyUSB0")]);
        rig.Beside(focuser).ShouldBe("It dropped off USB 70 s earlier.");

        rig.Reports().ShouldHaveSingleItem().Line.ShouldBe("FT232R USB UART (/dev/ttyUSB0) arrived on USB.");
        rig.Clock.Advance(TimeSpan.FromHours(1));
        rig.Beside(focuser).ShouldBeNull();
    }

    /// <summary>
    /// Windows may have to fetch the driver of the new adapter, and nothing on the bus says when it has. So the ports are read again a few times, for what may
    /// have replaced an adapter and for nothing else.
    /// </summary>
    [Theory]
    [InlineData(3, "2, 10, 30, 120, 600")] // the focuser's own socket
    [InlineData(4, "2")] // the one beside it
    public void The_ports_are_read_again_for_what_is_in_a_missing_adapters_socket(int port, string secondsAfter)
    {
        var rig = new Rig { InUse = [Focuser] };
        rig.Take(rig.Usb.Leave(FocuserUsb));
        rig.Reports();
        var arrivedAt = rig.Clock.GetUtcNow();
        rig.Take(rig.Usb.Arrive(FakeUsbTree.In(Hub, port, 0x0403, 0x6001, "FT232R USB UART", serialNumber: "A10MOSEF")));

        var looks = new List<double>();
        while (rig.History.NextDue is { } due && looks.Count < 10)
        {
            rig.Clock.Advance(due - rig.Clock.GetUtcNow());
            rig.History.TakePorts([]);
            rig.History.Settle(rig.InUse);
            looks.Add((due - arrivedAt).TotalSeconds);
        }

        string.Join(", ", looks).ShouldBe(secondsAfter);
    }

    /// <summary>
    /// With a bad cable the focuser drops off, and Windows lists something that it does not recognise in its socket. That has no port and is no other adapter: the
    /// focuser is not back, and its cable is what to look at.
    /// </summary>
    [Fact]
    public void What_Windows_does_not_recognise_has_replaced_nothing()
    {
        var rig = new Rig { InUse = [Focuser] };
        rig.Take(rig.Usb.Leave(FocuserUsb));
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(FakeUsbTree.In(Hub, 3, 0x0000, 0x0002, null) with { SystemName = "Unknown USB Device (Device Descriptor Request Failed)" }));

        var report = rig.Reports().ShouldHaveSingleItem();
        report.Note.ShouldNotBeNull().Message.ShouldBe("Gemini Focuser Pro dropped off USB and is not back. Check its power and its cable.");
        report.Line.ShouldContain("Unknown USB Device (Device Descriptor Request Failed) arrived on USB.");
        rig.Beside(Focuser).ShouldNotBeNull().ShouldEndWith(" and is not back.");
    }

    /// <summary>Two cables change places. The adapter with a serial number is known in the other's socket, whatever is in its own by then.</summary>
    [Fact]
    public void An_adapter_with_a_serial_number_is_back_though_another_took_its_socket()
    {
        UsbDevice In(int port, ushort vendorId, ushort productId, string? serialNumber) => new UsbDevice($"1-{port}")
        {
            VendorId = vendorId, ProductId = productId, SerialNumber = serialNumber, ParentInstanceId = FakeUsbTree.Root.InstanceId, Port = port,
            LocationPath = $"/sys/devices/pci0000:00/0000:00:14.0/usb1/1-{port}",
        };
        UsbDevice Plain(int port) => In(port, 0x1A86, 0x7523, null);
        UsbDevice Numbered(int port) => In(port, 0x0403, 0x6001, "A10MOSEF");
        var rig = new Rig(Plain(1), Numbered(2)) { InUse = [Gemini("GeminiFocuser_1", "/dev/ttyUSB1", "Gemini Focuser Pro")] };
        rig.History.TakePorts([FakeUsbTree.PortOf(Plain(1), "/dev/ttyUSB0"), FakeUsbTree.PortOf(Numbered(2), "/dev/ttyUSB1")]);

        rig.Take(rig.Usb.Leave(Plain(1), Numbered(2)));
        rig.Wait(3);
        rig.Take(rig.Usb.Arrive(Plain(2)));
        rig.History.TakePorts([FakeUsbTree.PortOf(Plain(2), "/dev/ttyUSB0")]);
        rig.Wait(3);
        rig.Take(rig.Usb.Arrive(Numbered(1)));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("Gemini Focuser Pro dropped off USB and came back after 6 s.");
    }

    /// <summary>Two bodies of one model that have serial numbers are two, in any socket.</summary>
    [Fact]
    public void One_of_the_same_model_with_another_serial_number_is_not_it()
    {
        UsbDevice Body(int port, string serialNumber) => FakeUsbTree.In(Hub, port, 0x04A9, 0x32F5, "Canon Digital Camera", serialNumber);
        var rig = new Rig(Hub, Body(1, "0123")) { InUse = [new CanonDevice(new Uri("Camera://CanonDevice/123021005678?port=wpd#Canon%20EOS%20R6"))] };
        rig.Take(rig.Usb.Leave(Body(1, "0123")));
        rig.Wait(3);

        rig.Take(rig.Usb.Arrive(Body(2, "4567")));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("Canon EOS R6 dropped off USB and is not back. Check its power and its cable.");
    }

    /// <summary>Half of all hubs have the same chip and no serial number. Another one is not the power box that has lost its power.</summary>
    [Fact]
    public void A_hub_like_the_one_that_left_is_not_it()
    {
        var rig = new Rig();
        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, Hub));
        rig.Reports();

        rig.Take(rig.Usb.Arrive(FakeUsbTree.Hub(6)));

        rig.Reports().ShouldHaveSingleItem().Line.ShouldBe("USB2.0 Hub arrived on USB.");
        rig.Beside(Camera).ShouldBe("Its USB hub dropped off 12 s earlier and is not back.");
    }

    /// <summary>On Linux an instance id is the socket's name, so whatever is plugged in there next has it too.</summary>
    [Fact]
    public void Another_device_in_the_same_socket_is_not_the_one_that_left()
    {
        var camera = new UsbDevice("1-4")
        {
            VendorId = 0x03C3, ProductId = 0x294A, Product = "ASI294MC Pro", ParentInstanceId = FakeUsbTree.Root.InstanceId, Port = 4,
            LocationPath = "/sys/devices/pci0000:00/0000:00:14.0/usb1/1-4",
        };
        var rig = new Rig(camera) { InUse = [Camera] };
        rig.Take(rig.Usb.Leave(camera));
        rig.Reports();
        rig.Wait(5);

        rig.Take(rig.Usb.Arrive(camera with { VendorId = 0x0781, ProductId = 0x5581, Product = "Ultra", SerialNumber = "4C53" }));
        rig.Reports().ShouldHaveSingleItem().Line.ShouldBe("Ultra arrived on USB.");
        rig.Beside(Camera).ShouldBe("It dropped off USB 17 s earlier and is not back.");

        // Nor is another camera of the maker's.
        rig.Take(rig.Usb.Leave([.. rig.Usb.Attached.Where(static usb => usb.InstanceId == "1-4")]));
        rig.Take(rig.Usb.Arrive(camera with { ProductId = 0x462B, Product = "ASI462MC" }));
        rig.Beside(Camera).ShouldBe("It dropped off USB 17 s earlier and is not back.");
    }

    /// <summary>A watch that broke and began again finds the camera attached: it is back, though nobody saw it arrive.</summary>
    [Fact]
    public void What_a_new_watch_finds_attached_is_back()
    {
        var rig = new Rig();
        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.Reports();
        rig.Wait(50);

        rig.Take(rig.Usb.Present(FakeUsbTree.Root, Hub, CameraUsb, WheelUsb));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("ZWO ASI294MC Pro is back on USB after 60 s.");
        rig.History.Events.Length.ShouldBe(2, "those that never left are no events");
    }

    /// <summary>The new watch reports what is attached one by one, and the camera may be the last of them.</summary>
    [Fact]
    public void While_a_new_watch_lists_what_is_attached_nothing_is_missing()
    {
        var rig = new Rig();
        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.Wait(60);

        var attached = rig.Usb.Present(FakeUsbTree.Root, Hub, CameraUsb);
        rig.Take(attached[0]);
        rig.History.Settle(rig.InUse).ShouldBeEmpty("it has not come to the camera yet");
        rig.Take(attached[1..]);

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("ZWO ASI294MC Pro dropped off USB and came back after 60 s.");
    }

    /// <summary>The new watch lists the camera's twin, which never moved. It is not the one that left.</summary>
    [Fact]
    public void One_attached_beside_the_missing_one_all_along_is_not_it()
    {
        var twin = FakeUsbTree.In(Hub, 4, 0x03C3, 0x294A, "ASI294MC Pro");
        var rig = new Rig(Hub, CameraUsb, twin) { InUse = [Camera] };
        rig.Take(rig.Usb.Leave(CameraUsb));

        rig.Take(rig.Usb.Present(FakeUsbTree.Root, Hub, twin));

        rig.History.Events.Length.ShouldBe(1);
        rig.Reports().ShouldHaveSingleItem().Line.ShouldBe("ASI294MC Pro left USB.");
    }

    [Fact]
    public void Beside_a_fault_stands_what_USB_did_to_that_device()
    {
        var rig = new Rig();
        rig.Beside(Camera).ShouldBeNull();

        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.Wait(2);
        rig.Beside(Camera).ShouldBe("It dropped off USB 2 s earlier.", "it may be back in a moment");
        rig.Beside(Wheel).ShouldBeNull("the wheel on the same hub never moved");

        rig.Take(rig.Usb.Arrive(CameraUsb));
        rig.Beside(Camera).ShouldBe("It dropped off USB 2 s earlier and came back.");
        rig.Reports();
        rig.Beside(Camera).ShouldBe("It dropped off USB 4 s earlier and came back.");

        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.Reports();
        rig.Beside(Camera).ShouldBe("It dropped off USB 2 times, the last 10 s earlier, and is not back.");
    }

    [Fact]
    public void Beside_a_fault_stands_its_hub_where_it_was_the_hub()
    {
        var rig = new Rig();
        rig.Reset(seconds: 2);

        rig.Beside(Camera).ShouldBe("Its USB hub reset 2 s earlier.");
        rig.Beside(Focuser).ShouldBe("Its USB hub reset 2 s earlier.", "found by its port, though no USB name says Gemini");

        for (var again = 0; again < 4; again++)
        {
            rig.Reports();
            rig.Reset(seconds: 2);
        }
        rig.Beside(Camera).ShouldBe("Its USB hub reset 5 times, the last 2 s earlier.");
        rig.History.TroubleOf(Camera, DateTimeOffset.MinValue).ShouldNotBeNull().WhatToCheck.ShouldBe("the hub's power and its cable");

        // One time of its own among them, and it is not the hub alone any more.
        rig.Reports();
        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.Wait(1);
        rig.Beside(Camera).ShouldBe("It dropped off USB 6 times, the last 1 s earlier.");
        rig.History.TroubleOf(Camera, DateTimeOffset.MinValue).ShouldNotBeNull().WhatToCheck.ShouldBe("its power and its cable");
    }

    [Fact]
    public void Beside_a_fault_stands_a_hub_that_is_gone()
    {
        var rig = new Rig();
        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, Hub));
        rig.Wait(2);
        rig.Beside(Camera).ShouldBe("Its USB hub dropped off 2 s earlier.");

        rig.Reports();
        rig.Beside(Camera).ShouldBe("Its USB hub dropped off 10 s earlier and is not back.");

        rig.Take(rig.Usb.Arrive(Hub, WheelUsb));
        rig.Reports();
        rig.Beside(Camera).ShouldBe("Its USB hub reset 20 s earlier, and it is not back.");
    }

    /// <summary>A frame that began after the device was back was not lost to the time it was gone before.</summary>
    [Fact]
    public void What_was_over_before_does_not_count()
    {
        var rig = new Rig();
        rig.Reset(seconds: 2);
        rig.Clock.Advance(TimeSpan.FromMinutes(10));

        rig.Beside(Camera, secondsAgo: 300).ShouldBeNull();
        rig.Beside(Camera, secondsAgo: 900).ShouldBe("Its USB hub reset 10 min earlier.");

        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.Reports();
        rig.Clock.Advance(TimeSpan.FromHours(3));
        rig.Beside(Camera, secondsAgo: 60).ShouldBe("It dropped off USB 3 h 0 min earlier and is not back.", "one that is still away is away now");
    }

    /// <summary>Two cameras of one model, and nothing says which of them the node has open: only what is true of both is said.</summary>
    [Fact]
    public void Of_two_alike_only_what_happened_to_both_is_said()
    {
        var rig = new Rig { InUse = [Camera] };
        var twin = FakeUsbTree.In(Hub, 4, 0x03C3, 0x294A, "ASI294MC Pro");
        rig.Take(rig.Usb.Present(twin));

        rig.Take(rig.Usb.Leave(twin));
        rig.Wait(2);
        rig.Take(rig.Usb.Arrive(twin));
        rig.Beside(Camera).ShouldBeNull();
        rig.Reports().ShouldHaveSingleItem().Note.ShouldBeNull();

        rig.Take(rig.Usb.Leave(CameraUsb, WheelUsb, FocuserUsb, twin, Hub));
        rig.Wait(2);
        rig.Take(rig.Usb.Arrive(Hub, CameraUsb));
        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message
            .ShouldBe("A USB hub reset, and ZWO ASI294MC Pro did not come back. Check its power and its cable.", "one of the two is still away, and it may be this one");
    }

    /// <summary>
    /// The main camera is gone, and half a minute later the guide camera drops for a second. It is the only one of the maker's attached by then, and
    /// not the main camera for that, whether the node uses it or PHD2 does.
    /// </summary>
    [Theory]
    [InlineData("ASI120MM-S", true)]
    [InlineData("ASI120MM-S", false)]
    [InlineData("ASI294MM Pro", true)]
    [InlineData("ASI294MM Pro", false)]
    public void A_guide_camera_is_not_the_main_camera_that_is_away(string model, bool isGuideInUse)
    {
        var guideUsb = FakeUsbTree.In(Hub, 4, 0x03C3, 0x120A, model);
        DeviceBase guide = new ZWODevice(DeviceType.Camera, "9c8d7e6f", $"ZWO {model}");
        var rig = new Rig(Hub, CameraUsb, guideUsb, StickUsb) { InUse = isGuideInUse ? [Camera, guide] : [Camera] };
        rig.Take(rig.Usb.Leave(CameraUsb));
        rig.Reports();
        rig.Wait(20);

        rig.Take(rig.Usb.Leave(guideUsb));
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(guideUsb));

        rig.Beside(Camera).ShouldBe("It dropped off USB 31 s earlier and is not back.");
        var said = rig.Reports().ShouldHaveSingleItem().Note?.Message;
        said.ShouldBe(isGuideInUse ? $"ZWO {model} dropped off USB and came back after 1 s." : null);
    }

    /// <summary>USB has no name for these two, so nothing says which of them left either time, and neither is said to have.</summary>
    [Fact]
    public void Of_two_cameras_without_a_name_neither_is_taken_for_the_other()
    {
        var mainUsb = FakeUsbTree.In(Hub, 1, 0x1618, 0xC269, null);
        var guideUsb = FakeUsbTree.In(Hub, 4, 0x1618, 0x0463, null);
        DeviceBase main = new QHYDevice(DeviceType.Camera, "QHY268M-5e6f", "QHY268M");
        DeviceBase guide = new QHYDevice(DeviceType.Camera, "QHY5III462C-7a8b", "QHY5III462C");
        var rig = new Rig(Hub, mainUsb, guideUsb, StickUsb) { InUse = [main, guide] };

        rig.Take(rig.Usb.Leave(mainUsb));
        rig.Reports().ShouldHaveSingleItem().Note.ShouldBeNull();
        rig.Wait(20);
        rig.Take(rig.Usb.Leave(guideUsb));
        rig.Wait(1);
        rig.Take(rig.Usb.Arrive(guideUsb));

        rig.Beside(main).ShouldBeNull();
        rig.Beside(guide).ShouldBeNull();
        rig.Reports().ShouldHaveSingleItem().Note.ShouldBeNull();
    }

    /// <summary>
    /// The camera that this one was swapped for is away for good, and says nothing of it: USB has one name for every Canon, and the node was not
    /// using this one when that one left.
    /// </summary>
    [Fact]
    public void A_camera_that_was_swapped_for_another_does_not_stand_in_its_way()
    {
        var oldUsb = FakeUsbTree.In(Hub, 1, 0x04A9, 0x3250, "Canon Digital Camera");
        var newUsb = FakeUsbTree.In(Hub, 1, 0x04A9, 0x32F5, "Canon Digital Camera");
        DeviceBase old = new CanonDevice(new Uri("Camera://CanonDevice/063051001234?port=wpd#Canon%20EOS%206D"));
        DeviceBase now = new CanonDevice(new Uri("Camera://CanonDevice/123021005678?port=wpd#Canon%20EOS%20R6"));
        var rig = new Rig(Hub, oldUsb) { InUse = [old] };
        rig.Take(rig.Usb.Leave(oldUsb));
        rig.Reports();
        rig.Wait(60);
        rig.Take(rig.Usb.Arrive(newUsb));
        rig.Reports();

        rig.InUse = [now];
        rig.Take(rig.Usb.Leave(newUsb));
        rig.Wait(2);
        rig.Take(rig.Usb.Arrive(newUsb));

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldBe("Canon EOS R6 dropped off USB and came back after 2 s.");
    }

    /// <summary>An ASCOM driver says nothing about its USB device, and it is not guessed at.</summary>
    [Fact]
    public void A_device_nothing_ties_to_USB_is_never_said_to_have_left()
    {
        var ascom = new AscomDevice(new Uri("Camera://AscomDevice/ASCOM.ASICamera2.Camera#ASI294MC%20Pro"));
        var rig = new Rig { InUse = [ascom] };

        rig.Take(rig.Usb.Leave(CameraUsb));

        rig.Beside(ascom).ShouldBeNull();
        rig.Reports().ShouldHaveSingleItem().Note.ShouldBeNull();
    }

    /// <summary>The driver is closed as soon as its device is gone, so by the time there is something to say the node no longer has it.</summary>
    [Fact]
    public void A_device_the_node_lets_go_of_meanwhile_was_in_use_when_it_left()
    {
        var rig = new Rig();
        rig.Take(rig.Usb.Leave(CameraUsb));

        rig.InUse = [];

        rig.Reports().ShouldHaveSingleItem().Note.ShouldNotBeNull().Message.ShouldStartWith("ZWO ASI294MC Pro dropped off USB");
    }

    /// <summary>A focuser is known by its port, which goes when it does: what it was called is remembered while it is away.</summary>
    [Fact]
    public void A_serial_device_that_is_away_keeps_the_port_it_had()
    {
        var rig = new Rig { InUse = [Focuser] };
        rig.Take(rig.Usb.Leave(FocuserUsb));
        rig.History.TakePorts([]);
        rig.Wait(5);
        rig.Take(rig.Usb.Arrive(FocuserUsb));
        rig.Wait(5);

        // It leaves again before the ports were read with it on them.
        rig.Take(rig.Usb.Leave(FocuserUsb));

        rig.Beside(Focuser).ShouldBe("It dropped off USB 2 times, the last less than 1 s earlier.");
        rig.History.Events[^1].SerialPort.ShouldBe("COM5");
    }

    /// <summary>Linux gives the free name to the next device: it is not the focuser that had it.</summary>
    [Fact]
    public void A_port_name_that_goes_to_another_device_goes_with_it()
    {
        var first = FakeUsbTree.In(FakeUsbTree.Root, 1, 0x1A86, 0x7523, "USB Serial");
        var second = FakeUsbTree.In(FakeUsbTree.Root, 2, 0x1A86, 0x7523, "USB Serial");
        var focuser = Gemini("GeminiFocuser_1", "/dev/ttyUSB0", "Gemini Focuser Pro");
        var rig = new Rig(first) { InUse = [focuser] };
        rig.History.TakePorts([FakeUsbTree.PortOf(first, "/dev/ttyUSB0")]);

        rig.Take(rig.Usb.Leave(first));
        rig.Take(rig.Usb.Arrive(second));
        rig.History.TakePorts([FakeUsbTree.PortOf(second, "/dev/ttyUSB0")]);

        rig.History.Events.Select(static e => (e.HasArrived, e.SerialPort)).ShouldBe([(false, "/dev/ttyUSB0"), (true, "/dev/ttyUSB0")]);
        rig.Beside(focuser).ShouldBe("It dropped off USB less than 1 s earlier.", "it had that name when it left");
    }

    /// <summary>A driver that Windows is still installing brings its port later, and the arrival is told by it then.</summary>
    [Fact]
    public void An_arrivals_port_is_filled_in_once_there_is_one()
    {
        var rig = new Rig();
        var bridge = FakeUsbTree.In(FakeUsbTree.Root, 5, 0x0403, 0x6001, "FT232R USB UART", serialNumber: "A10MOSEF");

        var kept = rig.Take(rig.Usb.Arrive(bridge)).ShouldHaveSingleItem().ShouldNotBeNull();
        kept.SerialPort.ShouldBeNull();

        rig.History.TakePorts([FakeUsbTree.PortOf(FocuserUsb, "COM5"), FakeUsbTree.PortOf(bridge, "COM7")]);
        rig.History.Events[^1].SerialPort.ShouldBe("COM7");
        rig.Reports().ShouldHaveSingleItem().Line.ShouldBe("FT232R USB UART (COM7) arrived on USB.");
    }

    [Fact]
    public void An_event_says_which_hub_it_was_on()
    {
        var rig = new Rig();

        var left = rig.Take(rig.Usb.Leave(late: TimeSpan.FromSeconds(1), FocuserUsb)).ShouldHaveSingleItem().ShouldNotBeNull();

        left.ShouldBe(new UsbEvent(HasArrived: false, rig.Clock.GetUtcNow() - TimeSpan.FromSeconds(1), FocuserUsb, Hub, "COM5"));
        rig.History.Events.ShouldBe([left]);
    }

    /// <summary>A hub with a bad cable all night: what is kept of it has an end, and the newest is what stays.</summary>
    [Fact]
    public void What_is_kept_is_bounded()
    {
        var rig = new Rig();
        for (var reset = 0; reset < 100; reset++)
        {
            rig.Reset(seconds: 1);
            rig.Wait(30);
            rig.History.Settle(rig.InUse).ShouldHaveSingleItem();
        }

        rig.History.Events.Length.ShouldBe(UsbHistory.EventCapacity);
        rig.History.Events[^1].Device.ShouldBe(FocuserUsb);
        rig.Beside(Camera, secondsAgo: 1_000_000).ShouldBe($"Its USB hub reset {UsbHistory.IncidentCapacity} times, the last 31 s earlier.");
    }

    /// <summary>The same hub does not make anybody forget a camera that left before it all began.</summary>
    [Fact]
    public void What_is_still_away_is_not_forgotten()
    {
        var cameraUsb = FakeUsbTree.In(FakeUsbTree.Root, 3, 0x03C3, 0x294A, "ASI294MC Pro");
        var rig = new Rig(Hub, WheelUsb, FocuserUsb, cameraUsb);
        rig.Take(rig.Usb.Leave(cameraUsb));
        for (var reset = 0; reset < 100; reset++)
        {
            rig.Wait(30);
            rig.Take(rig.Usb.Leave(WheelUsb, FocuserUsb, Hub));
            rig.Wait(1);
            rig.Take(rig.Usb.Arrive(Hub, WheelUsb, FocuserUsb));
            rig.Reports();
        }

        rig.Beside(Camera).ShouldNotBeNull().ShouldEndWith(" earlier and is not back.");
        rig.Beside(Wheel, secondsAgo: 1_000_000).ShouldBe($"Its USB hub reset {UsbHistory.IncidentCapacity - 1} times, the last 3 s earlier.");
    }

    [Theory]
    [InlineData(0.2, "less than 1 s")]
    [InlineData(1.0, "1 s")]
    [InlineData(89.0, "89 s")]
    [InlineData(90.0, "2 min")]
    [InlineData(3000.0, "50 min")]
    [InlineData(7500.0, "2 h 5 min")]
    public void A_time_is_said_as_a_person_would(double seconds, string said) => UsbWords.Span(TimeSpan.FromSeconds(seconds)).ShouldBe(said);

    [Theory]
    [InlineData(1, "A1")]
    [InlineData(2, "A1 and A2")]
    [InlineData(6, "A1, A2, A3, A4, A5 and A6")]
    [InlineData(9, "A1, A2, A3, A4, A5, A6 and 3 more")]
    public void Names_are_listed_up_to_a_point(int count, string said)
        => UsbWords.Names([.. Enumerable.Range(1, count).Select(static n => $"A{n}")]).ShouldBe(said);
}
