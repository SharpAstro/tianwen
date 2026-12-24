using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices.Usb;

namespace TianWen.Lib.Tests;

/// <summary>A USB bus that reports what a test tells it to (#1745), one script for each of the two times it can be watched.</summary>
internal sealed class ScriptedUsbBus : IUsbBus
{
    private readonly Channel<UsbBusChange>[] _watches = [Channel.CreateUnbounded<UsbBusChange>(), Channel.CreateUnbounded<UsbBusChange>()];
    private readonly TaskCompletionSource[] _began = [Signal(), Signal()];
    private readonly TaskCompletionSource[] _ended = [Signal(), Signal()];
    private int _times;

    public bool IsSupported { get; init; } = true;

    /// <summary>Reports <paramref name="changes"/> to the watch of that number, from 0, now or once it begins.</summary>
    public void Report(int watch, params UsbBusChange[] changes)
    {
        foreach (var change in changes)
        {
            _watches[watch].Writer.TryWrite(change).ShouldBeTrue();
        }
    }

    /// <summary>Ends the watch of that number, after what was reported to it, with <paramref name="error"/>.</summary>
    public void Break(int watch, System.Exception error) => _watches[watch].Writer.Complete(error);

    /// <summary>Ends once somebody reads the watch of that number.</summary>
    public Task Began(int watch) => _began[watch].Task;

    /// <summary>Ends once nobody reads it any more.</summary>
    public Task Ended(int watch) => _ended[watch].Task;

    private static TaskCompletionSource Signal() => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public async IAsyncEnumerable<UsbBusChange> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var watch = Interlocked.Increment(ref _times) - 1;
        _began[watch].TrySetResult();
        try
        {
            await foreach (var change in _watches[watch].Reader.ReadAllAsync(cancellationToken))
            {
                yield return change;
            }
        }
        finally
        {
            _ended[watch].TrySetResult();
        }
    }
}
