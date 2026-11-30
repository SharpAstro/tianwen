using DIR.Lib;
using TianWen.Lib.Devices;

namespace TianWen.UI.Abstractions;

/// <summary>
/// How a long task a <see cref="Layout.Builder.BusyButton"/> shows ended, with when (DSN-1 v4, busy). A state class keeps one of these
/// and never a clock: the handler that ends the task stamps <see cref="At"/> from its <c>ITimeProvider</c> through
/// <see cref="Now"/>, and the painting tab reads the same reading back from <c>WindowUiSettings.MotionMilliseconds</c>.
/// </summary>
/// <param name="Phase">Done or Failed.</param>
/// <param name="Text">The result beside a done button, the reason beside a failed one.</param>
/// <param name="At">The motion clock's reading when the task ended, in milliseconds.</param>
public sealed record BusyOutcome(Layout.BusyPhase Phase, string? Text, long At)
{
    /// <summary>The motion clock's reading for <paramref name="time"/>: the one stamp every outcome is made with.</summary>
    public static long Now(ITimeProvider time) => MotionClock.MillisecondsAt(time.GetTimestamp(), time.TimestampFrequency);

    /// <summary>A task that finished with <paramref name="result"/>, at <paramref name="time"/>'s now.</summary>
    public static BusyOutcome Done(ITimeProvider time, string? result) => new(Layout.BusyPhase.Done, result, Now(time));

    /// <summary>A task that failed for <paramref name="reason"/>, at <paramref name="time"/>'s now.</summary>
    public static BusyOutcome Failed(ITimeProvider time, string reason) => new(Layout.BusyPhase.Failed, reason, Now(time));

    /// <summary>Whether this outcome is still shown at <paramref name="nowMilliseconds"/> (three seconds, <see cref="Layout.BusyState.HoldsDone"/>).</summary>
    public bool IsHeld(long nowMilliseconds) => Layout.BusyState.HoldsDone(At, nowMilliseconds);

    /// <summary>
    /// The state a busy button is drawn in: busy while the task <paramref name="running"/> (a Stop segment grows only when the
    /// caller then passes an <c>onStop</c>), else the held outcome, else rest.
    /// </summary>
    public static Layout.BusyState StateFor(bool running, BusyOutcome? outcome, long nowMilliseconds)
        => running ? Layout.BusyState.Busy
        : outcome is { } o && o.IsHeld(nowMilliseconds)
            ? (o.Phase == Layout.BusyPhase.Done ? Layout.BusyState.Done(o.Text) : Layout.BusyState.Failed(o.Text ?? "Failed"))
            : Layout.BusyState.Rest;

    /// <summary>True while a Done or Failed outcome is held: the GUI owes the frame that ends it.</summary>
    public static bool IsHolding(BusyOutcome? outcome, long nowMilliseconds) => outcome is { } o && o.IsHeld(nowMilliseconds);
}
