using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Astrometry.Focus;

/// <summary>
/// How a compensated move commands the focuser and asks whether it has arrived. The session passes
/// its resilient versions (a transient fault retried and counted against reconnect escalation, like
/// every other hot-path driver call); a caller with no resilience layer takes <see cref="Direct"/>.
/// <para>A move-wait that polled the driver directly stopped at the first failed read: a driver that
/// reported the failure as "not moving" ended the wait while the focuser was still travelling, and one
/// that throws failed the whole autofocus run on a single glitch the resilience layer would have
/// retried (#781).</para>
/// </summary>
public readonly record struct FocuserMotion(
    Func<int, CancellationToken, ValueTask> BeginMoveAsync,
    Func<CancellationToken, ValueTask<bool>> IsMovingAsync)
{
    /// <summary>The driver's own calls, a status asked again where one is lost: for a caller that is not a run.</summary>
    public static FocuserMotion Direct(IFocuserDriver focuser)
        => new(async (position, ct) => await focuser.BeginMoveAsync(position, ct).ConfigureAwait(false),
            ct => focuser.ReadStatusAsync(focuser.GetIsMovingAsync, ct));

    /// <summary>How long a focuser may stand in one place and say that it moves. Long, since a driver may give its old position until the move is over.</summary>
    public static readonly TimeSpan MaxStandstill = TimeSpan.FromMinutes(5);

    /// <summary>How often a focuser on its way is asked whether it has arrived.</summary>
    private static readonly TimeSpan ArrivalPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>How often it is asked where it is, which only tells whether it gets anywhere.</summary>
    private static readonly TimeSpan PositionPoll = TimeSpan.FromSeconds(5);

    /// <summary>What the caller does while the focuser is on its way: a run polls its devices, which is what keeps the mount's limits.</summary>
    public Func<CancellationToken, ValueTask>? WhileItMovesAsync { get; init; }

    /// <summary>
    /// The one wait for a move: until <paramref name="focuser"/> says that it stands. One that says for ever that it moves (its driver has lost sight of it, or
    /// something holds it short of where it was sent) held whoever waited for as long, a run over a tracking mount included. It is halted once it has stood in one
    /// place for <see cref="MaxStandstill"/>. No limit is set to a move that gets on.
    /// </summary>
    /// <exception cref="TimeoutException">The focuser stands still and says that it moves.</exception>
    public async ValueTask WaitUntilItStandsAsync(IFocuserDriver focuser, ITimeProvider timeProvider, CancellationToken cancellationToken)
    {
        int? position = null;
        var stoodSince = timeProvider.GetTimestamp();
        var askedWhere = stoodSince;
        while (await IsMovingAsync(cancellationToken))
        {
            if (WhileItMovesAsync is { } whileItMovesAsync)
            {
                await whileItMovesAsync(cancellationToken);
            }
            await timeProvider.SleepAsync(ArrivalPoll, cancellationToken);
            if (timeProvider.GetElapsedTime(askedWhere) < PositionPoll)
            {
                continue;
            }

            askedWhere = timeProvider.GetTimestamp();
            if (await PositionOrNullAsync(focuser, cancellationToken) is { } now && now != position)
            {
                position = now;
                stoodSince = askedWhere;
            }
            else if (timeProvider.GetElapsedTime(stoodSince) >= MaxStandstill)
            {
                await GiveUpAsync(focuser, position, cancellationToken);
            }
        }
    }

    // A position that is not answered says nothing either way, and is asked for again at the next look.
    private static async ValueTask<int?> PositionOrNullAsync(IFocuserDriver focuser, CancellationToken cancellationToken)
    {
        try
        {
            return await focuser.GetPositionAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async ValueTask GiveUpAsync(IFocuserDriver focuser, int? position, CancellationToken cancellationToken)
    {
        Exception? notHalted = null;
        try
        {
            await focuser.BeginHaltAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            notHalted = ex;
        }

        var where = position is { } stands ? $"stands at {stands}" : "does not say where it is";
        throw new TimeoutException(
            $"{focuser.Name} says that it moves and {where}, for {MaxStandstill.TotalMinutes:F0} minutes now. Check that it has power and that nothing holds it.", notHalted);
    }
}

/// <summary>
/// Provides backlash-compensated focuser movement. Always approaches the target
/// from the preferred direction (determined by <see cref="FocusDirection"/>) by
/// overshooting past the target and returning, ensuring consistent mechanical engagement.
/// </summary>
public static class BacklashCompensation
{
    /// <summary>
    /// Moves the focuser to <paramref name="targetPosition"/> with backlash compensation,
    /// always approaching from the preferred direction as defined by <paramref name="focusDirection"/>.
    /// When a direction reversal occurs, overshoots past target and returns from the preferred side.
    /// Every move and every is-moving poll goes through <paramref name="motion"/>.
    /// </summary>
    public static async Task MoveWithCompensationAsync(
        IFocuserDriver focuser,
        FocuserMotion motion,
        int targetPosition,
        int currentPosition,
        int backlashStepsIn,
        int backlashStepsOut,
        FocusDirection focusDirection,
        ITimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (targetPosition == currentPosition)
        {
            return;
        }

        var movingPositive = targetPosition > currentPosition;
        var approachingFromPreferred = movingPositive == focusDirection.PreferredDirectionIsPositive;

        if (approachingFromPreferred)
        {
            // Moving in the preferred direction: no compensation needed, just move directly
            await MoveAndWaitAsync(focuser, motion, targetPosition, timeProvider, cancellationToken);
        }
        else
        {
            // Moving against the preferred direction: overshoot past target, then approach from preferred side
            var backlashSteps = movingPositive ? backlashStepsOut : backlashStepsIn;
            if (backlashSteps > 0)
            {
                // Overshoot past target in the movement direction
                var overshootPos = movingPositive
                    ? targetPosition + backlashSteps
                    : targetPosition - backlashSteps;

                // Within the focuser's travel, whose floor may be below zero (IFocuserDriver.MinStep)
                overshootPos = focuser.ClampToTravel(overshootPos);

                await MoveAndWaitAsync(focuser, motion, overshootPos, timeProvider, cancellationToken);
            }
            // Now approach target from the preferred direction
            await MoveAndWaitAsync(focuser, motion, targetPosition, timeProvider, cancellationToken);
        }
    }

    private static async Task MoveAndWaitAsync(
        IFocuserDriver focuser,
        FocuserMotion motion,
        int position,
        ITimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await motion.BeginMoveAsync(position, cancellationToken);
        await motion.WaitUntilItStandsAsync(focuser, timeProvider, cancellationToken);
    }
}
