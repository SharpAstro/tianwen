using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>#2739: the census of a draw export's bright stars agrees with the rows it reads.</summary>
public class DatasetDrawCensusTests : IDisposable
{
    private const int Size = 32;
    private readonly TempFolders _folders = new();
    private readonly string _dir;

    public DatasetDrawCensusTests() => _dir = _folders.Create("draw-census").FullName;

    public void Dispose() => _folders.Dispose();

    [Theory]
    [InlineData(null, 6)]
    [InlineData(3.9, 0)]
    [InlineData(4.0, 1)]
    [InlineData(7.9, 2)]
    [InlineData(8.0, 3)]
    [InlineData(17.9, 4)]
    [InlineData(18.0, 5)]
    [InlineData(40.0, 5)]
    public void ATopFallsInItsClass(double? top, int expected) => DatasetDrawCensus.TopClass(top).ShouldBe(expected);

    [Theory]
    [InlineData(null, 0)]
    [InlineData(-1.3, 1)]
    [InlineData(1.0, 2)]
    [InlineData(4.9, 3)]
    [InlineData(5.0, 4)]
    [InlineData(8.0, 5)]
    public void AListedVFallsInItsClass(double? v, int expected) => DatasetDrawCensus.ListedVClass(v).ShouldBe(expected);

    [Fact]
    public async Task TheCensusAgreesWithTheRowsOfAnExportWithTheThreeOptionsOn()
    {
        var spikes2 = new DatasetDegradationExporter.SpikesRow(0, 2, 0.1, 5, 2, 1);
        var iris = new DatasetDegradationExporter.SpikesRow(0, 3, 0.1, 5, 2, 1);
        DatasetDegradationExporter.InjectedStarRow Star(double x, double y, bool sat, double? top, double? v,
            DatasetDegradationExporter.SpikesRow? spikes = null, bool giant = false, bool beside = false)
            => new(x, y, [1], [3], [2], 1, 0, sat, sat ? [1] : null, Giant: giant, Spikes: spikes, TopPx: top, ListedV: v, BesideBurnt: beside);
        var core = new DatasetDegradationExporter.BurntCoreRow(10, 10, 4, 3, 0, 1, 1, 1, 0, [1], 5, 0, 0);
        DatasetDegradationExporter.InjectionRow Draw(string tile, string session, DatasetDegradationExporter.InjectedStarRow[] stars, bool burnt)
            => new(tile, session, 0, 0, 0, "Random", "Moffat", stars.Length, stars.Length, false, stars, Burnt: burnt ? core : null);

        var rows = new[]
        {
            Draw("tiles/a/1.f16", "A", [Star(5, 5, true, 3.0, null), Star(20, 20, true, 9.0, 2.0, spikes2), Star(8, 8, false, null, null),
                Star(25, 6, true, 20.0, 0.5, spikes2, giant: true)], burnt: false),
            Draw("tiles/a/2.f16", "A", [Star(12, 12, true, 7.0, 4.0, iris, beside: true), Star(2, 2, true, null, null)], burnt: true),
            Draw("tiles/b/1.f16", "B", [Star(16, 16, true, 5.0, 9.0)], burnt: false),
        };
        await File.WriteAllLinesAsync(Path.Combine(_dir, DatasetDegradationExporter.InjectionManifestFileName),
            rows.Select(static r => JsonSerializer.Serialize(r, DatasetDegradationJsonContext.Default.InjectionRow)),
            TestContext.Current.CancellationToken);
        // Draw a/1 has an emission nebula under the star at (20, 20) and a reflection nebula under the giant; a/2 one under its burnt-core star.
        WritePlanes("tiles/a/1.f16", (20, 20, 0.5f), (25, 6, 1.0f));
        WritePlanes("tiles/a/2.f16", (12, 12, 0.5f));

        var report = await DatasetDrawCensus.RunAsync(_dir, cancellationToken: TestContext.Current.CancellationToken);

        report.Sessions.Select(static s => s.SessionId).ShouldBe(["A", "B"]);
        var a = report.Sessions[0];
        a.Draws.ShouldBe(2);
        a.BurntCoreDraws.ShouldBe(1);
        a.Saturated.Total.ShouldBe(5);
        a.Saturated.ByTop.ShouldBe([1, 0, 1, 1, 0, 1, 1]);
        a.Saturated.ByListedV.ShouldBe([2, 1, 1, 1, 0, 0]);
        a.Saturated.BySpikes.ShouldBe([2, 2, 1]);
        a.Saturated.InNebula.ShouldBe(2);
        a.Giants.Total.ShouldBe(1);
        a.Giants.ByTop[5].ShouldBe(1);
        a.Giants.InNebula.ShouldBe(0);
        a.BurntCoreStars.Total.ShouldBe(1);
        a.BurntCoreStars.BySpikes.ShouldBe([0, 0, 1]);
        a.BurntCoreStars.InNebula.ShouldBe(1);
        report.Total.Saturated.Total.ShouldBe(6);
        report.Total.Saturated.ByTop.Sum().ShouldBe(6);
        report.Total.Draws.ShouldBe(3);

        var only = await DatasetDrawCensus.RunAsync(_dir, ["b"], TestContext.Current.CancellationToken);
        only.Sessions.Length.ShouldBe(1);
        only.Total.Saturated.Total.ShouldBe(1);
        DatasetDrawCensus.Format(report).ShouldContain("burnt-core stars: 1");
        DatasetDrawCensus.ToJson(report).ShouldContain("\"BurntCoreStars\"");
    }

    private void WritePlanes(string tile, params (int X, int Y, float Value)[] nebulae)
    {
        var halfs = new Half[CataloguePlanes.Channels * Size * Size];
        foreach (var (x, y, value) in nebulae)
        {
            halfs[(CataloguePlanes.NebulaeChannel * Size * Size) + (y * Size) + x] = (Half)value;
        }
        var path = DatasetDegradationExporter.CataloguePathFor(Path.Combine(_dir, tile.Replace('/', Path.DirectorySeparatorChar)));
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? _dir);
        File.WriteAllBytes(path, MemoryMarshal.AsBytes<Half>(halfs).ToArray());
    }
}
