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
using Rig = TianWen.Lib.Tests.LossySkywatcherRig;

namespace TianWen.Lib.Tests;

/// <summary>
/// A Skywatcher board that does not take a command however often it is sent: whoever asked is told, and the mount is left as it was or standing, never running
/// where the caller takes it for stopped. <see cref="SkywatcherLinkFaultTests"/> loses one exchange at a time, which the driver makes good.
/// </summary>
[Collection("Skywatcher")]
public sealed class SkywatcherLostCommandTests(ITestOutputHelper output) : IDisposable
{
    private const double SiderealDegPerSec = Rig.SiderealDegPerSec;
    private const double JogDegPerSec = 2.0;

    /// <summary>How often the driver tries an exchange before it gives up on it.</summary>
    private const int Tries = 3;

    private readonly TempFolders _temp = new();
    private DirectoryInfo? _folder;

    public void Dispose() => _temp.Dispose();

    private Rig NewRig(string settings = "") => Rig.Create(output, _folder ??= _temp.Create("lost-command"), settings);

    private Task<Rig> ConnectAsync(bool isTracking, CancellationToken cancellationToken, string settings = "")
        => Rig.ConnectAsync(output, _folder ??= _temp.Create("lost-command"), isTracking, cancellationToken, settings);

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
        ["a park"] = static (rig, ct) => rig.Mount.ParkAsync(ct),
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

    /// <summary>
    /// A button ends a goto or a park, and the board does not answer any more once the first axis was told to stop. The caller hears that the move failed, so neither axis goes on.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData("a goto", TelescopeAxis.Primary)]
    [InlineData("a goto", TelescopeAxis.Seconary)]
    [InlineData("a park", TelescopeAxis.Seconary)]
    public async Task ASlewOfWhichNobodyKnowsWhetherItEndedIsStopped(string slew, TelescopeAxis axis)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        await Asks[slew](rig, ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        (await rig.Link.IsRunningAsync('1', ct) && await rig.Link.IsRunningAsync('2', ct)).ShouldBeTrue("premise: it is under way");
        var isTold = false;
        rig.Link.WatchCommands(sent => (isTold |= sent is ":K1") && sent[1] is 'f' ? LinkFault.ReplyLost : LinkFault.None);

        await Should.ThrowAsync<IOException>(async () => await rig.Mount.MoveAxisAsync(axis, JogDegPerSec, ct));

        rig.Link.Sent.Where(static sent => sent[1] is not 'f').ShouldBe([":K1", ":K2", ":K1", ":K2"], "both are told at once, and told again where nobody answers");
        rig.Link.Watch();
        await rig.ShouldStandAsync("after a jog that failed", ct);
        (await rig.Mount.IsSlewingAsync(ct)).ShouldBeFalse("and the next poll does not send it on");
        await rig.ShouldStandAsync("after that poll", ct);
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
    /// A goto or a park fails with RA on its way already where Dec's start is lost, and the question whether it was taken, too. RA at its target with Dec where it was is a place
    /// nobody asked for, and at a safety limit a mount that did not park is said to have been stopped.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData("a goto")]
    [InlineData("a park")]
    public async Task ASlewThatFailsWithRaOnItsWayStopsIt(string slew)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        var isRaOnItsWay = false;
        rig.Link.WatchCommands(LostUntilAStop(sent => sent is ":J2" && (isRaOnItsWay = rig.Board.RaMotion.Running), LinkFault.CommandLost));

        await Should.ThrowAsync<IOException>(async () => await Asks[slew](rig, ct));

        isRaOnItsWay.ShouldBeTrue("premise");
        await rig.ShouldStandAsync("after a slew that failed", ct);
        (await rig.Mount.IsSlewingAsync(ct)).ShouldBeFalse();
        (await rig.Mount.AtParkAsync(ct)).ShouldBeFalse();
    }

    /// <summary>
    /// A mount on its way home that does not answer for a while. Whoever waits for it is told that it failed, and nobody else knows of the slew: a button stopped its own axis then, and
    /// the other one went on.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AWayHomeThatFailsIsOver()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        rig.Link.WatchCommands(LostUntilAStop(sent => sent is ":f1" && rig.Link.Sent.Any(static before => before is ":J2")));

        await Should.ThrowAsync<IOException>(async () => await rig.Mount.FindHomeAsync(ct));

        rig.Link.Sent.TakeLast(2).ShouldBe([":K1", ":K2"]);
        rig.Link.Watch(); // it answers again
        await rig.ShouldStandAsync("after a way home that failed", ct);
        (await rig.Mount.IsSlewingAsync(ct)).ShouldBeFalse();
        rig.Board.Steps.Ra.ShouldNotBe(0);
        rig.Board.Steps.Dec.ShouldNotBe(0);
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
    /// What comes first is the rest of a reply that was cut short, which is passed over, or what a command before it was answered. A question is answered with data, so it is
    /// asked again then, and the second answer to it is not taken for where Dec stands.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData("02F")]
    [InlineData("")]
    [InlineData("=")]
    public async Task WhatIsNoAnswerToAQuestionIsNotTakenForOne(string noise)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        rig.Link.Latency = TimeSpan.FromMilliseconds(100);
        rig.Link.NoiseAhead = noise;

        (await rig.Mount.GetAxisPositionAsync(TelescopeAxis.Primary, ct)).ShouldBe(rig.Board.Steps.Ra);
        (await rig.Mount.GetAxisPositionAsync(TelescopeAxis.Seconary, ct)).ShouldBe(rig.Board.Steps.Dec);
    }

    /// <summary>
    /// A board that does not know the question for its rate is taken to have the pulse's where the answer to that was lost: sent again, the pulse of one that had it would be twice
    /// as long. A correction that was not made is made after the next frame.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(LinkFault.ReplyLost)]
    [InlineData(LinkFault.CommandLost)]
    public async Task APulseIsNotStartedAgainOnABoardThatDoesNotSayItsRate(LinkFault fault)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        rig.Board.InjectCommandFault('i', '1', occurrences: int.MaxValue, response: "!0\r");
        var rates = 0;
        rig.Link.WatchCommands(sent => sent.StartsWith(":I1", StringComparison.Ordinal) && rates++ == 0 ? fault : LinkFault.None);

        await rig.Mount.StartPulseGuideAsync(GuideDirection.West, TimeSpan.FromSeconds(1), ct);
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }

        rates.ShouldBe(2, "the pulse's, and the sidereal one");
        rig.IsTrackingAtSidereal.ShouldBeTrue();
    }

    /// <summary>A refusal says itself that the rate was not taken. A board that does not know the question would be taken to have it.</summary>
    [Fact(Timeout = 30_000)]
    public async Task NothingIsAskedAboutARateThatWasRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        rig.Link.Watch();
        rig.Board.InjectCommandFault('I', '1', occurrences: Tries, response: "!3\r");

        await Should.ThrowAsync<SkywatcherDriverException>(async () => await rig.Mount.StartPulseGuideAsync(GuideDirection.West, TimeSpan.FromSeconds(1), ct));

        rig.Link.Sent.ShouldNotContain(":i1");
        rig.IsTrackingAtSidereal.ShouldBeTrue();
    }

    /// <summary>It came after its question had been given up on, and nobody was asking anything. It is still there when the next question goes out.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AReplyThatCameWhenNobodyWaitedIsThrownAway()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        rig.Link.Latency = TimeSpan.FromSeconds(10);
        await Should.ThrowAsync<IOException>(async () => await rig.Mount.GetAxisPositionAsync(TelescopeAxis.Primary, ct));
        rig.Clock.Advance(rig.Link.Latency);
        rig.Link.Latency = TimeSpan.Zero;

        (await rig.Mount.GetAxisPositionAsync(TelescopeAxis.Seconary, ct)).ShouldBe(rig.Board.Steps.Dec);
    }

    /// <summary>
    /// The target moves on with the sky while a goto is under way, so it is sent again from where it ended. Where the board does not take that, the poll that asked is not told of a
    /// goto that failed: the next one sends it again.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task ACorrectionOfAGotoThatIsNotTakenIsSentByTheNextPoll()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        var ra = CoordinateUtils.ConditionRA(await rig.Mount.GetSiderealTimeAsync(ct) - 1);
        await rig.Mount.BeginSlewRaDecAsync(ra, 10, ct);
        var lost = 0;
        rig.Link.WatchCommands(sent => sent.StartsWith(":G1", StringComparison.Ordinal) && lost++ < Tries ? LinkFault.CommandLost : LinkFault.None);

        (await rig.Mount.WaitForSlewCompleteAsync(ct)).ShouldBeTrue();

        lost.ShouldBeGreaterThan(Tries, "premise: the correction was lost, and sent again");
        // The first pass takes ten seconds and ends 150 arcsec behind the sky. This board stands from the end of a pass until the poll that finds it there.
        (await rig.Mount.GetRightAscensionAsync(ct)).ShouldBe(ra, 60 / 3600.0 / 15);
    }

    /// <summary>Taken for a refusal, noise had the command sent again, and answered twice.</summary>
    [Fact(Timeout = 30_000)]
    public async Task NoiseIsNoRefusal()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        rig.Link.Watch();
        rig.Link.Latency = TimeSpan.FromMilliseconds(100);
        rig.Link.NoiseAhead = "02F";

        await rig.Mount.SetGuideRateDeclinationAsync(0.5 * SiderealDegPerSec, ct);

        rig.Link.NoiseAhead.ShouldBeNull("premise");
        rig.Link.Sent.ShouldBeUnique();
    }

    /// <summary>A pulse that is over by the time the driver knows that its start was taken is ended then, not held for less than nothing.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(GuideDirection.West, ":I1")]
    [InlineData(GuideDirection.North, ":J2")]
    public async Task APulseThatIsOverBeforeItsStartIsKnownEndsThen(GuideDirection direction, string start)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        var isLost = false;
        rig.Link.WatchCommands(sent => !isLost && (isLost = sent.StartsWith(start, StringComparison.Ordinal)) ? LinkFault.ReplyLost : LinkFault.None);
        var asked = rig.Clock.GetUtcNow();

        await rig.Mount.StartPulseGuideAsync(direction, TimeSpan.FromMilliseconds(100), ct);
        while (await rig.Mount.IsPulseGuidingAsync(ct))
        {
            await Task.Delay(1, ct);
        }

        isLost.ShouldBeTrue("premise");
        (rig.Clock.GetUtcNow() - asked).ShouldBeLessThan(TimeSpan.FromSeconds(1));
        rig.IsTrackingAtSidereal.ShouldBeTrue();
        (await rig.Link.IsRunningAsync('2', ct)).ShouldBeFalse();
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

    /// <summary>
    /// A stop of RA with no button held is not sent to a mount that tracks (SkywatcherParkTests). It is where RA turns in another way, such as for a button that was held as the
    /// link broke: faster, backwards, or with tracking's step period in the high-speed mode, where that is 16 times as fast.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(true, false, 2)]
    [InlineData(false, false, 1)]
    [InlineData(true, true, 1)]
    public async Task AReleaseOfNoButtonStopsRaThatMovesOtherwise(bool forward, bool isHighSpeed, uint faster)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        var sidereal = SkywatcherProtocol.DecodeUInt24((await AskBoardAsync(rig, ":i1\r", ct)).ShouldNotBeNull().AsSpan(1, 6));
        var mode = SkywatcherProtocol.EncodeMotionMode(isHighSpeed ? SkywatcherMotionFunc.HighSpeedSlew : SkywatcherMotionFunc.LowSpeedSlew, forward, southernHemisphere: false);
        foreach (var command in (string[])[":L1", $":G1{mode}", $":I1{SkywatcherProtocol.EncodeUInt24(sidereal / faster)}", ":J1"])
        {
            (await AskBoardAsync(rig, $"{command}\r", ct)).ShouldBe("=", command);
        }
        rig.Board.RaMotion.Running.ShouldBeTrue("premise");

        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, ct);

        await rig.ShouldStandAsync("after the release", ct);
    }

    /// <summary>Nor is it left out where the board does not say how RA turns.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(":f1")]
    [InlineData(":i1")]
    public async Task AReleaseOfNoButtonStopsRaThatDoesNotSayHowItMoves(string unanswered)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        rig.Link.WatchCommands(sent => sent.StartsWith(unanswered, StringComparison.Ordinal) ? LinkFault.CommandLost : LinkFault.None);

        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, ct);

        rig.Link.Watch();
        await rig.ShouldStandAsync("after the release", ct);
    }

    /// <summary>A button that was let go of says nothing of who turns RA later. Tracking that the handset started goes on after a sync.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ASyncKeepsTrackingThatWasStartedAtTheHandsetAfterAMove()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        var sidereal = (await AskBoardAsync(rig, ":i1\r", ct)).ShouldNotBeNull()[1..7];
        await rig.Mount.SetTrackingAsync(false, ct);
        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 8 * SiderealDegPerSec, ct);
        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, ct);
        await rig.ShouldStandAsync("premise", ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(5)); // nobody has looked at RA since its stop, but it does not take that long
        foreach (var command in (string[])[$":G1{SkywatcherProtocol.EncodeMotionMode(SkywatcherMotionFunc.LowSpeedSlew, forward: true, southernHemisphere: false)}", $":I1{sidereal}", ":J1"])
        {
            (await AskBoardAsync(rig, $"{command}\r", ct)).ShouldBe("=", command);
        }

        await rig.Mount.SyncRaDecAsync(3, 41, ct);

        rig.IsTrackingAtSidereal.ShouldBeTrue();
    }

    /// <summary>
    /// The move of a button is over for good where the power went, or RA stands as somebody connects. The handset may have the mount track by the time that the button is let go of.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AButtonWhoseMoveIsOverLeavesTheTrackingOfAHandsetAlone(bool isPowerGone)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: false, ct);
        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, SiderealDegPerSec, ct);
        if (isPowerGone)
        {
            rig.Board.PowerCycle();
            await rig.Mount.IsSlewingAsync(ct); // which finds it
        }
        else
        {
            await rig.Mount.DisconnectAsync(ct);
            (await AskBoardAsync(rig, ":K1\r", ct)).ShouldBe("=");
            await rig.Mount.ConnectAsync(ct);
        }
        foreach (var command in (string[])[":F1\r", ":F2\r", ":G110\r", ":I1F23700\r", ":J1\r"])
        {
            (await AskBoardAsync(rig, command, ct)).ShouldBe("=", command);
        }
        rig.IsTrackingAtSidereal.ShouldBeTrue("premise: its handset has it track");

        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, ct);

        rig.IsTrackingAtSidereal.ShouldBeTrue();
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

    /// <summary>
    /// A button is held in RA on a mount that tracks, and the power goes. The move goes with it, and so does the tracking that it rode on: the mount stands once it has its position
    /// again, and after the button is let go of. It tracked after either, and stood where nobody had held a button.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData("a poll", true)]
    [InlineData("a poll", false)]
    [InlineData("a connect", true)]
    [InlineData("a connect", false)]
    [InlineData("the sync", true)]
    public async Task AMoveIsOverWhereThePowerGoes(string foundBy, bool isSynced)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 8 * SiderealDegPerSec, ct);
        switch (foundBy)
        {
            case "a connect":
                await rig.Mount.DisconnectAsync(ct);
                rig.Board.PowerCycle();
                await rig.Mount.ConnectAsync(ct);
                break;
            case "a poll":
                rig.Board.PowerCycle();
                await rig.Mount.IsSlewingAsync(ct);
                break;
            default:
                rig.Board.PowerCycle();
                break;
        }
        (rig.Mount.PositionLoss is not null).ShouldBe(foundBy is not "the sync", "premise: it is found");

        await (isSynced ? rig.Mount.SyncRaDecAsync(3, 41, ct) : rig.Mount.RestorePositionAsync(MountPositionRestore.LastKnown, ct));
        rig.Mount.PositionLoss.ShouldBeNull("premise: it has its position again");
        rig.Board.RaMotion.Running.ShouldBeFalse("while the button is held");

        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, ct);
        rig.Board.RaMotion.Running.ShouldBeFalse("after it is let go of");
    }

    /// <summary>A mount goes on with a move while nobody is connected, and has to be stopped. Whoever lets go of the button after the next connect has it track again.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AMoveThatOutlastsItsConnectionEndsInTrackingAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 8 * SiderealDegPerSec, ct);
        await rig.Mount.DisconnectAsync(ct);
        await rig.Mount.ConnectAsync(ct);
        rig.IsTrackingAtSidereal.ShouldBeFalse("premise: it moves on");

        await rig.Mount.MoveAxisAsync(TelescopeAxis.Primary, 0, ct);

        rig.IsTrackingAtSidereal.ShouldBeTrue();
    }

    /// <summary>The handset may have a mount track again that lost its power, before anybody has told it where it is. A sync leaves it tracking then, as it leaves any other.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ASyncLeavesAMountTrackingThatHadLostItsPower()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(isTracking: true, ct);
        rig.Board.PowerCycle();
        await rig.Mount.IsSlewingAsync(ct);
        rig.Mount.PositionLoss.ShouldNotBeNull("premise: a poll found it");
        foreach (var command in (string[])[":F1\r", ":F2\r", ":G110\r", ":I1F23700\r", ":J1\r"])
        {
            (await AskBoardAsync(rig, command, ct)).ShouldBe("=", command);
        }
        rig.IsTrackingAtSidereal.ShouldBeTrue("premise: its handset has it track");

        await rig.Mount.SyncRaDecAsync(3, 41, ct);

        rig.Mount.PositionLoss.ShouldBeNull();
        rig.IsTrackingAtSidereal.ShouldBeTrue();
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
        var later = new Rig(rig.Device, rig.Services, rig.Clock, rig.Waits);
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
