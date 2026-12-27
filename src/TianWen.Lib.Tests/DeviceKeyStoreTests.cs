using System;
using System.IO;
using System.Threading.Tasks;
using LAN.Lib;
using SharpAstro.AppShell;
using Shouldly;
using TianWen.Hosting.Api;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// This machine's key over the credential store (#2981): made once, shared by whoever asks the same store of the same
/// data root, never replaced when it cannot be read.
/// </summary>
public sealed class DeviceKeyStoreTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static LanDeviceKeys KeysOver(DirectoryInfo dataRoot, ICredentialStore? store = null) =>
        new LanDeviceKeys(dataRoot.FullName, DeviceKeyStore.For(store ?? StoreOf(dataRoot), dataRoot));

    private static FileCredentialStore StoreOf(DirectoryInfo dataRoot) => new FileCredentialStore(Path.Combine(dataRoot.FullName, "Secrets"));

    [Fact]
    public async Task TheNodeAndAWindowOfOneDataRootShareOneKeyAndAnotherRootHasItsOwn()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = _folders.Create("key");
        var node = KeysOver(root);
        node.Read().ShouldBeNull("nothing was ever paired");

        var made = await node.ReadOrMakeAsync(ct);

        KeysOver(root).Read().ShouldNotBeNull().Public.ShouldBe(made.Public, "a window of the same user finds the node's key");
        var other = await KeysOver(_folders.Create("key")).ReadOrMakeAsync(ct);
        other.Public.ShouldNotBe(made.Public);
    }

    [Fact]
    public async Task AKeyThatCannotBeReadIsSaidAndNeverReplaced()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = _folders.Create("key");
        var store = StoreOf(root);
        store.Set(DeviceKeyStore.Entry, "not a key");

        var said = Should.Throw<LanDeviceKeyException>(() => KeysOver(root).Read());

        said.Message.ShouldContain("device_key.cred");
        await Should.ThrowAsync<LanDeviceKeyException>(() => KeysOver(root).ReadOrMakeAsync(ct));
        store.Get(DeviceKeyStore.Entry).ShouldBe("not a key");
    }

    [Fact]
    public async Task AKeyThatIsGoneAfterItWasMadeIsNotMadeAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = _folders.Create("key");
        await KeysOver(root).ReadOrMakeAsync(ct);
        StoreOf(root).Set(DeviceKeyStore.Entry, null);

        await Should.ThrowAsync<LanDeviceKeyException>(() => KeysOver(root).ReadOrMakeAsync(ct));

        StoreOf(root).Get(DeviceKeyStore.Entry).ShouldBeNull();
    }

    [Fact]
    public void WhatTheStoreThrowsIsSaidAsAKeyThatCannotBeRead()
    {
        var root = _folders.Create("key");

        var said = Should.Throw<LanDeviceKeyException>(() => KeysOver(root, new BrokenStore()).Read());

        said.Message.ShouldContain("the vault is locked");
    }

    /// <summary>A store that fails with an exception LanDeviceKeys does not handle itself.</summary>
    private sealed class BrokenStore : ICredentialStore
    {
        public string? Get(string key) => throw new InvalidOperationException("the vault is locked");

        public void Set(string key, string? value) => throw new InvalidOperationException("the vault is locked");
    }
}
