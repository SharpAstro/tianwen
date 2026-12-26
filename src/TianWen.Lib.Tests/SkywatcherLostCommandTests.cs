using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Skywatcher;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A Skywatcher board that does not take a command however often it is sent: whoever asked is told, and the mount is left as it was or standing, never running
/// where the caller takes it for stopped. <see cref="SkywatcherLinkFaultTests"/> loses one exchange at a time, which the driver makes good.
/// </summary>
[Collection("Skywatcher")]
public sealed class SkywatcherLostCommandTests(ITestOutputHelper output) : IDisposable
{
    private const double SiderealDegPerSec = 360.0 / 86164.0905;
    private const double JogDegPerSec = 2.0;

    /// <summary>How often the driver tries an exchange before it gives up on it.</summary>
    private const int Tries = 3;

    private readonly TempFolders _temp = new();

    public void Dispose() => _temp.Dispose();

    private sealed record Rig(LossySkywatcherDevice Device, IServiceProvider Services, FakeTimeProviderWrapper Clock)
    {
        public IMountDriver Mount { get; } = new Mount(Device, Services).Driver;

        public LossySkywatcherLink Link => Device.Link;

        public FakeSkywatcherSerialDevice Board => Link.Board;

        public bool IsTrackingAtSidereal
            => Board.RaMotion is (true, true, false, var rate) && Math.Abs(rate - SiderealDegPerSec) < 0.01 * SiderealDegPerSec;

        public async Task ShouldStandAsync(string when, CancellationToken cancellationToken)
        {
            (await Link.IsRunningAsync('1', cancellationToken)).ShouldBeFalse($"RA stands {when}");
            (await Link.IsRunningAsync('2', cancellationToken)).ShouldBeFalse($"Dec stands {when}");
        }
    }

    private Rig NewRig(string settings = "")
    {
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero));
        var sp = new ExternalInMemory(output, clock, _temp.Create("lost-command")).BuildServiceProvider();
        var board = new FakeSkywatcherSerialDevice(NullLogger.Instance, Encoding.ASCII, clock, isOpen: true) { StopsAtTheEndOfAGoto = true };
        var link = new LossySkywatcherLink(board, clock);
        var device = new LossySkywatcherDevice(new Uri($"Mount://SkywatcherDevice/lost-command?port=test&latitude=48.2&longitude=16.3{settings}#Lost command"), link);
        return new Rig(device, sp, clock);
    }

    /// <summary>A connected mount, away from home, that tracks where it is asked to.</summary>
    private async Task<Rig> ConnectAsync(bool isTracking, CancellationToken cancellationToken, string settings = "")
    {
        var rig = NewRig(settings);
        await rig.Mount.ConnectAsync(cancellationToken);
        var ra = CoordinateUtils.ConditionRA(await rig.Mount.GetSiderealTimeAsync(cancellationToken) - 3);
        await rig.Mount.SyncRaDecAsync(ra, 40, cancellationToken);
        if (isTracking)
        {
            await rig.Mount.SetTrackingAsync(true, cancellationToken);
        }
        rig.IsTrackingAtSidereal.ShouldBe(isTracking, "premise");
        return rig;
    }

    private static ValueTask JogAsync(Rig rig, double degPerSec, CancellationToken cancellationToken)
        => rig.Mount.MoveAxisAsync(TelescopeAxis.Seconary, degPerSec, cancellationToken);

    private static readonly Dictionary<string, Func<Rig, CancellationToken, ValueTask>> Asks = new()
    {
        ["tracking off"] = static (rig, ct) => rig.Mount.SetTrackingAsync(false, ct),
        ["the end of a jog"] = static (rig, ct) => JogAsync(rig, 0, ct),
        ["a jog"] = static (rig, ct) => JogAsync(rig, -JogDegPerSec, ct),
        ["an abort"] = static (rig, ct) => rig.Mount.AbortSlewAsync(ct),
        ["a sync"] = static async (rig, ct) => await rig.Mount.SyncRaDecAsync(await rig.Mount.GetRightAscensionAsync(ct), 41, ct),
        ["a goto"] = static async (rig, ct) => await rig.Mount.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await rig.Mount.GetSiderealTimeAsync(ct) - 1), 10, ct),
        ["the guide rate"] = static (rig, ct) => rig.Mount.SetGuideRateDeclinationAsync(0.5 * SiderealDegPerSec, ct),
        ["the shutter"] = static (rig, ct) => rig.Mount.CameraSnapAsync(new CameraSnapSettings(TimeSpan.FromSeconds(1), TimeSpan.Zero, 1), ct),
    };

    /// <summary>The mount tracks and Dec is held at a jog as each is asked.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData("tracking off", ":K1")]
    [InlineData("the end of a jog", ":K2")]
    [InlineData("a jog", ":G2")]
    [InlineData("a jog", ":I2")]
    [InlineData("a jog", ":J2")]
    [InlineData("an abort", ":L1")]
    [InlineData("an abort", ":L2")]
    [InlineData("a sync", ":E1")]
    [InlineData("a sync", ":E2")]
    [InlineData("a goto", ":G1")]
    [InlineData("a goto", ":H1")]
    [InlineData("a goto", ":M2")]
    [InlineData("a goto", ":J2")]
    [InlineData("the guide rate", ":P1")]
    [InlineData("the guide rate", ":P2")]
    [InlineData("the shutter", ":O1")]
    public async Task ACommandThatIsNeverTakenIsThrown(string ask, string command)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        await JogAsync(rig, JogDegPerSec, ct);
        rig.Link.WatchCommands(sent => sent.StartsWith(command, StringComparison.Ordinal) ? LinkFault.CommandLost : LinkFault.None);

        var ex = await Should.ThrowAsync<SkywatcherDriverException>(async () => await Asks[ask](rig, ct));

        ex.Data["Command"].ShouldBe(command);
        ex.Message.ShouldContain("no answer");
        rig.Link.Sent.Count(sent => sent.StartsWith(command, StringComparison.Ordinal)).ShouldBeGreaterThanOrEqualTo(Tries, "it was sent again before it was given up on");
    }

    [Fact(Timeout = 30_000)]
    public async Task AnAbortStopsDecThoughRaDoesNotAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        await JogAsync(rig, JogDegPerSec, ct);
        rig.Link.WatchCommands(static sent => sent is ":L1" ? LinkFault.CommandLost : LinkFault.None);

        await Should.ThrowAsync<SkywatcherDriverException>(async () => await rig.Mount.AbortSlewAsync(ct));

        (await rig.Link.IsRunningAsync('2', ct)).ShouldBeFalse();
    }

    /// <summary>
    /// An abort given while a goto is still sending its commands stops the mount twice, since the rest of them go out behind the first stop. The second is what counts: it
    /// goes out though the first was lost, and nobody is told of a mount that may still run where it stands.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AnAbortStopsWhatAGotoStillSendsThoughItsFirstStopIsLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        var ra = CoordinateUtils.ConditionRA(await rig.Mount.GetSiderealTimeAsync(ct) - 1);
        // The goto looks whether RA stands, is told that it still runs, and waits before it looks again, on a clock that only this test advances.
        rig.Clock.ExternalTimePump = true;
        rig.Board.InjectCommandFault('f', '1', occurrences: 1, response: "=011\r", skipFirstMatches: 1);
        var stopsLost = Tries;
        rig.Link.WatchCommands(sent => sent is ":L1" && stopsLost-- > 0 ? LinkFault.CommandLost : LinkFault.None);
        var slew = rig.Mount.BeginSlewRaDecAsync(ra, 10, ct).AsTask();
        slew.IsCompleted.ShouldBeFalse("premise: it is held before its first command");

        var abort = rig.Mount.AbortSlewAsync(ct).AsTask();
        await rig.Clock.PumpUntilCompletedAsync(Task.WhenAll(slew, abort), TimeSpan.FromMinutes(1), cancellationToken: ct);
        await abort;

        rig.Link.Sent.ShouldContain(":J1", "premise: the goto went on behind the first stop");
        stopsLost.ShouldBeLessThan(0, "premise: the first stop was lost");
        await rig.ShouldStandAsync("after the abort", ct);
    }

    /// <summary>A line that loses everything from the first command that <paramref name="isFirst"/> says, until the driver tells an axis to stop.</summary>
    private static Func<string, LinkFault> LostUntilAStop(Func<string, bool> isFirst, LinkFault fault = LinkFault.ReplyLost)
    {
        var isLost = false;
        return sent =>
        {
            isLost = (isFirst(sent) || isLost) && sent[1] is not ('K' or 'L');
            return isLost ? fault : LinkFault.None;
        };
    }

    /// <summary>A start that nobody acknowledges is looked at. Where that is not answered either, the caller hears that the move failed, so the axis must not run.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(TelescopeAxis.Primary)]
    [InlineData(TelescopeAxis.Seconary)]
    public async Task AMoveOfWhichNobodyKnowsWhetherItStartedIsStopped(TelescopeAxis axis)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        rig.Link.WatchCommands(LostUntilAStop(static sent => sent.StartsWith(":J", StringComparison.Ordinal)));

        await Should.ThrowAsync<IOException>(async () => await rig.Mount.MoveAxisAsync(axis, JogDegPerSec, ct));

        await rig.ShouldStandAsync("after a jog that failed", ct);
    }

    [Fact(Timeout = 30_000)]
    public async Task TrackingThatNeverStartsIsThrownAndRaStands()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        rig.Link.WatchCommands(static sent => sent is ":J1" ? LinkFault.CommandLost : LinkFault.None);

        await Should.ThrowAsync<SkywatcherDriverException>(async () => await rig.Mount.SetTrackingAsync(true, ct));
        rig.Link.Sent.Count(static sent => sent is ":J1").ShouldBe(Tries);

        await rig.ShouldStandAsync("where tracking could not be started", ct);
    }

    /// <summary>A move over tracking that needs high speed stops RA first. Where it then does not come about, tracking is not left off.</summary>
    /// <param name="command">The one that is not answered.</param>
    [Theory(Timeout = 30_000)]
    [InlineData(":J1")]
    [InlineData(":I1")]
    [InlineData(":f1")]
    public async Task AJogOverTrackingThatFailsGoesBackToTracking(string command)
    {
        var times = Tries;
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        var isStopped = false;
        rig.Link.WatchCommands(sent =>
        {
            isStopped |= sent is ":K1";
            return isStopped && sent.StartsWith(command, StringComparison.Ordinal) && times-- > 0 ? LinkFault.CommandLost : LinkFault.None;
        });

        await Should.ThrowAsync<Exception>(async () => await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, JogDegPerSec, ct));

        times.ShouldBeLessThanOrEqualTo(0, "premise");
        rig.IsTrackingAtSidereal.ShouldBeTrue();
        (await rig.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    /// <summary>
    /// A goto is armed before its first command, so that a poll beside it says that it slews. One that threw stayed armed: whoever sent it was told that it failed, and the
    /// next poll sent it after all. Nor does an axis that had set off go on alone.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AGotoThatThrewIsOver()
    {
        var ct = TestContext.Current.CancellationToken;
        var (commands, _) = await GotoAsync(lost: null);
        commands.Length.ShouldBeGreaterThan(10, "premise");

        for (var lost = 0; lost < commands.Length; lost++)
        {
            var (_, isFailed) = await GotoAsync(lost);
            isFailed.ShouldBe(commands[lost][1] is not 'K', $"a line that is dead from {commands[lost]} on, until a stop, fails a goto");
        }

        async Task<(string[] Commands, bool IsFailed)> GotoAsync(int? lost)
        {
            var rig = await ConnectAsync(isTracking: false, ct);
            var ra = CoordinateUtils.ConditionRA(await rig.Mount.GetSiderealTimeAsync(ct) - 1);
            // The command itself may have been taken: then the axis is on its way.
            var exchange = 0;
            rig.Link.WatchCommands(LostUntilAStop(_ => exchange++ == lost));
            Exception? heard = null;
            try
            {
                await rig.Mount.BeginSlewRaDecAsync(ra, 10, ct);
            }
            catch (Exception ex) when (ex is IOException or SkywatcherDriverException)
            {
                heard = ex;
            }
            string[] sent = [.. rig.Link.Sent];
            rig.Link.Watch();
            if (heard is null)
            {
                return (sent, false);
            }

            var when = $"after a goto that failed at exchange {lost}, {sent[lost ?? 0]}";
            await rig.ShouldStandAsync(when, ct);
            var stoodAt = rig.Board.Steps;
            for (var poll = 0; poll < 5; poll++)
            {
                (await rig.Mount.IsSlewingAsync(ct)).ShouldBeFalse(when);
                rig.Clock.Advance(TimeSpan.FromSeconds(3));
            }
            rig.Board.Steps.ShouldBe(stoodAt, when);
            return (sent, true);
        }
    }

    /// <summary>
    /// A goto fails with RA on its way already where Dec's start is lost, and the question whether it was taken, too. RA at its target with Dec where it was is a place nobody
    /// asked for.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AGotoThatFailsWithRaOnItsWayStopsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        var ra = CoordinateUtils.ConditionRA(await rig.Mount.GetSiderealTimeAsync(ct) - 1);
        var isRaOnItsWay = false;
        rig.Link.WatchCommands(LostUntilAStop(sent => sent is ":J2" && (isRaOnItsWay = rig.Board.RaMotion.Running), LinkFault.CommandLost));

        await Should.ThrowAsync<IOException>(async () => await rig.Mount.BeginSlewRaDecAsync(ra, 10, ct));

        isRaOnItsWay.ShouldBeTrue("premise");
        await rig.ShouldStandAsync("after a goto that failed", ct);
        (await rig.Mount.IsSlewingAsync(ct)).ShouldBeFalse();
    }

    /// <summary>
    /// The reply to a poll that was cancelled is still on its way, and has to be told from the next, which takes an exchange of its own. No axis runs on for that. Nor is that reply
    /// taken for the answer to a stop, which may have been lost.
    /// </summary>
    /// <param name="cancelledAt">The exchange of the poll that is cancelled as it waits: the first try of its question, the second, and the one that sorts out the replies.</param>
    /// <param name="faultOfTheStop">What happens to the first stop.</param>
    [Theory(Timeout = 30_000)]
    [InlineData(1, LinkFault.None)]
    [InlineData(1, LinkFault.CommandLost)]
    [InlineData(2, LinkFault.CommandLost)]
    [InlineData(3, LinkFault.CommandLost)]
    public async Task AStopDoesNotWaitForAReplyThatIsOwedNorTakeItForItsOwn(int cancelledAt, LinkFault faultOfTheStop)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        await rig.Mount.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await rig.Mount.GetSiderealTimeAsync(ct) - 1), 10, ct);
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
        rig.Link.WatchCommands(_ =>
        {
            if (rig.Link.Sent.Count == cancelledAt - 1)
            {
                poll.Cancel();
            }
            return LinkFault.ReplyLate;
        });
        await Should.ThrowAsync<OperationCanceledException>(async () => await rig.Mount.IsSlewingAsync(poll.Token));
        rig.Link.Sent.Take(3).ShouldBe(new[] { ":f1", ":f1", ":g1" }.Take(cancelledAt), "premise: cancelled as it waited");
        var stops = 0;
        rig.Link.WatchCommands(sent => sent is ":L1" && stops++ == 0 ? faultOfTheStop : LinkFault.None);

        await rig.Mount.AbortSlewAsync(ct);

        rig.Link.Sent[0].ShouldBe(":L1");
        await rig.ShouldStandAsync("after an abort", ct);
    }

    /// <summary>A line that is dead has no reply to be waited for: the second axis is told to stop, and the caller that neither may have, no later than when each was told once.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AnAbortOverADeadLineIsGivenUpOnInTime()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        rig.Link.WatchCommands(static _ => LinkFault.CommandLost);
        var asked = rig.Clock.GetUtcNow();

        await Should.ThrowAsync<SkywatcherDriverException>(async () => await rig.Mount.AbortSlewAsync(ct));

        (rig.Clock.GetUtcNow() - asked).ShouldBeLessThanOrEqualTo(2 * ISerialConnection.DefaultReplyTimeout);
        rig.Link.Sent.Count(static sent => sent is ":L2").ShouldBe(Tries);
    }

    /// <summary>
    /// What comes first is the rest of a reply that was cut short, or what a command before it was answered. A question is answered with data, so it is asked again, and the second
    /// answer to it is not taken for where Dec stands.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData("02F")]
    [InlineData("=")]
    public async Task AQuestionIsAskedAgainWhereWhatComesIsNoAnswer(string noise)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        rig.Link.Latency = TimeSpan.FromMilliseconds(100);
        rig.Link.NoiseAhead = noise;

        (await rig.Mount.GetAxisPositionAsync(TelescopeAxis.Primary, ct)).ShouldBe(rig.Board.Steps.Ra);
        (await rig.Mount.GetAxisPositionAsync(TelescopeAxis.Seconary, ct)).ShouldBe(rig.Board.Steps.Dec);
    }

    /// <summary>
    /// "The motor controller returns to 'Speed Mode' when the motor stops automatically", says Sky-Watcher's command set. A start that is sent again behind one whose answer was
    /// lost can find a short goto done, and then runs the axis on with nothing to stop it. So it is sent again only to an axis that stands where it stood.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(LinkFault.None, 1)]
    [InlineData(LinkFault.CommandLost, 2)]
    [InlineData(LinkFault.ReplyLost, 1)]
    public async Task AShortGotoIsNotStartedAgainOnceItIsDone(LinkFault fault, int starts)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct, "&decPulseGoto=true");
        var from = rig.Board.Steps.Dec;
        var lost = 1;
        rig.Link.WatchCommands(sent => sent is ":J2" && lost-- > 0 ? fault : LinkFault.None);

        await rig.Mount.StartPulseGuideAsync(GuideDirection.North, TimeSpan.FromMilliseconds(500), ct);
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }
        rig.Clock.Advance(TimeSpan.FromMinutes(1));

        (await rig.Link.IsRunningAsync('2', ct)).ShouldBeFalse();
        // Half a second at half of sidereal, in steps of an EQ6.
        ((double)Math.Abs(rig.Board.Steps.Dec - from)).ShouldBe(0.25 * SiderealDegPerSec * 9_024_000 / 360, 2);
        rig.Link.Sent.Count(static sent => sent is ":J2").ShouldBe(starts);
    }

    /// <summary>A board may refuse to stop an axis that stands, one that it has not initialised say. That is no news to whoever wants it to stand.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStopThatIsRefusedIsAFaultOnlyWhereTheAxisRuns(bool isRunning)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: isRunning, ct);
        rig.Board.InjectCommandFault('K', '1', occurrences: int.MaxValue, response: "!4\r");

        if (isRunning)
        {
            (await Should.ThrowAsync<SkywatcherDriverException>(async () => await rig.Mount.SetTrackingAsync(false, ct))).Message.ShouldContain("!4");
        }
        else
        {
            await rig.Mount.SetTrackingAsync(false, ct);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ARestoreThatTheBoardDoesNotInitialiseForLeavesThePositionLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        rig.Board.PowerCycle();
        await rig.Mount.IsTrackingAsync(ct);
        rig.Mount.PositionLoss.ShouldNotBeNull("premise");
        rig.Board.InjectCommandFault('F', '2', occurrences: int.MaxValue, response: "!0\r");

        await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Mount.RestorePositionAsync(MountPositionRestore.LastKnown, ct));

        rig.Mount.PositionLoss.ShouldNotBeNull();
        rig.Board.InjectCommandFault('F', '2', occurrences: 0, response: null);
        await rig.Mount.RestorePositionAsync(MountPositionRestore.LastKnown, ct);
        rig.Mount.PositionLoss.ShouldBeNull("asked again, it is done");
    }

    /// <summary>
    /// "Motor must be full stopped", says Sky-Watcher of <c>:E</c>. The driver wrote a sync to the tracking axis, which a board answers with <c>!2</c>, and only the log said
    /// that the mount had kept its old position. The same goes for Dec where somebody holds a button.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASyncOfATrackingMountIsTakenAndItTracksOn(bool isDecMoving)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        var target = CoordinateUtils.ConditionRA(await rig.Mount.GetRightAscensionAsync(ct) + 0.2);
        if (isDecMoving)
        {
            await JogAsync(rig, JogDegPerSec, ct);
        }
        rig.Link.Watch();

        await rig.Mount.SyncRaDecAsync(target, 41, ct);

        var sent = rig.Link.Sent.ToList();
        sent.IndexOf(":K1").ShouldBeInRange(0, sent.FindIndex(static command => command.StartsWith(":E1", StringComparison.Ordinal)), "stopped before it is told where it is");
        rig.IsTrackingAtSidereal.ShouldBeTrue();
        await ShouldReadAsync(rig, target, 41, ct);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await ShouldReadAsync(rig, target, 41, ct);
    }

    /// <summary>The mount goes on tracking until it stands, and what it points at goes with it. What was measured is where it pointed as it was asked.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ASyncIsRightHoweverLongRaTakesToStop()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        var target = CoordinateUtils.ConditionRA(await rig.Mount.GetRightAscensionAsync(ct) + 0.2);
        var asked = rig.Clock.GetUtcNow();
        DateTimeOffset? stoppedAt = null;
        var stopsLost = 8;
        rig.Link.WatchCommands(sent =>
        {
            if (sent is not ":K1" || stopsLost-- > 0)
            {
                return sent is ":K1" ? LinkFault.CommandLost : LinkFault.None;
            }
            stoppedAt ??= rig.Clock.GetUtcNow();
            return LinkFault.None;
        });

        await rig.Mount.SyncRaDecAsync(target, 41, ct);

        var stopped = stoppedAt.ShouldNotBeNull();
        (stopped - asked).ShouldBeGreaterThan(TimeSpan.FromSeconds(1), "premise: it tracked on for longer than a sync may be off");
        await ShouldReadAsync(rig, target, 41, ct);
    }

    /// <param name="command">The one that is not answered once RA has been told to stop.</param>
    [Theory(Timeout = 30_000)]
    [InlineData(":E1")]
    [InlineData(":E2")]
    [InlineData(":f1")]
    [InlineData(":j1")]
    public async Task ASyncThatFailsLeavesTheMountTracking(string command)
    {
        var times = Tries;
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        var isStopped = false;
        rig.Link.WatchCommands(sent =>
        {
            isStopped |= sent is ":K1";
            return isStopped && sent.StartsWith(command, StringComparison.Ordinal) && times-- > 0 ? LinkFault.CommandLost : LinkFault.None;
        });

        await Should.ThrowAsync<Exception>(async () => await rig.Mount.SyncRaDecAsync(3, 41, ct));

        times.ShouldBeLessThanOrEqualTo(0, "premise");
        rig.IsTrackingAtSidereal.ShouldBeTrue();
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASyncDoesNotTurnTrackingOn(bool isTurnedOffMeanwhile)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: isTurnedOffMeanwhile, ct);
        var isTurnedOff = false;
        rig.Link.WatchCommands(sent =>
        {
            if (isTurnedOffMeanwhile && sent.StartsWith(":E1", StringComparison.Ordinal))
            {
                rig.Link.DoBeforeTheNext(async () =>
                {
                    await rig.Mount.SetTrackingAsync(false, ct);
                    isTurnedOff = true;
                });
            }
            return LinkFault.None;
        });

        await rig.Mount.SyncRaDecAsync(3, 41, ct);

        isTurnedOff.ShouldBe(isTurnedOffMeanwhile, "premise");
        await rig.ShouldStandAsync("after the sync", ct);
    }

    /// <summary>The simulated board keeps the rule that the driver had broken unseen.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ABoardRefusesAPositionForAnAxisThatRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);

        (await AskBoardAsync(rig, ":E1000080\r", ct)).ShouldBe("!2");
        (await AskBoardAsync(rig, ":E2000080\r", ct)).ShouldBe("=", "Dec stands");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("e", "1")]
    [InlineData("a", "1")]
    [InlineData("a", "2")]
    [InlineData("b", "1")]
    [InlineData("g", "1")]
    [InlineData("j", "1")]
    [InlineData("P", "1")]
    public async Task AConnectThatIsNotAnsweredSaysSo(string command, string axis)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = NewRig();
        rig.Link.WatchCommands(sent => sent.StartsWith($":{command}{axis}", StringComparison.Ordinal) ? LinkFault.CommandLost : LinkFault.None);

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Mount.ConnectAsync(ct));

        ex.Message.ShouldContain($":{command}{axis}");
        rig.Mount.Connected.ShouldBeFalse();
        rig.Link.Watch();
        await rig.Mount.ConnectAsync(ct);
        rig.Mount.Connected.ShouldBeTrue("the next one runs the whole of it again");
    }

    /// <summary>A board that says that it does not know its steps per turn, or its timer's frequency, will not know them the next time either. Nor is nought one of them.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData('e', '1', "!0\r")]
    [InlineData('a', '1', "!0\r")]
    [InlineData('a', '1', "=000000\r")]
    [InlineData('a', '2', "!0\r")]
    [InlineData('a', '2', "=000000\r")]
    [InlineData('b', '1', "!0\r")]
    [InlineData('b', '1', "=000000\r")]
    public async Task AConnectIsRefusedByABoardThatDoesNotSayHowItTurns(char command, char axis, string response)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = NewRig();
        rig.Board.InjectCommandFault(command, axis, occurrences: int.MaxValue, response);

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Mount.ConnectAsync(ct));

        ex.Message.ShouldContain($":{command}{axis}");
        rig.Link.Sent.Count(sent => sent == $":{command}{axis}").ShouldBe(1);
    }

    /// <summary>What a mount can be driven without does not keep it from connecting.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData('s', '1', null)]
    [InlineData('s', '2', "!0\r")]
    [InlineData('g', '1', "!0\r")]
    [InlineData('q', '1', null)]
    [InlineData('P', '1', "!0\r")]
    [InlineData('P', '2', "!0\r")]
    [InlineData('F', '2', "!0\r")]
    public async Task AConnectDoesWithoutWhatItDoesNotNeed(char command, char axis, string? response)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = NewRig();
        rig.Board.InjectCommandFault(command, axis, occurrences: int.MaxValue, response);

        await rig.Mount.ConnectAsync(ct);

        await rig.Mount.SetTrackingAsync(true, ct);
        rig.IsTrackingAtSidereal.ShouldBeTrue();
    }

    /// <summary>
    /// A connect finds that the power was gone by the axes, which are not initialised, and then initialises them. Where it fails after that, the next one sees nothing of it any
    /// more on a board that came back a step off its home, so what the first one found stands.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task ALossThatAConnectFoundIsKeptThoughItThenFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        await LosePowerAStepOffHomeAsync(rig, ct);
        rig.Link.WatchCommands(static sent => sent.StartsWith(":P1", StringComparison.Ordinal) ? LinkFault.CommandLost : LinkFault.None);
        await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Mount.ConnectAsync(ct));
        rig.Link.Sent.ShouldContain(":F2", "premise: it had initialised the axes");
        rig.Link.Watch();

        await rig.Mount.ConnectAsync(ct);

        rig.Mount.PositionLoss.ShouldNotBeNull();
        await rig.Mount.RestorePositionAsync(MountPositionRestore.LastKnown, ct);
        await rig.Mount.DisconnectAsync(ct);
        await rig.Mount.ConnectAsync(ct);
        rig.Mount.PositionLoss.ShouldBeNull("it was restored since");
    }

    /// <summary>A poll asks one axis after the other. What the first said can be from before a restore that has ended by the time the second has answered.</summary>
    [Fact(Timeout = 30_000)]
    public async Task APollThatARestoreOvertakesFindsNoLoss()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        rig.Board.PowerCycle();
        await rig.Mount.IsSlewingAsync(ct);
        rig.Mount.PositionLoss.ShouldNotBeNull("premise: a poll found it");
        var isRestored = false;
        rig.Link.Watch(exchange =>
        {
            if (exchange is 0)
            {
                rig.Link.DoBeforeTheNext(async () =>
                {
                    await rig.Mount.RestorePositionAsync(MountPositionRestore.LastKnown, ct);
                    isRestored = true;
                });
            }
            return LinkFault.None;
        });

        await rig.Mount.IsSlewingAsync(ct);

        isRestored.ShouldBeTrue("premise");
        rig.Mount.PositionLoss.ShouldBeNull("it was restored since");
    }

    /// <summary>The power goes while nobody is connected, and the board comes back reading one step off its home.</summary>
    private static async Task LosePowerAStepOffHomeAsync(Rig rig, CancellationToken cancellationToken)
    {
        await rig.Mount.DisconnectAsync(cancellationToken);
        rig.Board.PowerCycle();
        (await AskBoardAsync(rig, ":E2010080\r", cancellationToken)).ShouldBe("=");
        rig.Board.Steps.ShouldBe((0, 1), "premise: a step off its home");
    }

    /// <summary>
    /// A poll that comes in the middle of a connect reads axes that are not initialised, as the connect does a moment later. It leaves it to that: a board that comes back a
    /// step off its home shows by nothing else that its power was gone, and whoever initialises the axes first wipes that out.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AConnectFindsThatThePowerWasGoneWhoeverAsksMeanwhile()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        await LosePowerAStepOffHomeAsync(rig, ct);
        // The next evening, in a program that was started again.
        var later = new Rig(rig.Device, rig.Services, rig.Clock);
        bool? isTracking = null;
        rig.Link.WatchCommands(sent =>
        {
            if (sent is ":e1")
            {
                rig.Link.DoBeforeTheNext(async () => isTracking = await later.Mount.IsTrackingAsync(ct));
            }
            return LinkFault.None;
        });

        await later.Mount.ConnectAsync(ct);

        isTracking.ShouldBe(false, "premise: it was asked meanwhile");
        later.Mount.PositionLoss.ShouldNotBeNull();
    }

    /// <summary>Nothing else closes it: a snap that was cancelled left it open until the next one.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AnExposureThatIsCancelledClosesTheShutter()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        rig.Clock.ExternalTimePump = true;
        rig.Link.Watch();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var exposure = rig.Mount.CameraSnapAsync(new CameraSnapSettings(TimeSpan.FromMinutes(1), TimeSpan.Zero, 1), cancel.Token).AsTask();
        await rig.Clock.WaitForFirstWaiterAsync(ct);
        rig.Link.Sent.ShouldBe([":O11"], "premise: it is open");

        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () => await exposure);
        rig.Link.Sent.ShouldBe([":O11", ":O10"]);
    }

    private static async Task<string?> AskBoardAsync(Rig rig, string command, CancellationToken cancellationToken)
    {
        await rig.Board.TryWriteAsync(Encoding.ASCII.GetBytes(command), cancellationToken);
        return await rig.Board.TryReadTerminatedAsync("\r"u8.ToArray(), cancellationToken);
    }

    /// <summary>Within a tenth of a second of time, which RA tracks in as long.</summary>
    private static async Task ShouldReadAsync(Rig rig, double ra, double dec, CancellationToken cancellationToken)
    {
        (CoordinateUtils.ConditionHA(await rig.Mount.GetRightAscensionAsync(cancellationToken) - ra) * 3600).ShouldBe(0, 0.1, "seconds of time off in RA");
        (await rig.Mount.GetDeclinationAsync(cancellationToken)).ShouldBe(dec, 0.001);
    }
}
