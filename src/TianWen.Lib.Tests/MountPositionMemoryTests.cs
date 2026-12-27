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

    /// <summary>
    /// A mount whose id ends in the path of its port had its file in folders below the memory's: the position it holds is
    /// still the mount's, or a loss of power would go unseen once. What lies outside is no mount's, whatever its id says.
    /// </summary>
    [Theory]
    [InlineData("Skywatcher_EQ6-R_/dev/ttyAMA0", "Mounts/Skywatcher_EQ6-R_/dev/ttyAMA0.last-position.json", true)]
    [InlineData("../elsewhere", "elsewhere.last-position.json", false)]
    public async Task APositionKeptBelowTheFolderIsFound(string mountId, string kept, bool found)
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, _temp.Create("tw-mounts-"));
        var position = new MountLastKnownPosition(1, 2, 3, 4, Moving: true, new DateTimeOffset(2026, 7, 26, 20, 0, 0, TimeSpan.Zero));
        await MountPositionMemory.RememberAsync(external, "a mount", position, ct);
        var file = new FileInfo(Path.Combine(external.AppDataFolder.FullName, kept));
        file.Directory.ShouldNotBeNull().Create();
        File.Move(Path.Combine(external.AppDataFolder.FullName, "Mounts", "a mount.last-position.json"), file.FullName);

        (await MountPositionMemory.TryRecallAsync(external, mountId, NullLogger.Instance, ct)).ShouldBe(found ? position : null);

        File.Exists(file.FullName).ShouldBe(!found, "a file that is found has its place in the folder from then on");
        (await MountPositionMemory.TryRecallAsync(external, mountId, NullLogger.Instance, ct)).ShouldBe(found ? position : null);
    }
}
