using Shouldly;
using System;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Skywatcher;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A SkyWatcher is parked once it stands at its park position, and slews until then, as ASCOM has it. It said "parked" as its axes set off, up to a minute early: a roof that
/// closes on that word would close on the telescope, and a run that let go of the mount then found it "lost" the next evening. A park is an encoder goto on each axis, and nothing
/// on the wire says when it ends.
/// </summary>
public class SkywatcherParkTests(ITestOutputHelper output)
{
    private sealed record Rig(IMountDriver Driver, FakeSkywatcherSerialDevice Board, FakeTimeProviderWrapper Clock)
    {
        /// <summary>How far from home the further axis stands, in arcseconds.</summary>
        public double OffHomeArcsec => Math.Max(Math.Abs(Board.Steps.Ra), Math.Abs(Board.Steps.Dec)) / 9_024_000.0 * 1_296_000.0;

        /// <summary>
        /// For a pump's <c>clockHeld</c>: true while any of <paramref name="work"/> is at it, so the clock runs only while all of it sleeps on the clock or is over. Talking to the
        /// board takes none of the clock's time, but a busy machine may hold the thread up that does. The clock ran on meanwhile, and an abort that waits ten seconds for a
        /// slew to be sent gave up on it within a tenth of one.
        /// </summary>
        public Func<bool> AnyAtWork(params Task[] work) => () => Clock.WaiterCount < work.Count(static task => !task.IsCompleted);

        /// <summary>Lets the mount go on until it no longer slews, looking as often as a poll of the node or of a run does.</summary>
        public async Task UntilItStandsAsync(TimeSpan poll, CancellationToken ct)
        {
            for (var end = Clock.GetUtcNow() + TimeSpan.FromMinutes(10); await Driver.IsSlewingAsync(ct); Clock.Advance(poll))
            {
                Clock.GetUtcNow().ShouldBeLessThan(end, "it slews on and on");
            }
        }
    }

    /// <summary>A mount that a goto took about a quarter turn from home on both axes.</summary>
    /// <param name="tracksOn">The board tracks on from the end of a goto by itself, as some do (#638).</param>
    /// <param name="startLatency">How long the board says that it does not run yet, once it is told to.</param>
    private async Task<Rig> AwayFromHomeAsync(bool tracksOn, CancellationToken ct, TimeSpan startLatency = default)
    {
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
        var sp = new FakeExternal(output, clock).BuildServiceProvider();
        var driver = new Mount(new FakeDevice(DeviceType.Mount, 1, new NameValueCollection
        {
            { "latitude", "-37.8769444" },
            { "longitude", "145.1775" },
            { "port", "SkyWatcher" },
            { "slewStartLatencyMs", startLatency.TotalMilliseconds.ToString(CultureInfo.InvariantCulture) },
        }), sp).Driver;
        await driver.ConnectAsync(ct);
        var rig = new Rig(driver, ((SkywatcherMountDriverBase<FakeDevice>)driver).SerialConnection.ShouldBeOfType<FakeSkywatcherSerialDevice>(), clock);
        rig.Board.StopsAtTheEndOfAGoto = !tracksOn;

        await driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await driver.GetSiderealTimeAsync(ct) + 1.1), 0.0, ct);
        await rig.UntilItStandsAsync(TimeSpan.FromSeconds(5), ct);
        rig.OffHomeArcsec.ShouldBeGreaterThan(3600, "premise");
        return rig;
    }

    /// <summary>
    /// However seldom it is asked: by the time a node looks again, a board that tracks on has left the park position, so the last short way is waited for within the look.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false, 0.1)]
    [InlineData(false, 5.0)]
    [InlineData(true, 0.1)]
    [InlineData(true, 5.0)]
    [InlineData(true, 60.0)]
    public async Task AMountIsParkedOnceItStandsAtItsPark(bool tracksOn, double pollSeconds)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn, ct);

        await rig.Driver.ParkAsync(ct);

        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse("it has only just set out");
        for (var look = 0; !await rig.Driver.AtParkAsync(ct); look++)
        {
            look.ShouldBeLessThan(1_000, "it never says that it is parked");
            rig.Clock.Advance(TimeSpan.FromSeconds(pollSeconds));
        }
        rig.OffHomeArcsec.ShouldBeLessThanOrEqualTo(SkywatcherMountDriverBase<FakeDevice>.HomeToleranceArcsec);
        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeFalse();

        var parkedAt = rig.Board.Steps;
        rig.Clock.Advance(TimeSpan.FromHours(6));
        await rig.Driver.GetRightAscensionAsync(ct);
        rig.Board.Steps.ShouldBe(parkedAt, "a parked mount stands still");
        (await rig.Driver.AtParkAsync(ct)).ShouldBeTrue();
    }

    /// <summary>"The driver must set AtPark to True before setting Slewing to False" (ASCOM): whoever waits for the end of the slew asks then whether it is parked.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AParkedMountSaysSoAsSoonAsItNoLongerSlews(bool tracksOn)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn, ct);

        await rig.Driver.ParkAsync(ct);
        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeTrue();
        await rig.UntilItStandsAsync(TimeSpan.FromSeconds(1), ct);

        (await rig.Driver.AtParkAsync(ct)).ShouldBeTrue();
        (await rig.Driver.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    /// <summary>A board that says for a moment that it does not run yet has not arrived.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABoardThatIsSlowToStartIsWaitedFor(bool tracksOn)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn, ct, startLatency: TimeSpan.FromMilliseconds(700));
        var before = rig.Board.CommandLogSnapshot.Length;

        await rig.Driver.ParkAsync(ct);
        for (var look = 0; look < 5; look++)
        {
            (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();
        }
        rig.Board.CommandLogSnapshot[before..].Count(static command => command.StartsWith(":J", StringComparison.Ordinal)).ShouldBe(2, "one start for each axis");
        await rig.UntilItStandsAsync(TimeSpan.FromMilliseconds(100), ct);

        (await rig.Driver.AtParkAsync(ct)).ShouldBeTrue();
        rig.OffHomeArcsec.ShouldBeLessThanOrEqualTo(SkywatcherMountDriverBase<FakeDevice>.HomeToleranceArcsec);
    }

    [Fact(Timeout = 30_000)]
    public async Task AMountThatStandsAtItsParkIsParkedAtOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: false, ct);
        await rig.Driver.FindHomeAsync(ct);
        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse("premise: nobody has parked it");
        var before = rig.Board.CommandLogSnapshot.Length;

        await rig.Driver.ParkAsync(ct);

        (await rig.Driver.AtParkAsync(ct)).ShouldBeTrue();
        rig.Board.CommandLogSnapshot[before..].ShouldNotContain(static command => command.StartsWith(":J", StringComparison.Ordinal));
    }

    [Fact(Timeout = 30_000)]
    public async Task AParkThatIsAbortedIsNoPark()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: false, ct);
        await rig.Driver.ParkAsync(ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));

        await rig.Driver.AbortSlewAsync(ct);

        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeFalse();
        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();
        var stoppedAt = rig.Board.Steps;
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();
        rig.Board.Steps.ShouldBe(stoppedAt, "nobody sends it on");
        rig.OffHomeArcsec.ShouldBeGreaterThan(3600, "premise: it was on its way");
    }

    /// <summary>A move takes its place, on its way or once it is done: "parked" was said of a mount that somebody had slewed away since.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(nameof(IMountDriver.BeginSlewRaDecAsync), false)]
    [InlineData(nameof(IMountDriver.BeginSlewRaDecAsync), true)]
    [InlineData(nameof(IMountDriver.MoveAxisAsync), false)]
    [InlineData(nameof(IMountDriver.MoveAxisAsync), true)]
    [InlineData(nameof(IMountDriver.SetTrackingAsync), false)]
    [InlineData(nameof(IMountDriver.SetTrackingAsync), true)]
    [InlineData(nameof(IMountDriver.SetSideOfPierAsync), false)]
    [InlineData(nameof(IMountDriver.SetSideOfPierAsync), true)]
    public async Task AnotherMoveEndsAPark(string move, bool isParked)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: true, ct);
        await rig.Driver.ParkAsync(ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        if (isParked)
        {
            await rig.UntilItStandsAsync(TimeSpan.FromSeconds(1), ct);
        }
        (await rig.Driver.AtParkAsync(ct)).ShouldBe(isParked, "premise");

        switch (move)
        {
            case nameof(IMountDriver.BeginSlewRaDecAsync):
                await rig.Driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await rig.Driver.GetSiderealTimeAsync(ct) + 2.0), -60.0, ct);
                break;
            case nameof(IMountDriver.MoveAxisAsync):
                await rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, 1.0, ct);
                break;
            case nameof(IMountDriver.SetSideOfPierAsync):
                await rig.Driver.SetSideOfPierAsync(await rig.Driver.GetSideOfPierAsync(ct) is PointingState.Normal ? PointingState.ThroughThePole : PointingState.Normal, ct);
                break;
            default:
                await rig.Driver.SetTrackingAsync(true, ct);
                break;
        }

        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();
        (await rig.Driver.IsTrackingAsync(ct) || await rig.Driver.IsSlewingAsync(ct)).ShouldBeTrue("what took its place goes on");
    }

    /// <summary>
    /// A button may be held as the mount is parked (a safety limit parks it whatever is held) and is let go of later. The release returned the mount to the tracking that the
    /// button had ridden on, which ended the park.
    /// </summary>
    /// <param name="move">What took the place of the held one.</param>
    /// <param name="after">How long after it the button is let go of, in seconds.</param>
    [Theory(Timeout = 30_000)]
    [InlineData(nameof(IMountDriver.ParkAsync), 5)]
    [InlineData(nameof(IMountDriver.ParkAsync), 600)]
    [InlineData(nameof(IMountDriver.FindHomeAsync), 0)]
    public async Task AButtonThatIsLetGoOfAfterAParkStartsNoTracking(string move, int after)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: true, ct);
        await rig.Driver.SetTrackingAsync(true, ct);
        await rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, MountJog.RateDegPerSec(8), ct);
        var isPark = move is nameof(IMountDriver.ParkAsync);

        await (isPark ? rig.Driver.ParkAsync(ct) : rig.Driver.FindHomeAsync(ct));
        rig.Clock.Advance(TimeSpan.FromSeconds(after));
        await rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, 0.0, ct);
        await rig.UntilItStandsAsync(TimeSpan.FromSeconds(1), ct);

        rig.Board.RaMotion.Running.ShouldBeFalse();
        (await rig.Driver.AtHomeAsync(ct)).ShouldBeTrue();
        (await rig.Driver.AtParkAsync(ct)).ShouldBe(isPark);
    }

    /// <summary>
    /// A stop of RA with no button held has nothing to end: the second of two releases, or the release of a button whose move a goto or a flip took the place of. It ended the
    /// tracking.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(nameof(IMountDriver.SetTrackingAsync))]
    [InlineData(nameof(IMountDriver.MoveAxisAsync))]
    [InlineData(nameof(IMountDriver.BeginSlewRaDecAsync))]
    [InlineData(nameof(IMountDriver.SetSideOfPierAsync))]
    public async Task AReleaseOfNoButtonLeavesTheMountTracking(string last)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: false, ct);
        await rig.Driver.SetTrackingAsync(true, ct);
        if (last is not nameof(IMountDriver.SetTrackingAsync))
        {
            await rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, MountJog.RateDegPerSec(8), ct);
        }
        switch (last)
        {
            case nameof(IMountDriver.MoveAxisAsync):
                await rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, 0.0, ct);
                break;
            case nameof(IMountDriver.BeginSlewRaDecAsync):
                await rig.Driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await rig.Driver.GetSiderealTimeAsync(ct) + 2.0), -60.0, ct);
                break;
            case nameof(IMountDriver.SetSideOfPierAsync):
                await rig.Driver.SetSideOfPierAsync(await rig.Driver.GetSideOfPierAsync(ct) is PointingState.Normal ? PointingState.ThroughThePole : PointingState.Normal, ct);
                break;
        }
        await rig.UntilItStandsAsync(TimeSpan.FromSeconds(1), ct);
        (await rig.Driver.IsTrackingAsync(ct)).ShouldBeTrue("premise");

        await rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, 0.0, ct);

        rig.Board.RaMotion.Running.ShouldBeTrue();
        rig.Board.RaMotion.DegPerSec.ShouldBe(MountJog.RateDegPerSec(1), MountJog.RateDegPerSec(1) * 0.01);
    }

    /// <summary>
    /// A goto and a flip leave the mount tracking, also one that did not track and had a button held as they began. The sync to a plate solve that comes next keeps it so.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASyncAfterAGotoKeepsTrackingWhateverWasHeldBeforeIt(bool isFlip)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: false, ct);
        await rig.Driver.SetTrackingAsync(false, ct);
        await rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, MountJog.RateDegPerSec(8), ct);
        if (isFlip)
        {
            await rig.Driver.SetSideOfPierAsync(await rig.Driver.GetSideOfPierAsync(ct) is PointingState.Normal ? PointingState.ThroughThePole : PointingState.Normal, ct);
        }
        else
        {
            await rig.Driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await rig.Driver.GetSiderealTimeAsync(ct) + 2.0), -60.0, ct);
        }
        await rig.UntilItStandsAsync(TimeSpan.FromSeconds(1), ct);
        rig.Board.RaMotion.Running.ShouldBeTrue("premise: it tracks");

        await rig.Driver.SyncRaDecAsync(await rig.Driver.GetRightAscensionAsync(ct), await rig.Driver.GetDeclinationAsync(ct), ct);

        rig.Board.RaMotion.Running.ShouldBeTrue();
        rig.Board.RaMotion.DegPerSec.ShouldBe(MountJog.RateDegPerSec(1), MountJog.RateDegPerSec(1) * 0.01);
    }

    /// <summary>Going home takes the place of a park on its way as well. Both end in one spot, where the mount is then at home and not parked.</summary>
    [Fact(Timeout = 30_000)]
    public async Task GoingHomeOnTheWayIsNoPark()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: false, ct);
        await rig.Driver.ParkAsync(ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));

        await rig.Driver.FindHomeAsync(ct);

        (await rig.Driver.AtHomeAsync(ct)).ShouldBeTrue();
        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();
    }

    /// <summary>
    /// A connect moves nothing, nor does the first look after it. A board that tracks on has left its park position by then, which is no lost position: what was left of the park
    /// would have been slewed at once.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AParkIsForgottenAtANewConnection()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: true, ct);
        await rig.Driver.ParkAsync(ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        rig.Board.IsUnplugged = true;
        for (var i = 0; i < 60; i++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(5));
        }
        rig.Board.IsUnplugged = false;
        await rig.Driver.DisconnectAsync(ct);
        await rig.Driver.ConnectAsync(ct);
        rig.Driver.PositionLoss.ShouldBeNull("premise");
        rig.OffHomeArcsec.ShouldBeGreaterThan(1800, "premise: it got there, and tracked on");
        var before = rig.Board.CommandLogSnapshot.Length;

        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeFalse();
        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();

        rig.Board.CommandLogSnapshot[before..].ShouldNotContain(static command => command.StartsWith(":J", StringComparison.Ordinal) || command.StartsWith(":K", StringComparison.Ordinal));
    }

    /// <summary>Tracking switched off, or the end of a guide pulse, stops the RA axis half way: it is sent on, and parked only once it is there.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAxisThatIsStoppedOnTheWayIsSentOn(bool tracksOn)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn, ct);
        await rig.Driver.ParkAsync(ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(3));

        await rig.Driver.SetTrackingAsync(false, ct);

        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();
        await rig.UntilItStandsAsync(TimeSpan.FromSeconds(5), ct);
        (await rig.Driver.AtParkAsync(ct)).ShouldBeTrue();
        rig.OffHomeArcsec.ShouldBeLessThanOrEqualTo(SkywatcherMountDriverBase<FakeDevice>.HomeToleranceArcsec);
    }

    /// <summary>One that does not get there is not parked, and is not slewed for ever.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AMountThatDoesNotGetThereIsNotParked()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: false, ct);
        var before = rig.Board.CommandLogSnapshot.Length;
        await rig.Driver.ParkAsync(ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        await rig.Driver.SetTrackingAsync(false, ct);
        rig.Board.InjectCommandFault('J', '1', occurrences: 1_000, response: "!2\r");

        await rig.UntilItStandsAsync(TimeSpan.FromSeconds(5), ct);

        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();
        rig.OffHomeArcsec.ShouldBeGreaterThan(3600, "premise: RA was stopped on its way, and would not start again");
        rig.Board.CommandLogSnapshot[before..].Count(static command => command.StartsWith(":H1", StringComparison.Ordinal)).ShouldBe(3, "it was slewed three times");

        rig.Board.InjectCommandFault('J', '1', occurrences: 0, response: null);
        await rig.Driver.ParkAsync(ct);
        await rig.UntilItStandsAsync(TimeSpan.FromSeconds(5), ct);
        (await rig.Driver.AtParkAsync(ct)).ShouldBeTrue("it can be given again");
    }

    [Fact(Timeout = 30_000)]
    public async Task AMountThatDoesNotAnswerOnItsWayIsNotTakenForParked()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: false, ct);
        await rig.Driver.ParkAsync(ct);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Board.InjectCommandFault('f', '2', occurrences: 3, response: null);

        await Should.ThrowAsync<IOException>(async () => await rig.Driver.AtParkAsync(ct));

        (await rig.Driver.AtParkAsync(ct)).ShouldBeTrue("the next answer says so");
    }

    /// <summary>One that is disconnected on its way answers nothing any more, which was taken for a board that had lost its power.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMountThatIsDisconnectedOnItsWayHasNotLostItsPower(bool isParking)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: false, ct);
        if (isParking)
        {
            await rig.Driver.ParkAsync(ct);
        }
        else
        {
            await rig.Driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await rig.Driver.GetSiderealTimeAsync(ct) - 3.0), -60.0, ct);
        }
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await rig.Driver.DisconnectAsync(ct);

        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeFalse();
        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();

        rig.Driver.PositionLoss.ShouldBeNull();
    }

    /// <summary>Its handset, or another program, can move a parked mount.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AParkedMountThatStandsElsewhereSinceIsNotParked()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: false, ct);
        await rig.Driver.ParkAsync(ct);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        (await rig.Driver.AtParkAsync(ct)).ShouldBeTrue("premise");

        const int wire = 0x800000 + 100_000;
        (await rig.Board.TryWriteAsync(Encoding.ASCII.GetBytes($":E2{wire & 0xFF:X2}{(wire >> 8) & 0xFF:X2}{(wire >> 16) & 0xFF:X2}\r"), ct)).ShouldBeTrue();
        (await rig.Board.TryReadTerminatedAsync("\r"u8.ToArray(), ct)).ShouldBe("=");

        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse("asked with nothing else read first");
    }

    /// <summary>Time for the park's gotos to end and, after that, for a board that tracks on to leave the park position: the fake ends a goto at the end of one advance.</summary>
    private static void TrackOnFromThePark(Rig rig)
    {
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.OffHomeArcsec.ShouldBeGreaterThan(SkywatcherMountDriverBase<FakeDevice>.HomeToleranceArcsec, "premise: it tracked on from its park");
    }

    /// <summary>A poll that is going on with a park waits for its last short slew. A move that is given then is kept: the poll stopped it again.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(nameof(IMountDriver.SetTrackingAsync))]
    [InlineData(nameof(IMountDriver.MoveAxisAsync))]
    public async Task AMoveGivenWhileAPollGoesOnWithAParkIsKept(string move)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: true, ct);
        await rig.Driver.ParkAsync(ct);
        TrackOnFromThePark(rig);
        rig.Clock.ExternalTimePump = true;
        var poll = rig.Driver.IsSlewingAsync(ct).AsTask();
        await rig.Clock.WaitForFirstWaiterAsync(poll, ct);
        poll.IsCompleted.ShouldBeFalse("premise: it waits for its slew");

        var moved = move == nameof(IMountDriver.SetTrackingAsync)
            ? rig.Driver.SetTrackingAsync(true, ct).AsTask()
            : rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, 1.0, ct).AsTask();
        await rig.Clock.PumpUntilCompletedAsync(Task.WhenAll(poll, moved), TimeSpan.FromMinutes(1), clockHeld: rig.AnyAtWork(poll, moved), cancellationToken: ct);
        await moved;

        rig.Board.RaMotion.Running.ShouldBeTrue("the poll stopped what took the park's place");
        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();
    }

    /// <summary>A move that waits for a poll has sent nothing yet: a stop given meanwhile went out first, and the move after it ran on.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(nameof(IMountDriver.MoveAxisAsync), "release")]
    [InlineData(nameof(IMountDriver.MoveAxisAsync), "abort")]
    [InlineData(nameof(IMountDriver.SetTrackingAsync), "off")]
    [InlineData(nameof(IMountDriver.SetTrackingAsync), "abort")]
    [InlineData(nameof(IMountDriver.BeginSlewRaDecAsync), "abort")]
    [InlineData(nameof(IMountDriver.ParkAsync), "abort")]
    [InlineData(nameof(IMountDriver.FindHomeAsync), "abort")]
    public async Task AStopGivenWhileAMoveWaitsForAPollIsNotOvertakenByIt(string move, string stop)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: true, ct);
        var target = CoordinateUtils.ConditionRA(await rig.Driver.GetSiderealTimeAsync(ct) - 3.0);
        await rig.Driver.ParkAsync(ct);
        TrackOnFromThePark(rig);
        rig.Clock.ExternalTimePump = true;
        var poll = rig.Driver.IsSlewingAsync(ct).AsTask();
        await rig.Clock.WaitForFirstWaiterAsync(poll, ct);
        poll.IsCompleted.ShouldBeFalse("premise: it waits for its slew");

        var moved = move switch
        {
            nameof(IMountDriver.MoveAxisAsync) => rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, 1.0, ct).AsTask(),
            nameof(IMountDriver.SetTrackingAsync) => rig.Driver.SetTrackingAsync(true, ct).AsTask(),
            nameof(IMountDriver.BeginSlewRaDecAsync) => rig.Driver.BeginSlewRaDecAsync(target, -60.0, ct).AsTask(),
            nameof(IMountDriver.ParkAsync) => rig.Driver.ParkAsync(ct).AsTask(),
            _ => rig.Driver.FindHomeAsync(ct).AsTask(),
        };
        moved.IsCompleted.ShouldBeFalse("premise: it waits for the poll");
        var before = rig.Board.CommandLogSnapshot.Length;
        var stopped = stop switch
        {
            "release" => rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, 0.0, ct).AsTask(),
            "off" => rig.Driver.SetTrackingAsync(false, ct).AsTask(),
            _ => rig.Driver.AbortSlewAsync(ct).AsTask(),
        };
        // The move's own end is looked at below: a goto, park or going home says that it was aborted.
        await rig.Clock.PumpUntilCompletedAsync(Task.WhenAll(poll, stopped, moved.ContinueWith(static _ => { }, TaskScheduler.Default)), TimeSpan.FromMinutes(1),
            clockHeld: rig.AnyAtWork(poll, stopped, moved), cancellationToken: ct);
        await stopped;
        if (move is nameof(IMountDriver.MoveAxisAsync) or nameof(IMountDriver.SetTrackingAsync))
        {
            await moved;
        }
        else
        {
            await Should.ThrowAsync<InvalidOperationException>(moved);
        }

        rig.Board.CommandLogSnapshot[before..].ShouldNotContain(static command => command.StartsWith(":J", StringComparison.Ordinal), "nothing was started after the stop");
        rig.Board.RaMotion.Running.ShouldBeFalse();
    }

    /// <summary>The release of one axis says nothing about the other.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AReleaseOfTheOtherAxisKeepsAMoveThatWaits()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: true, ct);
        await rig.Driver.ParkAsync(ct);
        TrackOnFromThePark(rig);
        rig.Clock.ExternalTimePump = true;
        var poll = rig.Driver.IsSlewingAsync(ct).AsTask();
        await rig.Clock.WaitForFirstWaiterAsync(poll, ct);

        var moved = rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, 1.0, ct).AsTask();
        await rig.Driver.MoveAxisAsync(TelescopeAxis.Seconary, 0.0, ct);
        await rig.Clock.PumpUntilCompletedAsync(Task.WhenAll(poll, moved), TimeSpan.FromMinutes(1), clockHeld: rig.AnyAtWork(poll, moved), cancellationToken: ct);
        await moved;

        rig.Board.RaMotion.Running.ShouldBeTrue();
    }

    /// <summary>
    /// An abort stopped a mount on its way home, and it was sent on: it read as one whose slew was over. Given while the slew was being sent, the rest of it went out
    /// after the stop.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAbortEndsAGoingHomeThatHasBegun(bool asItIsSent)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: false, ct);
        rig.Clock.ExternalTimePump = true;
        Task? aborted = null;
        rig.Board.CommandReceived = command =>
        {
            if (asItIsSent && aborted is null && command.StartsWith(":G1", StringComparison.Ordinal))
            {
                aborted = rig.Driver.AbortSlewAsync(ct).AsTask();
            }
        };

        var home = rig.Driver.FindHomeAsync(ct).AsTask();
        await rig.Clock.WaitForFirstWaiterAsync(home, ct);
        if (!asItIsSent)
        {
            rig.Board.RaMotion.Running.ShouldBeTrue("premise: it is on its way");
            aborted = rig.Driver.AbortSlewAsync(ct).AsTask();
        }
        var abort = aborted.ShouldNotBeNull("premise: it was sent home");
        await rig.Clock.PumpUntilCompletedAsync(Task.WhenAll(abort, home.ContinueWith(static _ => { }, TaskScheduler.Default)), TimeSpan.FromMinutes(5),
            clockHeld: rig.AnyAtWork(abort, home), cancellationToken: ct);
        await abort;

        (await Should.ThrowAsync<InvalidOperationException>(home)).Message.ShouldEndWith("Going home was aborted");
        rig.Board.RaMotion.Running.ShouldBeFalse();
        rig.OffHomeArcsec.ShouldBeGreaterThan(3600, "it stands where it was stopped");
    }

    /// <summary>An abort between a poll's look and the start of its slew: the start went out after the stop.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AnAbortAsAPollSendsTheMountOnStopsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await AwayFromHomeAsync(tracksOn: true, ct);
        await rig.Driver.ParkAsync(ct);
        TrackOnFromThePark(rig);
        // Pumped: a clock that runs on with every sleep would run the abort's wait out while the poll was still sending.
        rig.Clock.ExternalTimePump = true;
        Task? aborted = null;
        rig.Board.CommandReceived = command =>
        {
            if (aborted is null && command.StartsWith(":G1", StringComparison.Ordinal))
            {
                aborted = rig.Driver.AbortSlewAsync(ct).AsTask();
            }
        };

        var poll = rig.Driver.IsSlewingAsync(ct).AsTask();
        var abort = aborted.ShouldNotBeNull("premise: the poll sent the mount on");
        await rig.Clock.PumpUntilCompletedAsync(Task.WhenAll(poll, abort), TimeSpan.FromMinutes(1), clockHeld: rig.AnyAtWork(poll, abort), cancellationToken: ct);
        await abort;

        rig.Board.RaMotion.Running.ShouldBeFalse();
        (await rig.Driver.AtParkAsync(ct)).ShouldBeFalse();
    }
}
