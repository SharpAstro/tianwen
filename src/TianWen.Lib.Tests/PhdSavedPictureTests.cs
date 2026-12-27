using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.OpenPHD2;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A guide picture is taken as a file only from a PHD2 on this computer, and only the file that PHD2 makes for it (#2995): a file by
/// another name or elsewhere, or one named by a PHD2 on another computer, is neither read nor deleted.
/// </summary>
[Collection("Guider")]
public sealed class PhdSavedPictureTests : IDisposable
{
    private const int Limit = 30_000;

    private readonly TempFolders _folders = new TempFolders();
    private readonly FakePhd2 _phd2 = new FakePhd2();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _folders.Dispose();

    /// <summary>The name PHD2 gives the file, on the system the test runs on.</summary>
    private static string PhdName => OperatingSystem.IsWindows() ? "sav2F1C.tmp" : "save_image_a1B2c3";

    private OpenPHD2GuiderDriver Driver(string host, string dataFolder)
    {
        var external = Substitute.For<IExternal>();
        external.ConnectGuiderAsync(Arg.Any<EndPoint>(), Arg.Any<CommunicationProtocol>(), Arg.Any<CancellationToken>())
            .Returns(_ => _phd2.AcceptAsync());
        var device = new OpenPHD2GuiderDevice(DeviceType.Guider, OpenPHD2GuiderDevice.MakeDeviceId(host, 1), "PHD2");
        return new OpenPHD2GuiderDriver(device, external, NullLogger.Instance, new FakeTimeProviderWrapper()) { Phd2DataFolder = dataFolder };
    }

    private async Task<(string? Copied, string Output)> SaveAsync(string host, string dataFolder, string file)
    {
        _phd2.SavedImagePath = file;
        var output = _folders.Create("twph").FullName;
        await using var driver = Driver(host, dataFolder);
        await driver.ConnectAsync(Token);
        return (await driver.SaveImageAsync(output, Token), output);
    }

    private static async Task<string> WriteAsync(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        await File.WriteAllTextAsync(path, "mine", Token);
        return path;
    }

    private static async Task ShouldBeUntouchedAsync(string file, (string? Copied, string Output) saved)
    {
        saved.Copied.ShouldBeNull();
        (await File.ReadAllTextAsync(file, Token)).ShouldBe("mine");
        Directory.GetFiles(saved.Output).ShouldBeEmpty();
    }

    [Fact]
    public void ThisComputerUnderAHomeNetworksSuffixIsThisComputerAndUnderAnyOtherIsNot()
    {
        Phd2SavedImage.IsThisComputer($"{Environment.MachineName}.lan").ShouldBeTrue();
        Phd2SavedImage.IsThisComputer($"{Environment.MachineName}.local.").ShouldBeTrue();
        Phd2SavedImage.IsThisComputer($"{Environment.MachineName}.example.com").ShouldBeFalse();
    }

    [Fact(Timeout = Limit)]
    public async Task ThePictureOfThisComputersPhd2IsReadAndGone()
    {
        var data = _folders.Create("twpd").FullName;
        var file = await WriteAsync(data, PhdName);

        var saved = await SaveAsync("localhost", data, file);

        saved.Copied.ShouldNotBeNull();
        (await File.ReadAllTextAsync(saved.Copied, Token)).ShouldBe("mine");
        File.Exists(file).ShouldBeFalse();
    }

    [Fact(Timeout = Limit)]
    public async Task AFileByAnotherNameIsLeftAsItIs()
    {
        var data = _folders.Create("twpd").FullName;
        var file = await WriteAsync(data, "node-grants.json");

        await ShouldBeUntouchedAsync(file, await SaveAsync("localhost", data, file));
    }

    [Fact(Timeout = Limit)]
    public async Task AFileElsewhereIsLeftAsItIs()
    {
        var data = _folders.Create("twpd").FullName;
        var elsewhere = await WriteAsync(_folders.Create("twpe").FullName, PhdName);

        await ShouldBeUntouchedAsync(elsewhere, await SaveAsync("localhost", data, elsewhere));
        // Nor by a path that goes out of PHD2's folder and back into another.
        var around = Path.Combine(data, "..", Path.GetFileName(Path.GetDirectoryName(elsewhere))!, PhdName);
        await ShouldBeUntouchedAsync(elsewhere, await SaveAsync("localhost", data, around));
    }

    [Fact(Timeout = Limit)]
    public async Task APhd2OnAnotherComputerNamesNoFileOfThisOne()
    {
        var data = _folders.Create("twpd").FullName;
        var file = await WriteAsync(data, PhdName);

        await ShouldBeUntouchedAsync(file, await SaveAsync("203.0.113.5", data, file));
        _phd2.Requests.ShouldNotContain("save_image", "it is not asked for a file it would leave on its own computer");
    }
}
