using DotNext.Threading;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Tests;

/// <summary>
/// In-memory <see cref="ISerialConnection"/> that answers like a QHYCFW3 (<c>docs/architecture/qhy-serial-protocols.md</c>): a question at once, a turn
/// when the test lets it arrive (<see cref="Arrive"/>), and nothing at all while it looks for its first slot. Used by the probe and driver tests; no
/// hardware. A read that finds nothing, with no turn under way, stands for one that timed out.
/// </summary>
internal sealed class FakeCfw3SerialDevice(int slots = 7) : ISerialConnection
{
    private readonly SemaphoreSlim _sem = new(1, 1);
    private readonly Queue<char> _toHost = new();
    private TaskCompletionSource? _arrival;
    private int _target;
    private bool _namesItsSlotNext;

    public string Firmware { get; init; } = "20181114";

    /// <summary>What <c>MXP</c> is answered with.</summary>
    public string SlotCount { get; init; } = slots >= 16 ? "F" : slots.ToString("X1", CultureInfo.InvariantCulture);

    public int Slot { get; set; }

    /// <summary>How many writes go unheard until the wheel has found its first slot, which it then names.</summary>
    public int UnheardWrites { get; set; }

    /// <summary>Names that slot once the read for the last unheard write has ended, not during it: the name then lies ahead of the next reply.</summary>
    public bool NamesItsSlotLate { get; init; }

    /// <summary>Takes every write and answers nothing, as a wheel in its 4-pin mode does.</summary>
    public bool Silent { get; set; }

    /// <summary>A port that takes no more writes: unplugged, or given up.</summary>
    public bool TakesNoWrites { get; set; }

    /// <summary>Everything written, one entry a write.</summary>
    public List<string> Written { get; } = [];

    /// <summary>Called as a write begins: for a test that cancels it there.</summary>
    public Action? Writing { get; set; }

    /// <summary>Called as a read begins, as <see cref="Writing"/>.</summary>
    public Action? Reading { get; set; }

    public TimeSpan ReplyTimeout { get; set; } = ISerialConnection.DefaultReplyTimeout;

    public bool IsOpen { get; private set; } = true;
    public Encoding Encoding => Encoding.ASCII;

    public ValueTask<bool> TryCloseAsync()
    {
        IsOpen = false;
        LoseTheArrival();
        return ValueTask.FromResult(true);
    }

    public async ValueTask DisposeAsync() => await TryCloseAsync();

    public ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken) => _sem.AcquireLockAsync(cancellationToken);

    public void DiscardInBuffer() => _toHost.Clear();

    /// <summary>The turn under way arrives: the wheel stands at its slot and names it.</summary>
    public void Arrive()
    {
        Slot = _target;
        Say(Hex(Slot));
        Interlocked.Exchange(ref _arrival, null)?.SetResult();
    }

    /// <summary>An earlier turn's word of its arrival at <paramref name="slot"/> comes while the wheel still turns.</summary>
    public void NameAnEarlierSlot(int slot)
    {
        Say(Hex(slot));
        Interlocked.Exchange(ref _arrival, new TaskCompletionSource())?.SetResult();
    }

    /// <summary>The turn under way arrives and the wheel's word of it does not: the read for it times out.</summary>
    public void LoseTheArrival()
    {
        Slot = _target;
        Interlocked.Exchange(ref _arrival, null)?.SetResult();
    }

    public ValueTask<bool> TryWriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        Writing?.Invoke();
        if (TakesNoWrites || !IsOpen || cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(false);
        }

        var text = Encoding.GetString(data.Span);
        Written.Add(text);
        if (UnheardWrites > 0)
        {
            if (--UnheardWrites == 0)
            {
                _namesItsSlotNext = NamesItsSlotLate;
                if (!NamesItsSlotLate)
                {
                    Say(Hex(Slot));
                }
            }
        }
        else if (!Silent)
        {
            switch (text)
            {
                case "VRS":
                    Say(Firmware);
                    break;
                case "MXP":
                    Say(SlotCount);
                    break;
                case "NOW":
                    Say(Hex(Slot));
                    break;
                default:
                    _target = int.Parse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                    _arrival = new TaskCompletionSource();
                    break;
            }
        }

        return ValueTask.FromResult(true);
    }

    private static string Hex(int slot) => slot.ToString("X1", CultureInfo.InvariantCulture);

    private void Say(string text)
    {
        foreach (var c in text)
        {
            _toHost.Enqueue(c);
        }
    }

    public async ValueTask<string?> TryReadExactlyAsync(int count, CancellationToken cancellationToken)
    {
        Reading?.Invoke();
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if (_toHost.Count < count && _arrival is { } arrival)
        {
            await arrival.Task;
        }

        if (_toHost.Count < count)
        {
            _toHost.Clear();
            if (_namesItsSlotNext)
            {
                _namesItsSlotNext = false;
                Say(Hex(Slot));
            }

            return null;
        }

        return string.Concat(Enumerable.Range(0, count).Select(_ => _toHost.Dequeue()));
    }

    public ValueTask<string?> TryReadTerminatedAsync(ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken) => throw new NotSupportedException();
    public ValueTask<int> TryReadTerminatedRawAsync(Memory<byte> message, ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken) => throw new NotSupportedException();
    public ValueTask<bool> TryReadExactlyRawAsync(Memory<byte> message, CancellationToken cancellationToken) => throw new NotSupportedException();
}
