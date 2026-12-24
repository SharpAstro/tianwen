using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Alpaca;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The connect of an Alpaca device is all or nothing (<c>docs/architecture/driver-resilience.md</c>). What it asks a device about it asks once, and it took a
/// lost reply for a no: a mount that "cannot slew" or a camera that "cannot cool" stayed one until somebody connected it anew.
/// </summary>
public class AlpacaConnectTests(ITestOutputHelper output)
{
    private const string AMountsGuideRate = "guideraterightascension";

    /// <summary>A server whose devices have what the connect asks about, so that a request can get no answer where there was one to get.</summary>
    private static StubAlpacaServer Server() => new()
    {
        ["interfaceversion"] = "3",
        ["canslewasync"] = "true",
        ["canmoveaxis"] = "true",
        ["axisrates"] = """[{"Minimum":0.0,"Maximum":4.0}]""",
        ["trackingrates"] = "[0]",
        [AMountsGuideRate] = "0.002",
        ["guideratedeclination"] = "0.003",
        ["rightascensionrate"] = "0.1",
        ["declinationrate"] = "0.2",
        ["utcdate"] = "\"2025-12-15T22:00:00Z\"",
        ["cansetccdtemperature"] = "true",
        ["setccdtemperature"] = "-10",
        ["cooleron"] = "true",
        ["heatsinktemperature"] = "12.5",
        ["fullwellcapacity"] = "50000",
        ["gain"] = "100",
        ["gainmin"] = "0",
        ["gainmax"] = "400",
        ["offset"] = "1",
        ["offsets"] = """["Low","High"]""",
        ["readoutmodes"] = """["Normal","Fast"]""",
        ["stepsize"] = "1.5",
        ["temperature"] = "7.5",
        ["maxbrightness"] = "255",
    };

    [Theory(Timeout = 30_000)]
    [InlineData(DeviceType.Telescope, "canslewasync")]
    [InlineData(DeviceType.Telescope, "canmoveaxis")]
    [InlineData(DeviceType.Telescope, "axisrates")]
    [InlineData(DeviceType.Telescope, "trackingrates")]
    [InlineData(DeviceType.Telescope, AMountsGuideRate)]
    [InlineData(DeviceType.Telescope, "utcdate")]
    [InlineData(DeviceType.Camera, "cansetccdtemperature")]
    [InlineData(DeviceType.Camera, "setccdtemperature")]
    [InlineData(DeviceType.Camera, "cooleron")]
    [InlineData(DeviceType.Camera, "heatsinktemperature")]
    [InlineData(DeviceType.Camera, "fullwellcapacity")]
    [InlineData(DeviceType.Camera, "gainmax")]
    [InlineData(DeviceType.Camera, "offsets")]
    [InlineData(DeviceType.Camera, "readoutmodes")]
    [InlineData(DeviceType.Focuser, "stepsize")]
    [InlineData(DeviceType.Focuser, "temperature")]
    [InlineData(DeviceType.CoverCalibrator, "maxbrightness")]
    public async Task ARequestWithoutAnAnswerFailsTheConnectAndTheNextOneConnects(DeviceType type, string member)
    {
        var ct = TestContext.Current.CancellationToken;
        var server = Server();
        server.Lose(member);
        var driver = DriverOf(type, server);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await driver.ConnectAsync(ct))).Message.ShouldContain(StubAlpacaServer.NoAnswer);
        driver.Connected.ShouldBeFalse();

        server.LoseNothing();
        await driver.ConnectAsync(ct);
        driver.Connected.ShouldBeTrue();
        server.TimesAsked(member).ShouldBeGreaterThan(0, "premise: the connect asks for it");
    }

    /// <summary>It is no answer to whether the mount can slew. It passed for one, and the device was connected all the same.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ADeviceThatSaysItIsNotConnectedFailsTheConnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = Server();
        server.Refuse("canslewasync", 0x407, "The mount lost its cable");
        var driver = DriverOf(DeviceType.Telescope, server);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await driver.ConnectAsync(ct))).Message.ShouldContain("The mount lost its cable");
        driver.Connected.ShouldBeFalse();
    }

    /// <summary>A device refuses what it does not have, in whatever way its driver does that, and is connected without it.</summary>
    [Fact(Timeout = 30_000)]
    public async Task WhatADeviceRefusesItDoesWithout()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = Server();
        server.Refuse("canslewasync", 0x400, "Not implemented");
        server.Refuse("axisrates", 0x500, "Object reference not set to an instance of an object");
        server.AnswerBarely("trackingrates", HttpStatusCode.BadRequest);
        server["utcdate"] = "{}";
        var mount = (IMountDriver)DriverOf(DeviceType.Telescope, server);

        await mount.ConnectAsync(ct);

        (mount.Connected, mount.CanSlewAsync, mount.TrackingSpeeds.Count, mount.AxisRates(TelescopeAxis.Primary).Count).ShouldBe((true, false, 0, 0));
        (await mount.TryGetUTCDateFromMountAsync(ct)).ShouldBeNull();
    }

    /// <summary>Another client or the hand controller changes them, and they were those of the connect for as long as it lasted.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AMountsRatesAreAskedOfItEachTime()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = Server();
        var mount = (IMountDriver)DriverOf(DeviceType.Telescope, server);
        await mount.ConnectAsync(ct);
        (await RatesAsync()).ShouldBe((0.1, 0.2, 0.002, 0.003));

        server["rightascensionrate"] = "0.3";
        server["declinationrate"] = "0.4";
        server[AMountsGuideRate] = "0.004";
        server["guideratedeclination"] = "0.005";
        (await RatesAsync()).ShouldBe((0.3, 0.4, 0.004, 0.005));

        await mount.SetGuideRateRightAscensionAsync(0.001, ct);
        server.SentTo(AMountsGuideRate).ShouldHaveSingleItem().ShouldContain("GuideRateRightAscension=0.001");

        server.Unreachable = true;
        await Should.ThrowAsync<HttpRequestException>(async () => await mount.GetGuideRateRightAscensionAsync(ct));
        await Should.ThrowAsync<HttpRequestException>(async () => await mount.GetDeclinationRateAsync(ct));

        async Task<(double Ra, double Dec, double GuideRa, double GuideDec)> RatesAsync()
            => (await mount.GetRightAscensionRateAsync(ct), await mount.GetDeclinationRateAsync(ct),
                await mount.GetGuideRateRightAscensionAsync(ct), await mount.GetGuideRateDeclinationAsync(ct));
    }

    /// <summary>A guide rate it does not have is unknown, as an ASCOM mount's is, and it is not asked for it again. It read as 0.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AMountWithoutRatesIsNotAskedForItsGuideRatesAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubAlpacaServer();
        var mount = (IMountDriver)DriverOf(DeviceType.Telescope, server);
        await mount.ConnectAsync(ct);

        (await mount.GetGuideRateRightAscensionAsync(ct), await mount.GetGuideRateDeclinationAsync(ct)).ShouldBe((double.NaN, double.NaN));
        (await mount.GetRightAscensionRateAsync(ct), await mount.GetDeclinationRateAsync(ct)).ShouldBe((0.0, 0.0), "no offset from the tracking rate");
        server.TimesAsked(AMountsGuideRate).ShouldBe(1, "at the connect, and not since");
    }

    /// <summary>The message is all that a job of the node and the GUI show. It named the device and not what was wrong.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AConnectThatCannotReachItsServerSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = Server();
        server.Unreachable = true;
        var driver = DriverOf(DeviceType.Focuser, server);

        var failure = await Should.ThrowAsync<InvalidOperationException>(async () => await driver.ConnectAsync(ct));

        failure.Message.ShouldBe($"Could not connect to device stub-device (Stub Device): {StubAlpacaServer.NoAnswer}");
        failure.InnerException.ShouldBeOfType<HttpRequestException>();
    }

    [Fact(Timeout = 30_000)]
    public async Task AConnectThatItsCallerEndsIsNoFailureOfTheDevice()
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var server = Server();
        server.Asking = member =>
        {
            if (member is "connected")
            {
                ended.Cancel();
            }
        };
        var driver = DriverOf(DeviceType.Focuser, server);

        await Should.ThrowAsync<OperationCanceledException>(async () => await driver.ConnectAsync(ended.Token));
        driver.Connected.ShouldBeFalse();
    }

    private IDeviceDriver DriverOf(DeviceType type, StubAlpacaServer server)
    {
        var device = server.DeviceOf(type);
        var services = new FakeExternal(output).BuildServiceProvider();
        return type switch
        {
            DeviceType.Telescope => new AlpacaTelescopeDriver(device, services),
            DeviceType.Camera => new AlpacaCameraDriver(device, services),
            DeviceType.Focuser => new AlpacaFocuserDriver(device, services),
            DeviceType.CoverCalibrator => new AlpacaCoverCalibratorDriver(device, services),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "no driver for it here"),
        };
    }
}
