using LAN.Lib;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Console.Lib;
using Node.Lib;
using Shouldly;
using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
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
/// What a grant leaves behind (#2981): every grant and every application allowed says which grant made it, a revoke ends
/// the grant with all it made, down the line, and names it; the TCP port answers only a <c>Host</c> that is an address,
/// localhost or this computer's name; and <c>tianwen node</c> talks to the node on its socket and to no other.
/// </summary>
[Collection("Hosting")]
#pragma warning disable CS8774 // MemberNotNull on InitializeAsync; xUnit guarantees init before tests
#pragma warning disable CS8602 // Dereference of possibly null; same reason
public class GrantsEndTogetherTests(ITestOutputHelper outputHelper) : IAsyncLifetime
{
    private const string LoopbackHost = "laptop.lan";

    private NodeHarness? _harness;
    private readonly TempFolders _folders = new();

    private sealed class LoopbackNamed : IHostNameResolver
    {
        public Task<string?> ReverseAsync(IPAddress address, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(IPAddress.IsLoopback(address) ? LoopbackHost : null);

        public Task<IReadOnlyList<IPAddress>> ForwardAsync(string hostName, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IPAddress>>(hostName == LoopbackHost ? [IPAddress.Loopback, IPAddress.IPv6Loopback] : []);
    }

    [MemberNotNull(nameof(_harness))]
    public async ValueTask InitializeAsync()
    {
        _harness = await NodeHarness.StartAsync(outputHelper, TestContext.Current.CancellationToken,
            services => services.Replace(ServiceDescriptor.Singleton<IHostNameResolver, LoopbackNamed>()));
        // The harness let loopback's applications in; here who let them in is what is tested.
        var ct = TestContext.Current.CancellationToken;
        await Access.RevokeAppAsync(IPAddress.Loopback, ct);
        await Access.RevokeAppAsync(IPAddress.IPv6Loopback, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null)
        {
            await _harness.DisposeAsync();
        }
        _folders.Dispose();
    }

    private NodeAccess Access => _harness.App.Services.GetRequiredService<NodeAccess>();

    private TianWenNodeClient Owner => NodeTestClients.ClientOf(_harness.Client);

    /// <summary>A window that holds a grant the rig itself made, its client talking encrypted.</summary>
    private sealed class Window : IDisposable
    {
        private readonly HttpClient _http;

        private Window(NodeTransport transport, LanGrant grant)
        {
            Transport = transport;
            Grant = grant;
            _http = transport.CreateHttpClient();
            Client = NodeTestClients.ClientOf(_http);
        }

        public NodeTransport Transport { get; }

        public LanGrant Grant { get; }

        public TianWenNodeClient Client { get; }

        public void Dispose() => _http.Dispose();

        public static async Task<Window> GrantedByTheRigAsync(GrantsEndTogetherTests test, string label, CancellationToken ct)
        {
            var key = LanDeviceKey.Create();
            var grant = await test.Access.GrantAsync(label, key.Public, ct);
            var rig = await test._harness!.App.Services.GetRequiredService<LanDeviceKeys>().ReadOrMakeAsync(ct);
            return new Window(NodeTransport.OverTcp(test._harness.Transport.BaseAddress, key, rig.Public), grant);
        }

        /// <summary>A second key asks, and <paramref name="by"/>, a granted window, types its code.</summary>
        public static async Task<Window> LetInByAsync(GrantsEndTogetherTests test, Window by, string label, CancellationToken ct)
        {
            // Kept for as long as the test: its key is what the window returned talks with.
            var asking = await AskingWindow.AskAsync(test._harness!.Transport.BaseAddress, label, ct);
            var reply = (await by.Client.AnswerControlRequestAsync(asking.Ticket.Id, asking.Code, ct)).Value.ShouldNotBeNull();
            test.Access.Poll(asking.Ticket.Id, asking.Ticket.Secret).State.ShouldBe(ControlRequestState.Granted);
            var held = (await test.Owner.GetAccessAsync(ct)).Value.ShouldNotBeNull().Grants.Single(g => g.Id == reply.GrantId);
            var transport = NodeTransport.OverTcp(test._harness.Transport.BaseAddress, asking.Key, asking.Rig.ShouldNotBeNull());
            return new Window(transport, new LanGrant(held.Id, held.Label, held.GrantedAt, ""));
        }
    }

    private async Task<NodeAccessDto> ReadAsync(CancellationToken ct) => (await Owner.GetAccessAsync(ct)).Value.ShouldNotBeNull();

    [Fact(Timeout = 60_000)]
    public async Task ARevokeAtTheRigEndsAllTheGrantMadeAndSaysWhich()
    {
        var ct = TestContext.Current.CancellationToken;
        using var laptop = await Window.GrantedByTheRigAsync(this, "laptop", ct);
        using var second = await Window.LetInByAsync(this, laptop, "tablet", ct);
        using var third = await Window.LetInByAsync(this, second, "phone", ct);
        (await laptop.Client.AllowAppAsync("192.168.1.77", always: false, ct)).IsSuccess.ShouldBeTrue();
        (await laptop.Client.AllowAppAsync("127.0.0.1", always: true, ct)).IsSuccess.ShouldBeTrue();

        var before = await ReadAsync(ct);
        before.Grants.Single(g => g.Id == laptop.Grant.Id).AllowedBy.ShouldBeNull("the rig made it");
        before.Grants.Single(g => g.Id == second.Grant.Id).AllowedBy.ShouldBe("laptop");
        before.Grants.Single(g => g.Id == third.Grant.Id).AllowedBy.ShouldBe("tablet");
        before.AppsAllowed.ShouldAllBe(app => app.AllowedBy == "laptop");
        before.HostsAlwaysAllowed.ShouldHaveSingleItem().AllowedBy.ShouldBe("laptop");

        await using var laptopEvents = laptop.Transport.CreateEventStream(SystemTimeProvider.Instance, NullLogger.Instance);
        await using var secondEvents = second.Transport.CreateEventStream(SystemTimeProvider.Instance, NullLogger.Instance);
        laptopEvents.Start(ct);
        secondEvents.Start(ct);
        var hub = _harness.App.Services.GetRequiredService<EventHub>();
        await NodeWait.UntilAsync("both windows' sockets able to command", _ =>
            ValueTask.FromResult((hub.CommandingClientCount == 2, $"{hub.CommandingClientCount} commanding")), ct);

        // At the rig: what the rig's own socket asks for.
        var said = (await Access.RevokeAsync(laptop.Grant.Id, ct)).ShouldNotBeNull();

        said.ShouldContain("laptop may no longer command");
        said.ShouldContain("tablet");
        said.ShouldContain("phone");
        said.ShouldContain("applications at 192.168.1.77");
        said.ShouldContain("applications at 127.0.0.1");
        said.ShouldContain($"applications on {LoopbackHost}");

        var after = await ReadAsync(ct);
        after.Grants.ShouldHaveSingleItem().Label.ShouldBe("The test's client");
        after.AppsAllowed.ShouldBeEmpty();
        after.HostsAlwaysAllowed.ShouldBeEmpty();
        foreach (var gone in new[] { laptop, second, third })
        {
            // Over a connection made after the revoke: one from before is being closed just now, and a request sent into
            // it is lost (a 503).
            using var httpAfter = gone.Transport.CreateHttpClient();
            (await NodeTestClients.ClientOf(httpAfter).AbortSessionAsync(ct)).StatusCode.ShouldBe(401);
        }
        hub.CommandingClientCount.ShouldBe(0, "an open socket of a revoked key counts for nothing");
    }

    [Fact(Timeout = 60_000)]
    public async Task WhoMadeWhatOutlivesARestartAndAKeyPairedAgainKeepsItsMaker()
    {
        var ct = TestContext.Current.CancellationToken;
        using var laptop = await Window.GrantedByTheRigAsync(this, "laptop", ct);
        using var tablet = await Window.LetInByAsync(this, laptop, "tablet", ct);
        (await tablet.Client.AllowAppAsync("192.168.1.77", always: false, ct)).IsSuccess.ShouldBeTrue();

        var restarted = new NodeAccess(_harness.External, _harness.App.Services.GetRequiredService<NodeSettingsStore>(),
            _harness.App.Services.GetRequiredService<EventHub>(), SystemTimeProvider.Instance, new LoopbackNamed(),
            _harness.App.Services.GetRequiredService<LanDeviceKeys>(), new PeerConnections(), NullLogger<NodeAccess>.Instance);
        await restarted.LoadAsync(ct);
        var read = await restarted.DescribeAsync(_harness.App.Services.GetRequiredService<NodeListening>(), ct);
        read.Grants.Single(g => g.Id == tablet.Grant.Id).AllowedBy.ShouldBe("laptop");

        File.Exists(Path.Combine(_harness.External.AppDataFolder.FullName, NodeGrantOrigins.FileName)).ShouldBeTrue();
    }

    [Fact(Timeout = 60_000)]
    public async Task AGrantWhoseNameAnotherHasIsListedWithTheAddressItWasMadeFrom()
    {
        var ct = TestContext.Current.CancellationToken;
        using var laptop = await Window.GrantedByTheRigAsync(this, "laptop", ct);
        (await ReadAsync(ct)).Grants.ShouldAllBe(g => g.Address == null, "a name nobody else has needs no address");

        using var other = await Window.LetInByAsync(this, laptop, "laptop", ct);

        var grants = (await ReadAsync(ct)).Grants;
        grants.Single(g => g.Id == other.Grant.Id).Address.ShouldBe("127.0.0.1");
        grants.Single(g => g.Id == other.Grant.Id).AllowedBy.ShouldBe("laptop", "the one made at the rig has no address to add");
    }

    [Fact(Timeout = 60_000)]
    public async Task TakingAnAddressOrItsHostAwayLeavesNeitherOfTheTwo()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = _harness.App.Services.GetRequiredService<NodeSettingsStore>();

        (await Owner.AllowAppAsync("127.0.0.1", always: true, ct)).IsSuccess.ShouldBeTrue();
        var said = (await Owner.RevokeAppAsync("127.0.0.1", ct)).Value.ShouldNotBeNull();
        said.ShouldContain(LoopbackHost);
        (settings.Current.AlwaysAllowedHosts ?? []).ShouldBeEmpty();
        (await Access.AppMayCommandAsync(IPAddress.Loopback, ct)).ShouldBeFalse();

        (await Owner.AllowAppAsync("127.0.0.1", always: true, ct)).IsSuccess.ShouldBeTrue();
        (await Owner.RevokeHostAsync(LoopbackHost, ct)).Value.ShouldNotBeNull().ShouldContain("127.0.0.1");
        (await ReadAsync(ct)).AppsAllowed.ShouldBeEmpty();
        (await Access.AppMayCommandAsync(IPAddress.Loopback, ct)).ShouldBeFalse();
    }

    [Fact(Timeout = 60_000)]
    public async Task WhatTheRigAllowedStaysTheRigsWhenAGrantAllowsItAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        using var laptop = await Window.GrantedByTheRigAsync(this, "laptop", ct);
        (await Access.AllowAppAsync(IPAddress.Parse("192.168.1.77"), always: false, by: null, ct)).ShouldBe(NodeAccess.AppAllowOutcome.Allowed);
        (await laptop.Client.AllowAppAsync("192.168.1.77", always: false, ct)).IsSuccess.ShouldBeTrue();

        await Access.RevokeAsync(laptop.Grant.Id, ct);

        (await ReadAsync(ct)).AppsAllowed.ShouldHaveSingleItem().AllowedBy.ShouldBeNull();
    }

    [Theory(Timeout = 60_000)]
    [InlineData("api/v1/node")]
    [InlineData("management/v1/configureddevices")]
    [InlineData("v2/api/version")]
    [InlineData("no/such/route")]
    public async Task TheTcpPortAnswers421ToANameThatIsNotThisComputers(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient { BaseAddress = _harness.Transport.BaseAddress };

        foreach (var host in new[] { "evil.example", $"{Environment.MachineName}x", $"evil.{Environment.MachineName}" })
        {
            (await StatusOfAsync(http, path, host, ct)).ShouldBe(HttpStatusCode.MisdirectedRequest, host);
        }
        foreach (var host in new[] { "127.0.0.1", "192.168.1.9:1", "[::1]:5", "localhost:9999", "LOCALHOST", Environment.MachineName,
            $"{Environment.MachineName}.local:1888", $"{Dns.GetHostName()}" })
        {
            (await StatusOfAsync(http, path, host, ct)).ShouldNotBe(HttpStatusCode.MisdirectedRequest, host);
        }
    }

    private static async Task<HttpStatusCode> StatusOfAsync(HttpClient http, string path, string host, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        using var response = await http.SendAsync(request, ct);
        return response.StatusCode;
    }

    [Theory]
    [InlineData("rig", true)]
    [InlineData("RIG.", true)]
    [InlineData("rig.local", true)]
    [InlineData("rig.home.arpa", true)]
    [InlineData("rig.corp.example", true)]
    [InlineData("rig.other.example", false)]
    [InlineData("rig.example", false)]
    [InlineData("rigx", false)]
    [InlineData("evil.rig", false)]
    [InlineData("localhost", true)]
    [InlineData("[fe80::1]", true)]
    [InlineData("1234", false)]
    public void ALongerNameIsThisComputersOnlyUnderItsSuffixes(string host, bool taken) =>
        NodeHostRule.IsOfThisComputer(host, ["rig"], ["corp.example"]).ShouldBe(taken);

    [Theory]
    [InlineData("http://192.168.1.9:1888", true)]
    [InlineData("http://10.0.0.1", true)]
    [InlineData("http://172.31.0.1", true)]
    [InlineData("http://172.32.0.1", false)]
    [InlineData("http://169.254.3.3", true)]
    [InlineData("http://100.100.1.1", true)]
    [InlineData("http://100.128.1.1", false)]
    [InlineData("http://127.0.0.2:3000", true)]
    [InlineData("http://[fd00::5]", true)]
    [InlineData("http://[fe80::5]", true)]
    [InlineData("http://[2001:db8::5]", false)]
    [InlineData("http://8.8.8.8", false)]
    [InlineData("http://localhost:8080", true)]
    [InlineData("http://shed-pc", true)]
    [InlineData("http://shed-pc.lan", true)]
    [InlineData("https://shed.corp.example", true)]
    [InlineData("https://named.example.net:9", true)]
    [InlineData("https://evil.example", false)]
    [InlineData("null", false)]
    [InlineData("", false)]
    public void AnOriginIsOfTheNetworkOrNot(string origin, bool taken) =>
        NodeHostRule.IsOfTheNetwork(origin, "named.example.net", ["corp.example"]).ShouldBe(taken);

    [Theory(Timeout = 60_000)]
    [InlineData("api/v1/events")]
    [InlineData("v2/socket")]
    public async Task AnEventSocketOpensForAnOriginOfTheNetworkAlone(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        var address = new UriBuilder(_harness.Transport.BaseAddress) { Scheme = "ws", Path = path }.Uri;

        using var outside = new ClientWebSocket();
        outside.Options.SetRequestHeader("Origin", "https://evil.example");
        outside.Options.CollectHttpResponseDetails = true;
        await Should.ThrowAsync<WebSocketException>(() => outside.ConnectAsync(address, ct));
        outside.HttpStatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using var inside = new ClientWebSocket();
        inside.Options.SetRequestHeader("Origin", "http://192.168.1.9:3000");
        await inside.ConnectAsync(address, ct);
        inside.State.ShouldBe(WebSocketState.Open);
    }

    [Fact(Timeout = 60_000)]
    public async Task ANinaCommandFromAPageOutsideIsNotAnAllowedApplications()
    {
        var ct = TestContext.Current.CancellationToken;
        await Access.AllowAppAsync(IPAddress.Loopback, always: false, by: null, ct);
        using var http = new HttpClient { BaseAddress = _harness.Transport.BaseAddress };

        async Task<int> ParkAsync(string? header, string value)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "v2/api/equipment/mount/park");
            if (header is not null)
            {
                request.Headers.TryAddWithoutValidation(header, value).ShouldBeTrue();
            }
            using var response = await http.SendAsync(request, ct);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return body.RootElement.GetProperty("StatusCode").GetInt32();
        }

        (await ParkAsync(null, "")).ShouldNotBe(403);
        (await ParkAsync("Referer", "http://192.168.1.9/panel")).ShouldNotBe(403);
        (await ParkAsync("Referer", "https://evil.example/page")).ShouldBe(403);
        (await ParkAsync("Sec-Fetch-Site", "cross-site")).ShouldBe(403);
        (await ReadAsync(ct)).Refused.ShouldBeEmpty("no application asked");
    }

    [Fact(Timeout = 60_000)]
    public async Task ABrowsersCommandIsAnApplicationsOnlyWhereItSaysWhichPageOfTheNetworkItIsFrom()
    {
        var ct = TestContext.Current.CancellationToken;
        await Access.AllowAppAsync(IPAddress.Loopback, always: false, by: null, ct);
        using var http = new HttpClient { BaseAddress = _harness.Transport.BaseAddress };
        const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

        async Task<int> ParkAsync(string userAgent, string? header = null, string value = "")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "v2/api/equipment/mount/park");
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent).ShouldBeTrue();
            if (header is not null)
            {
                request.Headers.TryAddWithoutValidation(header, value).ShouldBeTrue();
            }
            using var response = await http.SendAsync(request, ct);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return body.RootElement.GetProperty("StatusCode").GetInt32();
        }

        // An image or a link of a page from anywhere sends neither header.
        (await ParkAsync(Browser)).ShouldBe(403);
        (await ReadAsync(ct)).Refused.ShouldBeEmpty("nothing is recorded for its address");

        (await ParkAsync(Browser, "Origin", "http://192.168.1.9:3000")).ShouldNotBe(403);
        (await ParkAsync(Browser, "Referer", "http://192.168.1.9/panel")).ShouldNotBe(403);
        (await ParkAsync("AstroRemote/1.0")).ShouldNotBe(403, "a program that names itself otherwise is judged by its address");
    }

    [Fact(Timeout = 60_000)]
    public async Task ARequestWithoutAHostIsA400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, _harness.Transport.BaseAddress.Port, ct);
        await using var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /api/v1/node HTTP/1.0\r\n\r\n"), ct);
        using var reader = new StreamReader(stream, Encoding.ASCII);

        (await reader.ReadLineAsync(ct)).ShouldNotBeNull().ShouldContain("400");
    }

    [Fact(Timeout = 60_000)]
    public async Task TheNodeVerbsTalkToTheSocketsNodeAndToNoOther()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("twv").FullName;
        var written = new StringWriter();
        var errors = new StringWriter();
        using var host = new ConsoleHost(_harness.External, Substitute.For<IHostApplicationLifetime>(), Substitute.For<IVirtualTerminal>(),
            SystemTimeProvider.Instance, NullLogger<ConsoleHost>.Instance,
            new LocalNodeOptions
            {
                SocketPath = Path.Combine(folder, "none.sock"), ServerDirectory = folder,
                AnotherAccountProbe = _harness.Transport.BaseAddress, LocalOnly = LocalOnlyMode.Off,
            }, written, errors);
        var root = new RootCommand { Subcommands = { new NodeSubCommand(host).Build() } };

        foreach (var verb in new[] { new[] { "grants" }, ["requests"], ["decline"], ["revoke", "laptop"], ["ignore", "192.168.1.5"], ["share", "on"], ["allow", "123456"] })
        {
            (await root.Parse(["node", .. verb]).InvokeAsync(cancellationToken: ct)).ShouldBe(1, string.Join(' ', verb));
        }

        errors.ToString().ShouldContain("run it under that account");
        written.ToString().ShouldBeEmpty();
        (await host.NodeAsync(ct)).ShouldNotBeNull("the other verbs keep their node");
    }
}
