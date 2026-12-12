using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>A catalogued nebula's extent on a frame (<see cref="CatalogueScene.Nebulae"/>), with its catalogue type.</summary>
/// <param name="Ellipse">Its extent in frame pixels, carried through the WCS as a galaxy's is (<see cref="GalaxyNuclei.EllipseFor"/>).</param>
/// <param name="Type">Its catalogue type, which sets its value in the nebula channel (<see cref="CataloguePlanes.NebulaValue"/>).</param>
public sealed record NebulaEllipse(GalaxyNuclei.Ellipse Ellipse, ObjectType Type);

/// <summary>
/// R16 (#2713, docs/plans/star-remover-training.md, "R16: the catalogue as input planes"): what the catalogue says is where
/// on one frame, the scene the star remover's catalogue planes are drawn from (<see cref="CataloguePlanes.Render(CatalogueScene, int, int, int, Span{float})"/>).
/// Every position and size is in the frame's 0-based pixels with a pixel's centre at its index, as
/// <see cref="WCS.SkyToPixel"/> gives them.
/// </summary>
/// <remarks>
/// <para><b>One scene for training and for the app.</b> A real frame's scene is read from the sky by
/// <see cref="FromSolutionAsync"/> alone, by the exporter for a real pair and by the runner for the frame it is given, so the
/// two see the same catalogue for the same frame. A synthetic cell's scene is made from it by
/// <see cref="CatalogueEntries"/>.</para>
/// <para><b>The catalogue is fixed:</b> the embedded Tycho-2 to <see cref="MaxMagnitude"/>, never an installed ASTAP database,
/// whose depth differs from one computer to the next and would give a model another sky than it was trained on.</para>
/// </remarks>
/// <param name="Solved">Whether the scene comes from a plate solution. An unsolved scene renders as all zeros, the
/// <c>solved</c> channel with it.</param>
/// <param name="PixelScaleArcsec">The frame's pixel scale, which carries the planes' arcsecond sizes into pixels.</param>
/// <param name="Stars">The catalogued stars to <see cref="MaxMagnitude"/>, on the frame and within <see cref="StarWalkPx"/> of it.</param>
/// <param name="Galaxies">The catalogued galaxies whose extent reaches the frame (<see cref="GalaxyNuclei.EllipsesInFrame"/>).</param>
/// <param name="Nebulae">The catalogued nebulae with a shape whose extent reaches the frame.</param>
public sealed record CatalogueScene(
    bool Solved, double PixelScaleArcsec, ImmutableArray<FrameStar> Stars, ImmutableArray<GalaxyNuclei.Ellipse> Galaxies,
    ImmutableArray<NebulaEllipse> Nebulae)
{
    /// <summary>The faintest star the scene holds, in Tycho-2's V: about the embedded catalogue's own depth.</summary>
    public const double MaxMagnitude = 11.0;

    /// <summary>How far off the frame a catalogued star is still listed, in pixels: the largest reach a star's cone has
    /// (<see cref="CataloguePlanes.MaxStarReachPx"/>), so a bright star just off the frame still reaches into it.</summary>
    public const double StarWalkPx = CataloguePlanes.MaxStarReachPx;

    /// <summary>The catalogue's name in a contract (<c>catalogueSource</c>) and a step's key.</summary>
    public const string Source = "embedded";

    /// <summary>The nebula types a scene lists, with a shape: dark clouds are left out.</summary>
    public static readonly IReadOnlySet<ObjectType> NebulaTypes = new HashSet<ObjectType>
    {
        ObjectType.RefNeb, ObjectType.GalNeb, ObjectType.HIIReg, ObjectType.EmObj, ObjectType.SNRemnant, ObjectType.PlanetaryNeb,
    };

    /// <summary>The scene of a frame with no plate solution: it renders as all zeros.</summary>
    public static CatalogueScene Unsolved { get; } = new(false, double.NaN, [], [], []);

    /// <summary>
    /// The scene of a <paramref name="width"/> by <paramref name="height"/> frame solved as <paramref name="wcs"/>, from the
    /// embedded catalogue <paramref name="db"/>: <see cref="Unsolved"/> where <paramref name="wcs"/> is no plate solution
    /// (<see cref="CatalogFrameStars.IsSolved"/>) or cannot place the frame. The only way a scene is read from the sky.
    /// </summary>
    public static async ValueTask<CatalogueScene> FromSolutionAsync(WCS? wcs, int width, int height, ICelestialObjectDB db,
        CancellationToken cancellationToken = default)
    {
        if (wcs is not { } solution || !CatalogFrameStars.IsSolved(solution) || !(solution.PixelScaleArcsec > 0)
            || solution.PixelToSky((width - 1) / 2.0, (height - 1) / 2.0) is not { } centre)
        {
            return Unsolved;
        }
        await db.InitDBAsync(waitForTycho2BulkLoad: true, cancellationToken).ConfigureAwait(false);

        // The frame's circumscribed circle on the sky, widened by the star walk's reach.
        var radiusDeg = 0.0;
        foreach (var (x, y) in new[] { (-0.5, -0.5), (width - 0.5, -0.5), (-0.5, height - 0.5), (width - 0.5, height - 0.5) })
        {
            if (solution.PixelToSky(x, y) is not { } corner)
            {
                return Unsolved;
            }
            radiusDeg = Math.Max(radiusDeg, CoordinateUtils.AngularSeparationDeg(centre.RA, centre.Dec, corner.RA, corner.Dec));
        }
        radiusDeg += StarWalkPx * solution.PixelScaleArcsec / 3600.0;

        var stars = ImmutableArray.CreateBuilder<FrameStar>();
        foreach (var star in CatalogStarCounter.EnumerateFieldStars(db, centre.RA, centre.Dec, radiusDeg * 1.01))
        {
            var v = (double)star.V_Mag;
            if (!(v <= MaxMagnitude)
                || solution.SkyToPixel(star.RA, (double)star.Dec) is not { } at
                || at.X < -StarWalkPx || at.Y < -StarWalkPx || at.X >= width + StarWalkPx || at.Y >= height + StarWalkPx)
            {
                continue;
            }
            stars.Add(new FrameStar((float)at.X, (float)at.Y, (float)v));
        }

        var galaxies = GalaxyNuclei.EllipsesInFrame(db, solution, width, height).ToImmutableArray();

        var nebulae = ImmutableArray.CreateBuilder<NebulaEllipse>();
        foreach (var (index, type, ra, dec, x, y) in GalaxyNuclei.CataloguedInFrame(db, solution, width, height, GalaxyNuclei.MaxSemiMajorPx, NebulaTypes))
        {
            // A nebula enters only with a catalogued shape: a position alone (Sharpless, RCW) says nothing of its extent.
            if (!db.TryGetShape(index, out var shape))
            {
                continue;
            }
            var ellipse = GalaxyNuclei.EllipseFor(index.ToCanonical(), shape, ra, dec, x, y, solution);
            if (ellipse.Shaped && GalaxyNuclei.Reaches(ellipse, width, height))
            {
                nebulae.Add(new NebulaEllipse(ellipse, type));
            }
        }
        return new CatalogueScene(true, solution.PixelScaleArcsec, stars.ToImmutable(), galaxies, nebulae.ToImmutable());
    }

    /// <summary>This scene with <paramref name="extra"/> stars added (<c>image remove-stars --catalogue-extra</c>: the planted
    /// stars a scoring read puts on a real master, each at the magnitude a catalogue would carry it at). An unsolved scene stays
    /// unsolved: an extra star cannot make a plate solution.</summary>
    public CatalogueScene WithExtraStars(IEnumerable<FrameStar> extra)
        => Solved ? this with { Stars = [.. Stars, .. extra.Where(static s => s.Magnitude <= MaxMagnitude)] } : this;
}
