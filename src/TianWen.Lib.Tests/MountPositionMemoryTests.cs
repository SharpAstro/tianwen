using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using System;
using System.IO;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A mount's last known position on disk (<see cref="MountPositionMemory"/>): one file per mount, named by the id its URI says.</summary>
public class MountPositionMemoryTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _temp = new TempFolders();

    public void Dispose() => _temp.Dispose();

    /// <summary>Whatever the id is, it names a file of the memory's folder.</summary>
    [Theory]
    [InlineData("Skywatcher_EQ6-R_COM3")]
    [InlineData("../../elsewhere")]
    [InlineData(@"..\..\elsewhere")]
    [InlineData("/elsewhere")]
    [InlineData("..")]
    public async Task AMountsPositionIsAFileOfItsFolder(string mountId)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = _temp.Create("tw-mounts-");
        var external = new FakeExternal(output, root);
        var position = new MountLastKnownPosition(8_388_608, 8_388_700, 9_024_000, 9_024_000, Moving: false, new DateTimeOffset(2026, 7, 26, 20, 0, 0, TimeSpan.Zero));

        await MountPositionMemory.RememberAsync(external, mountId, position, ct);

        (await MountPositionMemory.TryRecallAsync(external, mountId, NullLogger.Instance, ct)).ShouldBe(position);
        root.EnumerateFiles("*.json", SearchOption.AllDirectories).ShouldHaveSingleItem()
            .DirectoryName.ShouldBe(Path.Combine(external.AppDataFolder.FullName, "Mounts"));
    }
}
