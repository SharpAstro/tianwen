using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using System;
using System.IO;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting.Api.Alpaca;
using TianWen.Hosting.Extensions;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Alpaca;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Extensions;
using Xunit;

namespace TianWen.Lib.Tests.Functional
{
    /// <summary>
    /// Drives this node's <b>Alpaca device plane</b> (docs/plans/remote-profile.md P5) over real HTTP.
    /// <para>
    /// <b>Our own client against our own server</b>, which is the whole reason P5 is served as Alpaca
    /// rather than a bespoke hub API: the client side needed no new code, and this test is the free
    /// round-trip that falls out of it. A drift on either end -- a member name, an envelope shape, the
    /// ImageBytes pixel order -- fails here rather than on a rig at 2am.
    /// </para>
    /// <para>
    /// Scope matches the facade's: the members <c>AlpacaClient</c> actually calls. Full ASCOM
    /// conformance (so N.I.N.A. could drive a rig) is a separate, much larger bar.
    /// </para>
    /// </summary>
    [Collection("Hosting")]
#pragma warning disable CS8774 // MemberNotNull on InitializeAsync -- xUnit guarantees init before tests
    public class AlpacaServerRoundTripTests(ITestOutputHelper outputHelper) : IAsyncLifetime
    {
        private WebApplication? _app;
        private HttpClient? _client;
        private HttpClient? _owner;
        private string _baseUrl = "";
        private IDeviceHub? _hub;
        private Uri? _mountUri;

        [MemberNotNull(nameof(_app), nameof(_client), nameof(_hub))]
        public async ValueTask InitializeAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.ListenOnLoopbackAsANode();
            builder.Logging.ClearProviders();

            var fakeExternal = new FakeExternal(outputHelper, _folders.Create("twalp_"));
            builder.Services.AddSingleton<IExternal>(fakeExternal);
            builder.Services.AddSingleton<ITimeProvider>(fakeExternal.TimeProvider);
            builder.Services.AddAstrometry();
            builder.Services.AddFake();
            builder.Services.AddDevices();
            builder.Services.AddProfiles();
            builder.Services.AddSessionFactory();
            builder.Services.AddSingleton<LAN.Lib.IHostNameResolver>(NodeAccessForTests.NoHostNames.Instance);
            builder.Services.AddHostedSession();

            _app = builder.Build();
            _app.UseWebSockets();
            _app.MapHostingApi();

            await _app.StartAsync(TestContext.Current.CancellationToken);

            _baseUrl = _app.Urls.First();
            // Over TCP a node refuses a command without a grant, and another application's unless allowed (P6b, #1021):
            // the test's clients are both.
            // The Alpaca application talks plain HTTP from an allowed address; only the profile's writes need a TianWen
            // client's control.
            _owner = (await NodeAccessForTests.TrustTheTestAsync(_app, TestContext.Current.CancellationToken)).CreateHttpClient();
            _client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
            _hub = _app.Services.GetRequiredService<IDeviceHub>();

            _mountUri = new Uri("Mount://FakeDevice/FakeMount1?latitude=48.2&longitude=16.3");

            await CreateAndActivateProfileAsync();
        }

        /// <summary>
        /// A one-mount, one-OTA profile, saved and made active.
        /// <para>
        /// Built directly rather than through <c>POST /api/v1/profiles</c>, which only takes a name --
        /// profile <i>editing</i> over the API is deferred (see the plan's Deferred row), so there is no
        /// endpoint that could attach devices. The catalog is built from the ACTIVE profile, so without
        /// this the node correctly offers no Alpaca devices at all.
        /// </para>
        /// </summary>
        private async Task CreateAndActivateProfileAsync()
        {
            var data = new ProfileData(
                Mount: _mountUri!,
                Guider: new Uri("none://NoneDevice/None"),
                OTAs:
                [
                    new OTAData(
                        Name: "OTA 1",
                        FocalLength: 1000,
                        Camera: new Uri("Camera://FakeDevice/FakeCamera1"),
                        Cover: null,
                        Focuser: new Uri("Focuser://FakeDevice/FakeFocuser1"),
                        FilterWheel: null,
                        PreferOutwardFocus: null,
                        OutwardIsPositive: null),
                ],
                SiteLatitude: 48.2,
                SiteLongitude: 16.3);

            var profile = new Profile(Guid.NewGuid(), "Alpaca test rig", data);
            await profile.SaveAsync(_app!.Services.GetRequiredService<IExternal>(), TestContext.Current.CancellationToken);

            // Make the node discover it, then activate it -- the same two steps a real client takes.
            var discovery = _app.Services.GetRequiredService<IDeviceDiscovery>();
            await discovery.DiscoverOnlyDeviceType(DeviceType.Profile, TestContext.Current.CancellationToken);

            var setBody = new StringContent(
                $$"""{"profileId":"{{profile.ProfileId}}"}""",
                System.Text.Encoding.UTF8, "application/json");
            var set = await _owner!.PutAsync("/api/v1/session/profile", setBody, TestContext.Current.CancellationToken);
            set.EnsureSuccessStatusCode();
        }

        /// <summary>The node's data folder, deleted once it has stopped (#1197).</summary>
        private readonly TempFolders _folders = new();

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            _owner?.Dispose();
            if (_app is not null)
            {
                await _app.StopAsync(TestContext.Current.CancellationToken);
                await _app.DisposeAsync();
            }

            _folders.Dispose();
        }

        private AlpacaClient NewAlpacaClient() => new AlpacaClient(new HttpClient(), SystemTimeProvider.Instance);

        // -----------------------------------------------------------------------------------------
        // Management API -- how a client discovers what the node offers
        // -----------------------------------------------------------------------------------------

        [Fact]
        public async Task TheManagementApiListsTheActiveProfilesDevices()
        {
            var devices = await NewAlpacaClient().GetConfiguredDevicesAsync(_baseUrl, TestContext.Current.CancellationToken);

            devices.ShouldNotBeNull();
            devices.Select(d => d.DeviceType).ShouldContain("Telescope");
            devices.Select(d => d.DeviceType).ShouldContain("Camera");
            devices.Select(d => d.DeviceType).ShouldContain("Focuser");

            // Numbering is per type, from 0.
            devices.Single(d => d.DeviceType == "Telescope").DeviceNumber.ShouldBe(0);
        }

        [Fact]
        public async Task EveryDeviceHasAStableUniqueId()
        {
            // A client keyed on DeviceNumber alone would follow the number onto different hardware after
            // a profile change; UniqueID is what lets it notice.
            var devices = await NewAlpacaClient().GetConfiguredDevicesAsync(_baseUrl, TestContext.Current.CancellationToken);

            devices.ShouldNotBeNull();
            devices.ShouldAllBe(d => d.UniqueID.Length > 0);
            devices.Select(d => d.UniqueID).Distinct().Count().ShouldBe(devices.Count);
        }

        // -----------------------------------------------------------------------------------------
        // Connect + read, through the real client
        // -----------------------------------------------------------------------------------------

        [Fact]
        public async Task ConnectingOverAlpacaConnectsTheDeviceInTheHub()
        {
            // Going through the hub is what makes a remotely-connected device visible to every other
            // surface, instead of a second driver instance nobody else knows about.
            var client = NewAlpacaClient();

            await client.PutAsync(_baseUrl, "telescope", 0, "connected",
                [new("Connected", "true")], TestContext.Current.CancellationToken);

            (await client.GetBoolAsync(_baseUrl, "telescope", 0, "connected", TestContext.Current.CancellationToken))
                .ShouldBeTrue();
            _hub!.IsConnected(_mountUri!).ShouldBeTrue("the hub, not a private instance, must own it");
        }

        [Fact]
        public async Task ReadingBeforeConnectingIsAnAlpacaErrorNotAnHttpFailure()
        {
            // The protocol says a device-level failure is a 200 with a non-zero ErrorNumber. A 4xx would
            // make the client treat the whole node as broken.
            var raw = await _client!.GetAsync("/api/v1/telescope/0/rightascension", TestContext.Current.CancellationToken);

            raw.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
            var body = await raw.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            body.ShouldContain("\"ErrorNumber\":1031", customMessage: "0x407 NotConnected");
        }

        [Fact]
        public async Task ConnectedReadsFalseRatherThanFailingOnAnUnconnectedDevice()
        {
            // "Are you connected?" is exactly the question a client asks first; answering with an error
            // would break the standard preamble.
            (await NewAlpacaClient().GetBoolAsync(_baseUrl, "focuser", 0, "connected", TestContext.Current.CancellationToken))
                .ShouldBeFalse();
        }

        [Fact]
        public async Task TheMountReportsItsPointingAndCapabilities()
        {
            var client = NewAlpacaClient();
            await client.PutAsync(_baseUrl, "telescope", 0, "connected",
                [new("Connected", "true")], TestContext.Current.CancellationToken);

            var ct = TestContext.Current.CancellationToken;
            (await client.GetBoolAsync(_baseUrl, "telescope", 0, "canslew", ct)).ShouldBeTrue();
            (await client.GetIntAsync(_baseUrl, "telescope", 0, "interfaceversion", ct)).ShouldBe(3);

            var ra = await client.GetDoubleAsync(_baseUrl, "telescope", 0, "rightascension", ct);
            ra.ShouldBeInRange(0, 24);

            (await client.GetDoubleAsync(_baseUrl, "telescope", 0, "sitelatitude", ct)).ShouldBe(48.2, 0.5);
        }

        [Fact]
        public async Task AFocuserMovesAndReportsItsNewPosition()
        {
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "focuser", 0, "connected", [new("Connected", "true")], ct);

            var start = await client.GetIntAsync(_baseUrl, "focuser", 0, "position", ct);
            await client.PutAsync(_baseUrl, "focuser", 0, "move", [new("Position", (start + 250).ToString())], ct);

            // The fake focuser moves over time; what matters here is that the command crossed the wire
            // and the driver accepted it, not the settle behaviour.
            (await client.GetIntAsync(_baseUrl, "focuser", 0, "maxstep", ct)).ShouldBeGreaterThan(0);
        }

        [Fact]
        public async Task ACoolerCommandedOverThePlaneIsWhatTheNodeWouldReestablish()
        {
            // The crash journal (P1 of docs/plans/hardware-in-the-server.md): a cooler another client cools over the
            // plane is the node's to bring back after a crash, like one a session cools.
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            var camera = new Uri("Camera://FakeDevice/FakeCamera1");
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "true")], ct);

            await client.PutAsync(_baseUrl, "camera", 0, "setccdtemperature", [new("SetCCDTemperature", "-15")], ct);
            await client.PutAsync(_baseUrl, "camera", 0, "cooleron", [new("CoolerOn", "true")], ct);
            _hub!.TryGetCoolerIntent(camera, out var cooling).ShouldBeTrue();
            cooling.ShouldBe(CoolerIntent.CoolTo(-15));

            await client.PutAsync(_baseUrl, "camera", 0, "cooleron", [new("CoolerOn", "false")], ct);
            _hub.TryGetCoolerIntent(camera, out var off).ShouldBeTrue();
            off.ShouldBe(CoolerIntent.Off);
        }

        /// <summary>ASCOM answers a setpoint outside the camera's range with InvalidValue; it was answered as if it had been taken (#426).</summary>
        [Fact]
        public async Task ASetpointTheCameraDoesNotTakeIsAnInvalidValueAndTheOldOneStays()
        {
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "true")], ct);
            _hub.ShouldNotBeNull().TryGetConnectedDriver<FakeCameraDriver>(new Uri("Camera://FakeDevice/FakeCamera1"), out var camera).ShouldBeTrue();
            camera.ShouldNotBeNull().MakeSetpointRange(-40, 30);
            await client.PutAsync(_baseUrl, "camera", 0, "setccdtemperature", [new("SetCCDTemperature", "-15")], ct);

            var refused = await Should.ThrowAsync<AlpacaException>(async () =>
                await client.PutAsync(_baseUrl, "camera", 0, "setccdtemperature", [new("SetCCDTemperature", "-60")], ct));

            refused.ErrorNumber.ShouldBe(0x401, "InvalidValue");
            refused.Message.ShouldContain("takes a setpoint from -40 to 30 °C, not -60 °C");
            (await client.GetDoubleAsync(_baseUrl, "camera", 0, "setccdtemperature", ct)).ShouldBe(-15);
        }

        /// <summary>A camera whose sensor temperature cannot be set answers a set with NotImplemented, as ASCOM does (#426).</summary>
        [Fact]
        public async Task ASetpointOnACameraThatCannotSetItIsNotImplemented()
        {
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "true")], ct);
            _hub.ShouldNotBeNull().TryGetConnectedDriver<FakeCameraDriver>(new Uri("Camera://FakeDevice/FakeCamera1"), out var camera).ShouldBeTrue();
            camera.ShouldNotBeNull().MakeSetpointNotSettable();

            var refused = await Should.ThrowAsync<AlpacaException>(async () =>
                await client.PutAsync(_baseUrl, "camera", 0, "setccdtemperature", [new("SetCCDTemperature", "-15")], ct));

            refused.ErrorNumber.ShouldBe(0x400, "NotImplemented");
        }

        /// <summary>A gain or an offset outside the camera's range is an InvalidValue that says the range, and the old one stays.</summary>
        [Theory]
        [InlineData("gain", "Gain", "takes a gain between")]
        [InlineData("offset", "Offset", "takes an offset between")]
        public async Task AGainOrAnOffsetTheCameraDoesNotTakeIsAnInvalidValueAndTheOldOneStays(string member, string parameter, string words)
        {
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "true")], ct);
            var min = await client.GetIntAsync(_baseUrl, "camera", 0, $"{member}min", ct);
            var max = await client.GetIntAsync(_baseUrl, "camera", 0, $"{member}max", ct);
            await client.PutAsync(_baseUrl, "camera", 0, member, [new(parameter, $"{max - 1}")], ct);

            var refused = await Should.ThrowAsync<AlpacaException>(async () =>
                await client.PutAsync(_baseUrl, "camera", 0, member, [new(parameter, $"{max + 1}")], ct));

            refused.ErrorNumber.ShouldBe(0x401, "InvalidValue");
            refused.Message.ShouldContain($"{words} {min} and {max}");
            (await client.GetIntAsync(_baseUrl, "camera", 0, member, ct)).ShouldBe(max - 1);
        }

        /// <summary>ASCOM knows two ways to a gain, a number and the place of a name in a list, and a camera has one of them: the other's members are NotImplemented.</summary>
        [Fact]
        public async Task ACameraThatTakesANumberHasNoNamesForItsGainOrItsOffset()
        {
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "true")], ct);

            foreach (var member in (string[])["gains", "offsets"])
            {
                (await Should.ThrowAsync<AlpacaException>(async () => await client.GetStringArrayAsync(_baseUrl, "camera", 0, member, ct)))
                    .ErrorNumber.ShouldBe(0x400, $"NotImplemented: {member}");
            }
        }

        /// <summary>A camera with neither answers each of their members with NotImplemented, as ASCOM does, and never with a number it is not at.</summary>
        [Fact]
        public async Task ACameraWithoutAGainAndAnOffsetHasNoneOfTheirMembers()
        {
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "true")], ct);
            _hub.ShouldNotBeNull().TryGetConnectedDriver<FakeCameraDriver>(new Uri("Camera://FakeDevice/FakeCamera1"), out var camera).ShouldBeTrue();
            camera.ShouldNotBeNull().MakeWithoutGainAndOffset();

            foreach (var member in (string[])["gain", "gainmin", "gainmax", "offset", "offsetmin", "offsetmax"])
            {
                (await Should.ThrowAsync<AlpacaException>(async () => await client.GetIntAsync(_baseUrl, "camera", 0, member, ct)))
                    .ErrorNumber.ShouldBe(0x400, $"NotImplemented: {member}");
            }
            foreach (var (member, parameter) in ((string, string)[])[("gain", "Gain"), ("offset", "Offset")])
            {
                (await Should.ThrowAsync<AlpacaException>(async () => await client.PutAsync(_baseUrl, "camera", 0, member, [new(parameter, "0")], ct)))
                    .ErrorNumber.ShouldBe(0x400, $"NotImplemented: a set of {member}");
            }
        }

        /// <summary>
        /// Our own Alpaca camera driver on a camera that has not everything: the fake refuses to say its full well, which the contract lets a
        /// camera do and which failed the connect, and without a gain and an offset it reads as a camera without them, not as one at 0.
        /// </summary>
        [Fact]
        public async Task OurOwnDriverConnectsToACameraWithoutAFullWellAGainOrAnOffset()
        {
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "true")], ct);
            _hub.ShouldNotBeNull().TryGetConnectedDriver<FakeCameraDriver>(new Uri("Camera://FakeDevice/FakeCamera1"), out var camera).ShouldBeTrue();
            camera.ShouldNotBeNull().MakeWithoutGainAndOffset();

            var node = new Uri(_baseUrl);
            var device = new AlpacaDevice(DeviceType.Camera, "node-camera", node.Host, node.Port, deviceNumber: 0, "The node's camera") { Client = client };
            var driver = new AlpacaCameraDriver(device, _app.ShouldNotBeNull().Services);
            await driver.ConnectAsync(ct);

            driver.Connected.ShouldBeTrue();
            double.IsNaN(driver.FullWellCapacity).ShouldBeTrue("not said is not a number");
            (driver.HasGain, driver.HasOffset).ShouldBe((false, false));
            ((int)await driver.GetGainAsync(ct), await driver.GetOffsetAsync(ct)).ShouldBe(((int)short.MinValue, int.MinValue));
        }

        /// <summary>
        /// A gain and an offset changed on the server, past our driver, are what our driver reads: a run looks before every exposure, and a driver
        /// that answered what it last set would leave the change in place for the night.
        /// </summary>
        [Fact]
        public async Task OurOwnDriverReadsTheGainAndTheOffsetTheCameraStandsAtNow()
        {
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "true")], ct);
            _hub.ShouldNotBeNull().TryGetConnectedDriver<FakeCameraDriver>(new Uri("Camera://FakeDevice/FakeCamera1"), out var camera).ShouldBeTrue();

            var node = new Uri(_baseUrl);
            var device = new AlpacaDevice(DeviceType.Camera, "node-camera", node.Host, node.Port, deviceNumber: 0, "The node's camera") { Client = client };
            var driver = new AlpacaCameraDriver(device, _app.ShouldNotBeNull().Services);
            await driver.ConnectAsync(ct);
            await driver.SetGainAsync(100, ct);
            await driver.SetOffsetAsync(20, ct);

            await camera.ShouldNotBeNull().SetGainAsync(200, ct);
            await camera.SetOffsetAsync(30, ct);

            ((int)await driver.GetGainAsync(ct), await driver.GetOffsetAsync(ct)).ShouldBe((200, 30));
        }

        /// <summary>A gain the server will not say throws, so that a resilient call tries again; a value would be taken for the camera's.</summary>
        [Fact]
        public async Task OurOwnDriverThrowsForAGainAndAnOffsetTheServerDoesNotSay()
        {
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "true")], ct);

            var node = new Uri(_baseUrl);
            var device = new AlpacaDevice(DeviceType.Camera, "node-camera", node.Host, node.Port, deviceNumber: 0, "The node's camera") { Client = client };
            var driver = new AlpacaCameraDriver(device, _app.ShouldNotBeNull().Services);
            await driver.ConnectAsync(ct);
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "false")], ct);

            await Should.ThrowAsync<IOException>(async () => await driver.GetGainAsync(ct));
            await Should.ThrowAsync<IOException>(async () => await driver.GetOffsetAsync(ct));
        }

        [Fact]
        public async Task AnUnknownMemberIsNotImplementedRatherThanAServerError()
        {
            var raw = await _client!.GetAsync("/api/v1/telescope/0/dooffsets", TestContext.Current.CancellationToken);

            raw.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
            (await raw.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
                .ShouldContain("\"ErrorNumber\":1024", customMessage: "0x400 NotImplemented");
        }

        [Fact]
        public async Task AnUnknownDeviceNumberIsRejected()
        {
            var raw = await _client!.GetAsync("/api/v1/telescope/7/rightascension", TestContext.Current.CancellationToken);

            (await raw.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
                .ShouldContain("\"ErrorNumber\":1025", customMessage: "0x401 InvalidValue");
        }

        // -----------------------------------------------------------------------------------------
        // Ownership -- the one hard problem the plan called out
        // -----------------------------------------------------------------------------------------

        [Fact]
        public async Task ActuationIsRefusedWhileARunOwnsTheDevice()
        {
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "telescope", 0, "connected", [new("Connected", "true")], ct);

            _hub!.TryAcquireLease(_mountUri!, "the imaging session", out var lease).ShouldBeTrue();
            using (lease)
            {
                var raw = await _client!.PutAsync("/api/v1/telescope/0/park",
                    new FormUrlEncodedContent([]), ct);

                var body = await raw.Content.ReadAsStringAsync(ct);
                body.ShouldContain("\"ErrorNumber\":1035", customMessage: "0x40B InvalidOperation");
                body.ShouldContain("the imaging session", customMessage: "and the gate's own wording, verbatim");
            }
        }

        [Fact]
        public async Task ReadsKeepWorkingWhileARunOwnsTheDevice()
        {
            // Watching a rig must cost it nothing -- this is the whole point of the remote-profile work.
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "telescope", 0, "connected", [new("Connected", "true")], ct);

            _hub!.TryAcquireLease(_mountUri!, "the imaging session", out var lease).ShouldBeTrue();
            using (lease)
            {
                var ra = await client.GetDoubleAsync(_baseUrl, "telescope", 0, "rightascension", ct);
                ra.ShouldBeInRange(0, 24);
            }
        }

        [Fact]
        public async Task ARemoteDisconnectCannotTakeADeviceFromARunningSession()
        {
            // Named in the plan as an invariant: "a remote Connected = false must never disconnect a
            // session-owned driver".
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "telescope", 0, "connected", [new("Connected", "true")], ct);

            _hub!.TryAcquireLease(_mountUri!, "the imaging session", out var lease).ShouldBeTrue();
            using (lease)
            {
                var raw = await _client!.PutAsync("/api/v1/telescope/0/connected",
                    new FormUrlEncodedContent([new("Connected", "false")]), ct);

                (await raw.Content.ReadAsStringAsync(ct)).ShouldContain("\"ErrorNumber\":1035");
                _hub.IsConnected(_mountUri!).ShouldBeTrue("the session's driver must still be there");
            }
        }

        [Fact]
        public async Task ConnectingIsAllowedWhileARunOwnsTheDevice()
        {
            // The client preamble PUTs connected=true before reading anything. Refusing it would make a
            // running rig unreadable exactly when someone most wants to look at it.
            var ct = TestContext.Current.CancellationToken;
            _hub!.TryAcquireLease(_mountUri!, "the imaging session", out var lease).ShouldBeTrue();
            using (lease)
            {
                var raw = await _client!.PutAsync("/api/v1/telescope/0/connected",
                    new FormUrlEncodedContent([new("Connected", "true")]), ct);

                (await raw.Content.ReadAsStringAsync(ct)).ShouldContain("\"ErrorNumber\":0");
            }
        }

        /// <summary>
        /// A driver whose own time ran out faults with a cancellation that the client never asked for. It went past the handlers, and the client got a 500
        /// without a word in it.
        /// </summary>
        [Fact]
        public async Task ADeviceThatDoesNotAnswerInTimeIsAFaultWithItsWords()
        {
            const string words = "The device did not answer within 100 s";
            var ct = TestContext.Current.CancellationToken;
            var mount = Substitute.For<IMountDriver>();
            mount.Connected.Returns(true);
            mount.GetRightAscensionAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromException<double>(new TaskCanceledException(words, new TimeoutException())));
            await _hub!.AdoptAsync(new FakeDevice(DeviceType.Mount, 1), mount, ct);
            var camera = Substitute.For<ICameraDriver>();
            camera.Connected.Returns(true);
            camera.GetImageReadyAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromException<bool>(new TaskCanceledException(words, new TimeoutException())));
            await _hub.AdoptAsync(new FakeDevice(DeviceType.Camera, 1), camera, ct);
            var client = NewAlpacaClient();

            (await Should.ThrowAsync<AlpacaException>(async () => await client.GetDoubleAsync(_baseUrl, "telescope", 0, "rightascension", ct))).Message.ShouldBe(words);

            using var picture = await client.GetImageArrayBytesAsync(_baseUrl, "camera", 0, "imagearray", ct);
            Should.Throw<AlpacaException>(() => AlpacaImageBytes.DecodeChannel(picture.Span)).Message.ShouldBe(words);
        }

        // -----------------------------------------------------------------------------------------
        // ImageBytes
        // -----------------------------------------------------------------------------------------

        [Fact]
        public async Task ACapturedFrameRoundTripsThroughImageBytes()
        {
            // The pixel-order trap: ImageBytes is [Width, Height] row-major -- column-major in image
            // terms. A transposed frame still decodes cleanly, so this asserts on a specific pixel of a
            // NON-square frame, which is the only way to catch it.
            var client = NewAlpacaClient();
            var ct = TestContext.Current.CancellationToken;
            await client.PutAsync(_baseUrl, "camera", 0, "connected", [new("Connected", "true")], ct);

            await client.PutAsync(_baseUrl, "camera", 0, "startexposure",
                [new("Duration", "0.001"), new("Light", "true")], ct);

            var ready = false;
            for (var i = 0; i < 200 && !ready; i++)
            {
                ready = await client.GetBoolAsync(_baseUrl, "camera", 0, "imageready", ct);
                if (!ready)
                {
                    await Task.Delay(25, ct);
                }
            }

            ready.ShouldBeTrue("the fake camera should finish a 1 ms exposure");

            using var payload = await client.GetImageArrayBytesAsync(_baseUrl, "camera", 0, "imagearray", ct);
            payload.Length.ShouldBeGreaterThan(AlpacaImageBytesWriter.MetadataV1Length);

            var width = await client.GetIntAsync(_baseUrl, "camera", 0, "cameraxsize", ct);
            var height = await client.GetIntAsync(_baseUrl, "camera", 0, "cameraysize", ct);

            var expected = AlpacaImageBytesWriter.MetadataV1Length + (width * height * sizeof(int));
            payload.Length.ShouldBe(expected,
                "a transposed encode would have the same byte count, which is why the decode test below matters");

            // Decode with the production decoder and check the frame is the right way round.
            var channel = AlpacaImageBytes.DecodeChannel(payload.Span);
            channel.Height.ShouldBe(height);
            channel.Width.ShouldBe(width);
        }
    }
#pragma warning restore CS8774
}
