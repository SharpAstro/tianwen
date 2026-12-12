using System;
using System.IO;
using System.Linq;
using Shouldly;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// R16 (#2713): how the runner feeds a catalogue model (<see cref="StarRemoverRunner.CatalogueFeed"/>,
/// <see cref="StarRemoverRunner.SceneFor"/>) and how a scoring read's planted stars enter its scene
/// (<see cref="CatalogueEntries.ForPlants"/>, <see cref="RemoveStarsCatalogueRead"/>, <see cref="CatalogueZeroPoint.FieldFwhm"/>).
/// </summary>
public sealed class StarRemoverCatalogueFeedTests
{
    private const int Tile = 64;

    private static readonly CatalogueScene Scene = new(true, 2.0,
        [new FrameStar(30.3f, 20.6f, 5f), new FrameStar(5f, 50f, 8f)],
        [new GalaxyNuclei.Ellipse("G", 40, 45, 20, 8, 0.6, true)],
        [new NebulaEllipse(new GalaxyNuclei.Ellipse("N", 10, 10, 25, 15, 0.2, true), ObjectType.RefNeb)]);

    private static float[] Rendered(int x0, int y0)
    {
        var planes = new float[CataloguePlanes.Channels * Tile * Tile];
        CataloguePlanes.Render(Scene, x0, y0, Tile, planes);
        return Fp16(planes);
    }

    /// <summary>The values as the exporter stores them, fp16, which the runner feeds too.</summary>
    private static float[] Fp16(float[] values) => [.. values.Select(static v => (float)(Half)v)];

    /// <summary>A window on the frame is fed the renderer's planes of that window, as the exporter writes them.</summary>
    [Fact]
    public void AWindowOnTheFrameIsFedThePlanesTheExporterDraws()
    {
        var feed = StarRemoverRunner.CatalogueFeed.Build(Scene, Tile, 200, 150, StarRemoverRunner.Views(1));
        var fed = new float[CataloguePlanes.Channels * Tile * Tile];
        feed.Fill(10, 5, fed);
        fed.ShouldBe(Rendered(10, 5));
    }

    /// <summary>A window past the frame's left and top edges is fed the planes of the frame's mirror there, as its pixels are.</summary>
    [Fact]
    public void AWindowPastTheEdgeIsFedTheMirrorsPlanes()
    {
        var feed = StarRemoverRunner.CatalogueFeed.Build(Scene, Tile, 200, 150, StarRemoverRunner.Views(1));
        var fed = new float[CataloguePlanes.Channels * Tile * Tile];
        feed.Fill(-20, -8, fed);
        var columns = Enumerable.Range(-20, Tile).Select(static x => StarRemoverRunner.Mirror(x, 200)).ToArray();
        var rows = Enumerable.Range(-8, Tile).Select(static y => StarRemoverRunner.Mirror(y, 150)).ToArray();
        var mirrored = new float[fed.Length];
        CataloguePlanes.Render(Scene, columns, rows, mirrored);
        fed.ShouldBe(Fp16(mirrored), "fed through fp16, as the exporter stores the planes");
        fed.ShouldNotBe(Rendered(-20, -8), "past the edge the planes are the mirror's, not the off-frame sky's");
    }

    /// <summary>Each view's planes are turned as its tile is (<see cref="StarRemoverRunner.ViewMap"/>).</summary>
    [Fact]
    public void EachViewsPlanesAreTurnedAsItsTileIs()
    {
        var views = StarRemoverRunner.Views(8);
        var feed = StarRemoverRunner.CatalogueFeed.Build(Scene, Tile, 200, 150, views);
        var n = Tile * Tile;
        var fed = new float[views.Length * CataloguePlanes.Channels * n];
        feed.Fill(10, 5, fed);
        var plain = Rendered(10, 5);
        for (var k = 0; k < views.Length; k++)
        {
            var map = StarRemoverRunner.ViewMap(views[k], Tile);
            for (var c = 0; c < CataloguePlanes.Channels; c++)
            {
                for (var i = 0; i < n; i++)
                {
                    fed[(((k * CataloguePlanes.Channels) + c) * n) + i].ShouldBe(plain[(c * n) + map[i]]);
                }
            }
        }
    }

    /// <summary>
    /// A solved scene is fed as it is. An unsolved one, or none, is fed blank planes to a set whose catalogue models were all
    /// trained with blanks, and refused, with the reason, when one was trained with none.
    /// </summary>
    [Fact]
    public void AFrameWithNoSolutionIsFedBlankPlanesOnlyToAModelTrainedWithThem()
    {
        StarRemoverRunner.SceneFor(Scene, [("m.onnx", 0.0)], logger: null).ShouldBeSameAs(Scene);
        StarRemoverRunner.SceneFor(null, [("m.onnx", 0.2)], logger: null).ShouldBeSameAs(CatalogueScene.Unsolved);
        StarRemoverRunner.SceneFor(CatalogueScene.Unsolved, [("a.onnx", 0.2), ("b.onnx", 0.1)], logger: null).ShouldBeSameAs(CatalogueScene.Unsolved);
        Should.Throw<NotSupportedException>(() => StarRemoverRunner.SceneFor(null, [("a.onnx", 0.2), ("b.onnx", 0.0)], logger: null))
            .Message.ShouldContain("b.onnx reads the frame's catalogue and was trained with no blank planes");
    }

    /// <summary>A plant enters by the synthetic draws' rule from a stream seeded by its position, so a read repeats exactly; a
    /// frame with no zero point enters none.</summary>
    [Fact]
    public void APlantEntersByItsPositionsOwnStreamAndRepeats()
    {
        var zp = new CatalogueZeroPoint.Result(20.0, 40, 0.05);
        (double X, double Y, double Flux)[] plants = [(100, 200, Math.Pow(10, (20 - 8.0) / 2.5)), (300, 50, Math.Pow(10, (20 - 13.0) / 2.5))];
        var once = CatalogueEntries.ForPlants(zp, plants);
        CatalogueEntries.ForPlants(zp, plants).ShouldBe(once, "the same read twice");
        once.ShouldAllBe(static s => s.Magnitude <= CatalogueScene.MaxMagnitude, "the 13th magnitude plant is past the catalogue's depth");
        CatalogueEntries.ForPlants(null, plants).ShouldBeEmpty();
        var entered = Enumerable.Range(0, 300)
            .SelectMany(k => CatalogueEntries.ForPlants(zp, [(k * 7.0, k * 3.0, Math.Pow(10, (20 - 8.0) / 2.5))]))
            .ToList();
        (entered.Count / 300.0).ShouldBe(0.98 * 0.95, 0.04);
        entered.Average(static s => s.Magnitude).ShouldBe(8f, 0.03f);
    }

    [Fact]
    public void APlantsFileIsItsHeaderThenThreeNumbersARow()
    {
        using var folders = new TempFolders();
        var dir = folders.Create("plants-").FullName;
        var good = Path.Combine(dir, "good.tsv");
        File.WriteAllLines(good, ["x\ty\tflux", "10\t20\t1500.5", "30.5\t40\t2e3"]);
        RemoveStarsCatalogueRead.ReadPlants(good, out var refusal).ShouldNotBeNull().ShouldBe([(10.0, 20.0, 1500.5), (30.5, 40.0, 2000.0)]);
        refusal.ShouldBeNull();

        var noHeader = Path.Combine(dir, "no-header.tsv");
        File.WriteAllLines(noHeader, ["10\t20\t1500"]);
        RemoveStarsCatalogueRead.ReadPlants(noHeader, out refusal).ShouldBeNull();
        refusal.ShouldNotBeNull().ShouldContain("header");

        var bad = Path.Combine(dir, "bad.tsv");
        File.WriteAllLines(bad, ["x\ty\tflux", "10\t20"]);
        RemoveStarsCatalogueRead.ReadPlants(bad, out refusal).ShouldBeNull();
        refusal.ShouldNotBeNull().ShouldContain("line 2");

        var gap = Path.Combine(dir, "gap.tsv");
        File.WriteAllLines(gap, ["x\ty\tflux", "", "10\t20\t5", "", "oops"]);
        RemoveStarsCatalogueRead.ReadPlants(gap, out refusal).ShouldBeNull();
        refusal.ShouldNotBeNull().ShouldContain("line 5", Case.Sensitive);
    }

    /// <summary>The frame's FWHM, read off its catalogued stars where no field profile is at hand, is the drawn stars' own.</summary>
    [Fact]
    public void AFramesFwhmIsReadOffItsCataloguedStars()
    {
        const int size = 600;
        var profile = StarProfile.Round(StarProfileFamily.Moffat, 3.4, 2.7);
        var planes = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            planes[c] = new float[size, size];
        }
        var stars = new System.Collections.Generic.List<FrameStar>();
        for (var k = 0; k < 36; k++)
        {
            var (x, y) = (40.4 + (90 * (k % 6)), 40.7 + (90 * (k / 6)));
            stars.Add(new FrameStar((float)x, (float)y, 8f));
            for (var py = (int)y - 30; py < (int)y + 30; py++)
            {
                for (var px = (int)x - 30; px < (int)x + 30; px++)
                {
                    for (var c = 0; c < 3; c++)
                    {
                        planes[c][py, px] += (float)(0.3 * profile.At(px - x, py - y));
                    }
                }
            }
        }
        for (var c = 0; c < 3; c++)
        {
            planes[c][0, 0] = 1f;
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    planes[c][y, x] += 0.05f;
                }
            }
        }
        var image = new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        CatalogueZeroPoint.FieldFwhm(image, stars).ShouldNotBeNull().ShouldBe(3.4, 0.35);
        CatalogueZeroPoint.FieldFwhm(image, stars.Take(19).ToList()).ShouldBeNull("under twenty stars, no FWHM");
    }
}
