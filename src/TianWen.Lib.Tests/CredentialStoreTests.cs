using SharpAstro.AppShell;
using System;
using System.IO;
using System.Text;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Weather;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Covers the credential store fallback (AppShell's <see cref="FileCredentialStore"/>, the path CI/Linux
/// exercises; the Windows Credential Manager backend is not unit-tested to avoid writing into the
/// real per-user vault) and the property that fixes the OpenWeatherMap-key-wiped-on-provider-switch
/// bug: the secret is keyed by device, not by the device URI.
/// </summary>
public class CredentialStoreTests(ITestOutputHelper output)
{
    [Fact]
    public void FileCredentialStore_SetGetUpdateDelete_RoundTrips()
    {
        using var folders = new TempFolders();
        ICredentialStore store = new FileCredentialStore(folders.Create("cred").FullName);
        var key = ICredentialStore.KeyFor("openweathermap", "apiKey");

        store.Get(key).ShouldBeNull();

        store.Set(key, "secret-1");
        store.Get(key).ShouldBe("secret-1");

        // Overwrite.
        store.Set(key, "secret-2");
        store.Get(key).ShouldBe("secret-2");

        // Null removes it.
        store.Set(key, null);
        store.Get(key).ShouldBeNull();
    }

    [Fact]
    public void OpenWeatherMapApiKey_IsKeyedByDevice_NotUri_SoSurvivesProviderSwitch()
    {
        using var folders = new TempFolders();
        ICredentialStore store = new FileCredentialStore(folders.Create("cred").FullName);

        // The key the user entered, stored against the configured device (which may carry stale
        // query params from an earlier reconcile).
        var configured = new OpenWeatherMapDevice(
            new Uri("weather://OpenWeatherMapDevice/openweathermap?foo=bar#OpenWeatherMap"));
        store.Set(configured.CredentialKey, "my-owm-key");

        // Switching the weather provider away and back yields a freshly-discovered, *keyless* OWM
        // device URI. Because the credential key is derived from the device id (not the URI), the
        // secret is still found: the bug (key wiped on provider switch) is gone.
        var rediscovered = new OpenWeatherMapDevice();
        rediscovered.CredentialKey.ShouldBe(configured.CredentialKey);
        store.Get(rediscovered.CredentialKey).ShouldBe("my-owm-key");
    }

    [Fact]
    public void FileCredentialStore_ReadsAndDeletesASecretFileWrittenUnderTheOldName()
    {
        using var folders = new TempFolders();
        var folder = folders.Create("cred").FullName;
        IExternal external = new FakeExternal(output);
        var key = ICredentialStore.KeyFor("openweathermap", "apiKey");

        // How TianWen's own store wrote it before AppShell's took over: <safe key>.cred, UTF-8 without BOM.
        var file = Path.Combine(folder, external.GetSafeFileName(key) + ".cred");
        File.WriteAllBytes(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes("old-secret"));

        ICredentialStore store = new FileCredentialStore(folder);
        store.Get(key).ShouldBe("old-secret");

        store.Set(key, null);
        File.Exists(file).ShouldBeFalse();
        store.Get(key).ShouldBeNull();
    }
}
