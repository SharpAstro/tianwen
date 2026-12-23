using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System.Linq;
using TianWen.Hosting;
using TianWen.Hosting.WebSocket;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What the node's feed says of a mount and its limits: each change once, however often the session looks at the mount.</summary>
public class EventBroadcasterLimitTests
{
    /// <summary>
    /// A mount that stands past its limit is a warning. That the limit then acts, because the mount tracks, is news, and an error: by the words "past the limit"
    /// alone it was the same thing, and nothing said that the run had ended.
    /// </summary>
    [Fact]
    public void AMountAtRestPastItsLimitIsAWarningAndTheLimitActingOnItIsToldToo()
    {
        var clock = new FakeTimeProviderWrapper();
        var host = new HostedSession(Substitute.For<ISessionFactory>(), Substitute.For<IDeviceHub>(), clock,
            new NodeSettingsStore(Substitute.For<IExternal>(), NodeSettings.Default), NullLogger<HostedSession>.Instance);
        var broadcaster = new EventBroadcaster(host, new HostedImageEnhancer(pipeline: null, NullLogger<HostedImageEnhancer>.Instance),
            new NodeJobs(Substitute.For<IHostApplicationLifetime>(), clock, NullLogger<NodeJobs>.Instance), new NodeFrames(host),
            new EventHub(clock, NullLogger<EventHub>.Instance), clock, NullLogger<EventBroadcaster>.Instance);
        var session = Substitute.For<ISessionTelemetry>();
        var reached = new MountLimitVerdict(MountLimitKind.Meridian, MountLimitResponse.StopTracking, 3.0);
        var latched = reached with { Response = MountLimitResponse.Warn, Latched = true };

        foreach (var verdict in (MountLimitVerdict[])[latched with { MountDoesNotTrack = true }, latched with { MountDoesNotTrack = true }, reached, latched,
            MountLimitVerdict.Clear])
        {
            session.MountLimitVerdict.Returns(verdict);
            broadcaster.NotifyLimitTransition(session);
        }

        host.Notifications.Select(static n => n.Severity).ShouldBe(["Warning", "Error", "Info"]);
        host.Notifications[0].Message.ShouldContain("does not track");
    }
}
