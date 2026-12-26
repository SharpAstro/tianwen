using System;
using System.Collections.Generic;
using System.IO;
using LAN.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using SharpAstro.AppShell;
using Shouldly;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What a window holds of its pairings (#2981): each rig's key by its node id, in the credential store where the token from
/// before pairing was, and the way it reaches a rig whose key it holds.
/// </summary>
public class RigKeysTests
{
    private const string NodeId = "node-1";

    private static readonly Uri Address = new Uri("http://rig.local:1888/");

    private sealed class MemoryStore : ICredentialStore
    {
        public Dictionary<string, string> Kept { get; } = [];

        public string? Get(string key) => Kept.GetValueOrDefault(key);

        public void Set(string key, string? value)
        {
            if (value is null)
            {
                Kept.Remove(key);
            }
            else
            {
                Kept[key] = value;
            }
        }
    }

    private static RigKeys Keys(ICredentialStore? store) =>
        new RigKeys(store, new DirectoryInfo(Path.Combine("no", "such", "folder")), new FakeTimeProviderWrapper(), NullLogger.Instance);

    [Fact]
    public void ARigsKeyIsKeptByItsNodeId()
    {
        var store = new MemoryStore();
        using var rig = LanDeviceKey.Create();

        Keys(store).Keep(NodeId, rig.Public);

        Keys(store).KeyOf(NodeId).ShouldBe(rig.Public);
        Keys(store).KeyOf("another-node").ShouldBeNull();
    }

    [Fact]
    public void ATokenKeptFromBeforePairingIsDropped()
    {
        var store = new MemoryStore();
        store.Kept[ICredentialStore.KeyFor($"tianwen-node-{NodeId}", "grant")] = "0f1e2d3c4b5a69788796a5b4c3d2e1f0";

        Keys(store).KeyOf(NodeId).ShouldBeNull();

        store.Kept.ShouldBeEmpty();
    }

    [Fact]
    public void ARigWhoseKeyIsHeldIsReachedEncryptedAndNoOtherWay()
    {
        var store = new MemoryStore();
        var keys = Keys(store);
        keys.TransportFor(NodeId, Address).IsEncrypted.ShouldBeFalse("nothing is held of a rig never paired with");
        using var rig = LanDeviceKey.Create();

        keys.Keep(NodeId, rig.Public);

        keys.TransportFor(NodeId, Address).IsEncrypted.ShouldBeTrue("even before this computer's own key can be read");
    }

    [Fact]
    public void WithNowhereToKeepThemNothingIsHeld()
    {
        using var rig = LanDeviceKey.Create();
        var keys = Keys(store: null);

        keys.Keep(NodeId, rig.Public);

        keys.KeyOf(NodeId).ShouldBeNull();
    }
}
