using LAN.Lib;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Cli;
using TianWen.Hosting;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Hosting.WebSocket;
using TianWen.Lib.Devices;
using TianWen.RemoteClient;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// Taking somebody off the short list of who may command a rig is final for what is under way too (#2995): a request is
/// judged when it takes effect, a revoke is answered without a question to the network, and what a key that pairs again had
/// made stays with it, so that revoking the key ends all of it.
/// </summary>
[Collection("Hosting")]
public sealed class RevokeIsFinalTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static NodeAccess AccessOf(NodeHarness node) => node.App.Services.GetRequiredService<NodeAccess>();

    [Fact(Timeout = 60_000)]
    public async Task ARequestWhoseBodyComesAfterTheRevokeChangesNothingAndIsTold401()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(output, ct);
        using var key = LanDeviceKey.Create();
        var grant = await AccessOf(node).GrantAsync("laptop", key.Public, ct);
        var rig = node.App.Services.GetRequiredService<LanDeviceKeys>().Read().ShouldNotBeNull().Public;
        var body = JsonSerializer.SerializeToUtf8Bytes(new PendingTarget("after the revoke", 5.5, -5.4), HostingJsonContext.Default.PendingTarget);

        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(IPAddress.Loopback, node.Transport.BaseAddress.Port, ct);
        await using var stream = await LanSessionStream.AskAsync(new NetworkStream(socket, ownsSocket: true), key, rig, ct);
        await stream.WriteAsync(Encoding.ASCII.GetBytes("POST /api/v1/session/targets HTTP/1.1\r\nHost: localhost\r\n"
            + $"Content-Type: application/json\r\nContent-Length: {body.Length}\r\nExpect: 100-continue\r\n\r\n"), ct);
        await stream.FlushAsync(ct);

        // The node asks for the body only once it has found that the key may command.
        (await ReadHeadersAsync(stream, ct)).ShouldStartWith("HTTP/1.1 100");
        (await AccessOf(node).RevokeAsync(grant.Id, ct)).ShouldNotBeNull();
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);

        (await ReadHeadersAsync(stream, ct)).ShouldStartWith("HTTP/1.1 401");
        node.Node.PendingTargets.ShouldBeEmpty();
        // The rest of that answer, and then the end: a revoked key's connection is not left open.
        var rest = new byte[1024];
        while (await stream.ReadAsync(rest, ct) > 0)
        {
        }
    }

    // One byte at a time, so nothing of what follows the headers is taken with them.
    private static async Task<string> ReadHeadersAsync(Stream stream, CancellationToken cancellationToken)
    {
        var read = new StringBuilder();
        var one = new byte[1];
        while (!(read.Length >= 4 && read.ToString(read.Length - 4, 4) == "\r\n\r\n"))
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0)
            {
                break;
            }
            read.Append((char)one[0]);
        }
        return read.ToString();
    }

    /// <summary>Names every address until <see cref="Silent"/>, and from then on answers nothing and counts what it was asked.</summary>
    private sealed class Resolver : IHostNameResolver
    {
        private int _asked;

        public volatile bool Silent;

        public int AskedWhileSilent => Volatile.Read(ref _asked);

        public Task<string?> ReverseAsync(IPAddress address, CancellationToken cancellationToken) =>
            Silent ? NeverAsync<string?>(cancellationToken) : Task.FromResult<string?>($"host-{address.ToString().Replace('.', '-')}.lan");

        public Task<IReadOnlyList<IPAddress>> ForwardAsync(string hostName, CancellationToken cancellationToken) =>
            Silent ? NeverAsync<IReadOnlyList<IPAddress>>(cancellationToken)
                : Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse(hostName["host-".Length..^".lan".Length].Replace('-', '.'))]);

        private async Task<T> NeverAsync<T>(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asked);
            var never = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            return await never.Task.WaitAsync(cancellationToken);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ARevokeAfterAsManyAddressesAsMayBeAllowedAsksNobodyForAName()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProviderWrapper(DateTimeOffset.UtcNow);
        var resolver = new Resolver();
        await using var node = await NodeHarness.StartAsync(output, ct, services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IHostNameResolver>(resolver));
            services.Replace(ServiceDescriptor.Singleton(sp => new NodeAccess(sp.GetRequiredService<IExternal>(),
                sp.GetRequiredService<NodeSettingsStore>(), sp.GetRequiredService<EventHub>(), clock, sp.GetRequiredService<IHostNameResolver>(),
                sp.GetRequiredService<LanDeviceKeys>(), new PeerConnections(), sp.GetRequiredService<ILogger<NodeAccess>>())));
        }, onItsSocket: true);
        var access = AccessOf(node);
        await access.RevokeAppAsync(IPAddress.Loopback, ct);
        await access.RevokeAppAsync(IPAddress.IPv6Loopback, ct);
        var owner = NodeTestClients.ClientOf(node.Client);
        var written = new StringWriter();
        var errors = new StringWriter();
        using var host = new ConsoleHost(node.External, Substitute.For<IHostApplicationLifetime>(), Substitute.For<Console.Lib.IVirtualTerminal>(),
            SystemTimeProvider.Instance, NullLogger<ConsoleHost>.Instance,
            new LocalNodeOptions { NamedSocket = node.SocketPath, AnotherAccountProbe = null, LocalOnly = LocalOnlyMode.Off }, written, errors);
        var cli = new RootCommand { Subcommands = { new NodeSubCommand(host).Build() } };

        async Task<LanGrant> AllowAllAsync(string label)
        {
            resolver.Silent = false;
            using var key = LanDeviceKey.Create();
            var grant = await access.GrantAsync(label, key.Public, ct);
            for (var i = 1; i <= NodeAccess.MostAllowed; i++)
            {
                (await access.AllowAppAsync(IPAddress.Parse($"10.1.0.{i}"), always: false, by: NodeAccess.KeyTextOf(grant), ct))
                    .ShouldBe(NodeAccess.AppAllowOutcome.Allowed);
            }
            return grant;
        }

        // From the panel's route.
        var laptop = await AllowAllAsync("laptop");

        // One more is refused, for the rig itself too, and every way of asking says why.
        var oneMore = IPAddress.Parse("10.1.0.99");
        (await access.AllowAppAsync(oneMore, always: false, by: null, ct)).ShouldBe(NodeAccess.AppAllowOutcome.TooManyAddresses);
        var refused = await owner.AllowAppAsync(oneMore.ToString(), always: false, ct);
        refused.StatusCode.ShouldBe(409);
        refused.Error.ShouldNotBeNull().ShouldContain("addresses at most");
        (await cli.Parse(["node", "allow", oneMore.ToString()]).InvokeAsync(cancellationToken: ct)).ShouldBe(1);
        errors.ToString().ShouldContain("addresses at most");

        // Far past how long a name once found is kept, with a resolver that answers nothing.
        resolver.Silent = true;
        clock.Advance(TimeSpan.FromHours(1));
        (await owner.GetAccessAsync(ct)).Value.ShouldNotBeNull().AppsAllowed.Length.ShouldBe(NodeAccess.MostAllowed);
        (await owner.RevokeGrantAsync(laptop.Id, ct)).IsSuccess.ShouldBeTrue();
        (await owner.GetAccessAsync(ct)).Value.ShouldNotBeNull().AppsAllowed.ShouldBeEmpty();

        // From a terminal.
        await AllowAllAsync("tablet");
        resolver.Silent = true;
        clock.Advance(TimeSpan.FromHours(1));
        (await cli.Parse(["node", "revoke", "tablet"]).InvokeAsync(cancellationToken: ct)).ShouldBe(0, errors.ToString());
        (await owner.GetAccessAsync(ct)).Value.ShouldNotBeNull().AppsAllowed.ShouldBeEmpty();

        resolver.AskedWhileSilent.ShouldBe(0, "a name that is not asked for delays nothing");
    }

    [Fact(Timeout = 60_000)]
    public async Task OneHostNameMoreThanMayBeAllowedIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(output, ct,
            services => services.Replace(ServiceDescriptor.Singleton<IHostNameResolver>(new Resolver())));
        var settings = node.App.Services.GetRequiredService<NodeSettingsStore>();
        await settings.UpdateAsync(current => current with
        {
            AlwaysAllowedHosts = [.. Enumerable.Range(1, NodeAccess.MostAllowed).Select(static i => $"observer-{i}.lan")],
        }, ct);

        (await AccessOf(node).AllowAppAsync(IPAddress.Parse("10.1.0.1"), always: true, by: null, ct))
            .ShouldBe(NodeAccess.AppAllowOutcome.TooManyHosts);
        settings.Current.AlwaysAllowedHosts.ShouldNotBeNull().Count.ShouldBe(NodeAccess.MostAllowed);
    }

    [Fact(Timeout = 60_000)]
    public async Task AKeyThatPairsAgainKeepsWhatItHadMadeAlsoWhenItsGrantIsNotWritten()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(output, ct);
        var access = AccessOf(node);
        var listening = node.App.Services.GetRequiredService<NodeListening>();
        using var key = LanDeviceKey.Create();
        var first = await access.GrantAsync("laptop", key.Public, ct);
        var maker = NodeAccess.KeyTextOf(first);
        using var tablet = await AskingWindow.AskAsync(access, "tablet", IPAddress.Parse("192.168.1.20"), ct);
        (await access.AnswerAsync(tablet.Ticket.Id, tablet.Code, by: maker, ct)).ShouldNotBeNull().GrantId.ShouldNotBeNull();
        (await access.AllowAppAsync(IPAddress.Parse("192.168.1.77"), always: false, by: maker, ct)).ShouldBe(NodeAccess.AppAllowOutcome.Allowed);

        async Task MadeByTheLaptopAsync()
        {
            var shown = await access.DescribeAsync(listening, ct);
            shown.Grants.Single(g => g.Label == "tablet").AllowedBy.ShouldBe("laptop");
            shown.AppsAllowed.Single(a => a.Address == "192.168.1.77").AllowedBy.ShouldBe("laptop");
        }

        var second = await access.GrantAsync("laptop", key.Public, ct);
        second.Id.ShouldNotBe(first.Id);
        await MadeByTheLaptopAsync();

        // A third pairing whose second write, the grant itself, fails: a folder is where the file belongs.
        var grants = Path.Combine(node.External.AppDataFolder.FullName, NodeAccess.GrantsFileName);
        var aside = grants + ".aside";
        File.Move(grants, aside);
        Directory.CreateDirectory(grants);
        (await Record.ExceptionAsync(() => access.GrantAsync("laptop", key.Public, ct))).ShouldNotBeNull();
        Directory.Delete(grants);
        File.Move(aside, grants);
        await MadeByTheLaptopAsync();

        var said = (await access.RevokeAsync(second.Id, ct)).ShouldNotBeNull();

        said.ShouldContain("tablet");
        said.ShouldContain("192.168.1.77");
        var after = await access.DescribeAsync(listening, ct);
        after.Grants.ShouldHaveSingleItem().Label.ShouldBe("The test's client");
        after.AppsAllowed.ShouldNotContain(a => a.Address == "192.168.1.77");
    }
}
