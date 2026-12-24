using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Devices;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A compensated move commands the focuser and polls it only through the <see cref="FocuserMotion"/> it is
/// handed, which is how the session's resilient reads reach the move-wait (#781). The driver here throws
/// on any direct call, so a helper that bypassed the motion fails the test.
/// </summary>
public class BacklashCompensationMotionTests
{
    [Fact]
    public async Task EveryMoveAndPollGoesThroughTheSuppliedMotionNeverTheDriver()
    {
        var ct = TestContext.Current.CancellationToken;
        var focuser = Substitute.For<IFocuserDriver>();
        focuser.MaxStep.Returns(10_000);
        focuser.GetIsMovingAsync(Arg.Any<CancellationToken>()).Returns<ValueTask<bool>>(_ => throw new IOException("polled the driver directly"));
        focuser.BeginMoveAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new IOException("moved the driver directly"));

        var moves = new List<int>();
        var polls = 0;
        var motion = new FocuserMotion(
            (position, _) => { moves.Add(position); return ValueTask.CompletedTask; },
            _ => ValueTask.FromResult(++polls % 2 == 1)); // each move: moving once, then arrived

        // Against the preferred (outward, positive) direction, so the move overshoots and comes back.
        await BacklashCompensation.MoveWithCompensationAsync(
            focuser, motion, targetPosition: 800, currentPosition: 1000, backlashStepsIn: 20, backlashStepsOut: 20,
            new FocusDirection(PreferOutward: true, OutwardIsPositive: true), new FakeTimeProviderWrapper(), ct);

        moves.ShouldBe([780, 800]);
        polls.ShouldBe(4);
    }

    [Theory]
    [InlineData(0, new[] { 0, 5 })]
    [InlineData(-1000, new[] { -15, 5 })]
    public async Task AnOvershootBelowZeroStopsAtTheFocusersOwnFloor(int minStep, int[] expectedMoves)
    {
        // From 50 down to 5 against the preferred (outward, positive) direction, with 20 steps of backlash: the
        // overshoot wants -15. A focuser that counts from 0 stops it at 0; one whose counter goes negative (a QHY
        // QFOC, #1763) takes it, so its backlash is taken out like any other's.
        var ct = TestContext.Current.CancellationToken;
        var focuser = Substitute.For<IFocuserDriver>();
        focuser.MinStep.Returns(minStep);
        focuser.MaxStep.Returns(10_000);

        var moves = new List<int>();
        var polls = 0;
        var motion = new FocuserMotion(
            (position, _) => { moves.Add(position); return ValueTask.CompletedTask; },
            _ => ValueTask.FromResult(++polls % 2 == 1));

        await BacklashCompensation.MoveWithCompensationAsync(
            focuser, motion, targetPosition: 5, currentPosition: 50, backlashStepsIn: 20, backlashStepsOut: 20,
            new FocusDirection(PreferOutward: true, OutwardIsPositive: true), new FakeTimeProviderWrapper(), ct);

        moves.ShouldBe(expectedMoves);
    }

    /// <summary>
    /// A focuser that something holds, or whose driver has lost sight of it, says for ever that it moves, and whoever waited for it did so for as long: an
    /// autofocus over a tracking mount, a filter change, a move by hand.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(true, "Focuser 1 says that it moves and stands at 700, for 5 minutes now. Check that it has power and that nothing holds it.")]
    [InlineData(false, "Focuser 1 says that it moves and does not say where it is, for 5 minutes now. Check that it has power and that nothing holds it.")]
    public async Task AFocuserThatStandsStillAndSaysThatItMovesIsHaltedAndGivenUp(bool saysWhereItIs, string words)
    {
        var ct = TestContext.Current.CancellationToken;
        ITimeProvider clock = new FakeTimeProviderWrapper();
        var began = clock.GetTimestamp();
        var focuser = Substitute.For<IFocuserDriver>();
        focuser.Name.Returns("Focuser 1");
        focuser.GetPositionAsync(Arg.Any<CancellationToken>()).Returns(_ => saysWhereItIs ? ValueTask.FromResult(700) : throw new IOException("no answer"));
        var looks = 0;
        var motion = new FocuserMotion((_, _) => ValueTask.CompletedTask, _ => ValueTask.FromResult(true))
        {
            WhileItMovesAsync = _ => { looks++; return ValueTask.CompletedTask; },
        };

        var failure = await Should.ThrowAsync<TimeoutException>(async () => await motion.WaitUntilItStandsAsync(focuser, clock, ct));

        failure.Message.ShouldBe(words);
        await focuser.Received(1).BeginHaltAsync(Arg.Any<CancellationToken>());
        clock.GetElapsedTime(began).ShouldBeInRange(FocuserMotion.MaxStandstill, FocuserMotion.MaxStandstill + TimeSpan.FromSeconds(10));
        looks.ShouldBeGreaterThan(1000, "the caller has its say all the while: a run looks after its mount then");
    }

    /// <summary>The limit is on standing still: a slow focuser on a long way is waited for, also over a while in which it does not say where it is.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ALongMoveIsWaitedForAsLongAsItGetsOn()
    {
        var ct = TestContext.Current.CancellationToken;
        ITimeProvider clock = new FakeTimeProviderWrapper();
        var began = clock.GetTimestamp();
        var arrivesAfter = 4 * FocuserMotion.MaxStandstill;
        var focuser = Substitute.For<IFocuserDriver>();
        focuser.GetPositionAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var minutes = (int)clock.GetElapsedTime(began).TotalMinutes;
            return minutes % 3 is 1 ? throw new IOException("no answer") : ValueTask.FromResult(minutes);
        });
        var motion = new FocuserMotion((_, _) => ValueTask.CompletedTask, _ => ValueTask.FromResult(clock.GetElapsedTime(began) < arrivesAfter));

        await motion.WaitUntilItStandsAsync(focuser, clock, ct);

        clock.GetElapsedTime(began).ShouldBeGreaterThanOrEqualTo(arrivesAfter);
        await focuser.DidNotReceive().BeginHaltAsync(Arg.Any<CancellationToken>());
    }
}
