using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// R16 (#2713, docs/plans/star-remover-training.md, "R16: the catalogue as input planes"): a training draw's scene, as a real
/// catalogue would list what the draw holds, so a model never learns to trust the planes more than a catalogue deserves.
/// </summary>
/// <remarks>
/// <para><b>A real pair</b> (<see cref="ForRealPair"/>) is its master's own scene (<see cref="CatalogueScene.FromSolutionAsync"/>),
/// each entry dropped with <see cref="DropShare"/> and moved by <see cref="PositionJitterPx"/> on each axis.</para>
/// <para><b>A synthetic draw</b> (<see cref="ForSyntheticDraw"/>) holds the master's galaxies and nebulae (its background keeps
/// the master's large-scale light at the cell's place) and the draw's own stars, each entered as a catalogue would carry it:
/// its V from the master's zero point (<see cref="CatalogueZeroPoint"/>) and its aperture flux, jittered by
/// <see cref="MagnitudeJitter"/>, kept with <see cref="CompletenessAt"/> and never past <see cref="CatalogueScene.MaxMagnitude"/>.
/// A synthetic galaxy enters with <see cref="SyntheticGalaxyShare"/> and a reflection nebula drawn round a giant with
/// <see cref="ReflectionShare"/>, each jittered. A burnt core and a kept core never enter: an emission core or a knot no
/// catalogue lists as a star is exactly the compact bright source the star channel must stay silent on. A master with no
/// zero point gives its synthetic draws the blank scene, never a solved one with no stars, which would teach "nothing
/// catalogued here".</para>
/// <para>Every number comes from the draw's own stream (<c>rng</c>), so each draw of a cell has its own realisation.</para>
/// </remarks>
public static class CatalogueEntries
{
    /// <summary>The share of a draw's catalogue entries dropped.</summary>
    public const double DropShare = 0.05;

    /// <summary>A real pair's entries and a drawn star's position move by this sigma on each axis, in pixels.</summary>
    public const double PositionJitterPx = 0.3;

    /// <summary>A drawn star's magnitude moves by this sigma: the zero point's own scatter.</summary>
    public const double MagnitudeJitter = 0.15;

    /// <summary>The completeness to V 10, falling linearly to <see cref="CompletenessAtLimit"/> at V 11.</summary>
    public const double Completeness = 0.98, CompletenessAtLimit = 0.5, FullCompletenessTo = 10.0;

    /// <summary>The share of synthetic galaxies and of reflection nebulae a catalogue lists.</summary>
    public const double SyntheticGalaxyShare = 0.9, ReflectionShare = 0.8;

    /// <summary>A synthetic galaxy's and a reflection nebula's centre jitter (pixels, per axis), its axes' factor's half range
    /// about 1, and its angle's half range in degrees.</summary>
    public const double ShapeCentreJitterPx = 1.0, ShapeAxisJitter = 0.15, ShapeAngleJitterDeg = 10.0;

    /// <summary>A reflection nebula's listed extent: where its light falls to a tenth of the centre's
    /// (<see cref="ReflectionNebulae.Illumination"/>, 1 / (1 + r^2 / s^2)), three of its scales out.</summary>
    public const double ReflectionExtentScales = 3.0;

    /// <summary>The chance a catalogue lists a star of magnitude <paramref name="v"/>: <see cref="Completeness"/> to
    /// <see cref="FullCompletenessTo"/>, falling linearly to <see cref="CompletenessAtLimit"/> at
    /// <see cref="CatalogueScene.MaxMagnitude"/>, and 0 past it.</summary>
    public static double CompletenessAt(double v)
        => v <= FullCompletenessTo ? Completeness
            : v <= CatalogueScene.MaxMagnitude ? Completeness + ((CompletenessAtLimit - Completeness) * (v - FullCompletenessTo) / (CatalogueScene.MaxMagnitude - FullCompletenessTo))
            : 0.0;

    /// <summary>A real pair's scene: its master's, each entry dropped with <see cref="DropShare"/> and moved by
    /// <see cref="PositionJitterPx"/>.</summary>
    public static CatalogueScene ForRealPair(CatalogueScene master, Random rng)
    {
        if (!master.Solved)
        {
            return CatalogueScene.Unsolved;
        }
        var stars = ImmutableArray.CreateBuilder<FrameStar>();
        foreach (var star in master.Stars)
        {
            if (rng.NextDouble() < DropShare)
            {
                continue;
            }
            stars.Add(star with { X = (float)(star.X + (PositionJitterPx * Gaussian(rng))), Y = (float)(star.Y + (PositionJitterPx * Gaussian(rng))) });
        }
        var (galaxies, nebulae) = MasterShapes(master, rng);
        return master with { Stars = stars.ToImmutable(), Galaxies = galaxies, Nebulae = nebulae };
    }

    /// <summary>
    /// A synthetic draw's scene: the master's galaxies and nebulae (dropped and jittered as a real pair's), the draw's
    /// <paramref name="stars"/> (in the draw's coordinates, its (0, 0) at frame pixel (<paramref name="originX"/>,
    /// <paramref name="originY"/>); lobes are left out, since their star is listed) entered by magnitude, and its synthetic
    /// galaxy and reflection nebula (in the tile's coordinates, its (0, 0) at (<paramref name="tileX"/>,
    /// <paramref name="tileY"/>)) each with its share. The blank scene where the master is unsolved or has no
    /// <paramref name="zeroPoint"/>. With <paramref name="giantRelation"/> (#2739) a giant (a star with a
    /// <see cref="InjectedStar.TopPx"/>) is listed at the relation's V for its top; <paramref name="listedV"/>, where given,
    /// receives each listed star's V by its index in <paramref name="stars"/>.
    /// </summary>
    public static CatalogueScene ForSyntheticDraw(CatalogueScene master, CatalogueZeroPoint.Result? zeroPoint, double apertureRadiusPx,
        IReadOnlyList<InjectedStar> stars, double originX, double originY, SyntheticGalaxy? galaxy, ReflectionNebula? reflection,
        double tileX, double tileY, Random rng, ClippedTopMagnitude.Relation? giantRelation = null, Dictionary<int, double>? listedV = null,
        InjectedStar? beside = null, Random? besideRng = null, Action<double>? besideV = null)
    {
        if (!master.Solved || zeroPoint is not { } zp)
        {
            return CatalogueScene.Unsolved;
        }
        var listed = ImmutableArray.CreateBuilder<FrameStar>();
        for (var index = 0; index < stars.Count; index++)
        {
            var star = stars[index];
            if (star.Lobe)
            {
                continue;
            }
            // #2739: a giant (it carries its designed top) is listed at the V a real star of that clipped top has on the session, never at
            // its unclipped light's. It takes the same five numbers as every entry, so the stars after it are listed as before.
            var entered = giantRelation is not null && star.TopPx is { } top
                ? EnteredAtV(originX + star.X, originY + star.Y, giantRelation.VAt(top), rng)
                : Entered(originX + star.X, originY + star.Y, CatalogueZeroPoint.ApertureFlux(star, apertureRadiusPx), zp.ZeroPoint, rng);
            if (entered is { } entry)
            {
                listed.Add(entry);
                listedV?[index] = entry.Magnitude;
            }
        }
        var (galaxies, nebulae) = MasterShapes(master, rng);
        if (galaxy is not null)
        {
            var entered = Shaped(new GalaxyNuclei.Ellipse("synthetic galaxy", tileX + galaxy.X, tileY + galaxy.Y, galaxy.DiameterPx / 2.0,
                galaxy.DiameterPx / 2.0 * galaxy.AxisRatio, galaxy.AngleRad, true), SyntheticGalaxyShare, rng);
            if (entered is not null)
            {
                galaxies = galaxies.Add(entered);
            }
        }
        if (reflection is not null)
        {
            var radius = ReflectionExtentScales * reflection.ScalePx;
            var entered = Shaped(new GalaxyNuclei.Ellipse("reflection nebula", tileX + (reflection.LightX ?? reflection.X), tileY + (reflection.LightY ?? reflection.Y),
                radius, radius, 0.0, true), ReflectionShare, rng);
            if (entered is not null)
            {
                nebulae = nebulae.Add(new NebulaEllipse(entered, ObjectType.RefNeb));
            }
        }
        // #2739: the star beside a burnt core is always listed, at the relation's V for its top, jittered, from a stream of its own
        // (a fixed count of numbers), so every other entry is as it was. It is not in `stars`. No relation, no entry.
        if (beside is { TopPx: { } besideTop } && giantRelation is not null && besideRng is not null)
        {
            var jitter = MagnitudeJitter * Gaussian(besideRng);
            var dx = PositionJitterPx * Gaussian(besideRng);
            var dy = PositionJitterPx * Gaussian(besideRng);
            var v = giantRelation.VAt(besideTop) + jitter;
            if (double.IsFinite(v) && v <= CatalogueScene.MaxMagnitude)
            {
                listed.Add(new FrameStar((float)(originX + beside.X + dx), (float)(originY + beside.Y + dy), (float)v));
                besideV?.Invoke(v);
            }
        }
        return master with { Stars = listed.ToImmutable(), Galaxies = galaxies, Nebulae = nebulae };
    }

    /// <summary>
    /// The planted stars of a scoring read (<c>image remove-stars --catalogue-extra</c>) as a catalogue would list them: each
    /// plant's <c>Flux</c> (its light, on the scale <paramref name="zeroPoint"/> was read on) made a magnitude by the zero
    /// point and entered by the synthetic draws' own rule, from a stream seeded by its whole-pixel position
    /// (<see cref="PlantSeed"/>), so a read repeats exactly. None with no zero point.
    /// </summary>
    public static ImmutableArray<FrameStar> ForPlants(CatalogueZeroPoint.Result? zeroPoint, IEnumerable<(double X, double Y, double Flux)> plants)
    {
        if (zeroPoint is not { } zp)
        {
            return [];
        }
        var listed = ImmutableArray.CreateBuilder<FrameStar>();
        foreach (var (x, y, flux) in plants)
        {
            if (Entered(x, y, flux, zp.ZeroPoint, new Random(PlantSeed(x, y))) is { } entry)
            {
                listed.Add(entry);
            }
        }
        return listed.ToImmutable();
    }

    /// <summary>The seed of a plant's entry, from its whole-pixel position.</summary>
    public static int PlantSeed(double x, double y) => unchecked(((int)Math.Round(x) * 73856093) ^ ((int)Math.Round(y) * 19349663) ^ 0x2545f491);

    // One star as a catalogue would list it: its magnitude from the zero point less its flux, jittered, kept with the
    // completeness and the drop, moved a fraction of a pixel. Every star takes its five numbers whether it enters or not, so
    // the stars after it are listed the same either way.
    private static FrameStar? Entered(double x, double y, double flux, double zeroPoint, Random rng)
        => EnteredWith(x, y, rng, jitter => flux > 0 ? zeroPoint - (2.5 * Math.Log10(flux)) + jitter : double.NaN);

    // The same, for a star whose catalogue magnitude is already known (before the jitter).
    private static FrameStar? EnteredAtV(double x, double y, double v, Random rng)
        => EnteredWith(x, y, rng, jitter => double.IsFinite(v) ? v + jitter : double.NaN);

    private static FrameStar? EnteredWith(double x, double y, Random rng, Func<double, double> magnitude)
    {
        var jitter = MagnitudeJitter * Gaussian(rng);
        var dx = PositionJitterPx * Gaussian(rng);
        var dy = PositionJitterPx * Gaussian(rng);
        var keep = rng.NextDouble();
        var drop = rng.NextDouble();
        var v = magnitude(jitter);
        if (double.IsNaN(v))
        {
            return null;
        }
        return v > CatalogueScene.MaxMagnitude || keep >= CompletenessAt(v) || drop < DropShare
            ? null
            : new FrameStar((float)(x + dx), (float)(y + dy), (float)v);
    }

    // The master's galaxies and nebulae, each dropped with DropShare and moved by PositionJitterPx.
    private static (ImmutableArray<GalaxyNuclei.Ellipse> Galaxies, ImmutableArray<NebulaEllipse> Nebulae) MasterShapes(CatalogueScene master, Random rng)
    {
        var galaxies = ImmutableArray.CreateBuilder<GalaxyNuclei.Ellipse>();
        foreach (var galaxy in master.Galaxies)
        {
            var (keep, moved) = Moved(galaxy, rng);
            if (keep)
            {
                galaxies.Add(moved);
            }
        }
        var nebulae = ImmutableArray.CreateBuilder<NebulaEllipse>();
        foreach (var nebula in master.Nebulae)
        {
            var (keep, moved) = Moved(nebula.Ellipse, rng);
            if (keep)
            {
                nebulae.Add(nebula with { Ellipse = moved });
            }
        }
        return (galaxies.ToImmutable(), nebulae.ToImmutable());
    }

    private static (bool Keep, GalaxyNuclei.Ellipse Moved) Moved(GalaxyNuclei.Ellipse ellipse, Random rng)
    {
        var drop = rng.NextDouble();
        var dx = PositionJitterPx * Gaussian(rng);
        var dy = PositionJitterPx * Gaussian(rng);
        return (drop >= DropShare, ellipse with { X = ellipse.X + dx, Y = ellipse.Y + dy });
    }

    // A drawn shape as a catalogue lists it: with the share, its centre, axes and angle jittered, and dropped with DropShare
    // as every entry is. The same numbers whether it enters or not.
    private static GalaxyNuclei.Ellipse? Shaped(GalaxyNuclei.Ellipse ellipse, double share, Random rng)
    {
        var listed = rng.NextDouble();
        var drop = rng.NextDouble();
        var dx = ShapeCentreJitterPx * Gaussian(rng);
        var dy = ShapeCentreJitterPx * Gaussian(rng);
        var axes = 1.0 + (ShapeAxisJitter * ((2.0 * rng.NextDouble()) - 1.0));
        var angle = double.DegreesToRadians(ShapeAngleJitterDeg * ((2.0 * rng.NextDouble()) - 1.0));
        if (listed >= share || drop < DropShare)
        {
            return null;
        }
        return ellipse with
        {
            X = ellipse.X + dx,
            Y = ellipse.Y + dy,
            SemiMajorPx = ellipse.SemiMajorPx * axes,
            SemiMinorPx = ellipse.SemiMinorPx * axes,
            AngleRad = ellipse.AngleRad + angle,
        };
    }

    /// <summary>A standard normal number from two of <paramref name="rng"/>'s (Box-Muller).</summary>
    private static double Gaussian(Random rng)
    {
        var u = 1.0 - rng.NextDouble();
        var v = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u)) * Math.Cos(2.0 * Math.PI * v);
    }
}
