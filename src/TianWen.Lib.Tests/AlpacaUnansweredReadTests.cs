using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Alpaca;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// An Alpaca device that is connected and does not answer faults the read (<c>docs/architecture/driver-resilience.md</c>), where the focuser's temperature and
/// the mount's clock answered any failure with "it has none". What a device may do without is found out at the connect, as an ASCOM driver's is.
/// </summary>
public class AlpacaUnansweredReadTests(ITestOutputHelper output)
{
    private const string FocuserTemperature = "temperature";
    private const string MountClock = "utcdate";

    [Fact(Timeout = 30_000)]
    public async Task ATemperatureThatWasThereAndDoesNotAnswerIsAFault()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubServer { [FocuserTemperature] = "7.5" };
        var focuser = await FocuserAsync(server, ct);
        (await focuser.GetTemperatureAsync(ct)).ShouldBe(7.5);

        server.Unreachable = true;
        await Should.ThrowAsync<HttpRequestException>(async () => await focuser.GetTemperatureAsync(ct));

        server.Unreachable = false;
        server.Refuse(FocuserTemperature, 0x500, "The probe did not answer");
        (await Should.ThrowAsync<AlpacaException>(async () => await focuser.GetTemperatureAsync(ct))).Message.ShouldBe("The probe did not answer");
    }

    [Fact(Timeout = 30_000)]
    public async Task AFocuserWithoutAProbeIsNotAskedForItsTemperatureAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubServer();
        var focuser = await FocuserAsync(server, ct);
        server.TimesAsked(FocuserTemperature).ShouldBe(1, "the connect asked, or it could not know");

        (await focuser.GetTemperatureAsync(ct)).ShouldBe(double.NaN);
        server.TimesAsked(FocuserTemperature).ShouldBe(1);
    }

    [Fact(Timeout = 30_000)]
    public async Task AClockThatWasThereAndDoesNotAnswerIsAFault()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubServer { [MountClock] = "\"2025-12-15T22:00:00Z\"" };
        var mount = await MountAsync(server, ct);
        (await mount.TryGetUTCDateFromMountAsync(ct)).ShouldBe(new DateTime(2025, 12, 15, 22, 0, 0, DateTimeKind.Utc));

        server.Unreachable = true;
        await Should.ThrowAsync<HttpRequestException>(async () => await mount.TryGetUTCDateFromMountAsync(ct));
    }

    /// <summary>A mount refuses to read a clock that nobody has set, so the connect finds none. Setting it is having it.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AMountWithoutAClockIsNotAskedForItAgainUntilOneIsSet()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubServer();
        var mount = await MountAsync(server, ct);

        (await mount.TryGetUTCDateFromMountAsync(ct)).ShouldBeNull();
        server.TimesAsked(MountClock).ShouldBe(1, "at the connect, and not since");

        server[MountClock] = "\"2025-12-16T01:00:00Z\"";
        await mount.SetUTCDateAsync(new DateTime(2025, 12, 16, 1, 0, 0, DateTimeKind.Utc), ct);
        (await mount.TryGetUTCDateFromMountAsync(ct)).ShouldBe(new DateTime(2025, 12, 16, 1, 0, 0, DateTimeKind.Utc));
    }

    /// <summary>
    /// A goto refuses a mount that does not say whether it is parked, so a mount that cannot park has to be told from one that is silent.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AMountWithoutAParkIsNotParkedAndASilentOneIsAFault()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubServer();
        var mount = await MountAsync(server, ct);

        (await mount.AtParkAsync(ct), await mount.AtHomeAsync(ct)).ShouldBe((false, false));

        server.Unreachable = true;
        await Should.ThrowAsync<HttpRequestException>(async () => await mount.AtParkAsync(ct));
        await Should.ThrowAsync<HttpRequestException>(async () => await mount.AtHomeAsync(ct));
    }

    /// <summary>The camera of the Alpaca simulators has neither, and was asked all the same: each step of a cool-down logged an error over its heat sink.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ACameraIsNotAskedForWhatItsConnectFoundMissing()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubServer();
        ICameraDriver camera = new AlpacaCameraDriver(DeviceOn(server, DeviceType.Camera), new FakeExternal(output).BuildServiceProvider());
        await camera.ConnectAsync(ct);

        (await camera.GetHeatSinkTemperatureAsync(ct)).ShouldBe(double.NaN);
        (await camera.GetIsPulseGuidingAsync(ct)).ShouldBeFalse();
        (server.TimesAsked("heatsinktemperature"), server.TimesAsked("ispulseguiding")).ShouldBe((1, 0), "the connect asked for the one, and whether it can guide");
    }

    private async Task<IFocuserDriver> FocuserAsync(StubServer server, CancellationToken cancellationToken)
    {
        var driver = new AlpacaFocuserDriver(DeviceOn(server, DeviceType.Focuser), new FakeExternal(output).BuildServiceProvider());
        await driver.ConnectAsync(cancellationToken);
        return driver;
    }

    private async Task<IMountDriver> MountAsync(StubServer server, CancellationToken cancellationToken)
    {
        var driver = new AlpacaTelescopeDriver(DeviceOn(server, DeviceType.Telescope), new FakeExternal(output).BuildServiceProvider());
        await driver.ConnectAsync(cancellationToken);
        return driver;
    }

    private static AlpacaDevice DeviceOn(StubServer server, DeviceType type)
        => new(type, "stub-device", "device.invalid", 11111, 0, "Stub Device") { Client = new AlpacaClient(new HttpClient(server), SystemTimeProvider.Instance) };

    /// <summary>Answers the members it is given, as JSON, and refuses every other one as a device without it does. Nothing goes over a network.</summary>
    private sealed class StubServer : HttpMessageHandler
    {
        private const int NotImplemented = 0x400;

        // What a mount, a focuser or a camera cannot be connected without.
        private readonly ConcurrentDictionary<string, string> _values = new()
        {
            ["connected"] = "true",
            ["equatorialsystem"] = "2",
            ["absolute"] = "true",
            ["maxincrement"] = "1000",
            ["maxstep"] = "60000",
            ["tempcompavailable"] = "false",
            ["interfaceversion"] = "2",
            ["pixelsizex"] = "3.76",
            ["pixelsizey"] = "3.76",
            ["maxbinx"] = "4",
            ["maxbiny"] = "4",
            ["cameraxsize"] = "640",
            ["cameraysize"] = "480",
            ["maxadu"] = "65535",
            ["exposureresolution"] = "0.001",
            ["sensortype"] = "0",
            ["binx"] = "1",
            ["biny"] = "1",
            ["startx"] = "0",
            ["starty"] = "0",
            ["numx"] = "640",
            ["numy"] = "480",
        };
        private readonly ConcurrentDictionary<string, (int Number, string Words)> _refusals = new();
        private readonly ConcurrentQueue<string> _asked = new();
        private volatile bool _unreachable;

        /// <summary>Whether the server is gone from the network.</summary>
        public bool Unreachable { get => _unreachable; set => _unreachable = value; }

        public string this[string member] { set => _values[member] = value; }

        public void Refuse(string member, int number, string words) => _refusals[member] = (number, words);

        public int TimesAsked(string member) => _asked.Count(asked => asked == member);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Unreachable)
            {
                return Task.FromException<HttpResponseMessage>(new HttpRequestException("No connection could be made"));
            }

            var member = (request.RequestUri ?? throw new InvalidOperationException("request has no URI")).Segments[^1].ToLowerInvariant();
            if (request.Method == HttpMethod.Put)
            {
                return Json("""{"ClientTransactionID":0,"ServerTransactionID":0,"ErrorNumber":0,"ErrorMessage":""}""");
            }

            _asked.Enqueue(member);
            if (!_refusals.TryGetValue(member, out var refusal) && _values.TryGetValue(member, out var value))
            {
                return Json($$"""{"Value":{{value}},"ClientTransactionID":0,"ServerTransactionID":0,"ErrorNumber":0,"ErrorMessage":""}""");
            }
            var (number, words) = refusal is { Number: > 0 } ? refusal : (NotImplemented, $"{member} is not implemented");
            return Json($$"""{"ClientTransactionID":0,"ServerTransactionID":0,"ErrorNumber":{{number}},"ErrorMessage":"{{words}}"}""");

            Task<HttpResponseMessage> Json(string body) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }
}
