using System;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Connections;

/// <summary>
/// The lock an <see cref="ISerialConnection"/> hands to its callers, one exchange at a time, which its close ends for all of them: who waits for it
/// then, or asks for it later, gets an <see cref="ObjectDisposedException"/> at once.
/// </summary>
/// <remarks>
/// A semaphore alone cannot say that the connection was closed. Disposed by the close, it left whoever waited for it asleep for good, and whoever held
/// it failed as it was given back (#2322); left alone, it let the next caller through to a port that is no longer there.
/// </remarks>
internal sealed class ExchangeLock
{
    // Neither is ever disposed: they hold nothing of the system's, and both may be asked after the close.
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly CancellationTokenSource _closed = new();

    /// <param name="connection">What is closed, for the message of the refusal.</param>
    /// <param name="cancellationToken">The caller's.</param>
    /// <exception cref="ObjectDisposedException">The connection is closed, or was closed while this waited.</exception>
    public async ValueTask<ResourceLock> WaitAsync(string connection, CancellationToken cancellationToken)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        try
        {
            return await _semaphore.AcquireLockAsync(either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(connection, $"{connection} was closed.");
        }
    }

    /// <summary>
    /// Wakes everybody who waits, not on the thread that closes. An exchange under way keeps the lock until it gives it back.
    /// </summary>
    public void Close() => _ = _closed.CancelAsync();
}
