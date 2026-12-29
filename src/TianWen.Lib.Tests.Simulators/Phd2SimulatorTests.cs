using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Devices.OpenPHD2;
using Xunit;

namespace TianWen.Lib.Tests.Simulators;

/// <summary>
/// The PHD2 driver against the real PHD2, through what a night asks of it and does to it. The unit tests have a stand-in, <see cref="FakePhd2"/>, which was
/// written from PHD2's source; here PHD2 itself says whether driver and stand-in have it right. Opt-in (<see cref="SimulatorGate.Phd2Var"/>).
/// </summary>
/// <remarks>Its simulated camera and mount take their time as real ones do, so a test lasts a minute or two. Each starts a PHD2 of its own.</remarks>
public class Phd2SimulatorTests(ITestOutputHelper output)
{
    private const int Limit = 300_000;

    private const string Who = "PHD2 instance 9 on localhost";

    private static readonly ITimeProvider Clock = SystemTimeProvider.Instance;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static OpenPHD2GuiderDevice AnyProfile { get; }
        = new OpenPHD2GuiderDevice(DeviceType.Guider, OpenPHD2GuiderDevice.MakeDeviceId("localhost", Phd2Program.Instance), "PHD2");

    private OpenPHD2GuiderDriver Driver(OpenPHD2GuiderDevice device)
    {
        var driver = new OpenPHD2GuiderDriver(device, new ExternalWithPhd2(output), FakeExternal.CreateLogger(output), Clock);
        var start = Clock.GetTimestamp();
        driver.GuiderStateChangedEvent += (_, e) => Say($"{e.Event} ({e.AppState})");
        driver.GuidingErrorEvent += (_, e) => Say($"fault: {e.Message}");
        return driver;

        void Say(string what)
        {
            if (what is not ("GuideStep (Guiding)" or "ConfigurationChange (Unknown)"))
            {
                output.WriteLine($"{Clock.GetElapsedTime(start).TotalSeconds,6:0.0} s  {what}");
            }
        }
    }

    /// <summary>The driver of a guider chosen in the equipment tab, as a run has it when it starts.</summary>
    private async Task<OpenPHD2GuiderDriver> ReadyAsync(string profileName = Phd2Program.ChosenProfile)
    {
        var driver = Driver(AnyProfile.WithProfile(profileName));
        await driver.ConnectAsync(Token);
        await driver.ConnectEquipmentAsync(Token);
        return driver;
    }

    private static async Task GuideAsync(OpenPHD2GuiderDriver driver)
    {
        await driver.GuideAsync(settlePixels: 2, settleTime: 3, settleTimeout: 90, Token);
        await SettledAsync(driver);
    }

    private static async Task SettledAsync(OpenPHD2GuiderDriver driver)
    {
        (await SimulatorTestHelpers.WaitAsync(Clock, async () => !await driver.IsSettlingAsync(Token), TimeSpan.FromMinutes(3), Token))
            .ShouldBeTrue("it still settles");
        (await driver.GetSettleProgressAsync(Token)).ShouldNotBeNull().Error.ShouldBeNull();
        (await driver.IsGuidingAsync(Token)).ShouldBeTrue();
    }

    [Fact(Timeout = Limit)]
    public async Task TheProfileChosenInTheEquipmentTabIsTheOneItGuidesWith()
    {
        await using var phd2 = await Phd2Program.StartAsync(output, Token);
        (await ActiveProfileAsync()).ShouldBe(Phd2Program.OtherProfile);

        await using var finder = Driver(AnyProfile);
        await finder.DiscoverAsync(Token);
        var found = finder.RegisteredDevices(DeviceType.Guider).ToArray();
        found.Select(phd2 => phd2.DisplayName).ShouldBe([Phd2Program.OtherProfile, Phd2Program.ChosenProfile, Phd2Program.StuckProfile], ignoreOrder: true);

        // Chosen, saved in a profile of ours by its address, and read back.
        var saved = found.Single(phd2 => phd2.DisplayName is Phd2Program.ChosenProfile).DeviceUri.OriginalString;
        await using var driver = Driver(new OpenPHD2GuiderDevice(new Uri(saved)));
        await driver.ConnectAsync(Token);
        await driver.ConnectEquipmentAsync(Token);

        (await ActiveProfileAsync()).ShouldBe(Phd2Program.ChosenProfile);
        (await phd2.AskAsync("get_connected", Token)).GetBoolean().ShouldBeTrue();

        async Task<string?> ActiveProfileAsync() => (await phd2.AskAsync("get_profile", Token)).GetProperty("name").GetString();
    }

    [Fact(Timeout = Limit)]
    public async Task AProfileItDoesNotHaveIsNamed()
    {
        await using var phd2 = await Phd2Program.StartAsync(output, Token);
        await using var driver = Driver(AnyProfile.WithProfile("Sold Rig"));
        await driver.ConnectAsync(Token);

        (await Should.ThrowAsync<GuiderException>(async () => await driver.ConnectEquipmentAsync(Token))).Message
            .ShouldBe($"{Who} has no profile named \"Sold Rig\". Choose another guider in the Equipment tab, or give the profile that name in PHD2.");
    }

    [Fact(Timeout = Limit)]
    public async Task ItGuidesDithersPausesAndStops()
    {
        await using var phd2 = await Phd2Program.StartAsync(output, Token);
        await using var driver = await ReadyAsync();
        (await driver.PixelScaleAsync(Token)).ShouldBe(1.53, 0.01);
        var measured = 0;
        driver.GuideCorrectionEvent += (_, e) => measured += e is { RaError: not null, DecError: not null } ? 1 : 0;

        await GuideAsync(driver);
        driver.GuideStarSNR.ShouldNotBeNull().ShouldBeGreaterThan(0);
        measured.ShouldBeGreaterThan(0, "no guide step carried its error in arcseconds");

        await driver.DitherAsync(ditherPixels: 3, settlePixels: 2, settleTime: 3, settleTimeout: 60, cancellationToken: Token);
        (await SimulatorTestHelpers.WaitAsync(Clock, async () => await driver.GetSettleProgressAsync(Token) is { Done: false, StarLocked: true }, TimeSpan.FromSeconds(30), Token))
            .ShouldBeTrue("it settles with its star, and does not say so");
        await SettledAsync(driver);

        await driver.PauseAsync(Token);
        await Clock.SleepAsync(TimeSpan.FromSeconds(4), Token); // longer than its exposures, which go on
        (await driver.GetStatusAsync(Token)).AppState.ShouldBe("Paused");
        await driver.UnpauseAsync(Token);
        (await driver.IsGuidingAsync(Token)).ShouldBeTrue("what it does after the pause was not asked");

        await driver.StopCaptureAsync(TimeSpan.FromSeconds(10), Token);
        (await driver.IsGuidingAsync(Token)).ShouldBeFalse();
    }

    /// <summary>PHD2 does not say that such a start is over, and refuses the next one until it was stopped.</summary>
    [Fact(Timeout = Limit)]
    public async Task ACalibrationThatFailsIsToldAndTheNextStartIsTaken()
    {
        await using var phd2 = await Phd2Program.StartAsync(output, Token);
        await using var driver = await ReadyAsync(Phd2Program.StuckProfile);
        (await driver.PixelScaleAsync(Token)).ShouldBe(double.NaN, "nobody entered what it takes to know it");
        var told = new ConcurrentQueue<string>();
        driver.GuidingErrorEvent += (_, e) => told.Enqueue(e.Message);

        (await ((IGuider)driver).StartGuidingLoopAsync(2, cancellationToken: Token)).ShouldBeFalse();

        told.ShouldBe(Enumerable.Repeat($"{Who}: RA Calibration Failed: star did not move enough", 2));
    }

    /// <summary>PHD2 says then what it does before it answers the start, and the driver waited for the answer with its reader held up.</summary>
    [Fact(Timeout = Limit)]
    public async Task AStartWhileItLoopsIsTaken()
    {
        await using var phd2 = await Phd2Program.StartAsync(output, Token);
        await using var driver = await ReadyAsync();
        (await driver.LoopAsync(TimeSpan.FromSeconds(30), Token)).ShouldBeTrue();

        await GuideAsync(driver);
    }

    [Fact(Timeout = Limit)]
    public async Task AClearedCalibrationIsMadeAnewByTheNextStart()
    {
        await using var phd2 = await Phd2Program.StartAsync(output, Token);
        await using var driver = await ReadyAsync();
        await GuideAsync(driver);
        (await IsCalibratedAsync()).ShouldBeTrue();

        await driver.StopCaptureAsync(TimeSpan.FromSeconds(10), Token);
        await driver.ClearCalibrationAsync(Token);
        (await IsCalibratedAsync()).ShouldBeFalse();

        await GuideAsync(driver);
        (await IsCalibratedAsync()).ShouldBeTrue();

        async Task<bool> IsCalibratedAsync() => (await phd2.AskAsync("get_calibrated", Token)).GetBoolean();
    }

    [Fact(Timeout = Limit)]
    public async Task ClosedByItsUserItIsGoneAndStartedAgainItGuidesOn()
    {
        await using var phd2 = await Phd2Program.StartAsync(output, Token);
        await using var driver = await ReadyAsync();
        await GuideAsync(driver);

        await phd2.CloseAsync(Token);
        await GoneAsync(driver);
        await Should.ThrowAsync<GuiderException>(async () => await driver.IsGuidingAsync(Token));
        (await Should.ThrowAsync<GuiderException>(async () => await driver.ConnectAsync(Token))).Message
            .ShouldBe($"{Who} takes no connection. Start PHD2, and check that \"Enable Server\" in its Tools menu is ticked.");

        await phd2.StartAgainAsync(Token);
        (await phd2.AskAsync("get_connected", Token)).GetBoolean().ShouldBeFalse("it has no gear until somebody connects it, or this shows nothing");
        await driver.ConnectAsync(Token);
        (await phd2.AskAsync("get_connected", Token)).GetBoolean().ShouldBeTrue();
        await GuideAsync(driver);
    }

    [Fact(Timeout = Limit)]
    public async Task KilledWhileItCalibratesTheNextStartIsTaken()
    {
        await using var phd2 = await Phd2Program.StartAsync(output, Token);
        await using var driver = await ReadyAsync();
        await driver.GuideAsync(settlePixels: 2, settleTime: 3, settleTimeout: 90, Token);
        (await driver.IsSettlingAsync(Token)).ShouldBeTrue();

        await phd2.KillAsync(Token);
        await GoneAsync(driver);

        await phd2.StartAgainAsync(Token);
        await driver.ConnectAsync(Token);
        await GuideAsync(driver); // it was refused with "cannot guide while settling"
    }

    [Fact(Timeout = Limit)]
    public async Task FrozenItIsGivenUpAndFoundAgainOnceItAnswers()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no signal that freezes a program");
        await using var phd2 = await Phd2Program.StartAsync(output, Token);
        await using var driver = await ReadyAsync();
        await GuideAsync(driver);

        phd2.Freeze();
        (await Should.ThrowAsync<GuiderException>(async () => await driver.ExposureTimeAsync(Token))).Message.ShouldBe($"{Who} did not answer 'get_exposure' within 30 s");
        driver.Connected.ShouldBeFalse();
        await Should.ThrowAsync<GuiderException>(async () => await driver.IsGuidingAsync(Token)); // it said "Guiding" last

        // The system takes a connection for a program that hangs.
        (await Should.ThrowAsync<GuiderException>(async () => await driver.ConnectAsync(Token))).Message.ShouldBe($"{Who} did not answer 'get_app_state' within 30 s");
        driver.Connected.ShouldBeFalse();

        phd2.Thaw();
        await driver.ConnectAsync(Token);
        (await driver.IsGuidingAsync(Token)).ShouldBeTrue("it goes on guiding where it was frozen");
    }

    [Fact(Timeout = Limit)]
    public async Task FrozenWhileItCalibratesItIsNotWaitedForForGood()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no signal that freezes a program");
        await using var phd2 = await Phd2Program.StartAsync(output, Token);
        await using var driver = await ReadyAsync();
        await driver.GuideAsync(settlePixels: 2, settleTime: 3, settleTimeout: 90, Token);

        phd2.Freeze();
        (await Should.ThrowAsync<GuiderException>(async () =>
        {
            while (await driver.IsSettlingAsync(Token))
            {
                await Clock.SleepAsync(TimeSpan.FromSeconds(1), Token);
            }
        })).Message.ShouldBe($"{Who} did not answer 'get_app_state' within 30 s");
        driver.Connected.ShouldBeFalse();
    }

    private static async Task GoneAsync(OpenPHD2GuiderDriver driver)
        => (await SimulatorTestHelpers.WaitAsync(Clock, () => Task.FromResult(!driver.Connected), TimeSpan.FromSeconds(10), Token))
            .ShouldBeTrue("the driver goes by the socket");

    /// <summary>The host the apps give a driver, as far as PHD2 goes: a real connection over the network.</summary>
    private sealed class ExternalWithPhd2(ITestOutputHelper output, [CallerMemberName] string? callerName = null) : FakeExternal(output, callerName: callerName)
    {
        private readonly JsonRPCOverTcpConnectionFactory _connections = new JsonRPCOverTcpConnectionFactory();

        public override Task<IUtf8TextBasedConnection> ConnectGuiderAsync(
            EndPoint address, CommunicationProtocol protocol = CommunicationProtocol.JsonRPC, CancellationToken cancellationToken = default)
            => _connections.ConnectAsync(address, protocol, cancellationToken);
    }
}
