using SharpAstro.AppShell;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A rig's view gets control by pairing (#2981): a connection over TCP sees until the codes were typed on both sides, then
/// is made anew, encrypted to the rig's key, commands and may manage who else may, keeps the rig's key for the next start,
/// and goes on seeing encrypted once the grant is revoked. Against a real node over loopback TCP, which it treats as the
/// LAN; the node's harness client is the rig's owner here.
/// </summary>
[Collection("Hosting")]
public sealed class RigControlTests(ITestOutputHelper outputHelper) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Fact(Timeout = 90_000)]
    public async Task ARigsViewPairsKeepsTheRigsKeyAndGoesOnSeeingEncryptedOnceRevoked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        var owner = NodeTestClients.ClientOf(node.Client);
        var folder = _folders.Create("window");
        var keys = new RigKeys(new FileCredentialStore(folder.CreateSubdirectory("Secrets").FullName), folder, SystemTimeProvider.Instance, NullLogger.Instance);
        var binding = await BindingOfAsync(node, owner);

        await using (var rig = Connect(binding, keys, ct))
        {
            rig.Transport.IsEncrypted.ShouldBeFalse("nothing is held of a rig this window never paired with");
            await rig.MaybeRefreshAccessAsync(ct);
            rig.MayCommand.ShouldBeFalse("a rig's view over the LAN sees until it is paired");
            rig.Access.ShouldBeNull("who may command the rig is for its owner");

            var asking = rig.AskForControlAsync("laptop", ct);
            var pending = await NodeWait.UntilAsync("the request to reach the rig", async token =>
            {
                var waiting = (await owner.GetAccessAsync(token)).Value?.Pending;
                return (waiting, waiting?.Label ?? "none waiting");
            }, ct);
            pending.Label.ShouldBe("laptop");
            var code = await NodeWait.UntilAsync("the window to show its code", _ => ValueTask.FromResult((rig.Ask.Code, rig.Ask.State.ToString())), ct);

            var reply = (await owner.AnswerControlRequestAsync(pending.Id, TianWen.Hosting.Api.PairingCode.Bare(code), ct)).Value.ShouldNotBeNull();
            await NodeWait.UntilAsync("the window to ask for the rig's code", _ => ValueTask.FromResult(
                (rig.Ask.State == ControlAskState.AwaitingSecondCode, rig.Ask.State.ToString())), ct);
            rig.TypeSecondCode(reply.SecondCode.ShouldNotBeNull()).ShouldBeTrue();

            (await asking).ShouldBeTrue("paired: the caller connects anew");
            rig.Ask.State.ShouldBe(ControlAskState.None);
        }

        await using var again = Connect(binding, keys, ct);
        again.Transport.IsEncrypted.ShouldBeTrue("the rig's key is held, from the first request on");
        await again.MaybeRefreshAccessAsync(ct);
        again.MayCommand.ShouldBeTrue("a grant is remembered until revoked, across restarts of the client");
        var held = again.Access.ShouldNotBeNull("a client granted control may manage who else may").Grants.Single(grant => grant.Label == "laptop");
        held.ConnectedAt.ShouldNotBeNull("the rig's screen learns that the window has its code");

        (await owner.RevokeGrantAsync(held.Id, ct)).IsSuccess.ShouldBeTrue();
        await NodeWait.UntilAsync("the revoke to reach the rig's view, pushed", async token =>
        {
            await again.MaybeRefreshAccessAsync(token);
            return (!again.MayCommand, again.MayCommand ? "still commands" : "sees");
        }, ct);
        again.Access.ShouldBeNull();
        keys.KeyOf(binding.NodeId).ShouldNotBeNull("the rig's key stays: the window goes on seeing encrypted, and may ask again");
        (await again.Client.GetNodeAsync(ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact(Timeout = 90_000)]
    public async Task ADeclinedAskLeavesTheViewSeeing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        var owner = NodeTestClients.ClientOf(node.Client);
        var folder = _folders.Create("window");
        var keys = new RigKeys(new FileCredentialStore(folder.CreateSubdirectory("Secrets").FullName), folder, SystemTimeProvider.Instance, NullLogger.Instance);
        var binding = await BindingOfAsync(node, owner);
        await using var rig = Connect(binding, keys, ct);

        var asking = rig.AskForControlAsync("laptop", ct);
        var pending = await NodeWait.UntilAsync("the request to reach the rig", async token =>
        {
            var waiting = (await owner.GetAccessAsync(token)).Value?.Pending;
            return (waiting, waiting?.Label ?? "none waiting");
        }, ct);
        (await owner.AnswerControlRequestAsync(pending.Id, code: null, ct)).IsSuccess.ShouldBeTrue();

        (await asking).ShouldBeFalse();
        rig.Ask.State.ShouldBe(ControlAskState.Declined);
        rig.MayCommand.ShouldBeFalse();
        keys.KeyOf(binding.NodeId).ShouldBeNull();
    }

    private static async Task<RemoteRigBinding> BindingOfAsync(NodeHarness node, TianWenNodeClient owner) => new RemoteRigBinding
    {
        BindingId = Guid.NewGuid(),
        NodeId = (await owner.GetNodeAsync(TestContext.Current.CancellationToken)).Value.ShouldNotBeNull().NodeId,
        Alias = "Rig",
        LastAddress = node.Transport.BaseAddress.ToString(),
    };

    private static RemoteRigConnection Connect(RemoteRigBinding binding, RigKeys keys, CancellationToken ct) =>
        RemoteRigConnection.TryConnect(binding, new ViewContexts(), peers: null, keys, SystemTimeProvider.Instance, NullLogger.Instance, ct)
            .ShouldNotBeNull();
}
