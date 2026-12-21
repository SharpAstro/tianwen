using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Dataset.Training;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="TileExportIndex"/> reads what <see cref="DatasetTileExporter"/> itself wrote (a real export of the synthetic
/// RGGB fixture, half-masters and noise planes included), so the reader and the exporter cannot drift apart: every row is
/// in a cell, every tile is where the index says, and every sidecar extension is the exporters' own constant.
/// </summary>
[Collection("Imaging")]
public sealed class TileExportIndexTests(ITestOutputHelper output) : IDisposable
{
    private const int TileSize = 64;
    private const int SubsPerCell = 3;

    private readonly TempFolders _temp = new();

    public void Dispose() => _temp.Dispose();

    private static List<FrameInfo> ReadFrames(string dir, string pattern)
    {
        var frames = new List<FrameInfo>();
        foreach (var path in Directory.GetFiles(dir, pattern).Order(StringComparer.Ordinal))
        {
            Image.TryReadFitsFile(path, out var img).ShouldBeTrue();
            var image = img.ShouldNotBeNull();
            frames.Add(new FrameInfo(path, image.Width, image.Height, image.ChannelCount, image.BitDepth, image.ImageMeta));
            image.Release();
        }
        return frames;
    }

    private async Task<(string OutDir, DatasetTileExporter.TileExportResult Result)> ExportFixtureAsync(CancellationToken ct)
    {
        var dir = _temp.Create("tileindex").FullName;
        var lightsDir = Path.Combine(dir, "LIGHT");
        var darksDir = Path.Combine(dir, "DARK");
        Directory.CreateDirectory(lightsDir);
        Directory.CreateDirectory(darksDir);
        RgbBayerSyntheticFixture.WriteSyntheticLights(lightsDir);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(darksDir);

        var calibrator = new Calibrator(Dark: await MasterFrameBuilder.BuildDarkMasterAsync(ReadFrames(darksDir, "dark_*.fits"), ct));
        var session = new ImagingSession(lightsDir, "synth/rggb", "SynthBayer", "SynthRgb", "", [.. ReadFrames(lightsDir, "light_*.fits")]);
        var registered = (await SessionRegistrar.RegisterAsync(
            session, calibrator, Path.Combine(dir, "scratch"), minSubs: 4, minSubsForHalfMasters: 4, cancellationToken: ct)).ShouldNotBeNull();

        var outDir = Path.Combine(dir, "out");
        var result = await DatasetTileExporter.ExportAsync(
            registered, outDir, tileSize: TileSize, cellsPerSession: 6, subsPerCell: SubsPerCell, logger: new XunitLogger(output), cancellationToken: ct);
        result.Cells.ShouldBeGreaterThan(0);
        return (outDir, result);
    }

    [Fact(Timeout = 300_000)]
    public async Task TheIndexHoldsEveryRowTheExporterWroteInItsCell()
    {
        var ct = TestContext.Current.CancellationToken;
        var (outDir, result) = await ExportFixtureAsync(ct);

        var index = TileExportIndex.Read(outDir, ct);

        index.Root.ShouldBe(outDir);
        index.CellCount.ShouldBe(result.Cells);
        index.RowCount.ShouldBe(result.Rows.Length);
        var expected = result.Rows.GroupBy(r => (r.SessionId, r.CellX, r.CellY)).ToDictionary(g => g.Key, g => g.ToArray());
        for (var cell = 0; cell < index.CellCount; cell++)
        {
            var key = index.KeyOf(cell);
            var rows = expected[(key.SessionId, key.CellX, key.CellY)];
            var frames = index.FramesOf(cell);
            frames.Select(f => f.Tile).ShouldBe(rows.Select(r => r.Tile));
            frames.Select(f => f.Frame).ShouldBe(rows.Select(r => r.Frame));
            frames.ShouldAllBe(f => f.Channels == rows[0].Channels && f.TileSize == TileSize);
            frames.ShouldAllBe(f => File.Exists(Path.Combine(outDir, f.Tile)));
            // Named by the file, as the exporter names it: the whole-frame tiles by their kind, a sub by its index.
            frames.Select(f => f.Name).Take(3).ShouldBe([DatasetTileExporter.FrameMaster, DatasetTileExporter.FrameHalfMasterA, DatasetTileExporter.FrameHalfMasterB]);
            frames.Skip(3).Count().ShouldBe(SubsPerCell);
            frames.Skip(3).ShouldAllBe(f => f.Frame == DatasetTileExporter.FrameSub && f.Name.Length == 4 && f.Name[0] == 's');
        }
    }

    [Fact(Timeout = 300_000)]
    public async Task ATilesNoisePlaneIsFoundBesideIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (outDir, result) = await ExportFixtureAsync(ct);

        var withPlane = result.Rows.Where(r => r.SigmaTile is not null).ToArray();
        withPlane.ShouldNotBeEmpty("the fixture's frames are stretched, so the exporter writes their planes");
        foreach (var row in withPlane)
        {
            TileExportIndex.SidecarsOf(outDir, row.Tile).ShouldContain(new TileSidecar("sigma", row.SigmaTile.ShouldNotBeNull()));
        }
    }

    [Fact(Timeout = 300_000)]
    public async Task ARowStillBeingWrittenIsPassedOver()
    {
        var ct = TestContext.Current.CancellationToken;
        var (outDir, result) = await ExportFixtureAsync(ct);
        await File.AppendAllTextAsync(Path.Combine(outDir, TileExportIndex.ManifestFileName), "{\"Tile\":\"tiles/half-written\",\"Frame\":\"master\"", ct);

        var index = TileExportIndex.Read(outDir, ct);

        index.RowCount.ShouldBe(result.Rows.Length);
        // The board's cheap count (every whole master row) agrees with the index's cells, the half-written row left out.
        TileExportIndex.CountMasterRows(outDir, ct).ShouldBe(index.CellCount);
    }

    [Fact]
    public void TheSidecarExtensionsAreTheExportersOwn()
    {
        TileExportIndex.SidecarKinds.ShouldBe([
            ("sigma", DatasetDegradationExporter.SigmaTileExtension),
            ("keep", StarRemovalMasks.KeepTileExtension),
            ("bigstar", StarRemovalMasks.BigStarTileExtension),
            ("catalogue", DatasetDegradationExporter.CatalogueTileExtension),
            ("photo", DatasetDegradationExporter.PhotoTileExtension),
        ]);
        TileExportIndex.ManifestFileName.ShouldBe(DatasetTileExporter.ManifestFileName);
    }

    [Fact]
    public void ATileIsNamedByWhatFollowsItsOrigin()
    {
        TileExportIndex.NameOf($"tiles/slug/x698_y193_{DatasetDegradationExporter.FrameForDraw(2)}{DatasetTileExporter.TileExtension}").ShouldBe("deg002");
        TileExportIndex.NameOf("tiles/QHYCCD_Lobster Nebula_IDAS LPS D3/x10_y20_halfmaster_a.f16").ShouldBe("halfmaster_a");
        TileExportIndex.NameOf("tiles/000123.f16").ShouldBe("000123");
    }
}
