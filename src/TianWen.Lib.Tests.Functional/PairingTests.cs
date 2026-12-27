using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharpAstro.AppShell;
using Shouldly;
using TianWen.Hosting;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Hosting.WebSocket;
using TianWen.Lib.Devices;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A window and a rig pair by two typed codes (#2981), against a real node over loopback TCP, which it treats as the LAN:
/// the window's asking, the node's routes, the key each side keeps and the connection that is made anew. The window's data
/// root is its own, as a second computer's is. A node gives out five codes in a row and then one a minute, so each test
/// takes a new host.
/// </summary>
[Collection("Hosting")]
public sealed class PairingTests(ITestOutputHelper outputHelper) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static NodeAccess Access(NodeHarness node) => node.App.Services.GetRequiredService<NodeAccess>();

    private static TianWenNodeClient Owner(NodeHarness node) => NodeTestClients.ClientOf(node.Client);

    [Fact(Timeout = 90_000)]
    public async Task TwoHostsPairByTheTwoCodesAndTheWindowsConnectionIsMadeAnewEncryptedAndCommands()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await GuiNodeHarness.StartAsync(outputHelper, ct);
        var (node, rig, _) = await h.ConnectRigAsync(outputHelper, ct, paired: false);
        var bindingId = rig.Binding.BindingId;
        var context = rig.Context;
        rig.Transport.IsEncrypted.ShouldBeFalse();
        rig.MayCommand.ShouldBeFalse();

        h.Post(new AskForControlSignal(bindingId));
        var (pending, code) = await ShownAsync(node, rig, ct);
        var reply = (await Owner(node).AnswerControlRequestAsync(pending, code, ct)).Value.ShouldNotBeNull();
        await UntilTheWindowWantsTheSecondAsync(rig, ct);
        h.Post(new TypeSecondCodeSignal(reply.SecondCode.ShouldNotBeNull(), bindingId));

        var anew = await NodeWait.UntilAsync("the window's connection to be made anew and to command", async token =>
        {
            var found = h.Handler.Rigs.Find(bindingId);
            if (found is null || ReferenceEquals(found, rig))
            {
                return ((RemoteRigConnection?)null, "not yet");
            }
            await found.RefreshAccessNowAsync(token);
            return (found.MayCommand ? found : null, "made, not commanding");
        }, ct);

        anew.Transport.IsEncrypted.ShouldBeTrue();
        anew.Context.ShouldBeSameAs(context, "the same view of the rig");
        h.Contexts.Active.ShouldBeSameAs(context, "and still the one on show");
        (await anew.Client.AbortSessionAsync(ct)).StatusCode.ShouldNotBe(401);
        (await Owner(node).GetAccessAsync(ct)).Value.ShouldNotBeNull().Grants.ShouldContain(grant => grant.Id == reply.GrantId);
    }

    [Fact(Timeout = 60_000)]
    public async Task ThreeWrongCodesOnTheRigEndTheRequestAndTheSecondCodeIsNotToBeHadBeforeTheFirstWasRight()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        using var laptop = await AskingWindow.AskAsync(node.Transport.BaseAddress, "laptop", ct);

        using var access = await node.Client.GetAsync("api/v1/node/access", ct);
        var read = await access.Content.ReadAsStringAsync(ct);
        read.ShouldNotContain(laptop.Code, Case.Sensitive);
        read.ShouldNotContain(laptop.SecondCode, Case.Sensitive);

        foreach (var left in new[] { 2, 1, 0 })
        {
            var reply = (await Owner(node).AnswerControlRequestAsync(laptop.Ticket.Id, laptop.WrongCode, ct)).Value.ShouldNotBeNull();
            reply.SecondCode.ShouldBeNull();
            reply.TriesLeft.ShouldBe(left);
        }

        (await laptop.PollAsync(ct)).ShouldBe(ControlRequestState.Declined);
        (await Owner(node).AnswerControlRequestAsync(laptop.Ticket.Id, laptop.Code, ct)).StatusCode.ShouldBe(404, "it is over, right code or not");
        (await Owner(node).GetAccessAsync(ct)).Value.ShouldNotBeNull().Grants.ShouldNotContain(grant => grant.Label == "laptop");
    }

    [Fact(Timeout = 60_000)]
    public async Task ASecondCodeTypedBeforeTheFirstIsNotTakenAndThreeWrongOnesEndThePairingInTheWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        var (keys, binding) = await WindowAsync(node, ct);
        await using var rig = Connect(binding, keys, SystemTimeProvider.Instance, ct);

        var asking = rig.AskForControlAsync("laptop", ct);
        var (pending, code) = await ShownAsync(node, rig, ct);
        rig.TypeSecondCode("123456").ShouldBeFalse("the first code was not typed on the rig yet");
        var second = (await Owner(node).AnswerControlRequestAsync(pending, code, ct)).Value.ShouldNotBeNull().SecondCode.ShouldNotBeNull();
        await UntilTheWindowWantsTheSecondAsync(rig, ct);
        rig.Ask.TriesLeft.ShouldBe(LanCodeEntry.DefaultTries, "what was typed too soon used no try");

        var wrong = second == "000000" ? "000001" : "000000";
        rig.TypeSecondCode(wrong).ShouldBeTrue();
        rig.Ask.TriesLeft.ShouldBe(2);
        rig.TypeSecondCode(wrong);
        rig.TypeSecondCode(wrong);

        (await asking).ShouldBeFalse();
        rig.Ask.State.ShouldBe(ControlAskState.Failed);
        keys.KeyOf(binding.NodeId).ShouldBeNull("the rig's key is kept only once the second code was right");
    }

    [Fact(Timeout = 60_000)]
    public async Task ARequestEndsAfterFiveMinutesOrWhenItsAskerStopsPolling()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProviderWrapper(DateTimeOffset.UtcNow);
        await using var node = await NodeHarness.StartAsync(outputHelper, ct, services => services.Replace(ServiceDescriptor.Singleton(
            sp => new NodeAccess(sp.GetRequiredService<IExternal>(), sp.GetRequiredService<NodeSettingsStore>(), sp.GetRequiredService<EventHub>(),
                clock, sp.GetRequiredService<IHostNameResolver>(), sp.GetRequiredService<LanDeviceKeys>(), new PeerConnections(), sp.GetRequiredService<ILogger<NodeAccess>>()))));
        var access = Access(node);

        using var gone = await AskingWindow.AskAsync(access, "gone", IPAddress.Parse("192.168.1.20"), ct);
        clock.Advance(NodeWire.ControlRequestLapse + TimeSpan.FromSeconds(1));
        (await access.AnswerAsync(gone.Ticket.Id, gone.Code, by: null, ct)).ShouldBeNull("its asker has stopped polling");

        using var kept = await AskingWindow.AskAsync(access, "kept", IPAddress.Parse("192.168.1.21"), ct);
        var step = TimeSpan.FromSeconds(10);
        for (var waited = step; waited < NodeWire.PairingLifetime; waited += step)
        {
            clock.Advance(step);
            access.Poll(kept.Ticket.Id, kept.Ticket.Secret).State.ShouldBe(ControlRequestState.Pending, $"after {waited}");
        }
        clock.Advance(step);

        access.Poll(kept.Ticket.Id, kept.Ticket.Secret).State.ShouldBe(ControlRequestState.Withdrawn);
        (await access.AnswerAsync(kept.Ticket.Id, kept.Code, by: null, ct)).ShouldBeNull();
    }

    [Fact(Timeout = 60_000)]
    public async Task AnAskWhoseKeyDoesNotComeGivesItsPlaceUpHoweverOftenItIsPolled()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProviderWrapper(DateTimeOffset.UtcNow);
        await using var node = await NodeHarness.StartAsync(outputHelper, ct, services => services.Replace(ServiceDescriptor.Singleton(
            sp => new NodeAccess(sp.GetRequiredService<IExternal>(), sp.GetRequiredService<NodeSettingsStore>(), sp.GetRequiredService<EventHub>(),
                clock, sp.GetRequiredService<IHostNameResolver>(), sp.GetRequiredService<LanDeviceKeys>(), new PeerConnections(), sp.GetRequiredService<ILogger<NodeAccess>>()))));
        var access = Access(node);
        var (silent, refused) = await access.RequestAsync("silent", NodeWire.Version, IPAddress.Parse("192.168.1.20"), ct);
        var ticket = silent.ShouldNotBeNull(refused.Words);

        clock.Advance(NodeWire.ControlKeyWait - TimeSpan.FromSeconds(1));
        access.Poll(ticket.Id, ticket.Secret).State.ShouldBe(ControlRequestState.Pending);
        (await access.RequestAsync("other", NodeWire.Version, IPAddress.Parse("192.168.1.21"), ct)).Ticket.ShouldBeNull("its place is still held");

        clock.Advance(TimeSpan.FromSeconds(1));
        access.Poll(ticket.Id, ticket.Secret).State.ShouldBe(ControlRequestState.Withdrawn);
        (await access.RequestAsync("other", NodeWire.Version, IPAddress.Parse("192.168.1.21"), ct)).Ticket.ShouldNotBeNull();
    }

    [Fact(Timeout = 60_000)]
    public async Task TheRoutesOpenToAllReadFourKilobytesOfARequestAtMost()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        using var stranger = NodeTransport.OverTcp(node.Transport.BaseAddress).CreateHttpClient();
        var tooLong = "{\"label\":\"" + new string('a', (int)NodeWire.ControlRequestBodyLimit) + "\",\"secret\":\"s\",\"wireVersion\":1}";

        foreach (var route in new[] { "api/v1/node/control/requests", "api/v1/node/control/requests/x/key", "api/v1/node/control/requests/x/poll" })
        {
            using var content = new StringContent(tooLong, Encoding.UTF8, "application/json");
            using var answer = await stranger.PostAsync(route, content, ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge, route);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task TheWindowEndsItsAskingAfterFiveMinutesToo()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        var (keys, binding) = await WindowAsync(node, ct);
        var clock = new AheadClock();
        await using var rig = Connect(binding, keys, clock, ct);

        var asking = rig.AskForControlAsync("laptop", ct);
        await ShownAsync(node, rig, ct);
        clock.Ahead = NodeWire.PairingLifetime;

        (await asking).ShouldBeFalse();
        rig.Ask.State.ShouldBe(ControlAskState.Failed);
    }

    [Fact(Timeout = 60_000)]
    public async Task AnAskerOfAnOlderWireIsToldItsComputerNeedsTheUpdate()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);

        var (ticket, refused) = await Access(node).RequestAsync("old-laptop", NodeWire.Version - 1, IPAddress.Parse("192.168.1.20"), ct);

        ticket.ShouldBeNull();
        refused.Status.ShouldBe(426);
        refused.Words.ShouldContain("TianWen on your computer needs the update");
    }

    [Fact(Timeout = 60_000)]
    public async Task AGrantToATokenEndsAtTheFirstStartAndTheTokenIsRefusedLikeNone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        const string Token = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Token)));
        var file = Path.Combine(node.External.AppDataFolder.FullName, NodeAccess.GrantsFileName);
        await File.WriteAllTextAsync(file,
            $$"""[{"id":"old","label":"An old laptop","grantedAt":"2026-10-01T00:00:00+00:00","tokenHash":"{{hash}}"}]""", ct);

        var started = new NodeAccess(node.External, node.App.Services.GetRequiredService<NodeSettingsStore>(),
            node.App.Services.GetRequiredService<EventHub>(), SystemTimeProvider.Instance, NodeAccessForTests.NoHostNames.Instance,
            node.App.Services.GetRequiredService<LanDeviceKeys>(), new PeerConnections(), NullLogger<NodeAccess>.Instance);
        await started.LoadAsync(ct);

        (await started.DescribeAsync(node.App.Services.GetRequiredService<NodeListening>(), ct)).Grants.ShouldBeEmpty();
        (await File.ReadAllTextAsync(file, ct)).ShouldNotContain(hash);
        foreach (var token in new[] { Token, "invented" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(node.Transport.BaseAddress, "api/v1/session/abort"));
            request.Headers.Add("Authorization", "Bearer " + token);
            using var plain = new HttpClient();
            using var response = await plain.SendAsync(request, ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task ARigWithAnotherKeyGetsNoRequestUntilAPersonPairsAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        var (keys, binding) = await WindowAsync(node, ct);
        using var before = LanDeviceKey.Create();
        await keys.OwnForPairingAsync(ct);
        keys.Keep(binding.NodeId, before.Public);
        await using var rig = Connect(binding, keys, SystemTimeProvider.Instance, ct);

        await NodeWait.UntilAsync("the view to say the key is another one", _ => ValueTask.FromResult((
            rig.Mirror.Contact.Refusal == TianWen.Lib.Sequencing.NodeContactRefusal.AnotherKey, rig.Mirror.Contact.State.ToString())), ct);
        rig.MayCommand.ShouldBeFalse();
        RemoteRigActions.DescribeContact(rig.Mirror.Contact, binding, DateTimeOffset.UtcNow).ShouldNotBeNull().ShouldContain("pair again");

        var asking = rig.AskForControlAsync("laptop", ct);
        var (pending, code) = await ShownAsync(node, rig, ct);
        keys.KeyOf(binding.NodeId).ShouldBe(before.Public, "the old key stays until the new second code was right");
        var reply = (await Owner(node).AnswerControlRequestAsync(pending, code, ct)).Value.ShouldNotBeNull();
        await UntilTheWindowWantsTheSecondAsync(rig, ct);
        rig.TypeSecondCode(reply.SecondCode.ShouldNotBeNull());

        (await asking).ShouldBeTrue();
        keys.KeyOf(binding.NodeId).ShouldBe(node.App.Services.GetRequiredService<LanDeviceKeys>().Read().ShouldNotBeNull().Public);
    }

    /// <summary>A sentence with six digits, as a host that wants a person to read its words would write.</summary>
    private const string Sentence = "Type 123456 now";

    public enum Hostile
    {
        NodeRefuses,
        NodeIsBrokenJson,
        NodeSpeaksAnotherWire,
        AskIsRefused,
        AskRedirects,
        TicketIdIsTheSentence,
        KeyIsRefused,
        PollIsRefused,
        PollIsBrokenJson,
        AnswerHasNoEnd,
    }

    [Theory(Timeout = 60_000)]
    [InlineData(Hostile.NodeRefuses)]
    [InlineData(Hostile.NodeIsBrokenJson)]
    [InlineData(Hostile.NodeSpeaksAnotherWire)]
    [InlineData(Hostile.AskIsRefused)]
    [InlineData(Hostile.AskRedirects)]
    [InlineData(Hostile.TicketIdIsTheSentence)]
    [InlineData(Hostile.KeyIsRefused)]
    [InlineData(Hostile.PollIsRefused)]
    [InlineData(Hostile.PollIsBrokenJson)]
    [InlineData(Hostile.AnswerHasNoEnd)]
    public async Task NothingAHostileRigWritesIsShown(Hostile step)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await HostileHost.StartAsync(step, ct);
        var folder = _folders.Create("window");
        var keys = new RigKeys(new FileCredentialStore(folder.CreateSubdirectory("Secrets").FullName), folder, SystemTimeProvider.Instance, NullLogger.Instance);
        var binding = new RemoteRigBinding { BindingId = Guid.NewGuid(), NodeId = HostileHost.NodeId, Alias = "Rig", LastAddress = host.Address.ToString() };
        await using var rig = Connect(binding, keys, SystemTimeProvider.Instance, ct);
        var shown = new List<ControlAsk>();

        var asking = rig.AskForControlAsync("laptop", ct);
        while (!asking.IsCompleted)
        {
            shown.Add(rig.Ask);
            await Task.Delay(20, ct);
        }
        shown.Add(rig.Ask);

        (await asking).ShouldBeFalse();
        rig.Ask.State.ShouldBe(ControlAskState.Failed);
        rig.Ask.Message.ShouldNotBeNullOrEmpty();
        foreach (var ask in shown)
        {
            var words = ask.ToString();
            words.ShouldNotContain("123456");
            words.ShouldNotContain("123 456");
            words.ShouldNotContain(Sentence);
        }
        if (step == Hostile.NodeSpeaksAnotherWire)
        {
            rig.Ask.Message.ShouldContain("needs the update to pair");
        }
        keys.KeyOf(HostileHost.NodeId).ShouldBeNull();
    }

    [Fact(Timeout = 60_000)]
    public async Task AnAskersLabelThatIsNoComputerNameIsShownAsAWindowAndItsAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);

        using var laptop = await AskingWindow.AskAsync(Access(node), Sentence, IPAddress.Parse("192.168.1.20"), ct);

        var pending = (await Owner(node).GetAccessAsync(ct)).Value.ShouldNotBeNull().Pending.ShouldNotBeNull();
        pending.Label.ShouldBe(MachineNames.Unnamed);
        pending.Address.ShouldBe("192.168.1.20");
        ControlRequestQuestion.Who(pending).ShouldNotContain("123456");
    }

    private async Task<(RigKeys Keys, RemoteRigBinding Binding)> WindowAsync(NodeHarness node, CancellationToken ct)
    {
        var folder = _folders.Create("window");
        var keys = new RigKeys(new FileCredentialStore(folder.CreateSubdirectory("Secrets").FullName), folder, SystemTimeProvider.Instance, NullLogger.Instance);
        var binding = new RemoteRigBinding
        {
            BindingId = Guid.NewGuid(),
            NodeId = (await Owner(node).GetNodeAsync(ct)).Value.ShouldNotBeNull().NodeId,
            Alias = "Rig",
            LastAddress = node.Transport.BaseAddress.ToString(),
        };
        return (keys, binding);
    }

    private static RemoteRigConnection Connect(RemoteRigBinding binding, RigKeys keys, ITimeProvider clock, CancellationToken ct) =>
        RemoteRigConnection.TryConnect(binding, new ViewContexts(), peers: null, keys, clock, NullLogger.Instance, ct).ShouldNotBeNull();

    /// <summary>The request the rig shows as waiting and the code the window shows for it, without its space.</summary>
    private static async Task<(string Pending, string Code)> ShownAsync(NodeHarness node, NodeConnection rig, CancellationToken ct)
    {
        var code = await NodeWait.UntilAsync("the window to show its code", _ => ValueTask.FromResult((rig.Ask.Code, $"{rig.Ask.State} {rig.Ask.Message}")), ct);
        var pending = await NodeWait.UntilAsync("the request to reach the rig", async token =>
        {
            var waiting = (await Owner(node).GetAccessAsync(token)).Value?.Pending;
            return (waiting, waiting?.Label ?? "none waiting");
        }, ct);
        return (pending.Id, TianWen.Hosting.Api.PairingCode.Bare(code));
    }

    private static Task UntilTheWindowWantsTheSecondAsync(NodeConnection rig, CancellationToken ct) =>
        NodeWait.UntilAsync("the window to ask for the rig's code", _ => ValueTask.FromResult(
            (rig.Ask.State == ControlAskState.AwaitingSecondCode, $"{rig.Ask.State} {rig.Ask.Message}")), ct);

    /// <summary>The machine's clock, run ahead by what a test says.</summary>
    private sealed class AheadClock : ITimeProvider
    {
        private long _aheadTicks;

        public TimeSpan Ahead
        {
            set => Volatile.Write(ref _aheadTicks, value.Ticks);
        }

        public DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + TimeSpan.FromTicks(Volatile.Read(ref _aheadTicks));

        public long GetTimestamp() =>
            TimeProvider.System.GetTimestamp() + (long)(Volatile.Read(ref _aheadTicks) / (double)TimeSpan.TicksPerSecond * TimestampFrequency);

        public long TimestampFrequency => TimeProvider.System.TimestampFrequency;

        public ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            TimeProvider.System.CreateTimer(callback, state, dueTime, period);

        public ValueTask SleepAsync(TimeSpan duration, CancellationToken cancellationToken = default) =>
            SystemTimeProvider.Instance.SleepAsync(duration, cancellationToken);

        public TimeProvider System => TimeProvider.System;
    }

    /// <summary>
    /// A host that answers as a node does up to one step, and there puts a sentence wherever it can: the status's reason
    /// phrase, the error text, a header, broken JSON.
    /// </summary>
    private sealed class HostileHost : IAsyncDisposable
    {
        public const string NodeId = "hostile-node";

        private readonly WebApplication _app;
        private readonly LanDeviceKey _key = LanDeviceKey.Create();

        private HostileHost(WebApplication app) => _app = app;

        public Uri Address => new Uri(_app.Urls.First());

        public static async Task<HostileHost> StartAsync(Hostile step, CancellationToken ct)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var host = new HostileHost(app);
            var answerer = new LanPairingAnswerer(host._key, new LanPairingLimit(TimeProvider.System));
            var polls = new StrongBox<int>();
            app.Run(context => AnswerAsync(context, step, answerer, polls));
            await app.StartAsync(ct);
            return host;
        }

        private static async Task AnswerAsync(HttpContext context, Hostile step, LanPairingAnswerer answerer, StrongBox<int> polls)
        {
            var path = context.Request.Path.Value ?? "";
            var ct = context.RequestAborted;
            if (path.EndsWith("/api/v1/node", StringComparison.Ordinal))
            {
                switch (step)
                {
                    case Hostile.NodeRefuses:
                        await RefuseAsync(context, 500, ct);
                        return;
                    case Hostile.NodeIsBrokenJson:
                        await WriteAsync(context, "{\"success\":true,\"response\":\"" + Sentence, ct);
                        return;
                    case Hostile.AnswerHasNoEnd:
                        var chunk = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Sentence, 1000)));
                        while (!ct.IsCancellationRequested)
                        {
                            await context.Response.Body.WriteAsync(chunk, ct);
                        }
                        return;
                    default:
                        var info = new NodeInfoDto
                        {
                            NodeId = NodeId,
                            Version = Sentence,
                            WireVersion = step == Hostile.NodeSpeaksAnotherWire ? NodeWire.Version - 1 : NodeWire.Version,
                        };
                        await WriteAsync(context, JsonSerializer.Serialize(ResponseEnvelope<NodeInfoDto>.Ok(info), HostingJsonContext.Default.ResponseEnvelopeNodeInfoDto), ct);
                        return;
                }
            }
            if (path.EndsWith("/requests", StringComparison.Ordinal))
            {
                if (step == Hostile.AskIsRefused)
                {
                    await RefuseAsync(context, 409, ct);
                    return;
                }
                if (step == Hostile.AskRedirects)
                {
                    context.Response.StatusCode = 307;
                    context.Response.Headers.Location = "/elsewhere/123456";
                    return;
                }
                var ticket = new ControlRequestTicketDto
                {
                    Id = step == Hostile.TicketIdIsTheSentence ? Sentence : "1234abcd",
                    Secret = "abcd",
                    Commitment = answerer.Commitment,
                };
                await WriteAsync(context, JsonSerializer.Serialize(ResponseEnvelope<ControlRequestTicketDto>.Ok(ticket), HostingJsonContext.Default.ResponseEnvelopeControlRequestTicketDto), ct);
                return;
            }
            if (path.EndsWith("/key", StringComparison.Ordinal))
            {
                var shown = await JsonSerializer.DeserializeAsync(context.Request.Body, HostingJsonContext.Default.ControlKeyDto, ct);
                if (step == Hostile.KeyIsRefused || shown is null || !answerer.TryReveal(shown.Key, out _, out var reveal, out _))
                {
                    await RefuseAsync(context, 400, ct);
                    return;
                }
                await WriteAsync(context, JsonSerializer.Serialize(ResponseEnvelope<ControlRevealDto>.Ok(new ControlRevealDto { Reveal = reveal }),
                    HostingJsonContext.Default.ResponseEnvelopeControlRevealDto), ct);
                return;
            }
            // The first poll is the hostile one; an answer that cannot be used is asked again, so the next one ends the request.
            var first = Interlocked.Increment(ref polls.Value) == 1;
            if (first && step == Hostile.PollIsRefused)
            {
                await RefuseAsync(context, 410, ct);
                return;
            }
            var ended = JsonSerializer.Serialize(ResponseEnvelope<ControlRequestOutcomeDto>.Ok(new ControlRequestOutcomeDto { State = ControlRequestState.Withdrawn }),
                HostingJsonContext.Default.ResponseEnvelopeControlRequestOutcomeDto);
            await WriteAsync(context, first && step == Hostile.PollIsBrokenJson ? "{\"success\":true,\"response\":\"" + Sentence : ended, ct);
        }

        private static async Task RefuseAsync(HttpContext context, int status, CancellationToken ct)
        {
            context.Response.StatusCode = status;
            context.Features.GetRequiredFeature<IHttpResponseFeature>().ReasonPhrase = Sentence;
            context.Response.Headers["X-Say"] = Sentence;
            await WriteAsync(context, JsonSerializer.Serialize(ResponseEnvelope<string>.Fail(Sentence, status), HostingJsonContext.Default.ResponseEnvelopeString), ct);
        }

        private static Task WriteAsync(HttpContext context, string json, CancellationToken ct)
        {
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync(json, ct);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            _key.Dispose();
        }
    }
}
