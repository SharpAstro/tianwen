using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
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

    /// <summary>
    /// The catalogued globular clusters whose extent reaches the frame, each with its extent as a galaxy's (<see cref="GalaxyNuclei.EllipsesInFrame"/>).
    /// What glows in one is the light of its own stars and no nebula, which <see cref="ClassicalStarRemover"/> has to know (#2933). The planes do not draw them.
    /// </summary>
    public ImmutableArray<GalaxyNuclei.Ellipse> Globulars { get; init; } = [];

    // How long half a galaxy is, arc seconds, that lies so near that its stars show one by one: the Magellanic Clouds are 2.5 and 5.4 degrees, Andromeda 1.5.
    private const double NearGalaxyArcsec = 7200.0;

    /// <summary>
    /// The galaxies on the frame that are not the Magellanic Clouds, whose stars show one by one: what the star list has no star for on one of these is a part of the
    /// galaxy, a cloud of gas or a star cluster (<see cref="CatalogueWitness"/>, #@ISSUE@).
    /// </summary>
    public IReadOnlyList<GalaxyNuclei.Ellipse> FarGalaxies => [.. Galaxies.Where(g => g.Shaped && g.SemiMajorPx * PixelScaleArcsec < NearGalaxyArcsec)];

    private static readonly IReadOnlySet<ObjectType> GlobularTypes = new HashSet<ObjectType> { ObjectType.GlobCluster };

    /// <summary>The scene of a frame with no plate solution: it renders as all zeros.</summary>
    public static CatalogueScene Unsolved { get; } = new(false, double.NaN, [], [], []);

    /// <summary>
    /// What a step that hands a remover its scene names in its key beside the remover (<c>catalogue planes v1 from embedded</c>):
    /// the planes' rule and the catalogue they are drawn from. <c>image remove-stars</c>, the enhance and <c>image combine</c> word
    /// it alike, each only where its remover reads the planes (<see cref="Enhancement.IStarRemover.TakesCatalogue"/>).
    /// </summary>
    public static string StepKeyWords { get; } = string.Create(CultureInfo.InvariantCulture, $"catalogue planes v{CataloguePlanes.Version} from {Source}");

    /// <summary>
    /// The scene a star remover that reads catalogue planes is given for a <paramref name="width"/> by <paramref name="height"/>
    /// frame: the frame's own, from its plate solution (<see cref="FromSolutionAsync"/>), or <see cref="Unsolved"/> (blank planes,
    /// which such a model was trained to take) where the embedded catalogue is not at hand or the frame carries no solution. The
    /// one routine behind every caller that runs such a remover: <c>image remove-stars</c>, the enhance program's star split and
    /// <c>image combine</c> (#2722). Each case is said in one line.
    /// </summary>
    /// <param name="wcs">The frame's plate solution on the frame's own grid, or null.</param>
    /// <param name="width">The frame's width.</param>
    /// <param name="height">The frame's height.</param>
    /// <param name="db">The embedded catalogue, or null where the caller was built without it.</param>
    /// <param name="say">Takes the one line that says what the planes were drawn from, or why they are blank.</param>
    /// <param name="cancellationToken">Ends the read.</param>
    public static async ValueTask<CatalogueScene> ForRemoverAsync(WCS? wcs, int width, int height, ICelestialObjectDB? db, Action<string>? say,
        CancellationToken cancellationToken = default)
    {
        if (db is null)
        {
            say?.Invoke("the embedded catalogue is not at hand here, so the star remover runs without its catalogue planes");
            return Unsolved;
        }

        var scene = await FromSolutionAsync(wcs, width, height, db, cancellationToken).ConfigureAwait(false);
        say?.Invoke(scene.Solved
            ? $"catalogue planes from its plate solution: {scene.Stars.Length} stars to V {MaxMagnitude}, {scene.Galaxies.Length} galaxies, {scene.Nebulae.Length} nebulae"
            : "the master carries no plate solution, so the star remover runs without its catalogue planes; tianwen solve writes one");
        return scene;
    }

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
            // A nebula enters only with a catalogued shape: a position alone (Sharpless, RCW) says nothing of its extent. One with a single diameter,
            // as the Helix and nearly every planetary nebula, stays out: the shipped remover was trained without them in its planes (#2937).
            if (!db.TryGetShape(index, out var shape) || shape.IsOneDiameter)
            {
                continue;
            }
            var ellipse = GalaxyNuclei.EllipseFor(index.ToCanonical(), shape, ra, dec, x, y, solution);
            if (ellipse.Shaped && GalaxyNuclei.Reaches(ellipse, width, height))
            {
                nebulae.Add(new NebulaEllipse(ellipse, type));
            }
        }
        return new CatalogueScene(true, solution.PixelScaleArcsec, stars.ToImmutable(), galaxies, nebulae.ToImmutable())
        {
            Globulars = [.. GalaxyNuclei.EllipsesInFrame(db, solution, width, height, GlobularTypes)],
        };
    }

    /// <summary>This scene with <paramref name="extra"/> stars added (<c>image remove-stars --catalogue-extra</c>: the planted
    /// stars a scoring read puts on a real master, each at the magnitude a catalogue would carry it at). An unsolved scene stays
    /// unsolved: an extra star cannot make a plate solution.</summary>
    public CatalogueScene WithExtraStars(IEnumerable<FrameStar> extra)
        => Solved ? this with { Stars = [.. Stars, .. extra.Where(static s => s.Magnitude <= MaxMagnitude)] } : this;

    /// <summary>This scene for a photo whose <paramref name="giants"/> were taken out by measurement
    /// (<see cref="GiantStarRemoval"/>): without the stars listed where a giant's middle was filled, so the planes do not point a
    /// remover at a star that is no longer there.</summary>
    public CatalogueScene WithoutGiants(ImmutableArray<RemovedGiant> giants)
        => giants.IsEmpty ? this : this with { Stars = Stars.RemoveAll(star => giants.Any(giant => giant.Filled(star.X, star.Y))) };
}
