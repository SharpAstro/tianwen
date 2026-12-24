using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SharpAstro.Serial;
using Shouldly;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Discovery;
using TianWen.Lib.Devices.Gemini;
using TianWen.Lib.Devices.IOptron;
using TianWen.Lib.Devices.Meade;
using TianWen.Lib.Devices.OnStep;
using TianWen.Lib.Devices.QHYCCD;
using TianWen.Lib.Devices.Skywatcher;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A stored serial device is opened on the port that has its port's own key now, never on a name that is another device's by now
/// (#784, <see cref="StoredSerialPort"/>): on Linux <c>ttyUSB0</c> is whatever was plugged in first.
/// </summary>
[Collection("Device")]
public class StoredSerialPortTests(ITestOutputHelper output)
{
    /// <summary>What the id of a stored device ends in.</summary>
    public enum IdEndsIn
    {
        /// <summary>The port's own key: <c>GeminiFocuser_socket-1a2b3c4d</c>.</summary>
        Key,

        /// <summary>The port's name, beside a key two ports reported when it was found: <c>GeminiFocuser_/dev/ttyUSB0</c>.</summary>
        PortName,

        /// <summary>Nothing of the port, the id names the hardware itself: an OnStep's UUID.</summary>
        Hardware,
    }

    /// <summary>
    /// The rule, cell by cell. The device was found on <paramref name="storedPort"/> with the key <c>A</c>; <paramref name="listed"/> is
    /// what there is now, as <c>name=key</c>, a port that has only its name as <c>name=</c>. No <paramref name="opened"/> is a refusal.
    /// </summary>
    [Theory]
    // The key is all that names the device: it is opened wherever its key is, and never on another device's port.
    [InlineData(IdEndsIn.Key, "ttyUSB0", "ttyUSB0=A ttyUSB1=B", "ttyUSB0")]
    [InlineData(IdEndsIn.Key, "ttyUSB0", "ttyUSB0=B ttyUSB1=A", "ttyUSB1")]
    [InlineData(IdEndsIn.Key, "ttyUSB0", "ttyUSB0=B", null)]
    [InlineData(IdEndsIn.Key, "ttyACM0", "ttyACM0=B", null)]
    // Nothing says its old name is another device's: that name is tried, and the open says what is wrong with it.
    [InlineData(IdEndsIn.Key, "ttyUSB0", "ttyUSB1=B", "ttyUSB0")]
    [InlineData(IdEndsIn.Key, "ttyUSB0", "ttyUSB0=", "ttyUSB0")]
    [InlineData(IdEndsIn.Key, "ttyUSB0", "", "ttyUSB0")]
    // Two adapters of one serial number: the stored name tells them apart as long as it is one of theirs.
    [InlineData(IdEndsIn.Key, "ttyUSB0", "ttyUSB0=A ttyUSB1=A", "ttyUSB0")]
    [InlineData(IdEndsIn.Key, "ttyUSB0", "ttyUSB0=B ttyUSB1=A ttyUSB2=A", null)]
    // A COM number stays with its socket, so it is never refused, but the key still finds a renumbered one.
    [InlineData(IdEndsIn.Key, "COM3", "COM3=B", "COM3")]
    [InlineData(IdEndsIn.Key, "COM3", "COM3=B COM4=A", "COM4")]
    // The id names the mount, so in another socket it is still this device, and may well have its old name again: nothing is refused.
    [InlineData(IdEndsIn.Hardware, "ttyUSB0", "ttyUSB0=B ttyUSB1=A", "ttyUSB1")]
    [InlineData(IdEndsIn.Hardware, "ttyUSB0", "ttyUSB0=B", "ttyUSB0")]
    // The key was two ports' when the device was found, so whichever has it now may be the other unit.
    [InlineData(IdEndsIn.PortName, "ttyUSB0", "ttyUSB0=B ttyUSB1=A", "ttyUSB0")]
    [InlineData(IdEndsIn.PortName, "ttyUSB0", "ttyUSB0=B", "ttyUSB0")]
    public void AStoredDeviceIsOpenedWhereItsKeyIsNow(IdEndsIn idEndsIn, string storedPort, string listed, string? opened)
    {
        var device = Stored(idEndsIn, storedPort, "socket", "socket:A");
        var ports = Listed(listed);

        if (opened is null)
        {
            Should.Throw<SerialPortTakenException>(() => StoredSerialPort.ToOpen(device, "Focuser", Full(storedPort), ports))
                .PortName.ShouldBe($"/dev/{storedPort}");
        }
        else
        {
            StoredSerialPort.ToOpen(device, "Focuser", Full(storedPort), ports).ShouldBe(Full(opened));
        }
    }

    [Theory]
    [InlineData("socket", "socket:A", "ttyUSB0=B",
        "Focuser is not in the USB socket it was found in, and /dev/ttyUSB0 is another device now. Plug it back in there, or run Discover to find it.")]
    [InlineData("device", "usb:0403:6001:AAA", "ttyUSB0=B",
        "Focuser is not plugged in, and /dev/ttyUSB0 is another device now. Plug it in, or run Discover if it has another cable.")]
    [InlineData("socket", "socket:A", "ttyUSB0=B ttyUSB1=A ttyUSB2=A",
        "Focuser was not opened: /dev/ttyUSB0 is another device now, and more than one port has its key. Run Discover and choose it again.")]
    public void ARefusalSaysWhatHappenedAndWhatToDo(string kind, string key, string listed, string message)
        => Should.Throw<SerialPortTakenException>(() => StoredSerialPort.ToOpen(Stored(IdEndsIn.Key, "ttyUSB0", kind, key), "Focuser", Full("ttyUSB0"), Listed(listed)))
            .Message.ShouldBe(message);

    /// <summary>
    /// The case it is for: two identical focusers with no serial number, unplugged and plugged into the same USB sockets again in the
    /// other order. Linux has given them each other's name, and each stored device still opens its own focuser.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task TwoFocusersPluggedInAgainInTheOtherOrderAreEachOpenedAsThemselves()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new LinuxHost(output);
        host.Plug("left", position: 11_111);
        host.Plug("right", position: 22_222);
        var (left, right) = await FindBothAsync(ServiceOn(host), ct);

        host.UnplugAll();
        host.Plug("right", position: 22_222);
        host.Plug("left", position: 11_111);

        await using var leftFocuser = await ConnectAsync(host, left, ct);
        await using var rightFocuser = await ConnectAsync(host, right, ct);

        (await leftFocuser.GetPositionAsync(ct)).ShouldBe(11_111, "the focuser in the left socket, whatever its port is called now");
        (await rightFocuser.GetPositionAsync(ct)).ShouldBe(22_222);
    }

    /// <summary>Only one of the two is plugged in again, and has the other's name: that one is never moved in the other's place.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AFocuserLeftUnpluggedIsRefusedAndTheOneWithItsNameIsNotTouched()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new LinuxHost(output);
        host.Plug("left", position: 11_111);
        host.Plug("right", position: 22_222);
        var (left, right) = await FindBothAsync(ServiceOn(host), ct);

        host.UnplugAll();
        host.Plug("right", position: 22_222);

        var refusal = await Should.ThrowAsync<SerialPortTakenException>(async () => await ConnectAsync(host, left, ct));

        refusal.Message.ShouldBe("Gemini Focuser Pro on /dev/ttyUSB0 is not in the USB socket it was found in, and /dev/ttyUSB0 is another device now. "
            + "Plug it back in there, or run Discover to find it.");
        host.Opened.ShouldBeEmpty("the right one answers just as the left one does, so it must not even be asked");
        await using var rightFocuser = await ConnectAsync(host, right, ct);
        (await rightFocuser.GetPositionAsync(ct)).ShouldBe(22_222, "and it still works as itself");
    }

    /// <summary>
    /// A Discover keeps a connected device's match by its port being in use. Its driver opened it under the name of today, so by the
    /// name of its match it was dropped from the list, and the other one, which has that name now, was listed twice.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task ADiscoverWhileOneIsConnectedListsBothOnceUnderTheirNamesOfToday()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new LinuxHost(output);
        host.Plug("left", position: 11_111);
        host.Plug("right", position: 22_222);
        var service = ServiceOn(host);
        var (left, right) = await FindBothAsync(service, ct);
        host.UnplugAll();
        host.Plug("right", position: 22_222);
        host.Plug("left", position: 11_111);
        await using var leftFocuser = await ConnectAsync(host, left, ct);

        await service.ProbeAllAsync(ct);

        service.ResultsFor(FocuserProbe.ProbeName).Select(m => (m.DeviceUri.DeviceKey, m.Port, DeviceBase.DisplayNameOf(m.DeviceUri))).ShouldBe(
        [
            (left.DeviceKey, "serial:/dev/ttyUSB1", "Gemini Focuser Pro on /dev/ttyUSB1"),
            (right.DeviceKey, "serial:/dev/ttyUSB0", "Gemini Focuser Pro on /dev/ttyUSB0"),
        ], ignoreOrder: true);
        leftFocuser.Connected.ShouldBeTrue("and the connected one was left alone");
    }

    /// <summary>One is not plugged in, and the other is connected under its name: the one that is not there is not listed on the other's port.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ADiscoverDoesNotListAnUnpluggedOneOnThePortTheOtherHasOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new LinuxHost(output);
        host.Plug("left", position: 11_111);
        host.Plug("right", position: 22_222);
        var service = ServiceOn(host);
        var (_, right) = await FindBothAsync(service, ct);
        host.UnplugAll();
        host.Plug("right", position: 22_222);
        await using var rightFocuser = await ConnectAsync(host, right, ct);

        await service.ProbeAllAsync(ct);

        service.ResultsFor(FocuserProbe.ProbeName).Select(m => (m.DeviceUri.DeviceKey, m.Port)).ShouldBe([(right.DeviceKey, "serial:/dev/ttyUSB0")]);
    }

    /// <summary>A profile's device is looked for on the port it is on now, so it is found at the first look and no other probe asks that port.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AProfilesDeviceIsVerifiedOnThePortItIsOnNow()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new LinuxHost(output);
        host.Plug("left", position: 11_111);
        host.Plug("right", position: 22_222);
        var (left, _) = await FindBothAsync(ServiceOn(host), ct);
        host.UnplugAll();
        host.Plug("right", position: 22_222);
        host.Plug("left", position: 11_111);
        var other = new ProbeThatFindsNothing();

        await ServiceOn(host, new Pinned(new PinnedSerialPort(Full("ttyUSB0"), left)), other).ProbeAllAsync(ct);

        other.Asked.ShouldBe(["serial:/dev/ttyUSB0"], "the left focuser was found on ttyUSB1 at once; only the right one's port was still unknown");
    }

    /// <summary>
    /// Only the right focuser is plugged in, under the name that others of the profile had. They are not looked for on its port, where
    /// each would open it at the same time as the right one's own check.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData("left")]
    [InlineData("left right")]
    // A mount is never refused, so what keeps it off this port is that the port has the right focuser's key.
    [InlineData("mount right")]
    public async Task APortIsOpenedOnceWhoeverElseInTheProfileHadItsName(string profile)
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new LinuxHost(output);
        host.Plug("left", position: 11_111);
        host.Plug("right", position: 22_222);
        var (left, right) = await FindBothAsync(ServiceOn(host), ct);
        host.UnplugAll();
        host.Plug("right", position: 22_222);
        host.Opened.Clear();
        var pinned = profile.Split(' ').Select(name => name switch
        {
            "left" => new PinnedSerialPort(Full("ttyUSB0"), left),
            "right" => new PinnedSerialPort(Full("ttyUSB1"), right),
            _ => new PinnedSerialPort(Full("ttyUSB0"), Stored(IdEndsIn.Hardware, "ttyUSB0", "socket", "socket:mount")),
        });
        var service = ServiceOn(host, new Pinned([.. pinned]), new ProbeThatFindsNothing(nameof(OnStepDevice)));

        await service.ProbeAllAsync(ct);

        host.Opened.ToArray().ShouldBe(["serial:/dev/ttyUSB0"]);
        service.ResultsFor(FocuserProbe.ProbeName).ShouldHaveSingleItem().DeviceUri.DeviceKey.ShouldBe(right.DeviceKey);
    }

    /// <summary>
    /// Every serial family asks for its port the same way, and every driver lets a refusal through as it is: five of them answered any
    /// failed open with "Could not connect to device", which tells nobody to plug it back in.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(nameof(GeminiFocuserDevice), DeviceType.Focuser)]
    [InlineData(nameof(GeminiDevice), DeviceType.CoverCalibrator)]
    [InlineData(nameof(GeminiPowerBoxDevice), DeviceType.Switch)]
    [InlineData(nameof(IOptronDevice), DeviceType.Mount)]
    [InlineData(nameof(MeadeDevice), DeviceType.Mount)]
    [InlineData(nameof(OnStepDevice), DeviceType.Mount)]
    [InlineData(nameof(SkywatcherDevice), DeviceType.Mount)]
    [InlineData(nameof(QHYDevice), DeviceType.Focuser)]
    [InlineData(nameof(QHYDevice), DeviceType.FilterWheel)]
    public async Task EveryFamilyIsOpenedWhereItsKeyIsAndRefusedOnAnotherDevicesPort(string family, DeviceType type)
    {
        var ct = TestContext.Current.CancellationToken;
        var uri = Stored(IdEndsIn.Key, "ttyUSB0", "socket", "socket:A", $"{type}://{family}/Model");
        DeviceBase device = family switch
        {
            nameof(GeminiFocuserDevice) => new GeminiFocuserDevice(uri),
            nameof(GeminiDevice) => new GeminiDevice(uri),
            nameof(GeminiPowerBoxDevice) => new GeminiPowerBoxDevice(uri),
            nameof(IOptronDevice) => new IOptronDevice(uri),
            nameof(MeadeDevice) => new MeadeDevice(uri),
            nameof(OnStepDevice) => new OnStepDevice(uri),
            nameof(SkywatcherDevice) => new SkywatcherDevice(uri),
            nameof(QHYDevice) => new QHYDevice(uri),
            _ => throw new ArgumentOutOfRangeException(nameof(family), family, "no such family here"),
        };
        var host = new HostWithNothingBehindItsPorts(output) { Ports = Listed("ttyUSB0=B ttyUSB1=A") };
        device.TryInstantiateDriver<IDeviceDriver>(host.BuildServiceProvider(), out var made).ShouldBeTrue();
        await using var driver = made.ShouldNotBeNull();

        await Should.ThrowAsync<Exception>(async () => await driver.ConnectAsync(ct));
        host.Opened.ToArray().ShouldBe(["serial:/dev/ttyUSB1"], "it is on ttyUSB1 now");

        host.Opened.Clear();
        host.Ports = Listed("ttyUSB0=B");
        (await Should.ThrowAsync<SerialPortTakenException>(async () => await driver.ConnectAsync(ct))).Message.ShouldContain("Plug it back in there");
        host.Opened.ShouldBeEmpty("ttyUSB0 is another device's");
        driver.Connected.ShouldBeFalse();
    }

    /// <summary>A family added later has to ask <c>DeviceBase.SerialPortToOpen</c> too: the port on its URI is only where it was found.</summary>
    [Fact]
    public void NoDeviceOpensThePortItsUriNamesWithoutAskingWhereItIsNow()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            return;
        }

        var sep = Path.DirectorySeparatorChar;
        var openers = new[] { "TianWen.Lib", "TianWen.Devices.Native" }
            .SelectMany(project => FileEnumeration.EnumerateFiles(Path.Combine(root, project), [".cs"], recursive: true))
            .Where(f => !f.Contains($"{sep}bin{sep}", StringComparison.Ordinal) && !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal))
            .Select(f => (File: Path.GetFileName(f), Text: File.ReadAllText(f)))
            .Where(static f => f.Text.Contains("await external.OpenSerialDeviceAsync(", StringComparison.Ordinal))
            .ToArray();

        openers.ShouldNotBeEmpty("or this looks for a call nobody makes any more");
        openers.Where(static f => !f.Text.Contains("SerialPortToOpen(", StringComparison.Ordinal)).Select(static f => f.File).ShouldBeEmpty();
    }

    /// <summary>
    /// A port a person types is the port to open, whatever a discovery noted for the one before it, and only until a Discover finds the
    /// device again. An id that ends in its port's key is recognised by the noted key alone, so without that it was never followed.
    /// </summary>
    [Theory]
    [InlineData(IdEndsIn.Key)]
    [InlineData(IdEndsIn.Hardware)]
    public void APortTypedByAPersonIsOpenedAsTypedUntilADiscoverFindsTheDevice(IdEndsIn idEndsIn)
    {
        const string model = "Mount://SkywatcherDevice/Skywatcher_EQ6-R";
        var found = Stored(idEndsIn, "ttyUSB0", "socket", "socket:A", model);

        var typed = DeviceSettingHelper.WithQueryParam(found, DeviceQueryKey.Port.Key, "/dev/ttyUSB5");

        StoredSerialPort.ToOpen(typed, "Mount", "/dev/ttyUSB5", Listed("ttyUSB0=A ttyUSB5=B")).ShouldBe(Full("ttyUSB5"), "and not where its key is");
        StoredSerialPort.ToOpen(typed, "Mount", "/dev/ttyUSB5", Listed("ttyUSB5=B")).ShouldBe(Full("ttyUSB5"), "nor refused, though it has another key");
        StoredSerialPort.ToOpen(typed, "Mount", "/dev/ttyUSB5", []).ShouldBe("/dev/ttyUSB5", "there is no such port, which the open says");

        var foundAgain = Stored(idEndsIn, "ttyUSB5", "socket", "socket:B", model);
        var discovery = new DeviceDiscoveryExtensionsTests.StubDiscovery { Mounts = [new DeviceDiscoveryExtensionsTests.FakeDeviceRecord(foundAgain)] };
        var (profile, _) = discovery.ReconcileProfileData(new ProfileData(Mount: typed, Guider: new Uri("Guider://NoneDevice/none"), OTAs: []), ProfileFollow.ForSelected());

        profile.Mount.DeviceKey.ShouldBe(foundAgain.DeviceKey);
        (profile.Mount.QueryValue(DeviceQueryKey.Port), profile.Mount.QueryValue(DeviceQueryKey.PortKey), profile.Mount.QueryValue(DeviceQueryKey.PortTyped))
            .ShouldBe((Full("ttyUSB5"), "socket:B", null));
    }

    /// <summary>The settings page writes a field that was only clicked into as well, so the port that is there already is not a typed one.</summary>
    [Fact]
    public void ThePortThatIsThereAlreadyIsNotATypedOne()
    {
        var found = Stored(IdEndsIn.Key, "ttyUSB0", "socket", "socket:A");

        DeviceSettingHelper.WithQueryParam(found, DeviceQueryKey.Port.Key, "ttyUSB0").QueryValue(DeviceQueryKey.PortTyped).ShouldBeNull();
        DeviceSettingHelper.WithQueryParam(found, DeviceQueryKey.Baud.Key, "9600").QueryValue(DeviceQueryKey.PortTyped).ShouldBeNull("another setting");
        DeviceSettingHelper.WithQueryParam(new Uri("Mount://FakeDevice/FakeMount1?port=LX200"), DeviceQueryKey.Port.Key, "SGP").QueryValue(DeviceQueryKey.PortTyped)
            .ShouldBeNull("no discovery noted a key that would be opened instead");
    }

    /// <summary>
    /// The whole way: the left focuser is moved to another USB socket and its new port typed. It is opened there, a Discover leaves it
    /// alone while it is connected, and the next one gives the profile the socket it is in, so it is found by its key again.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AFocuserInAnotherSocketIsOpenedOnItsTypedPortAndThenFollowed()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new LinuxHost(output);
        host.Plug("left", position: 11_111);
        host.Plug("right", position: 22_222);
        var service = ServiceOn(host);
        var (left, right) = await FindBothAsync(service, ct);
        host.UnplugAll();
        host.Plug("right", position: 22_222);
        host.Plug("another", position: 11_111);

        var typed = DeviceSettingHelper.WithQueryParam(left, DeviceQueryKey.Port.Key, "/dev/ttyUSB1");
        await using (var focuser = await ConnectAsync(host, typed, ct))
        {
            (await focuser.GetPositionAsync(ct)).ShouldBe(11_111);

            host.Opened.Clear();
            await service.ProbeAllAsync(ct);

            host.Opened.ToArray().ShouldBe(["serial:/dev/ttyUSB0"], "the right one's port alone: a connected device's is not probed");
            await focuser.DisconnectAsync(ct);
        }

        await service.ProbeAllAsync(ct);
        var discovery = new DeviceDiscoveryExtensionsTests.StubDiscovery
        {
            Focusers = [.. service.ResultsFor(FocuserProbe.ProbeName).Select(m => new DeviceDiscoveryExtensionsTests.FakeDeviceRecord(m.DeviceUri))],
        };
        var profile = new ProfileData(
            Mount: new Uri("Mount://NoneDevice/none"),
            Guider: new Uri("Guider://NoneDevice/none"),
            OTAs: [.. new[] { typed, right }.Select(static (f, i) => new OTAData($"OTA{i + 1}", 1000, new Uri($"Camera://ZwoDevice/cam{i}"), null, f, null, null, null))]);

        var (after, _) = discovery.ReconcileProfileData(profile, ProfileFollow.ForSelected());

        var followed = after.OTAs[0].Focuser.ShouldNotBeNull();
        followed.DeviceKey.ShouldNotBe(left.DeviceKey);
        (followed.QueryValue(DeviceQueryKey.Port), followed.QueryValue(DeviceQueryKey.PortKey), followed.QueryValue(DeviceQueryKey.PortTyped))
            .ShouldBe(("serial:/dev/ttyUSB1", "socket:another", null));
        after.OTAs[1].Focuser.ShouldNotBeNull().DeviceKey.ShouldBe(right.DeviceKey);

        host.UnplugAll();
        host.Plug("another", position: 11_111);
        host.Plug("right", position: 22_222);
        await using var again = await ConnectAsync(host, followed, ct);
        (await again.GetPositionAsync(ct)).ShouldBe(11_111, "found by its key again, now that the names have changed places");
    }

    // ---- helpers -----------------------------------------------------------

    /// <summary>A port's name as the enumeration gives it.</summary>
    private static string Full(string port) => port.StartsWith("tty", StringComparison.Ordinal) ? $"serial:/dev/{port}" : $"serial:{port}";

    private static IReadOnlyList<ListedSerialPort> Listed(string ports)
        => [.. ports.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(static p => p.Split('=')).Select(static p => new ListedSerialPort(Full(p[0]),
            p[1].Length > 0 ? new SerialPortIdentity(SerialIdentityKind.Socket, $"socket:{p[1]}") : new SerialPortIdentity(SerialIdentityKind.PortName, $"name:{p[0]}")))];

    /// <summary>A device as a discovery stored it, found on <paramref name="port"/> with <paramref name="key"/>.</summary>
    private static Uri Stored(IdEndsIn idEndsIn, string port, string kind, string key, string model = "Focuser://GeminiFocuserDevice/GeminiFocuser")
    {
        var id = idEndsIn switch
        {
            IdEndsIn.Key => $"{model}_{SerialPortIdentity.IdSuffixOf(kind, key)}",
            IdEndsIn.PortName => $"{model}_{ISerialConnection.RemoveProtoPrrefix(Full(port))}",
            _ => "Mount://OnStepDevice/0a1b2c3d-0000-4000-8000-000000000001",
        };
        return new Uri($"{id}?port={Uri.EscapeDataString(Full(port))}&portIdentity={kind}&portKey={Uri.EscapeDataString(key)}#Stored on {ISerialConnection.RemoveProtoPrrefix(Full(port))}");
    }

    /// <summary>A discovery with the focuser's probe, and before it <paramref name="asksFirst"/>, since a port that matched is asked nothing more.</summary>
    private static SerialProbeService ServiceOn(FakeExternal host, IPinnedSerialPortsProvider? pinned = null, params ISerialProbe[] asksFirst)
        => new(host.TimeProvider, host, NullLogger<SerialProbeService>.Instance, [.. asksFirst, new FocuserProbe()], pinned);

    /// <summary>The two focusers as a discovery finds them, the left one plugged in first.</summary>
    private static async Task<(Uri Left, Uri Right)> FindBothAsync(SerialProbeService service, CancellationToken cancellationToken)
    {
        await service.ProbeAllAsync(cancellationToken);
        var found = service.ResultsFor(FocuserProbe.ProbeName).OrderBy(static m => m.Port, StringComparer.Ordinal).Select(static m => m.DeviceUri).ToArray();
        found.Length.ShouldBe(2);
        found.All(static u => u.DeviceKey.Contains("/GeminiFocuser_socket-", StringComparison.Ordinal)).ShouldBeTrue("each is known by its socket");
        return (found[0], found[1]);
    }

    private static async Task<IFocuserDriver> ConnectAsync(LinuxHost host, Uri stored, CancellationToken cancellationToken)
    {
        host.Opened.Clear();
        new GeminiFocuserDevice(stored).TryInstantiateDriver<IFocuserDriver>(host.BuildServiceProvider(), out var driver).ShouldBeTrue();
        var focuser = driver.ShouldNotBeNull();
        await focuser.ConnectAsync(cancellationToken);
        return focuser;
    }

    /// <summary>
    /// A Linux computer with a Gemini focuser in some of its USB sockets, each known by the position it answers. A port is named in
    /// the order the devices were plugged in, whichever socket that was.
    /// </summary>
    private sealed class LinuxHost(ITestOutputHelper output) : FakeExternal(output)
    {
        private readonly List<(string Port, string Socket, int Position)> _plugged = [];
        private readonly ConcurrentDictionary<string, ISerialConnection> _connections = new();

        public ConcurrentQueue<string> Opened { get; } = new();

        public void Plug(string socket, int position) => _plugged.Add((Full($"ttyUSB{_plugged.Count}"), socket, position));

        public void UnplugAll()
        {
            _plugged.Clear();
            _connections.Clear();
        }

        public override IReadOnlyList<ListedSerialPort> ListSerialPorts()
            => [.. _plugged.Select(static p => new ListedSerialPort(p.Port, new SerialPortIdentity(SerialIdentityKind.Socket, $"socket:{p.Socket}")))];

        public override IReadOnlyList<string> EnumerateAvailableSerialPorts(ResourceLock _) => [.. _plugged.Select(static p => p.Port).Where(p => !IsSerialPortInUse(p))];

        public override SerialPortIdentity? SerialPortIdentityOf(string port) => ListSerialPorts().Where(p => p.Port == port).Select(static p => (SerialPortIdentity?)p.Identity).FirstOrDefault();

        public override bool IsSerialPortInUse(string port) => _connections.TryGetValue(port, out var connection) && connection.IsOpen;

        public override ValueTask<ISerialConnection> OpenSerialDeviceAsync(string address, int baud, Encoding encoding, bool assertControlLines = false, CancellationToken cancellationToken = default)
        {
            Opened.Enqueue(address);
            foreach (var (port, _, position) in _plugged)
            {
                if (port == address)
                {
                    return ValueTask.FromResult(_connections[address] = new FakeGeminiFocuserSerialDevice { Position = position });
                }
            }

            throw new SerialPortNotFoundException(address);
        }
    }

    /// <summary>A host that lists ports, notes which one a driver opens, and has nothing to open there.</summary>
    private sealed class HostWithNothingBehindItsPorts(ITestOutputHelper output) : FakeExternal(output)
    {
        public IReadOnlyList<ListedSerialPort> Ports { get; set; } = [];

        public ConcurrentQueue<string> Opened { get; } = new();

        public override IReadOnlyList<ListedSerialPort> ListSerialPorts() => Ports;

        public override ValueTask<ISerialConnection> OpenSerialDeviceAsync(string address, int baud, Encoding encoding, bool assertControlLines = false, CancellationToken cancellationToken = default)
        {
            Opened.Enqueue(address);
            throw new SerialPortNotFoundException(address);
        }
    }

    /// <summary>
    /// The focuser's own probe without its wait for the board to boot: that wait moves the fake clock, which would run the budget of a
    /// port probed at the same time.
    /// </summary>
    private sealed class FocuserProbe : ISerialProbe
    {
        public const string ProbeName = "GeminiFocuser";

        private readonly GeminiFocuserSerialProbe _probe = new();

        public string Name => ProbeName;
        public int BaudRate => _probe.BaudRate;
        public TimeSpan Budget => TimeSpan.FromSeconds(1);
        public IReadOnlyCollection<string> MatchesDeviceHosts => _probe.MatchesDeviceHosts;

        public ValueTask<SerialProbeMatch?> ProbeAsync(string port, ISerialConnection conn, CancellationToken cancellationToken) => _probe.ProbeAsync(port, conn, cancellationToken);
    }

    /// <summary>Another family's probe, which finds nothing and notes the ports it was asked about; <paramref name="hosts"/> are the devices it verifies.</summary>
    private sealed class ProbeThatFindsNothing(params string[] hosts) : ISerialProbe
    {
        private readonly ConcurrentDictionary<string, byte> _asked = new();

        public string[] Asked => [.. _asked.Keys];

        public string Name => "Other";
        public int BaudRate => GeminiFocuserProtocol.Baud;
        public TimeSpan Budget => TimeSpan.FromSeconds(1);
        public IReadOnlyCollection<string> MatchesDeviceHosts => hosts;

        public ValueTask<SerialProbeMatch?> ProbeAsync(string port, ISerialConnection conn, CancellationToken cancellationToken)
        {
            _asked.TryAdd(port, 0);
            return ValueTask.FromResult<SerialProbeMatch?>(null);
        }
    }

    private sealed class Pinned(params PinnedSerialPort[] pinned) : IPinnedSerialPortsProvider
    {
        public ValueTask<IReadOnlyList<PinnedSerialPort>> GetPinnedPortsAsync(CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<PinnedSerialPort>>(pinned);
    }
}
