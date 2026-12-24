using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Unit tests for <see cref="DeviceDiscoveryExtensions.ReconcileUri"/>. Covers the
/// "plug the mount into a different USB hub and COM5 becomes COM6" scenario (and the
/// DHCP-reassigned-WiFi-IP analogue): stored URI and discovered URI share the same
/// identity (scheme+authority+path) but the query drifted; reconciliation must adopt
/// the live discovered URI.
/// </summary>
public class DeviceDiscoveryExtensionsTests
{
    private static readonly Uri OnStepSerialCom5 =
        new Uri("Mount://OnStepDevice/abce318ef?port=COM5#Teesek 11");

    private static readonly Uri OnStepSerialCom6 =
        new Uri("Mount://OnStepDevice/abce318ef?port=COM6#Teesek 11");

    private static readonly Uri OnStepWifi =
        new Uri("Mount://OnStepDevice/abce318ef?host=192.168.1.42&tcp=9999#Teesek 11");

    [Fact]
    public void GivenSameDeviceIdWithDifferentPortReturnsDiscoveredUri()
    {
        var discovery = new StubDiscovery
        {
            MountDevices = [new FakeDeviceRecord(OnStepSerialCom6)]
        };

        var resolved = discovery.ReconcileUri(OnStepSerialCom5);

        resolved.ShouldBe(OnStepSerialCom6, "discovered URI is fresher, COM port was reassigned by the OS");
    }

    [Fact]
    public void GivenSameDeviceIdWithIdenticalUriReturnsStoredUri()
    {
        var discovery = new StubDiscovery
        {
            MountDevices = [new FakeDeviceRecord(OnStepSerialCom5)]
        };

        var resolved = discovery.ReconcileUri(OnStepSerialCom5);

        resolved.ShouldBeSameAs(OnStepSerialCom5, "no drift, must return the input unchanged to avoid pointless log spam");
    }

    [Fact]
    public void GivenNoMatchingDeviceIdReturnsStoredUri()
    {
        var discovery = new StubDiscovery
        {
            MountDevices = [new FakeDeviceRecord(new Uri("Mount://OnStepDevice/different-id?port=COM7#Other"))]
        };

        var resolved = discovery.ReconcileUri(OnStepSerialCom5);

        resolved.ShouldBeSameAs(OnStepSerialCom5, "different deviceId, no reconciliation applies");
    }

    [Fact]
    public void GivenSameDeviceIdSwitchingFromSerialToWifiReturnsWifiUri()
    {
        // User plugs the mount into WiFi while the profile still references the old serial URI.
        // Same deviceId (UUID in site-slot 4) → adopt the live WiFi URI.
        var discovery = new StubDiscovery
        {
            MountDevices = [new FakeDeviceRecord(OnStepWifi)]
        };

        var resolved = discovery.ReconcileUri(OnStepSerialCom5);

        resolved.ShouldBe(OnStepWifi, "transport may flip entirely, query drift is unconstrained");
    }

    [Fact]
    public void GivenStoredHasUserSetSiteAndDiscoveredHasDefaultSitePreservesUserSite()
    {
        // Reproduces the real-world "my latitude keeps getting reset to 48.2" bug:
        // user edited their site to high-precision 48.21 / 16.37, but the FakeMount
        // discovery advertises the source-default 48.2 / 16.3. Pre-fix, reconcile
        // clobbered the user's values; post-fix, user config is preserved while
        // transport (port) still refreshes from discovery.
        var storedUserSite = new Uri("Mount://FakeDevice/FakeMount_SkyWatcher?latitude=48.21&longitude=16.37&port=SkyWatcher#Fake Mount (SkyWatcher)");
        var discoveredDefaults = new Uri("Mount://FakeDevice/FakeMount_SkyWatcher?latitude=48.2&longitude=16.3&port=SkyWatcher#Fake Mount (SkyWatcher)");

        var discovery = new StubDiscovery
        {
            MountDevices = [new FakeDeviceRecord(discoveredDefaults)]
        };

        var resolved = discovery.ReconcileUri(storedUserSite);

        resolved.QueryValue(DeviceQueryKey.Latitude).ShouldBe("48.21", "user's precise latitude must survive reconcile");
        resolved.QueryValue(DeviceQueryKey.Longitude).ShouldBe("16.37", "user's precise longitude must survive reconcile");
        resolved.QueryValue(DeviceQueryKey.Port).ShouldBe("SkyWatcher", "transport (port) still reflected from discovery");
    }

    [Fact]
    public void GivenStoredHasFilterSlotAndDiscoveredOmitsItPreservesFilterSlot()
    {
        // Filter slot keys (filter1..filterN) are user-configured; they must survive
        // reconcile even when the device source doesn't advertise them.
        var storedWithFilters = new Uri("FilterWheel://QHYDevice/cfw123?filter1=Luminance&filter2=Red&port=COM7");
        var discoveredNoFilters = new Uri("FilterWheel://QHYDevice/cfw123?port=COM8");

        var discovery = new StubDiscovery
        {
            FilterWheels = [new FakeDeviceRecord(discoveredNoFilters)]
        };

        var resolved = discovery.ReconcileUri(storedWithFilters);

        resolved.ToString().ShouldContain("filter1=Luminance");
        resolved.ToString().ShouldContain("filter2=Red");
        resolved.QueryValue(DeviceQueryKey.Port).ShouldBe("COM8");
    }

    [Fact]
    public void GivenUnknownDeviceTypeSchemeReturnsStoredUri()
    {
        var discovery = new StubDiscovery();

        var junk = new Uri("not-a-device://foo/bar");
        var resolved = discovery.ReconcileUri(junk);

        resolved.ShouldBeSameAs(junk, "unknown scheme, skip reconciliation rather than throw");
    }

    [Fact]
    public void GivenProfileDataWithNoDriftReturnsChangedFalse()
    {
        var discovery = new StubDiscovery
        {
            Mounts = [new FakeDeviceRecord(OnStepSerialCom5)]
        };

        var data = MakeProfileData(mount: OnStepSerialCom5);

        var (reconciled, changed) = discovery.ReconcileProfileData(data, ProfileFollow.ForSelected());

        changed.ShouldBe(false, "profile URIs already match discovery, no rewrite");
        reconciled.ShouldBe(data); // value equality on record struct
    }

    [Fact]
    public void GivenProfileDataWithMountDriftReconcilesMountAndFlagsChange()
    {
        var discovery = new StubDiscovery
        {
            Mounts = [new FakeDeviceRecord(OnStepSerialCom6)] // freshly discovered on COM6
        };

        var data = MakeProfileData(mount: OnStepSerialCom5); // stored with COM5

        var (reconciled, changed) = discovery.ReconcileProfileData(data, ProfileFollow.ForSelected());

        changed.ShouldBe(true);
        reconciled.Mount.ShouldBe(OnStepSerialCom6);
    }

    [Fact]
    public void GivenProfileDataWithOtaCameraDriftReconcilesThatOtaOnly()
    {
        var camA = new Uri("Camera://ZwoDevice/cam123?gain=100#Main");
        var camAReconciled = new Uri("Camera://ZwoDevice/cam123?gain=100&offset=15#Main"); // query differs
        var camB = new Uri("Camera://ZwoDevice/guide456?gain=50#Guide"); // unrelated; no drift

        var discovery = new StubDiscovery
        {
            Cameras = [new FakeDeviceRecord(camAReconciled), new FakeDeviceRecord(camB)]
        };

        var ota1 = new OTAData("OTA1", 1000, camA, null, null, null, null, null);
        var ota2 = new OTAData("OTA2", 2000, camB, null, null, null, null, null);
        var data = MakeProfileData(mount: OnStepSerialCom5, otas: [ota1, ota2]);
        // Pre-seed mount in discovery too so only the OTA1 camera drifts.
        discovery.Mounts = [new FakeDeviceRecord(OnStepSerialCom5)];

        var (reconciled, changed) = discovery.ReconcileProfileData(data, ProfileFollow.ForSelected());

        changed.ShouldBe(true);
        reconciled.OTAs.Length.ShouldBe(2);
        reconciled.OTAs[0].Camera.ShouldBe(camAReconciled, "first OTA's camera query drifted, adopt discovered");
        reconciled.OTAs[1].Camera.ShouldBe(camB, "second OTA's camera matches exactly, unchanged");
    }

    // A Gemini focuser has no hardware identity, so its ID names the COM port, which Windows numbers by USB socket (#1744).
    private static Uri GeminiFocuser(string port, string query = "")
        => new Uri($"Focuser://GeminiFocuserDevice/GeminiFocuser_{port}?port=serial:{port}{query}#Gemini Focuser Pro on {port}");

    private static ProfileData WithFocusers(params Uri?[] focusers)
        => MakeProfileData(mount: OnStepSerialCom5, otas: [.. focusers.Select((f, i) => new OTAData($"OTA{i + 1}", 1000, new Uri($"Camera://ZwoDevice/cam{i}"), null, f, null, null, null))]);

    [Theory]
    [InlineData("Focuser://GeminiFocuserDevice/GeminiFocuser_COM3?port=serial:COM3", "focuser://geminifocuserdevice/GeminiFocuser")]
    [InlineData("Switch://GeminiPowerBoxDevice/GeminiPowerBox_COM5?port=serial:COM5", "switch://geminipowerboxdevice/GeminiPowerBox")]
    [InlineData("Mount://SkywatcherDevice/Skywatcher_EQ6_COM4?port=serial:COM4&baud=9600&firmware=3.39", "mount://skywatcherdevice/Skywatcher_EQ6")]
    [InlineData("Mount://IOptronDevice/SkyGuider-Pro_ttyUSB0?port=serial:ttyUSB0&firmware=210101", "mount://ioptrondevice/SkyGuider-Pro")]
    [InlineData("Mount://IOptronDevice/SkyGuider-Pro_usb-0403-6001-A10MOSEFA?port=serial:COM14&portIdentity=device&portKey=usb%3A0403%3A6001%3AA10MOSEFA", "mount://ioptrondevice/SkyGuider-Pro")]
    [InlineData("Mount://OnStepDevice/OnStep_1_abc-uuid?port=serial:COM5", null)]
    [InlineData("Camera://ZwoDevice/cam123?gain=100", null)]
    public void AModelKeyIsTheIdWithItsPortTakenOut(string uri, string? model)
        => new Uri(uri).ModelKey.ShouldBe(model);

    [Fact]
    public void AFocuserThatMovedToAnotherPortIsFollowedAndKeepsItsSettings()
    {
        var discovery = new StubDiscovery { Mounts = [new FakeDeviceRecord(OnStepSerialCom5)], Focusers = [new FakeDeviceRecord(GeminiFocuser("COM4"))] };

        var (reconciled, changed) = discovery.ReconcileProfileData(WithFocusers(GeminiFocuser("COM3", "&focuserBacklashIn=40")), ProfileFollow.ForSelected());

        changed.ShouldBeTrue();
        var focuser = reconciled.OTAs[0].Focuser.ShouldNotBeNull();
        focuser.DeviceKey.ShouldBe(GeminiFocuser("COM4").DeviceKey);
        var query = System.Web.HttpUtility.ParseQueryString(focuser.Query);
        query["port"].ShouldBe("serial:COM4");
        query["focuserBacklashIn"].ShouldBe("40", "the user's keys travel with the device");
        focuser.Fragment.ShouldContain("COM4");
    }

    [Fact]
    public void AFocuserStillOnItsPortIsNotMovedEvenWithAnotherOfItsModelAbout()
    {
        var discovery = new StubDiscovery { Mounts = [new FakeDeviceRecord(OnStepSerialCom5)], Focusers = [new FakeDeviceRecord(GeminiFocuser("COM3")), new FakeDeviceRecord(GeminiFocuser("COM4"))] };
        var data = WithFocusers(GeminiFocuser("COM3"));

        var (reconciled, changed) = discovery.ReconcileProfileData(data, ProfileFollow.ForSelected());

        changed.ShouldBeFalse();
        reconciled.OTAs[0].Focuser.ShouldBe(GeminiFocuser("COM3"));
    }

    [Fact]
    public void TwoUnclaimedFocusersOfTheModelAreNotGuessedBetween()
    {
        var discovery = new StubDiscovery { Mounts = [new FakeDeviceRecord(OnStepSerialCom5)], Focusers = [new FakeDeviceRecord(GeminiFocuser("COM4")), new FakeDeviceRecord(GeminiFocuser("COM6"))] };

        var (reconciled, changed) = discovery.ReconcileProfileData(WithFocusers(GeminiFocuser("COM3")), ProfileFollow.ForSelected());

        changed.ShouldBeFalse();
        reconciled.OTAs[0].Focuser.ShouldBe(GeminiFocuser("COM3"));
    }

    /// <summary>
    /// Two OTAs, each with a Gemini focuser: the first stayed on COM3, the second moved from COM4 to COM5. The one still on
    /// COM3 belongs to the first OTA, so the second takes the only one left and never the first OTA's.
    /// </summary>
    [Fact]
    public void AFocuserAnotherSlotHasIsNeverTakenByAMovedOne()
    {
        var discovery = new StubDiscovery { Mounts = [new FakeDeviceRecord(OnStepSerialCom5)], Focusers = [new FakeDeviceRecord(GeminiFocuser("COM3")), new FakeDeviceRecord(GeminiFocuser("COM5"))] };

        var (reconciled, changed) = discovery.ReconcileProfileData(WithFocusers(GeminiFocuser("COM3"), GeminiFocuser("COM4")), ProfileFollow.ForSelected());

        changed.ShouldBeTrue();
        reconciled.OTAs[0].Focuser.ShouldBe(GeminiFocuser("COM3"));
        reconciled.OTAs[1].Focuser.ShouldNotBeNull().DeviceKey.ShouldBe(GeminiFocuser("COM5").DeviceKey);
    }

    [Fact]
    public void TwoMovedFocusersOfOneModelAreLeftAlone()
    {
        var discovery = new StubDiscovery { Mounts = [new FakeDeviceRecord(OnStepSerialCom5)], Focusers = [new FakeDeviceRecord(GeminiFocuser("COM5")), new FakeDeviceRecord(GeminiFocuser("COM6"))] };
        var data = WithFocusers(GeminiFocuser("COM3"), GeminiFocuser("COM4"));

        var (reconciled, changed) = discovery.ReconcileProfileData(data, ProfileFollow.ForSelected());

        changed.ShouldBeFalse("which unit went where cannot be told without #783's fingerprint");
        reconciled.ShouldBe(data);
    }

    /// <summary>A Gemini focuser on a port whose own identity discovery noted (#1090), with the id discovery gives it there:
    /// the USB bridge's serial or the socket in place of the COM name (<see cref="Lib.Devices.Discovery.SerialPortIdentity.IdSuffixOf"/>).</summary>
    private static Uri GeminiFocuserOn(string port, string identity, string portKey, string query = "")
    {
        var suffix = Lib.Devices.Discovery.SerialPortIdentity.IdSuffixOf(identity, portKey) ?? port;
        return new Uri($"Focuser://GeminiFocuserDevice/GeminiFocuser_{suffix}?port=serial:{port}&portIdentity={identity}&portKey={Uri.EscapeDataString(portKey)}{query}#Gemini Focuser Pro on {port}");
    }

    /// <summary>
    /// The case the model rule must refuse (<see cref="TwoMovedFocusersOfOneModelAreLeftAlone"/>), made certain by the USB bridges:
    /// two identical focusers on adapters with serial numbers swapped COM ports, and each slot keeps ITS adapter, since the id is
    /// the adapter's (#1090 step 2) and the identity match takes it.
    /// </summary>
    [Fact]
    public void TwoMovedFocusersOnSerialNumberedCablesEachFollowTheirOwnCable()
    {
        var discovery = new StubDiscovery
        {
            Mounts = [new FakeDeviceRecord(OnStepSerialCom5)],
            Focusers = [new FakeDeviceRecord(GeminiFocuserOn("COM6", "device", "usb:0403:6001:BBB")), new FakeDeviceRecord(GeminiFocuserOn("COM5", "device", "usb:0403:6001:AAA"))],
        };
        var data = WithFocusers(GeminiFocuserOn("COM3", "device", "usb:0403:6001:AAA", "&focuserBacklashIn=40"), GeminiFocuserOn("COM4", "device", "usb:0403:6001:BBB"));

        var (reconciled, changed) = discovery.ReconcileProfileData(data, ProfileFollow.ForSelected());

        changed.ShouldBeTrue();
        var first = reconciled.OTAs[0].Focuser.ShouldNotBeNull();
        first.DeviceKey.ShouldBe(GeminiFocuserOn("COM5", "device", "usb:0403:6001:AAA").DeviceKey, "the slot whose adapter is AAA keeps AAA");
        var query = System.Web.HttpUtility.ParseQueryString(first.Query);
        query["port"].ShouldBe("serial:COM5", "now on COM5");
        query["focuserBacklashIn"].ShouldBe("40", "the user's keys travel with the device");
        System.Web.HttpUtility.ParseQueryString(reconciled.OTAs[1].Focuser.ShouldNotBeNull().Query)["port"].ShouldBe("serial:COM6", "and BBB is on COM6");
    }

    /// <summary>
    /// A focuser with no USB serial keeps its id while it stays in its socket, whatever COM number Windows hands it (#2040); moved
    /// to another socket with another of its model about, the model rule cannot tell them apart and refuses.
    /// </summary>
    [Fact]
    public void ASocketKeyedFocuserKeepsItsIdOnANewComNumberAndIsNotGuessedAfterASocketMove()
    {
        var stored = GeminiFocuserOn("COM3", "socket", "socket:USB(3)");
        var sameSocket = new StubDiscovery { Mounts = [new FakeDeviceRecord(OnStepSerialCom5)], Focusers = [new FakeDeviceRecord(GeminiFocuserOn("COM7", "socket", "socket:USB(3)"))] };
        var otherSockets = new StubDiscovery
        {
            Mounts = [new FakeDeviceRecord(OnStepSerialCom5)],
            Focusers = [new FakeDeviceRecord(GeminiFocuserOn("COM5", "socket", "socket:USB(4)")), new FakeDeviceRecord(GeminiFocuserOn("COM6", "socket", "socket:USB(5)"))],
        };

        var (renumbered, _) = sameSocket.ReconcileProfileData(WithFocusers(stored), ProfileFollow.ForSelected());
        var (moved, movedChanged) = otherSockets.ReconcileProfileData(WithFocusers(stored), ProfileFollow.ForSelected());

        System.Web.HttpUtility.ParseQueryString(renumbered.OTAs[0].Focuser.ShouldNotBeNull().Query)["port"].ShouldBe("serial:COM7", "the same socket is the same id");
        DeviceBase.DisplayNameOf(renumbered.OTAs[0].Focuser.ShouldNotBeNull()).ShouldBe("Gemini Focuser Pro on COM7", "and its name says where it is now, not where it was");
        movedChanged.ShouldBeFalse();
        moved.OTAs[0].Focuser.ShouldBe(stored);
    }

    /// <summary>
    /// Step 2 of #1090: on a serial-numbered cable the id ends in the cable, so a mount found on another COM port is the SAME
    /// device: the identity match takes it, keeping the user's keys, with no model guess needed.
    /// </summary>
    [Fact]
    public void ACableKeyedMountOnANewComPortIsTheSameDevice()
    {
        static Uri Sgp(string port, string query = "")
            => new Uri($"Mount://IOptronDevice/SkyGuider-Pro_usb-0403-6001-A10MOSEFA?port=serial:{port}&portIdentity=device&portKey=usb%3A0403%3A6001%3AA10MOSEFA&firmware=170518{query}#iOptron SkyGuider Pro (170518) on {port}");
        var discovery = new StubDiscovery { Mounts = [new FakeDeviceRecord(Sgp("COM15"))] };

        var resolved = discovery.ReconcileUri(Sgp("COM14", "&latitude=-33.9"));

        resolved.DeviceKey.ShouldBe(Sgp("COM15").DeviceKey);
        var query = System.Web.HttpUtility.ParseQueryString(resolved.Query);
        query["port"].ShouldBe("serial:COM15", "the port is transport and follows the discovery");
        query["latitude"].ShouldBe("-33.9", "the user's keys are kept");
    }

    /// <summary>The notes are transport state: a re-discovery's port identity replaces the stored one, never the reverse.</summary>
    [Fact]
    public void ARediscoveryRefreshesThePortIdentityNotes()
    {
        // The same id both times (a port with nothing better than its name keeps its COM id), so only the notes differ.
        var stored = GeminiFocuser("COM3", "&portIdentity=device&portKey=usb%3A0403%3A6001%3AAAA&focuserBacklashIn=40");
        var discovery = new StubDiscovery { Focusers = [new FakeDeviceRecord(GeminiFocuser("COM3", "&portIdentity=socket&portKey=socket%3AUSB(3)"))] };

        var query = System.Web.HttpUtility.ParseQueryString(discovery.ReconcileUri(stored).Query);

        query["portIdentity"].ShouldBe("socket");
        query["portKey"].ShouldBe("socket:USB(3)");
        query["focuserBacklashIn"].ShouldBe("40");
    }

    private static ProfileData MakeProfileData(Uri mount, ImmutableArray<OTAData>? otas = null)
        => new ProfileData(
            Mount: mount,
            Guider: new Uri("Guider://NoneDevice/none"),
            OTAs: otas ?? []);

    /// <summary>
    /// Minimal <see cref="IDeviceDiscovery"/> stub. Returns per-type fixed lists so tests
    /// can seed discovery results for mount, camera, etc. independently.
    /// </summary>
    internal sealed class StubDiscovery : IDeviceDiscovery
    {
        public IReadOnlyList<DeviceBase> Mounts { get; set; } = [];
        public IReadOnlyList<DeviceBase> Cameras { get; set; } = [];
        public IReadOnlyList<DeviceBase> FilterWheels { get; set; } = [];
        public IReadOnlyList<DeviceBase> Focusers { get; set; } = [];

        // Back-compat alias for existing tests.
        public IReadOnlyList<DeviceBase> MountDevices { set => Mounts = value; }

        public IEnumerable<DeviceType> RegisteredDeviceTypes => [DeviceType.Mount, DeviceType.Camera, DeviceType.FilterWheel, DeviceType.Focuser];

        public IEnumerable<DeviceBase> RegisteredDevices(DeviceType deviceType) => deviceType switch
        {
            DeviceType.Mount => Mounts,
            DeviceType.Camera => Cameras,
            DeviceType.FilterWheel => FilterWheels,
            DeviceType.Focuser => Focusers,
            _ => []
        };

        public ValueTask DiscoverAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DiscoverOnlyDeviceType(DeviceType type, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    /// <summary>
    /// Minimal <see cref="DeviceBase"/> that exposes only its URI; enough for
    /// reconciliation which only reads <c>DeviceUri</c>.
    /// </summary>
    internal sealed record FakeDeviceRecord(Uri DeviceUri) : DeviceBase(DeviceUri);
}
