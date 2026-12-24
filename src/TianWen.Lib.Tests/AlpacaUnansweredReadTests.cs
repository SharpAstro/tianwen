using System;
using System.Net.Http;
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
        var server = new StubAlpacaServer { [FocuserTemperature] = "7.5" };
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
        var server = new StubAlpacaServer();
        var focuser = await FocuserAsync(server, ct);
        server.TimesAsked(FocuserTemperature).ShouldBe(1, "the connect asked, or it could not know");

        (await focuser.GetTemperatureAsync(ct)).ShouldBe(double.NaN);
        server.TimesAsked(FocuserTemperature).ShouldBe(1);
    }

    [Fact(Timeout = 30_000)]
    public async Task AClockThatWasThereAndDoesNotAnswerIsAFault()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubAlpacaServer { [MountClock] = "\"2025-12-15T22:00:00Z\"" };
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
        var server = new StubAlpacaServer();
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
        var server = new StubAlpacaServer();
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
        var server = new StubAlpacaServer();
        ICameraDriver camera = new AlpacaCameraDriver(server.DeviceOf(DeviceType.Camera), new FakeExternal(output).BuildServiceProvider());
        await camera.ConnectAsync(ct);

        (await camera.GetHeatSinkTemperatureAsync(ct)).ShouldBe(double.NaN);
        (await camera.GetIsPulseGuidingAsync(ct)).ShouldBeFalse();
        (server.TimesAsked("heatsinktemperature"), server.TimesAsked("ispulseguiding")).ShouldBe((1, 0), "the connect asked for the one, and whether it can guide");
    }

    private async Task<IFocuserDriver> FocuserAsync(StubAlpacaServer server, CancellationToken cancellationToken)
    {
        var driver = new AlpacaFocuserDriver(server.DeviceOf(DeviceType.Focuser), new FakeExternal(output).BuildServiceProvider());
        await driver.ConnectAsync(cancellationToken);
        return driver;
    }

    private async Task<IMountDriver> MountAsync(StubAlpacaServer server, CancellationToken cancellationToken)
    {
        var driver = new AlpacaTelescopeDriver(server.DeviceOf(DeviceType.Telescope), new FakeExternal(output).BuildServiceProvider());
        await driver.ConnectAsync(cancellationToken);
        return driver;
    }
}
