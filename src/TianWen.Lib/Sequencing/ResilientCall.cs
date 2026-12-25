using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Alpaca;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// Wraps a single driver call with transient-retry, between-retry reconnect, and
/// opt-in fault reporting. Drop-in replacement for a naked <c>await driver.Op(...)</c>
/// in the Session hot path.
/// <para>
/// Classification:
/// <list type="bullet">
/// <item>Idempotent reads retry up to <see cref="ResilientCallOptions.MaxAttempts"/>
/// with exponential backoff.</item>
/// <item>Before every attempt, the first of a non-idempotent action included, a run has the driver
/// opened again where its connection is gone (<c>Session.OpenAgainAsync</c>, the <c>openAgain</c> of
/// each overload): strictly safer than racing a dead handle. Nobody else hands one in, so for them a
/// driver is never connected from here: a disconnect may be one somebody asked for, and a device
/// connected anew has lost what the caller had set on it.</item>
/// <item><see cref="OperationCanceledException"/> that matches the caller's
/// cancellation token is rethrown immediately, with no retry and no reconnect.</item>
/// <item>Non-transient exceptions (caller bugs: argument / invalid-operation /
/// not-supported) are rethrown immediately too, unless the connection is gone: whatever a
/// driver throws then is said of that.</item>
/// <item>What <c>openAgain</c> throws is the caller's: the device is back and is not to be
/// used as if nothing had happened.</item>
/// </list>
/// </para>
/// </summary>
internal static class ResilientCall
{
    public static ValueTask<T> InvokeAsync<T>(
        IDeviceDriver driver,
        Func<CancellationToken, ValueTask<T>> op,
        ResilientCallOptions options,
        CancellationToken cancellationToken,
        Func<IDeviceDriver, CancellationToken, ValueTask>? openAgain = null)
        => InvokeCoreAsync(driver, op, options, cancellationToken, openAgain);

    public static async ValueTask InvokeAsync(
        IDeviceDriver driver,
        Func<CancellationToken, ValueTask> op,
        ResilientCallOptions options,
        CancellationToken cancellationToken,
        Func<IDeviceDriver, CancellationToken, ValueTask>? openAgain = null)
    {
        await InvokeCoreAsync<object?>(driver, async ct =>
        {
            await op(ct).ConfigureAwait(false);
            return null;
        }, options, cancellationToken, openAgain).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="Task{T}"/>-returning overload. Drivers mix Task and ValueTask returns;
    /// this is a thin trampoline so callers don't have to wrap every <c>Task&lt;T&gt;</c>
    /// call site in <c>new ValueTask&lt;T&gt;(...)</c>.
    /// </summary>
    public static ValueTask<T> InvokeAsync<T>(
        IDeviceDriver driver,
        Func<CancellationToken, Task<T>> op,
        ResilientCallOptions options,
        CancellationToken cancellationToken,
        Func<IDeviceDriver, CancellationToken, ValueTask>? openAgain = null)
        => InvokeCoreAsync(driver, ct => new ValueTask<T>(op(ct)), options, cancellationToken, openAgain);

    /// <summary><see cref="Task"/>-returning (void) overload.</summary>
    public static async ValueTask InvokeAsync(
        IDeviceDriver driver,
        Func<CancellationToken, Task> op,
        ResilientCallOptions options,
        CancellationToken cancellationToken,
        Func<IDeviceDriver, CancellationToken, ValueTask>? openAgain = null)
    {
        await InvokeCoreAsync<object?>(driver, async ct =>
        {
            await op(ct).ConfigureAwait(false);
            return null;
        }, options, cancellationToken, openAgain).ConfigureAwait(false);
    }

    private static async ValueTask<T> InvokeCoreAsync<T>(
        IDeviceDriver driver,
        Func<CancellationToken, ValueTask<T>> op,
        ResilientCallOptions options,
        CancellationToken cancellationToken,
        Func<IDeviceDriver, CancellationToken, ValueTask>? openAgain)
    {
        using var _ = driver.Logger.BeginScope(new Dictionary<string, object?>
        {
            ["Device"] = driver.Name,
            ["Op"] = options.OperationName,
        });

        var backoff = options.InitialBackoff;

        for (var attempt = 1; ; attempt++)
        {
            if (openAgain is not null)
            {
                await openAgain(driver, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                return await op(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // The last attempt, and an action that is told once, throw to the caller, whose policy sets the session-level response.
            catch (Exception ex) when (options.IsIdempotent && attempt < options.MaxAttempts && IsWorthAnotherTry(driver, ex, openAgain is not null))
            {
                driver.Logger.LogWarning(ex,
                    "Resilient {Op} on {Device} failed (attempt {Attempt}/{Max}): {Message}. Backoff {Backoff} then retry.",
                    options.OperationName, driver.Name, attempt, options.MaxAttempts, ex.Message, backoff);

                if (backoff > TimeSpan.Zero)
                {
                    await driver.TimeProvider.SleepAsync(backoff, cancellationToken).ConfigureAwait(false);
                }

                if (openAgain is null && !driver.Connected)
                {
                    // Gone since the read failed. Asked again it would say what a device that is not connected says ("not moving", "not parked").
                    throw;
                }

                backoff = ScaleBackoff(backoff, options.BackoffMultiplier);
            }
        }
    }

    // On a connection that is gone the next attempt is worth it only for a caller who has it opened again before that.
    private static bool IsWorthAnotherTry(IDeviceDriver driver, Exception ex, bool opensAgain)
        => driver.ConnectionLost ? opensAgain : IsTransient(ex);

    private static TimeSpan ScaleBackoff(TimeSpan current, double multiplier)
    {
        if (multiplier <= 1.0)
        {
            return current;
        }
        return TimeSpan.FromMilliseconds(current.TotalMilliseconds * multiplier);
    }

    /// <summary>
    /// Transient-exception classifier. Conservative by design: false positives
    /// (treating a config error as transient) just log noise and spin through
    /// MaxAttempts; false negatives (not retrying a cable bump) defeat the whole
    /// point of this helper.
    /// </summary>
    internal static bool IsTransient(Exception ex) => ex switch
    {
        // Serial / TCP / pipe I/O faults: the primary target.
        IOException => true,
        SocketException => true,
        // The driver's transport recreated its handle under us (common after a USB re-plug).
        ObjectDisposedException => true,
        // Explicit per-call timeout from the driver's own CTS (not ours).
        TimeoutException => true,
        TaskCanceledException { InnerException: TimeoutException } => true,
        // Any COM throw: RPC_E_DISCONNECTED, CO_E_OBJNOTCONNECTED, driver HRESULTs.
        // ASCOM hub disconnects surface as COMException via SafeTask's faulted task.
        COMException => true,
        // An Alpaca device that could not be reached, or whose server broke off, and one whose driver failed (0x4FF and up). Below that are the refusals of
        // the contract (not implemented, invalid value, parked), which it would give again.
        HttpRequestException => true,
        AlpacaException { ErrorNumber: >= 0x4FF } => true,
        // AggregateException from a Task.WhenAll-style driver call, only transient
        // if every inner is transient.
        AggregateException agg when AllTransient(agg) => true,
        _ => false,
    };

    private static bool AllTransient(AggregateException agg)
    {
        foreach (var inner in agg.InnerExceptions)
        {
            if (!IsTransient(inner))
            {
                return false;
            }
        }
        return agg.InnerExceptions.Count > 0;
    }
}
