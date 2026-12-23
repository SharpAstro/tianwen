using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading;

namespace TianWen.Lib;

/// <summary>Working memory for the length of one call: <see cref="Rent{T}"/>, always in a <c>using</c>.</summary>
/// <remarks>
/// <para>
/// A block of <see cref="SystemFrom"/> bytes or more is the system's own memory and goes back to it when it is disposed. A smaller one is an array
/// of the shared pool, which is quicker to come by and too small to matter where the pool keeps it.
/// </para>
/// <para>
/// A large grid has no good place on the collector's heap (#2895). Made anew each time, it is garbage until the next full collection. Rented from
/// <see cref="ArrayPool{T}.Shared"/>, it stays, one for each thread that ever gave one back, for half a minute at the least: a planet's
/// diffraction curve took 448 MB of grids, six threads had each worked one out, and a viewer test that threw away half as much memory as before
/// held 4.5 GB at its highest and not 1.7.
/// </para>
/// </remarks>
internal static class ScratchMemory
{
    /// <summary>The bytes from which on a block is the system's own memory.</summary>
    internal const int SystemFrom = 1 << 20;

    private static int _asNaN;

    /// <summary>
    /// Whether every block starts with all its bits set, which is not-a-number in every floating point type, so an answer that reads what
    /// was never written shows it. So for as long as a test holds <see cref="HoldStartsAsNaN"/>.
    /// </summary>
    internal static bool StartsAsNaN => Volatile.Read(ref _asNaN) > 0;

    /// <summary>
    /// For a test: blocks start as NaN until the answer is disposed, and until every other holder's is. Tests run beside each other, and one
    /// that ends must not turn it off under another (#2900). Dispose it once.
    /// </summary>
    internal static NaNHold HoldStartsAsNaN()
    {
        Interlocked.Increment(ref _asNaN);
        return default;
    }

    /// <summary>One test's hold, always in a <c>using</c>.</summary>
    internal readonly struct NaNHold : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref _asNaN);
    }

    /// <summary>
    /// A block of <paramref name="length"/> values, the caller's until it is disposed. It holds whatever was there before: a caller that needs
    /// zeros clears it.
    /// </summary>
    public static ScratchMemory<T> Rent<T>(int length) where T : unmanaged => new(length);
}

/// <summary>One block of <see cref="ScratchMemory"/>. Nothing read through its span or its memory may be kept once it is disposed.</summary>
internal sealed unsafe class ScratchMemory<T> : MemoryManager<T> where T : unmanaged
{
    private readonly int _length;
    private T[]? _pooled;
    private T* _block;

    internal ScratchMemory(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _length = length;
        if ((long)length * sizeof(T) >= ScratchMemory.SystemFrom)
        {
            _block = (T*)NativeMemory.AlignedAlloc((nuint)length * (nuint)sizeof(T), 64);
        }
        else
        {
            _pooled = ArrayPool<T>.Shared.Rent(length);
        }

        if (ScratchMemory.StartsAsNaN)
        {
            MemoryMarshal.AsBytes(GetSpan()).Fill(byte.MaxValue);
        }
    }

    // For a caller that never disposed it: the system's memory is not the collector's to see.
    ~ScratchMemory() => Dispose(disposing: false);

    /// <summary>Whether the block is the system's own memory, not an array of the shared pool.</summary>
    internal bool IsTheSystems => _block is not null;

    public Span<T> AsSpan() => GetSpan();

    /// <summary>The block for a body that runs on other threads, which cannot capture a span.</summary>
    public Memory<T> AsMemory() => Memory;

    public override Span<T> GetSpan() => _block is not null
        ? new Span<T>(_block, _length)
        : _pooled is { } array ? array.AsSpan(0, _length) : throw new ObjectDisposedException(nameof(ScratchMemory));

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)elementIndex, (uint)_length);
        if (_block is not null)
        {
            return new MemoryHandle(_block + elementIndex);
        }

        ObjectDisposedException.ThrowIf(_pooled is null, this);
        var held = GCHandle.Alloc(_pooled, GCHandleType.Pinned);
        return new MemoryHandle((T*)held.AddrOfPinnedObject() + elementIndex, held);
    }

    // A handle of Pin lets go of what it holds itself.
    public override void Unpin()
    {
    }

    protected override void Dispose(bool disposing)
    {
        if (_block is not null)
        {
            NativeMemory.AlignedFree(_block);
            _block = null;
        }

        // Never from the finalizer: an array whose block was lost is the collector's, as any other.
        if (disposing && _pooled is { } array)
        {
            _pooled = null;
            ArrayPool<T>.Shared.Return(array);
        }
    }
}
