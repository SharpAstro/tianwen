using System.Collections.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Hosting;
using TianWen.Hosting.Dto;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="NodePlanetaryRun"/>'s order of publishing and counting (#2531): the node's state counts only what a client
/// can fetch, so a master is published before it is counted.
/// </summary>
public class NodePlanetaryRunTests
{
    [Fact]
    public void AMasterIsPublishedBeforeItIsCounted()
    {
        NodePlanetaryRun? run = null;
        var mastersWhenPublished = new List<int>();
        var hosted = Substitute.For<IHostedSession>();
        hosted.CurrentSession.Returns((Lib.Sequencing.ISession?)null);
        // Publish asks for the latest run as it stores the frame: that is the moment the state is read here.
        hosted.CurrentRun.Returns(_ =>
        {
            if (run is not null)
            {
                mastersWhenPublished.Add(run.State.Masters);
            }
            return run;
        });
        var frames = new NodeFrames(hosted);
        run = new NodePlanetaryRun(frames, new FakeTimeProviderWrapper(), NullLogger.Instance);
        var master = TestFrames.BufferedMono(out _);

        run.ShowMaster(master, 3, 9, 7);

        mastersWhenPublished.ShouldNotBeEmpty();
        mastersWhenPublished.ShouldAllBe(masters => masters == 0, "a state read while the master is published must not count it yet");
        run.State.Masters.ShouldBe(1);
        run.State.StackedFrames.ShouldBe(7);
        frames.Named(FrameSources.PlanetaryMaster).Frame.ShouldNotBeNull();
    }
}
