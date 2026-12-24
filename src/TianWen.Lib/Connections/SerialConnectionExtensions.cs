using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Connections;

internal static class SerialConnectionExtensions
{
    /// <summary>
    /// Closes a driver's connection: once the exchange under way has come to its end, so that no command is cut in half, and at once where the connection
    /// is lost. True where it was closed before. One that went down by itself was not: its handle keeps the port's name, and nobody could open the
    /// device again.
    /// </summary>
    /// <returns>As <see cref="ISerialConnection.TryCloseAsync"/>.</returns>
    public static async ValueTask<bool> CloseAfterExchangeAsync(this ISerialConnection connection, CancellationToken cancellationToken)
    {
        if (!connection.CanExchange)
        {
            return !connection.IsLost || await connection.TryCloseAsync().ConfigureAwait(false);
        }

        using var @lock = await connection.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await connection.TryCloseAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Starts closing without waiting, for a synchronous <c>Dispose</c> that cannot await: the close runs to its own
    /// (bounded) end on its own, and a fault is logged rather than lost. Every path that CAN await calls
    /// <see cref="ISerialConnection.TryCloseAsync"/> instead; this never blocks a thread on the close.
    /// </summary>
    public static void CloseInBackground(this ISerialConnection connection, ILogger? logger = null)
    {
        Task close;
        try
        {
            close = connection.TryCloseAsync().AsTask();
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Closing a serial connection failed");
            return;
        }
        _ = close.ContinueWith(static (t, state) =>
        {
            if (t.Exception is { } ex)
            {
                ((ILogger?)state)?.LogDebug(ex.InnerException ?? ex, "Closing a serial connection failed");
            }
        }, logger, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
