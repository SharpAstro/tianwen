using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// R16 (#2713): the catalogue planes' scene, read from the embedded catalogue through a frame's WCS
/// (<see cref="CatalogueScene.FromSolutionAsync"/>), and their one renderer (<see cref="CataloguePlanes"/>).
/// </summary>
public sealed class CataloguePlanesTests
{
    private const int Size = 400;

    internal static WCS FrameAt(double raHours, double decDeg, double arcsecPerPx, int size = Size)
    {
        var scale = arcsecPerPx / 3600.0;
        return new WCS(raHours, decDeg)
        {
            CRPix1 = (size - 1) / 2.0, CRPix2 = (size - 1) / 2.0, CD1_1 = -scale, CD1_2 = 0, CD2_1 = 0, CD2_2 = scale,
        };
    }

    private static CatalogueScene Scene(double pixelScale, FrameStar[]? stars = null, GalaxyNuclei.Ellipse[]? galaxies = null, NebulaEllipse[]? nebulae = null)
        => new(true, pixelScale, [.. stars ?? []], [.. galaxies ?? []], [.. nebulae ?? []]);

    private static float[] Render(CatalogueScene scene, int x0, int y0, int tile)
    {
        var planes = new float[CataloguePlanes.Channels * tile * tile];
        CataloguePlanes.Render(scene, x0, y0, tile, planes);
        return planes;
    }

    private static float At(float[] planes, int channel, int tile, int x, int y) => planes[(channel * tile * tile) + (y * tile) + x];

    /// <summary>
    /// lambda Cen (the clipped-star guard's star the R14 masks took the lessons of), Alcyone (the Pleiads) and Antares are the
    /// bright end of the embedded Tycho-2 that the planes must carry: each frame's scene holds its star at the frame's centre
    /// with its V.
    /// </summary>
    [Theory]
    [InlineData("lambda Cen", 11.5964, -63.0198, 3.1)]
    [InlineData("Alcyone", 3.7914, 24.1051, 2.9)]
    [InlineData("Antares", 16.4901, -26.4320, 1.1)]
    public async Task ABrightStarIsInTheEmbeddedSceneWithItsMagnitude(string name, double raHours, double decDeg, double v)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var scene = await CatalogueScene.FromSolutionAsync(FrameAt(raHours, decDeg, 2.0), Size, Size, db, TestContext.Current.CancellationToken);

        scene.Solved.ShouldBeTrue();
        scene.PixelScaleArcsec.ShouldBe(2.0, 1e-9);
        var centre = (Size - 1) / 2.0;
        var star = scene.Stars.OrderBy(s => Math.Pow(s.X - centre, 2) + Math.Pow(s.Y - centre, 2)).First();
        Math.Sqrt(Math.Pow(star.X - centre, 2) + Math.Pow(star.Y - centre, 2)).ShouldBeLessThan(20.0, $"{name} stands at the frame's centre");
        star.Magnitude.ShouldBe((float)v, 0.5f, $"{name}'s V");
        scene.Stars.ShouldAllBe(s => s.Magnitude <= CatalogueScene.MaxMagnitude);
    }

    /// <summary>The scene of a frame with no plate solution, or a pointing-only or made-up matrix, is the blank one.</summary>
    [Fact]
    public async Task AFrameWithNoPlateSolutionHasTheUnsolvedScene()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        (await CatalogueScene.FromSolutionAsync(null, Size, Size, db, ct)).ShouldBeSameAs(CatalogueScene.Unsolved);
        (await CatalogueScene.FromSolutionAsync(new WCS(11.5964, -63.0198), Size, Size, db, ct)).ShouldBeSameAs(CatalogueScene.Unsolved);
        (await CatalogueScene.FromSolutionAsync(FrameAt(11.5964, -63.0198, 2.0) with { IsApproximate = true }, Size, Size, db, ct))
            .ShouldBeSameAs(CatalogueScene.Unsolved);
    }

    /// <summary>The scene's galaxies are the frame's extents as the exporter's masks list them (<see cref="GalaxyNuclei.EllipsesInFrame"/>).</summary>
    [Fact]
    public async Task TheScenesGalaxiesAreTheFramesEllipses()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        // NGC 1365 and its neighbours in Fornax.
        var wcs = FrameAt(3.5631, -36.1404, 2.0, 800);
        var scene = await CatalogueScene.FromSolutionAsync(wcs, 800, 800, db, ct);

        scene.Galaxies.ShouldBe(GalaxyNuclei.EllipsesInFrame(db, wcs, 800, 800).ToImmutableArray());
        scene.Galaxies.ShouldContain(e => e.Name == "NGC 1365");
    }

    /// <summary>
    /// The nebulae are the shaped ones of the nebula types: M42's (OpenNGC) and a reflection nebula of Cederblad's shape file;
    /// the dark clouds the walk also finds near the Horsehead are left out.
    /// </summary>
    [Fact]
    public async Task TheNebulaWalkFindsShapedNebulaeAndLeavesOutTheDarkClouds()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);

        var orion = await CatalogueScene.FromSolutionAsync(FrameAt(5.5881, -5.3911, 6.0, 800), 800, 800, db, ct);
        orion.Nebulae.ShouldContain(n => n.Ellipse.Name == "NGC 1976", $"M42 is listed; found {string.Join(", ", orion.Nebulae.Select(n => n.Ellipse.Name))}");
        orion.Nebulae.ShouldAllBe(n => CatalogueScene.NebulaTypes.Contains(n.Type) && n.Ellipse.Shaped);

        var ced = await CatalogueScene.FromSolutionAsync(FrameAt(22.2236, 70.2600, 4.0, 600), 600, 600, db, ct);
        ced.Nebulae.ShouldContain(n => n.Type == ObjectType.RefNeb && n.Ellipse.Name.StartsWith("Ced", StringComparison.Ordinal),
            $"Ced 201 is listed; found {string.Join(", ", ced.Nebulae.Select(n => $"{n.Ellipse.Name} {n.Type}"))}");

        // The Horsehead's field: the walk finds dark clouds there, and the scene holds none of them.
        var horsehead = FrameAt(5.6831, -2.4583, 6.0, 800);
        GalaxyNuclei.CataloguedInFrame(db, horsehead, 800, 800, GalaxyNuclei.MaxSemiMajorPx, new System.Collections.Generic.HashSet<ObjectType> { ObjectType.DarkNeb })
            .ShouldNotBeEmpty("the catalogue holds dark clouds there");
        var scene = await CatalogueScene.FromSolutionAsync(horsehead, 800, 800, db, ct);
        scene.Nebulae.ShouldAllBe(n => n.Type != ObjectType.DarkNeb);

        // The Helix has one listed diameter: a size, and still no place in the planes, which the shipped remover was trained without.
        db.TryGetShape(CatalogIndex.NGC7293, out _).ShouldBeTrue();
        (await CatalogueScene.FromSolutionAsync(FrameAt(22.4941, -20.8372, 4.0, 600), 600, 600, db, ct)).Nebulae.ShouldNotContain(static n => n.Ellipse.Name == "NGC 7293");
    }

    /// <summary>Omega Centauri is a globular cluster with its extent, and none of the nebulae that the planes draw.</summary>
    [Fact]
    public async Task AGlobularClusterIsListedByItself()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await CatalogueScene.FromSolutionAsync(FrameAt(13.4465, -47.4795, 4.0, 800), 800, 800, await SharedCatalogDB.InitAsync(ct), ct);

        var cluster = scene.Globulars.ShouldHaveSingleItem();
        (cluster.Name, cluster.Shaped).ShouldBe(("NGC 5139", true));
        cluster.SemiMajorPx.ShouldBe(27.0 * 60 / 4 / 2, 3.0, "27 arcminutes wide, at 4 arcseconds a pixel");
        scene.Nebulae.ShouldNotContain(static n => n.Type == ObjectType.GlobCluster);
    }

    [Fact]
    public void AStarsConeIsItsHeightAtTheCentreAndZeroAtItsReach()
    {
        const int tile = 128;
        var scene = Scene(2.0, [new FrameStar(64, 64, 3.1f)]);
        var planes = Render(scene, 0, 0, tile);
        var reach = CataloguePlanes.StarReachPx(3.1, 2.0);
        reach.ShouldBe(6.0 * Math.Pow(10.0, 0.2 * 6.9), 1e-9, "12 arcsec at magnitude 10 is 6 px at 2\"/px, 10^0.2 more a magnitude");

        At(planes, CataloguePlanes.StarsChannel, tile, 64, 64).ShouldBe((float)CataloguePlanes.StarHeight(3.1), 1e-6f);
        CataloguePlanes.StarHeight(3.1).ShouldBe((13.0 - 3.1) / 17.0, 1e-12);
        At(planes, CataloguePlanes.StarsChannel, tile, 64 + 10, 64).ShouldBe((float)(CataloguePlanes.StarHeight(3.1) * (1 - (10 / reach))), 1e-6f);
        // At its reach the cone is 0: a magnitude 11 star (12 / 2 * 10^-0.2 = 3.8 px) is zero 4 px out.
        var faint = Render(Scene(2.0, [new FrameStar(64, 64, 11f)]), 0, 0, tile);
        At(faint, CataloguePlanes.StarsChannel, tile, 64, 64).ShouldBe((float)CataloguePlanes.StarHeight(11), 1e-6f);
        At(faint, CataloguePlanes.StarsChannel, tile, 68, 64).ShouldBe(0f);
        At(planes, CataloguePlanes.SolvedChannel, tile, 0, 0).ShouldBe(1f);
        At(planes, CataloguePlanes.GalaxiesChannel, tile, 64, 64).ShouldBe(0f);
    }

    [Fact]
    public void AStarsReachScalesAsOneOverThePixelScale()
    {
        CataloguePlanes.StarReachPx(8.0, 1.0).ShouldBe(2.0 * CataloguePlanes.StarReachPx(8.0, 2.0), 1e-9);
        CataloguePlanes.StarReachPx(-4.0, 0.5).ShouldBe(CataloguePlanes.MaxStarReachPx);
        CataloguePlanes.StarReachPx(11.0, 20.0).ShouldBe(CataloguePlanes.MinStarReachPx);
    }

    /// <summary>A magnitude 3 star 100 px off the tile at 2"/px (its reach 144 px) still reaches into it.</summary>
    [Fact]
    public void AStarOffTheTileReachesIntoIt()
    {
        const int tile = 64;
        var planes = Render(Scene(2.0, [new FrameStar(-100, 32, 3f)]), 0, 0, tile);
        var reach = CataloguePlanes.StarReachPx(3, 2.0);
        reach.ShouldBeGreaterThan(140.0);
        At(planes, CataloguePlanes.StarsChannel, tile, 0, 32).ShouldBe((float)(CataloguePlanes.StarHeight(3) * (1 - (100 / reach))), 1e-6f);
        At(planes, CataloguePlanes.StarsChannel, tile, 0, 32).ShouldBeGreaterThan(At(planes, CataloguePlanes.StarsChannel, tile, 40, 32));
    }

    [Fact]
    public void AGalaxyIsATaperOverItsExtentWithItsNucleusMarked()
    {
        const int tile = 128;
        // A 40 by 20 px galaxy at 45 degrees, at 1"/px (the nucleus sigma 3 px).
        var galaxy = new GalaxyNuclei.Ellipse("G", 64, 64, 40, 20, Math.PI / 4, true);
        var planes = Render(Scene(1.0, galaxies: [galaxy]), 0, 0, tile);
        At(planes, CataloguePlanes.GalaxiesChannel, tile, 64, 64).ShouldBe(1f, "the nucleus is marked at 1");
        // 20 px along the major axis: half way to the isophote, the taper reads 0.2 and the mark is gone.
        var (sin, cos) = Math.SinCos(Math.PI / 4);
        var x = (int)Math.Round(64 + (20 * cos));
        var y = (int)Math.Round(64 + (20 * sin));
        var u = Math.Sqrt(Math.Pow((((x - 64) * cos) + ((y - 64) * sin)) / 40, 2) + Math.Pow((((64 - x) * sin) + ((y - 64) * cos)) / 20, 2));
        At(planes, CataloguePlanes.GalaxiesChannel, tile, x, y).ShouldBe((float)(CataloguePlanes.GalaxyTaper * (1 - u)), 1e-6f);
        // Past the minor axis's isophote across the major axis it is 0.
        At(planes, CataloguePlanes.GalaxiesChannel, tile, (int)Math.Round(64 - (22 * sin)), (int)Math.Round(64 + (22 * cos))).ShouldBe(0f);
    }

    [Fact]
    public void ANebulaIsFullInsideFourFifthsAndFallsByASmoothstepToItsEdge()
    {
        const int tile = 128;
        var reflection = new NebulaEllipse(new GalaxyNuclei.Ellipse("R", 64, 64, 50, 50, 0, true), ObjectType.RefNeb);
        var emission = new NebulaEllipse(new GalaxyNuclei.Ellipse("E", 64, 64, 50, 50, 0, true), ObjectType.HIIReg);
        var planes = Render(Scene(2.0, nebulae: [reflection]), 0, 0, tile);
        At(planes, CataloguePlanes.NebulaeChannel, tile, 64 + 39, 64).ShouldBe(1f, "inside 0.8 of its extent");
        At(planes, CataloguePlanes.NebulaeChannel, tile, 64 + 45, 64).ShouldBe(0.5f, 1e-6f, "half way down the smoothstep at 0.9");
        At(planes, CataloguePlanes.NebulaeChannel, tile, 64 + 50, 64).ShouldBe(0f);
        At(Render(Scene(2.0, nebulae: [emission]), 0, 0, tile), CataloguePlanes.NebulaeChannel, tile, 64, 64).ShouldBe(0.5f);
    }

    /// <summary>A tile whose columns are the frame's mirrored renders the mirror of its planes: the runner's windows past the
    /// frame's edge show the mirror of the frame, and their planes must show the same.</summary>
    [Fact]
    public void AMirroredWindowRendersTheMirroredPlanes()
    {
        const int tile = 96;
        var scene = Scene(2.0, [new FrameStar(20.3f, 40.6f, 6f)], [new GalaxyNuclei.Ellipse("G", 70, 30, 30, 12, 0.4, true)],
            [new NebulaEllipse(new GalaxyNuclei.Ellipse("N", 50, 70, 25, 18, 1.1, true), ObjectType.GalNeb)]);
        var plain = Render(scene, 0, 0, tile);
        var columns = Enumerable.Range(0, tile).Select(j => tile - 1 - j).ToArray();
        var rows = Enumerable.Range(0, tile).ToArray();
        var mirrored = new float[plain.Length];
        CataloguePlanes.Render(scene, columns, rows, mirrored);
        for (var c = 0; c < CataloguePlanes.Channels; c++)
        {
            for (var y = 0; y < tile; y++)
            {
                for (var x = 0; x < tile; x++)
                {
                    At(mirrored, c, tile, x, y).ShouldBe(At(plain, c, tile, tile - 1 - x, y));
                }
            }
        }
    }

    [Fact]
    public void TheUnsolvedSceneRendersZerosOnEveryChannel()
    {
        Render(CatalogueScene.Unsolved, 0, 0, 32).ShouldAllBe(v => v == 0f);
        Render(Scene(2.0), 0, 0, 32).Take(32 * 32).ShouldAllBe(v => v == 1f, "a solved scene with nothing in it still says it is solved");
    }

    /// <summary>An extra star (a planted one in a scoring read) enters a solved scene, never an unsolved one, and only within
    /// the catalogue's depth.</summary>
    [Fact]
    public void ExtraStarsEnterASolvedSceneWithinTheCataloguesDepth()
    {
        var scene = Scene(2.0).WithExtraStars([new FrameStar(1, 2, 9f), new FrameStar(3, 4, 12f)]);
        scene.Stars.ShouldBe([new FrameStar(1, 2, 9f)]);
        CatalogueScene.Unsolved.WithExtraStars([new FrameStar(1, 2, 9f)]).ShouldBeSameAs(CatalogueScene.Unsolved);
    }
}
