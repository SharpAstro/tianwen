using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;

namespace TianWen.Lib.Tests;

/// <summary>
/// Notes the parallel loops that a test begins where its work has one thread (<see cref="SideBySide.ThreadsHere"/>): one that goes through <see cref="Imaging.ParallelFor"/> begins none there, a bare
/// Parallel.For takes the threads of others. .NET tells of every such loop on the very thread that begins it, so that what holds there can be asked. Other tests' loops are not noted.
/// </summary>
internal sealed class LoopsWhereThereIsOneThread : EventListener
{
    private static readonly AsyncLocal<LoopsWhereThereIsOneThread?> Mine = new();

    private readonly ConcurrentDictionary<string, bool> _begun = new();
    private int _heardOf;

    public LoopsWhereThereIsOneThread() => Mine.Value = this;

    /// <summary>Who began them, the nearest caller first.</summary>
    public IReadOnlyCollection<string> Begun => [.. _begun.Keys.Order()];

    /// <summary>How many loops of this test were told of, wherever they were begun: none would mean that nobody tells.</summary>
    public int HeardOf => Volatile.Read(ref _heardOf);

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "System.Threading.Tasks.Parallel.EventSource")
        {
            EnableEvents(source, EventLevel.Informational, EventKeywords.All);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs told)
    {
        if (told.EventName != "ParallelLoopBegin" || !ReferenceEquals(Mine.Value, this))
        {
            return;
        }
        Interlocked.Increment(ref _heardOf);
        if (SideBySide.ThreadsHere == 1)
        {
            _begun.TryAdd(string.Join(" < ", Environment.StackTrace.Split('\n').Select(static line => line.Trim())
                .Where(static line => line.Contains("TianWen", StringComparison.Ordinal) && !line.Contains(nameof(LoopsWhereThereIsOneThread), StringComparison.Ordinal)).Take(4)), true);
        }
    }
}
