using System;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// R16 (#2713, docs/plans/star-remover-training.md, "R16: the catalogue as input planes"): the four planes a star remover with
/// the catalogue is given beside each tile, drawn from a frame's <see cref="CatalogueScene"/>. The ONLY renderer: the
/// exporter draws every training tile's planes with it and the runner every window's, so a model meets at inference the
/// planes it was trained on, to the bit. Python never draws one; it reads the exporter's files.
/// </summary>
/// <remarks>
/// <para>The planes, channel-major then row-major, each value in [0, 1] (the maximum over the scene's objects of that kind,
/// 0 where none reaches):</para>
/// <list type="number">
/// <item><b>solved</b>: 1 everywhere when the scene comes from a plate solution. An unsolved scene renders as ALL zeros, so
/// the net tells "the catalogue says nothing here" from "there is no catalogue".</item>
/// <item><b>stars</b>: each star a cone, <see cref="StarHeight"/> at its centre falling linearly to 0 at
/// <see cref="StarReachPx"/>: where the star is, how bright the catalogue has it and how far its light reaches, in one
/// channel.</item>
/// <item><b>galaxies</b>: each galaxy's catalogued extent as a taper (<see cref="GalaxyTaper"/> at its centre, 0 at the
/// isophote) with its centre, the nucleus, marked at 1 by a Gaussian of <see cref="NucleusSigmaPx"/>.</item>
/// <item><b>nebulae</b>: each shaped nebula at its type's value (<see cref="NebulaValue"/>), full inside 0.8 of its extent
/// and falling by a smoothstep to 0 at its edge.</item>
/// </list>
/// <para>Sizes are given in arcseconds and carried to pixels by the scene's pixel scale, so the planes scale with the frame
/// and no plane states the optics. They depend on the WCS and the catalogue only, never on the image's pixels. Any change to
/// a function here is a new <see cref="Version"/>, and a model of one version is refused by a runner of another.</para>
/// </remarks>
public static class CataloguePlanes
{
    /// <summary>The rule's version, stated in a model's contract (<c>catalogueVersion</c>) and an export's manifest rows.</summary>
    public const int Version = 1;

    /// <summary>The planes' count: solved, stars, galaxies, nebulae.</summary>
    public const int Channels = 4;

    /// <summary>The channels, in order.</summary>
    public const int SolvedChannel = 0, StarsChannel = 1, GalaxiesChannel = 2, NebulaeChannel = 3;

    /// <summary>A star's reach at magnitude 10, in arcseconds; it grows by 10^0.2 a magnitude, the r^-2 law of a bright
    /// star's scattered halo.</summary>
    public const double StarReachAt10Arcsec = 12.0;

    /// <summary>The least and the most a star's cone reaches, in pixels.</summary>
    public const double MinStarReachPx = 3.0, MaxStarReachPx = 256.0;

    /// <summary>The galaxy channel's taper at a galaxy's centre, under the nucleus mark.</summary>
    public const double GalaxyTaper = 0.4;

    /// <summary>The nucleus mark's sigma in arcseconds, never under <see cref="MinNucleusSigmaPx"/> pixels.</summary>
    public const double NucleusSigmaArcsec = 3.0, MinNucleusSigmaPx = 1.5;

    /// <summary>The nucleus mark is cut where it falls under this: 4.29 sigma out, so a mark draws only the pixels near it.</summary>
    public const double NucleusFloor = 1e-4;

    /// <summary>Where a nebula's smoothstep starts, as a share of its extent: full inside, 0 at the extent.</summary>
    public const double NebulaFullInside = 0.8;

    /// <summary>A star's height at its centre: (13 - V) / 17 within [0, 1], so V 11 reads 0.12, V 3.1 0.58, V 0 0.76 and
    /// V -4 or brighter 1.</summary>
    public static double StarHeight(double magnitude) => Math.Clamp((13.0 - magnitude) / 17.0, 0.0, 1.0);

    /// <summary>How far a star's cone reaches, in pixels, on a frame of <paramref name="pixelScaleArcsec"/>:
    /// <see cref="StarReachAt10Arcsec"/> at magnitude 10 growing by 10^0.2 a magnitude, within
    /// <see cref="MinStarReachPx"/> and <see cref="MaxStarReachPx"/>.</summary>
    public static double StarReachPx(double magnitude, double pixelScaleArcsec)
        => Math.Clamp(StarReachAt10Arcsec / pixelScaleArcsec * Math.Pow(10.0, 0.2 * (10.0 - magnitude)), MinStarReachPx, MaxStarReachPx);

    /// <summary>The nucleus mark's sigma in pixels on a frame of <paramref name="pixelScaleArcsec"/>.</summary>
    public static double NucleusSigmaPx(double pixelScaleArcsec) => Math.Max(MinNucleusSigmaPx, NucleusSigmaArcsec / pixelScaleArcsec);

    /// <summary>A nebula's value in its channel by type: a reflection nebula 1, an emission one (and a supernova remnant)
    /// 0.5, a planetary 0.25; 0 for any other.</summary>
    public static double NebulaValue(ObjectType type) => type switch
    {
        ObjectType.RefNeb => 1.0,
        ObjectType.GalNeb or ObjectType.HIIReg or ObjectType.EmObj or ObjectType.SNRemnant => 0.5,
        ObjectType.PlanetaryNeb => 0.25,
        _ => 0.0,
    };

    /// <summary>
    /// The planes of the <paramref name="tile"/> px square tile at (<paramref name="x0"/>, <paramref name="y0"/>) on the frame
    /// into <paramref name="dst"/> (<see cref="Channels"/> x tile x tile, channel-major then row-major): tile pixel (i, j) is
    /// frame pixel (x0 + j, y0 + i).
    /// </summary>
    public static void Render(CatalogueScene scene, int x0, int y0, int tile, Span<float> dst)
    {
        Span<int> columns = tile <= 1024 ? stackalloc int[tile] : new int[tile];
        Span<int> rows = tile <= 1024 ? stackalloc int[tile] : new int[tile];
        for (var k = 0; k < tile; k++)
        {
            columns[k] = x0 + k;
            rows[k] = y0 + k;
        }
        Render(scene, columns, rows, dst);
    }

    /// <summary>
    /// The planes of a tile whose column j is frame column <paramref name="columns"/>[j] and whose row i is frame row
    /// <paramref name="rows"/>[i], into <paramref name="dst"/> (<see cref="Channels"/> x rows x columns, channel-major then
    /// row-major). The runner's windows past the frame's edge are its mirror (reflect-101), and their planes are the mirror's
    /// too, so a tile's planes always show what its pixels show.
    /// </summary>
    public static void Render(CatalogueScene scene, ReadOnlySpan<int> columns, ReadOnlySpan<int> rows, Span<float> dst)
    {
        var w = columns.Length;
        var h = rows.Length;
        var n = w * h;
        if (dst.Length != Channels * n)
        {
            throw new ArgumentException($"the planes of a {w} by {h} tile take {Channels * n} values, not {dst.Length}", nameof(dst));
        }
        dst.Clear();
        if (!scene.Solved || n == 0)
        {
            return;
        }
        dst[..n].Fill(1f);
        var (minX, maxX) = Extent(columns);
        var (minY, maxY) = Extent(rows);
        var p = scene.PixelScaleArcsec;

        var stars = dst.Slice(StarsChannel * n, n);
        foreach (var star in scene.Stars)
        {
            var reach = StarReachPx(star.Magnitude, p);
            var height = StarHeight(star.Magnitude);
            if (!(height > 0) || star.X + reach < minX || star.X - reach > maxX || star.Y + reach < minY || star.Y - reach > maxY)
            {
                continue;
            }
            for (var i = 0; i < h; i++)
            {
                var dy = rows[i] - (double)star.Y;
                if (Math.Abs(dy) >= reach)
                {
                    continue;
                }
                var row = stars.Slice(i * w, w);
                for (var j = 0; j < w; j++)
                {
                    var dx = columns[j] - (double)star.X;
                    if (Math.Abs(dx) >= reach)
                    {
                        continue;
                    }
                    var r = Math.Sqrt((dx * dx) + (dy * dy));
                    if (r < reach)
                    {
                        row[j] = Math.Max(row[j], (float)(height * (1.0 - (r / reach))));
                    }
                }
            }
        }

        var galaxies = dst.Slice(GalaxiesChannel * n, n);
        var sn = NucleusSigmaPx(p);
        var markReach = sn * Math.Sqrt(-2.0 * Math.Log(NucleusFloor));
        foreach (var galaxy in scene.Galaxies)
        {
            var (halfW, halfH) = HalfExtent(galaxy);
            halfW = Math.Max(halfW, markReach);
            halfH = Math.Max(halfH, markReach);
            if (galaxy.X + halfW < minX || galaxy.X - halfW > maxX || galaxy.Y + halfH < minY || galaxy.Y - halfH > maxY)
            {
                continue;
            }
            var (sin, cos) = Math.SinCos(galaxy.AngleRad);
            var a = Math.Max(galaxy.SemiMajorPx, 0.5);
            var b = Math.Max(galaxy.SemiMinorPx, 0.5);
            for (var i = 0; i < h; i++)
            {
                var dy = rows[i] - galaxy.Y;
                if (Math.Abs(dy) > halfH)
                {
                    continue;
                }
                var row = galaxies.Slice(i * w, w);
                for (var j = 0; j < w; j++)
                {
                    var dx = columns[j] - galaxy.X;
                    if (Math.Abs(dx) > halfW)
                    {
                        continue;
                    }
                    var u = Math.Sqrt(Square(((dx * cos) + (dy * sin)) / a) + Square(((-dx * sin) + (dy * cos)) / b));
                    var value = GalaxyTaper * Math.Max(0.0, 1.0 - u);
                    var r2 = (dx * dx) + (dy * dy);
                    if (r2 < markReach * markReach)
                    {
                        value = Math.Max(value, Math.Exp(-r2 / (2.0 * sn * sn)));
                    }
                    if (value > 0)
                    {
                        row[j] = Math.Max(row[j], (float)value);
                    }
                }
            }
        }

        var nebulae = dst.Slice(NebulaeChannel * n, n);
        foreach (var nebula in scene.Nebulae)
        {
            var value = NebulaValue(nebula.Type);
            var e = nebula.Ellipse;
            var (halfW, halfH) = HalfExtent(e);
            if (!(value > 0) || e.X + halfW < minX || e.X - halfW > maxX || e.Y + halfH < minY || e.Y - halfH > maxY)
            {
                continue;
            }
            var (sin, cos) = Math.SinCos(e.AngleRad);
            var a = Math.Max(e.SemiMajorPx, 0.5);
            var b = Math.Max(e.SemiMinorPx, 0.5);
            for (var i = 0; i < h; i++)
            {
                var dy = rows[i] - e.Y;
                if (Math.Abs(dy) > halfH)
                {
                    continue;
                }
                var row = nebulae.Slice(i * w, w);
                for (var j = 0; j < w; j++)
                {
                    var dx = columns[j] - e.X;
                    if (Math.Abs(dx) > halfW)
                    {
                        continue;
                    }
                    var u = Math.Sqrt(Square(((dx * cos) + (dy * sin)) / a) + Square(((-dx * sin) + (dy * cos)) / b));
                    var t = Math.Clamp((1.0 - u) / (1.0 - NebulaFullInside), 0.0, 1.0);
                    var v = value * t * t * (3.0 - (2.0 * t));
                    if (v > 0)
                    {
                        row[j] = Math.Max(row[j], (float)v);
                    }
                }
            }
        }
    }

    /// <summary>An ellipse's half extent along x and y, its axis-aligned bounding box's (<see cref="GalaxyNuclei.Reaches"/>).</summary>
    private static (double HalfW, double HalfH) HalfExtent(GalaxyNuclei.Ellipse ellipse)
    {
        var (sin, cos) = Math.SinCos(ellipse.AngleRad);
        var a = ellipse.SemiMajorPx;
        var b = ellipse.SemiMinorPx;
        return (Math.Sqrt((a * a * cos * cos) + (b * b * sin * sin)), Math.Sqrt((a * a * sin * sin) + (b * b * cos * cos)));
    }

    private static (int Min, int Max) Extent(ReadOnlySpan<int> values)
    {
        var min = int.MaxValue;
        var max = int.MinValue;
        foreach (var v in values)
        {
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }
        return (min, max);
    }

    private static double Square(double x) => x * x;
}
