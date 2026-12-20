using System.Collections.Generic;
using Shouldly;
using TianWen.Hosting;
using TianWen.Hosting.Api;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A frame route's lease (#2864): a frame the publisher released between a request's read of the source and its lease is
/// answered with the source's newer frame, which the publisher swapped in before the release, not with a 404 that a client
/// takes for "no frame to show" (a guide frame asked for once was missed in NodeGuidingTests).
/// </summary>
public sealed class FrameLeaseTests
{
    [Fact]
    public void AFrameReplacedBetweenTheReadAndTheLeaseIsAnsweredWithTheNewerOne()
    {
        var old = TestFrames.BufferedMono(out _);
        var newer = TestFrames.BufferedMono(out _);
        // The race held open: the request read the old frame, then the publisher swapped in the newer one and released it.
        old.Release();
        var reads = new Queue<NodeFrames.Shown>([new(old, 5), new(newer, 6)]);

        var outcome = FrameEndpoints.LeaseLatest(reads.Dequeue, after: null, out var shown, out var lease);
        using (lease)
        {
            outcome.ShouldBe(FrameEndpoints.LeaseOutcome.Leased, "the source is read again and its newer frame leased");
            shown.Number.ShouldBe(6, "the newer frame's token, so the newer frame was the one leased");
            shown.Frame.ShouldBeSameAs(newer);
        }
        reads.ShouldBeEmpty("one more read finds it");
    }

    [Fact]
    public void ASourceWhoseEveryFrameIsGoneIsAnsweredReplacedAfterItsTries()
    {
        var reads = 0;
        NodeFrames.Shown Read()
        {
            reads++;
            var frame = TestFrames.BufferedMono(out _);
            frame.Release();
            return new(frame, reads);
        }

        FrameEndpoints.LeaseLatest(Read, after: null, out _, out var lease).ShouldBe(FrameEndpoints.LeaseOutcome.Replaced);
        lease.Dispose();
        reads.ShouldBe(FrameEndpoints.LeaseTries);
    }

    [Fact]
    public void NoFrameAndAFrameTheClientHoldsAreAnsweredWithoutALease()
    {
        FrameEndpoints.LeaseLatest(() => new NodeFrames.Shown(null, 0), after: null, out _, out _).ShouldBe(FrameEndpoints.LeaseOutcome.NoFrame);

        var frame = TestFrames.BufferedMono(out _);
        FrameEndpoints.LeaseLatest(() => new NodeFrames.Shown(frame, 7), after: 7, out var shown, out _).ShouldBe(FrameEndpoints.LeaseOutcome.Held);
        shown.Number.ShouldBe(7);
    }
}
