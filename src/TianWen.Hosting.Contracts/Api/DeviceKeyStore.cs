using System;
using System.ComponentModel;
using System.IO;
using LAN.Lib;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharpAstro.AppShell;
using TianWen.Lib.Devices;

namespace TianWen.Hosting.Api;

/// <summary>
/// Where this machine's key (<see cref="LanDeviceKey"/>) is kept: the credential store, for both ends of an encrypted
/// connection (#2981). The node and the windows of one user ask the same store under the same name, so they share one
/// key; a data root of its own (<c>TIANWEN_DATA_ROOT</c>, a test's folder) has a store of its own, and so its own key.
/// </summary>
/// <param name="store">The credential store the key is in.</param>
/// <param name="where">What a person knows that place by, for what they are told.</param>
public sealed class DeviceKeyStore(ICredentialStore store, string where) : ILanKeyStore
{
    /// <summary>The name the key has in the credential store.</summary>
    internal static readonly string Entry = ICredentialStore.KeyFor("device", "key");

    /// <summary>The store over <paramref name="store"/>, naming the place it is for the data root <paramref name="dataFolder"/>.</summary>
    public static DeviceKeyStore For(ICredentialStore store, DirectoryInfo dataFolder) => new DeviceKeyStore(store,
        store is WindowsCredentialStore
            ? $"Windows' Credential Manager (TianWen/{Entry})"
            : Path.Combine(dataFolder.FullName, "Secrets", Entry.Replace('/', '_') + ".cred"));

    /// <inheritdoc/>
    public string Where => where;

    /// <inheritdoc/>
    public string? Get()
    {
        try
        {
            return store.Get(Entry);
        }
        // LanDeviceKeys says what these three are; anything else the store throws would leave it as a crash.
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or Win32Exception))
        {
            throw new IOException(ex.Message, ex);
        }
    }

    /// <inheritdoc/>
    public void Set(string key)
    {
        try
        {
            store.Set(Entry, key);
        }
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or Win32Exception))
        {
            throw new IOException(ex.Message, ex);
        }
    }
}

public static class DeviceKeyServiceCollectionExtensions
{
    /// <summary>
    /// One <see cref="LanDeviceKeys"/> for the process, over its data root (<see cref="IExternal.AppDataFolder"/>) and its
    /// <see cref="ICredentialStore"/>. Making a key is a pairing's job: reading one that is not there says so.
    /// </summary>
    public static IServiceCollection AddDeviceKeys(this IServiceCollection services)
    {
        services.TryAddSingleton(static sp =>
        {
            var folder = sp.GetRequiredService<IExternal>().AppDataFolder;
            return new LanDeviceKeys(folder.FullName, DeviceKeyStore.For(sp.GetRequiredService<ICredentialStore>(), folder));
        });
        return services;
    }
}
