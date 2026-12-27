using LAN.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A rig whose node goes away says so, on its Home card and on its own view, in one wording (P5b part 6b of
/// docs/plans/hardware-in-the-server.md, #935): the GUI's own connection to a real node over TCP, and the node then gone.
/// Before this the rig's tabs went on showing the last thing the node said as though it were live.
/// </summary>
[Collection("Hosting")]
public class RemoteRigContactTests(ITestOutputHelper output)
{
    [Fact(Timeout = 60_000)]
    public async Task AfterAFailedConnectionTheRigsOwnAddressIsTriedEverySecondTime()
    {
        var ct = TestContext.Current.CancellationToken;
        // Four places that answer and hang up at once: none proves a key.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var places = new (Uri At, Task Hanging)[4];
        for (var i = 0; i < places.Length; i++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            places[i] = (new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"), HangUpAsync(listener, stop.Token));
        }
        var own = places[0].At;
        var announced = new[] { places[1].At, places[2].At, places[3].At };
        using var key = LanDeviceKey.Create();
        using var rig = LanDeviceKey.Create();
        var transport = NodeTransport.OverTcp(own, key, rig.Public, () => announced);
        using var client = transport.CreateHttpClient();

        var tried = new List<Uri>();
        for (var i = 0; i < 8; i++)
        {
            tried.Add(transport.Address);
            await Should.ThrowAsync<Exception>(async () => await client.GetAsync("api/v1/node", ct));
        }

        tried.ShouldBe([own, announced[0], own, announced[1], own, announced[2], own, announced[0]]);
        await stop.CancelAsync();
        await Task.WhenAll(places.Select(static place => place.Hanging));
    }

    private static async Task HangUpAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using (listener)
        {
            try
            {
                while (true)
                {
                    using var taken = await listener.AcceptTcpClientAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public void OfTheAnnouncedAddressesOfARigTheSixteenNewestAreKeptNewestFirst()
    {
        var binding = new RemoteRigBinding { BindingId = Guid.NewGuid(), NodeId = "rig", Alias = "Rig" };
        var seen = DateTimeOffset.UnixEpoch;
        var peers = Substitute.For<IPeerTable>();
        peers.PeersOf(RemoteRigConnection.NodeServiceName).Returns(Enumerable.Range(1, 20)
            .Select(i => new LanPeer($"peer-{i}", RemoteRigConnection.NodeServiceName, "Rig", new IPEndPoint(IPAddress.Parse($"192.168.1.{i}"), 1888),
                "rig", "rig-pc", 1, new Dictionary<string, string>(), seen.AddSeconds(i)))
            .ToArray());

        RemoteRigConnection.Announced(binding, peers).Select(static at => at.Host)
            .ShouldBe(Enumerable.Range(5, 16).Reverse().Select(static i => $"192.168.1.{i}"));
    }

    [Fact(Timeout = 60_000)]
    public async Task ARigWhoseNodeGoesAwaySaysSoOnItsCardAndItsView()
    {
        var ct = TestContext.Current.CancellationToken;
        var node = await NodeHarness.StartAsync(output, ct);
        var nodeUp = true;
        try
        {
            var binding = new RemoteRigBinding
            {
                BindingId = Guid.NewGuid(),
                NodeId = "remote-rig-contact-test",
                Alias = "Contact test rig",
                LastAddress = node.Transport.BaseAddress.ToString(),
            };
            var contexts = new ViewContexts();
            var app = new GuiAppState();
            var rigs = new RemoteRigRegistry();
            rigs.Upsert(binding);
            var clock = SystemTimeProvider.Instance;
            await using var rig = RemoteRigConnection.TryConnect(binding, contexts, peers: null, keys: null, clock, NullLogger.Instance, ct)
                .ShouldNotBeNull();
            rigs.Attach(rig);
            contexts.Activate(rig.Context).ShouldBeTrue();

            await NodeWait.UntilAsync("the rig's node to answer", _ => ValueTask.FromResult((
                rig.Mirror.Contact.State is NodeContactState.Answering, rig.Mirror.Contact.State.ToString())), ct);
            HomeBoard.BuildCards(contexts, rigs, app, clock.GetUtcNow())[1].IsOnline.ShouldBeTrue();

            await node.DisposeAsync();
            nodeUp = false;

            await NodeWait.UntilAsync("the rig to notice its node is gone", _ => ValueTask.FromResult((
                rig.Mirror.Contact.State is NodeContactState.NotAnswering, rig.Mirror.Contact.State.ToString())), ct);

            var card = HomeBoard.BuildCards(contexts, rigs, app, clock.GetUtcNow())[1];
            card.IsOnline.ShouldBeFalse();
            card.Status.ShouldStartWith("Not answering (last seen ");

            // The view the Live Session and Guider tabs draw, as the render loop polls it.
            contexts.PollAll();
            RemoteRigActions.DescribeContact(rig.Context.LiveSession.Contact, binding: null, clock.GetUtcNow())
                .ShouldNotBeNull().ShouldStartWith("Not answering (last seen ");
        }
        finally
        {
            if (nodeUp)
            {
                await node.DisposeAsync();
            }
        }
    }
}
