using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>What the star catalogue says of a point source on a plate-solved photo.</summary>
public enum CatalogueWord
{
    /// <summary>Nothing: no catalogue or no brightness scale, a source fainter than the catalogue goes here, or one on the flank of
    /// a far brighter star or a burnt-out one. The source is judged by its form alone.</summary>
    Silent = 0,

    /// <summary>A catalogued star lies there and is bright enough to be the source.</summary>
    Star = 1,

    /// <summary>The catalogue goes deeper than this source is bright, and has no star there that could be it.</summary>
    NoStar = 2,
}

/// <summary>What the catalogue says of one source.</summary>
/// <param name="Word">Star, no star, or nothing.</param>
/// <param name="StarPeak">Of a catalogued star that still stands, looked for at its own place: how high it is over its sky on this photo, in
/// the plane's units. 0 for a source the search found.</param>
/// <param name="MostPeak">The most such a star may be, by the scatter of the photo's lone stars about its brightness scale.</param>
/// <param name="Share">The part of the source's light that the catalogued stars about it bring at its place.</param>
/// <param name="IsExact">Of a star that still stands: its place is known to a few hundredths of a pixel.</param>
/// <param name="HasAllAsBright">The catalogue has every star there that is as bright as the source.</param>
/// <param name="IsNoiseOfItsRow">It has no star there, and the photo says that the source is a peak of the noise where a part of its frames ends (<see cref="FrameEdges"/>).</param>
/// <param name="IsInGalaxy">It has no star there, and the source lies on a catalogued galaxy (<see cref="CatalogueScene.FarGalaxies"/>).</param>
internal readonly record struct CatalogueFinding(
    CatalogueWord Word, double StarPeak = 0.0, double MostPeak = 0.0, double Share = 0.0, bool IsExact = false, bool HasAllAsBright = false, bool IsNoiseOfItsRow = false,
    bool IsInGalaxy = false)
{
    /// <summary>Its catalogued stars bring most of its light: a star, or a group of them too close to part, and nothing under them is worth
    /// keeping. With less, what is wider than a star is a nebula with a star on it.</summary>
    public bool IsOnlyStars => Word is CatalogueWord.Star && Share >= CatalogueWitness.OnlyStarsShare;

    /// <summary>The catalogue has no more light there than the photo shows, so nothing of a star was cut off: a flat top is a nebula's, or a
    /// soft star's.</summary>
    public bool IsNotBurntOut => Word is not CatalogueWord.Silent && Share < CatalogueWitness.BurntOutShare;

    /// <summary>The catalogue goes deeper than the source is bright and has next to no light there: none of a star that burns out, nor of a
    /// reddened one.</summary>
    public bool IsWithoutLight => Word is CatalogueWord.NoStar && Share < CatalogueWitness.NextToNothingShare;

    /// <summary>The catalogue has next to no light there and has every star as bright as that, or the source lies on a galaxy, whose clouds of gas and star
    /// clusters are many and as narrow as a star: it is none, whatever it looks like. Of the narrow sources on M83's disc on the photo of 2025-03-07 that the catalogue has
    /// no star for, about ninety, Gaia sees one move, and 154 of the 158 stars that move there are in the catalogue (#@ISSUE@).</summary>
    public bool IsSurelyNoStar => IsWithoutLight && (HasAllAsBright || IsInGalaxy);

    /// <summary>The source is the catalogue's own: no star was taken out there for anything the search found.</summary>
    public bool IsStanding => StarPeak > 0;
}

/// <summary>
/// Asks the star catalogue of a plate-solved photo whether each point source on it can be a star. The builder of the starless plates
/// had the plate solution in hand and used it for the file's header only: by their form alone it took small bright nebulae for
/// burnt-out stars (the Ghost Head beside the Tarantula, the Bug, IC 349 beside Merope) and left stars standing on nebulae.
/// </summary>
/// <remarks>
/// <para><b>How much of a source's light its star explains.</b> The photo's own lone stars give the brightness scale (its scatter is
/// 0.1 to 0.3 magnitudes, 0.4 through a narrow red filter), each catalogued star is given to the source it fits best, and a source is
/// a star where its stars carry <see cref="ExplainedShare"/> of its light. Of 4,122 sources over 30 sigma on the Tarantula photo of
/// 2025-11-01 the catalogue does not explain 16, and none of those 16 is a star that anyone would miss: the Ghost Head's two knots
/// (11 %), two globular clusters, compact nebulae. IC 349 has no star at all.</para>
/// <para><b>It is a witness, never the judge.</b> A catalogue lacks some stars: of 32 unexplained sources drawn at random from 20 photos
/// about a third are stars, some very bright. So "no star" only asks a source to be as narrow as one
/// (<see cref="StarlessPlateOptions.MaxWidthScaleWithoutStar"/>), and "star" only takes a wide one that would have been left.</para>
/// </remarks>
internal sealed class CatalogueWitness
{
    /// <summary>The share of a source's light its catalogued stars must carry for it to be them: 1.5 magnitudes, past what the scale's
    /// scatter and a star's colour do to all but a few.</summary>
    internal const double ExplainedShare = 0.25;

    /// <summary>The share from which a source wider than a star is a group of stars, not a nebula with one on it. Of the 331 such sources on
    /// the Tarantula photo of 2025-11-01, the shipped model, which knows no catalogue, takes three in four over it, and keeps half of those
    /// under 0.4.</summary>
    internal const double OnlyStarsShare = 0.5;

    /// <summary>The share from which a star is burnt out: the photo shows less of it than the catalogue has. Those over 100 sigma that are not
    /// lie at 0.8 to 1.25 on the two photos of 2026-12-23, the Ghost Head and the Bug under 0.02.</summary>
    internal const double BurntOutShare = 1.3;

    /// <summary>The share under which the catalogue has next to nothing of a source: 2.5 magnitudes. A star reddened by dust still has a
    /// fifth of its light there through a narrow red filter.</summary>
    internal const double NextToNothingShare = 0.1;

    /// <summary>How many magnitudes fainter than a source the middle one of the catalogue's stars near there has to be for the catalogue to have every star as
    /// bright. A database of the brightest so many stars to the square degree thins out before it ends: in the Lagoon it has 99 in 100 of Gaia's stars half a
    /// magnitude over that middle, 74 half a magnitude under it and 38 a magnitude under it. And a reddened star is up to a magnitude fainter there than the photo
    /// says. Of the sources without a star's light Gaia has a star for 1 of 364 this far over the middle, on the Lagoon, Orion's nebula and the Tarantula, and for
    /// five in six of those within half a magnitude of it.</summary>
    internal const double SureMagnitudes = 1.5;

    /// <summary>And how many the middle one of the <see cref="ClosestStars"/> nearest to it. In a crowd the database ends sooner than round about: 3.8 arc minutes
    /// from the middle of the globular cluster M80 it lacks stars of magnitude 15 and has the others within 400 px to 17.4 and beyond, but of the 40 nearest the middle one is of
    /// 15.8. On nine photos the sources that the wider middle alone was sure of held 42 stars, 37 of them in M4, and this one is sure of none of them. It
    /// costs 59 of the 875 that are no stars.</summary>
    internal const double SureCloseMagnitudes = 1.0;

    private const int ClosestStars = 40;

    /// <summary>Under this many lone stars with a catalogued one the photo has no brightness scale, and the catalogue says nothing.</summary>
    internal const int MinCalibrationStars = 20;

    // A star belongs to a source within this many field widths of it, at least so many pixels: the solution and the wide stars of a
    // soft photo leave no more.
    private const double MatchFwhm = 0.8, MatchFloorPx = 3.0;

    // The flank of a star: its own lumps are found as sources of their own, and have no star of their own. A burnt-out star has them on its
    // plateau and rim, as bright as itself; those of any other are far fainter than it, and what is not is something else beside it.
    private const double FlankFwhm = 4.0, FlankFloorPx = 10.0, BurntFlankMagnitudes = 0.75, FlankMagnitudes = -1.75;

    // The scale's stars: well over the noise, under where a star may clip, and nothing with a tenth of their light beside them.
    private const float CalibrationFloor = 30f, CalibrationCeiling = 400f;
    private const double LoneFwhm = 4.0, LoneFloorPx = 12.0, LoneShare = 0.1;

    // How deep the catalogue goes here: the magnitude four fifths of its stars within DepthReachPx are brighter than, less half a
    // magnitude; and that of the middle one of them. A database of so many stars to the square degree ends earlier the more crowded the sky is.
    private const double DepthCellPx = 200.0, DepthReachPx = 400.0, DepthRank = 0.8, DepthMargin = 0.5;
    private const int MinDepthStars = 20;

    // The most a star may be over what its magnitude says, in scatters of the brightness scale.
    private const double MostScatters = 2.0;

    // The solution is off by a tenth of a pixel or so, the same for stars near each other: read off the lone stars within DepthReachPx, at
    // least so many of them, and good enough to take a star at its catalogued place where they agree to this many pixels.
    private const int MinPlaceStars = 5;
    private const double ExactPlacePx = 0.2;

    private readonly IReadOnlyList<FrameStar> _stars;
    private readonly CellList _grid;
    // Whether a star was given to a source yet; and the source whose own star it is, the brightest given to it, counted over every source
    // asked about, or -1.
    private readonly bool[] _given;
    private readonly int[] _ownOf;
    private int _asked;
    private readonly double _match, _flank, _zeroPoint, _peakPerLight, _most, _burntMagnitude;
    private readonly double _fwhm;
    // The sources of the first look the brightness scale was read off.
    private readonly HashSet<int> _lone;
    private readonly Dictionary<(int X, int Y), (double Depth, double Middle)> _depths = [];
    private readonly IReadOnlyList<GalaxyNuclei.Ellipse> _galaxies;

    private CatalogueWitness(
        IReadOnlyList<FrameStar> stars, CellList grid, HashSet<int> lone, double fwhmPx, double zeroPoint, double scatter, double peakPerLight, double burntPeak,
        IReadOnlyList<GalaxyNuclei.Ellipse> galaxies)
    {
        _galaxies = galaxies;
        (_stars, _grid, _lone, _fwhm, _given, _ownOf) = (stars, grid, lone, fwhmPx, new bool[stars.Count], new int[stars.Count]);
        Array.Fill(_ownOf, -1);
        (_match, _flank) = (Math.Max(MatchFloorPx, MatchFwhm * fwhmPx), Math.Max(FlankFloorPx, FlankFwhm * fwhmPx));
        (_zeroPoint, _peakPerLight, _most) = (zeroPoint, peakPerLight, Math.Pow(10.0, 0.4 * MostScatters * scatter));
        _burntMagnitude = zeroPoint - 2.5 * Math.Log10(burntPeak / peakPerLight);
    }

    /// <summary>
    /// Reads the photo's brightness scale off its lone stars; null where it has too few of them with a catalogued star.
    /// </summary>
    /// <param name="stars">The catalogue's stars, where the plate solution puts them on the photo.</param>
    /// <param name="found">The point sources of the photo's first look.</param>
    /// <param name="light">A source's light over its sky, on any one linear scale.</param>
    /// <param name="fwhmPx">The width of the photo's stars.</param>
    /// <param name="burntPeak">The height over the sky from which the photo's stars burn out; infinity where it does not say.</param>
    /// <param name="logger">Told the scale, or why there is none.</param>
    /// <param name="galaxies">The galaxies on the photo whose own sources are no stars (<see cref="CatalogueScene.FarGalaxies"/>).</param>
    public static CatalogueWitness? Read(
        IReadOnlyList<FrameStar> stars, PointSource[] found, Func<PointSource, double> light, double fwhmPx, double burntPeak = double.PositiveInfinity, ILogger? logger = null,
        IReadOnlyList<GalaxyNuclei.Ellipse>? galaxies = null)
    {
        var match = Math.Max(MatchFloorPx, MatchFwhm * fwhmPx);
        var lone = Math.Max(LoneFloorPx, LoneFwhm * fwhmPx);
        stars = CataloguePlaces.OnThePhoto(stars, found, match, logger);
        var grid = new CellList(stars.Count, k => (stars[k].X, stars[k].Y));
        var sources = new CellList(found.Length, k => (found[k].X, found[k].Y));
        var (zeroPoints, heights, calibrators) = (new List<double>(), new List<double>(), new HashSet<int>());
        for (var i = 0; i < found.Length; i++)
        {
            var s = found[i];
            var own = light(s);
            if (s.Significance is < CalibrationFloor or >= CalibrationCeiling || !(own > 0))
            {
                continue;
            }
            var alone = true;
            foreach (var k in sources.Within(s.X, s.Y, lone))
            {
                alone &= k == i || found[k].Significance <= LoneShare * s.Significance;
            }
            var flux = 0.0;
            foreach (var k in grid.Within(s.X, s.Y, match))
            {
                flux += FluxOf(stars[k].Magnitude);
            }
            if (alone && flux > 0)
            {
                zeroPoints.Add(2.5 * Math.Log10(own / flux));
                heights.Add(s.Peak / own);
                calibrators.Add(i);
            }
        }
        if (zeroPoints.Count < MinCalibrationStars)
        {
            logger?.LogInformation("CatalogueWitness: {Count} lone stars with a catalogued one, under {Min}: every source is judged by its form alone.", zeroPoints.Count, MinCalibrationStars);
            return null;
        }
        var zeroPoint = Median(zeroPoints);
        var scatter = 1.4826 * Median(zeroPoints.ConvertAll(z => Math.Abs(z - zeroPoint)));
        logger?.LogInformation("CatalogueWitness: {Stars} catalogued stars, the brightness scale read off {Count} lone ones, scatter {Scatter:F2} mag.",
            stars.Count, zeroPoints.Count, scatter);
        return new CatalogueWitness(stars, grid, calibrators, fwhmPx, zeroPoint, scatter, Median(heights), burntPeak, galaxies ?? []);
    }

    /// <summary>The magnitude the photo's own brightness scale gives a light, on the scale it was read off.</summary>
    public double MagnitudeOf(double light) => light > 0 ? _zeroPoint - 2.5 * Math.Log10(light) : double.NaN;

    /// <summary>
    /// What the catalogue says of each of <paramref name="sources"/>. Every catalogued star is given out once, to the source it fits best
    /// in place and brightness: so the photo's first look is asked first, and what a later look finds where a star was taken out has
    /// no star any more.
    /// </summary>
    public CatalogueFinding[] Judge(PointSource[] sources, Func<PointSource, double> light)
    {
        var grid = new CellList(sources.Length, k => (sources[k].X, sources[k].Y));
        // The magnitude a star with each source's light would have.
        var own = Array.ConvertAll(sources, s => light(s) is var l and > 0 ? _zeroPoint - 2.5 * Math.Log10(l) : double.PositiveInfinity);
        var flux = new double[sources.Length];
        var brightest = new int[sources.Length];
        Array.Fill(brightest, -1);
        for (var k = 0; k < _stars.Count; k++)
        {
            var star = _stars[k];
            if (_given[k] || !float.IsFinite(star.Magnitude))
            {
                continue;
            }
            var (best, least) = (-1, double.PositiveInfinity);
            foreach (var i in grid.Within(star.X, star.Y, _match))
            {
                var (dx, dy, dm) = (sources[i].X - star.X, sources[i].Y - star.Y, (star.Magnitude - own[i]) / 2.0);
                var misfit = (dx * dx + dy * dy) / (_match * _match) + dm * dm;
                if (misfit < least)
                {
                    (best, least) = (i, misfit);
                }
            }
            if (best >= 0)
            {
                _given[k] = true;
                flux[best] += FluxOf(star.Magnitude);
                brightest[best] = brightest[best] is var b and >= 0 && _stars[b].Magnitude <= star.Magnitude ? b : k;
            }
        }

        var findings = new CatalogueFinding[sources.Length];
        for (var i = 0; i < sources.Length; i++)
        {
            // The same linear scale as light(): what the given stars bring of it.
            var explained = flux[i] * Math.Pow(10.0, 0.4 * _zeroPoint);
            var (depth, middle) = DepthAt(sources[i].X, sources[i].Y);
            var word = !double.IsFinite(own[i]) ? CatalogueWord.Silent
                : explained >= ExplainedShare * light(sources[i]) ? CatalogueWord.Star
                : own[i] > depth || OnAFlank(sources[i], own[i]) ? CatalogueWord.Silent
                : CatalogueWord.NoStar;
            findings[i] = new CatalogueFinding(
                word, Share: double.IsFinite(own[i]) ? LightAt(sources[i].X, sources[i].Y) / light(sources[i]) : 0.0,
                HasAllAsBright: word is CatalogueWord.NoStar && middle - own[i] >= SureMagnitudes && MiddleOfTheClosest(sources[i].X, sources[i].Y) - own[i] >= SureCloseMagnitudes,
                IsInGalaxy: word is CatalogueWord.NoStar && _galaxies.Any(g => GalaxyNuclei.Inside(g, sources[i].X, sources[i].Y)));
            if (brightest[i] >= 0)
            {
                _ownOf[brightest[i]] = _asked + i;
            }
        }
        _asked += sources.Length;
        return findings;
    }

    // What the catalogue's stars bring at a place, on the scale of light(): each by how far off it lies. The search weighs the light with a
    // star's own form, so a star at the distance d still counts there as a form sqrt(2) wider than its own does.
    private double LightAt(double x, double y)
    {
        var flux = 0.0;
        foreach (var k in _grid.Within(x, y, 2.0 * _fwhm))
        {
            var (dx, dy) = ((_stars[k].X - x) / _fwhm, (_stars[k].Y - y) / _fwhm);
            flux += FluxOf(_stars[k].Magnitude) * Math.Pow(2.0, -2.0 * (dx * dx + dy * dy));
        }
        return flux * Math.Pow(10.0, 0.4 * _zeroPoint);
    }

    /// <summary>
    /// The catalogue's stars that still stand once the found sources were dealt with, the brightest first, as sources at their own places:
    /// each high enough to show (<paramref name="leastPeak"/>, in the plane's units), with no star taken out within <paramref name="reach"/>
    /// pixels of it. The search weighs a peak against the light's own structure about it, so in a nebula's bright core and on a brighter
    /// star's flank it finds none; or it finds one, and the fit slides or grows over the nebula it lies on and is left as that. The star of
    /// magnitude 13 in the round knot of Pismis 24's nebula stood in every plate.
    /// </summary>
    /// <param name="taken">Of every source asked about so far, in that order: where a star was taken out for it, null where none was.</param>
    /// <param name="companions">Where the fainter star of a pair was taken out.</param>
    /// <param name="reach">A star this near one that was taken out is part of it.</param>
    /// <param name="width">The photo's width.</param>
    /// <param name="height">The photo's height.</param>
    /// <param name="rms">The noise a source's significance is counted in, by place.</param>
    /// <param name="leastPeak">The least height that shows, by place.</param>
    public (PointSource Source, CatalogueFinding Finding)[] StillStanding(
        IReadOnlyList<(double X, double Y)?> taken, IReadOnlyList<(double X, double Y)> companions, double reach, int width, int height, Func<int, int, double> rms, Func<int, int, double> leastPeak)
    {
        var places = taken.OfType<(double X, double Y)>().Concat(companions).ToArray();
        var grid = new CellList(places.Length, k => ((float)places[k].X, (float)places[k].Y));
        var (offsetAt, isExact) = Offsets(taken);
        var standing = new List<(PointSource, CatalogueFinding)>();
        // A database has a star twice where two of its cells meet, and two within a pixel are one light here.
        var named = new HashSet<(int X, int Y)>();
        foreach (var k in Enumerable.Range(0, _stars.Count).Where(k => float.IsFinite(_stars[k].Magnitude) && !(_ownOf[k] >= 0 && taken[_ownOf[k]] is not null)).OrderBy(k => _stars[k].Magnitude))
        {
            var off = offsetAt(_stars[k].X, _stars[k].Y);
            var star = _stars[k] with { X = (float)(_stars[k].X + off.X), Y = (float)(_stars[k].Y + off.Y) };
            var (x, y) = ((int)MathF.Round(star.X), (int)MathF.Round(star.Y));
            if (x < 0 || y < 0 || x >= width || y >= height)
            {
                continue;
            }
            var light = FluxOf(star.Magnitude) * Math.Pow(10.0, 0.4 * _zeroPoint);
            var peak = light * _peakPerLight;
            if (!(peak >= leastPeak(x, y)) || grid.Within(star.X, star.Y, reach).Any() || IsNamed(x, y))
            {
                continue;
            }
            named.Add((x, y));
            standing.Add((new PointSource(star.X, star.Y, x, y, (float)(light / Math.Max(rms(x, y), 1e-12)), (float)peak), new CatalogueFinding(CatalogueWord.Star, peak, _most * peak, Share: 1.0, IsExact: isExact)));
        }
        return [.. standing];

        bool IsNamed(int x, int y)
        {
            for (var dy = -1; dy <= 1; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (named.Contains((x + dx, y + dy)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    // How far off the solution puts the catalogue's stars, by place: the middle of what the lone stars near there were fitted off theirs. And
    // whether they agree well enough to trust a star to it. On the two photos measured the lone stars lie within 0.03 px of it.
    private (Func<double, double, (double X, double Y)> At, bool IsExact) Offsets(IReadOnlyList<(double X, double Y)?> taken)
    {
        var known = new List<(double X, double Y, double OffX, double OffY)>();
        for (var k = 0; k < _stars.Count; k++)
        {
            if (_ownOf[k] is var i and >= 0 && _lone.Contains(i) && taken[i] is { } at)
            {
                known.Add((_stars[k].X, _stars[k].Y, at.X - _stars[k].X, at.Y - _stars[k].Y));
            }
        }
        if (known.Count < MinPlaceStars)
        {
            return (static (_, _) => (0.0, 0.0), false);
        }
        var everywhere = (Median(known.ConvertAll(static q => q.OffX)), Median(known.ConvertAll(static q => q.OffY)));
        var grid = new CellList(known.Count, k => ((float)known[k].X, (float)known[k].Y));
        var read = new Dictionary<(int X, int Y), (double X, double Y)>();
        var rest = Median(known.ConvertAll(q => At(q.X, q.Y) is var o ? Math.Max(Math.Abs(q.OffX - o.X), Math.Abs(q.OffY - o.Y)) : 0.0));
        return (At, 1.4826 * rest <= ExactPlacePx);

        (double X, double Y) At(double x, double y)
        {
            var cell = ((int)Math.Floor(x / DepthCellPx), (int)Math.Floor(y / DepthCellPx));
            if (!read.TryGetValue(cell, out var offset))
            {
                var near = grid.Within((cell.Item1 + 0.5) * DepthCellPx, (cell.Item2 + 0.5) * DepthCellPx, DepthReachPx).ToList();
                offset = near.Count < MinPlaceStars ? everywhere : (Median(near.ConvertAll(k => known[k].OffX)), Median(near.ConvertAll(k => known[k].OffY)));
                read.Add(cell, offset);
            }
            return offset;
        }
    }

    private bool OnAFlank(PointSource s, double own)
    {
        foreach (var k in _grid.Within(s.X, s.Y, _flank))
        {
            if (_stars[k].Magnitude < own + (_stars[k].Magnitude <= _burntMagnitude ? BurntFlankMagnitudes : FlankMagnitudes))
            {
                return true;
            }
        }
        return false;
    }

    // Read once per cell of DepthCellPx, about its centre; minus infinity where too few stars are near to say.
    private (double Depth, double Middle) DepthAt(double x, double y)
    {
        var cell = ((int)Math.Floor(x / DepthCellPx), (int)Math.Floor(y / DepthCellPx));
        if (!_depths.TryGetValue(cell, out var depth))
        {
            var near = new List<double>();
            foreach (var k in _grid.Within((cell.Item1 + 0.5) * DepthCellPx, (cell.Item2 + 0.5) * DepthCellPx, DepthReachPx))
            {
                if (float.IsFinite(_stars[k].Magnitude))
                {
                    near.Add(_stars[k].Magnitude);
                }
            }
            depth = near.Count < MinDepthStars ? (double.NegativeInfinity, double.NegativeInfinity)
                : (StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(near), (int)(DepthRank * (near.Count - 1))) - DepthMargin, Median(near));
            _depths.Add(cell, depth);
        }
        return depth;
    }

    // The magnitude of the middle one of the ClosestStars nearest to a place, or of as many as there are within DepthReachPx.
    private double MiddleOfTheClosest(double x, double y)
    {
        var (magnitudes, distances) = (new List<double>(), new List<double>());
        for (var reach = DepthReachPx / 16.0; reach <= DepthReachPx && magnitudes.Count < ClosestStars; reach *= 2.0)
        {
            magnitudes.Clear();
            distances.Clear();
            foreach (var k in _grid.Within(x, y, reach))
            {
                if (float.IsFinite(_stars[k].Magnitude))
                {
                    magnitudes.Add(_stars[k].Magnitude);
                    distances.Add(((_stars[k].X - x) * (_stars[k].X - x)) + ((_stars[k].Y - y) * (_stars[k].Y - y)));
                }
            }
        }
        if (magnitudes.Count < MinDepthStars)
        {
            return double.NegativeInfinity;
        }
        var furthest = magnitudes.Count <= ClosestStars ? double.PositiveInfinity : StatisticsHelper.NthSmallest(distances.ToArray(), ClosestStars - 1);
        return Median([.. magnitudes.Where((_, i) => distances[i] <= furthest)]);
    }

    private static double FluxOf(double magnitude) => double.IsFinite(magnitude) ? Math.Pow(10.0, -0.4 * magnitude) : 0.0;

    private static double Median(List<double> values) => StatisticsHelper.NthSmallest(values.ToArray(), values.Count / 2);

    /// <summary>Points by position, for what lies within a radius of a place.</summary>
    internal sealed class CellList
    {
        private const double CellPx = 16.0;
        private readonly Dictionary<(int X, int Y), List<int>> _cells = [];
        private readonly Func<int, (float X, float Y)> _at;

        public CellList(int count, Func<int, (float X, float Y)> at)
        {
            _at = at;
            for (var i = 0; i < count; i++)
            {
                var (x, y) = at(i);
                if (!float.IsFinite(x) || !float.IsFinite(y))
                {
                    continue;
                }
                var key = Key(x, y);
                if (!_cells.TryGetValue(key, out var list))
                {
                    _cells.Add(key, list = []);
                }
                list.Add(i);
            }
        }

        private static (int X, int Y) Key(double x, double y) => ((int)Math.Floor(x / CellPx), (int)Math.Floor(y / CellPx));

        public IEnumerable<int> Within(double x, double y, double radius)
        {
            var (low, high) = (Key(x - radius, y - radius), Key(x + radius, y + radius));
            for (var cy = low.Y; cy <= high.Y; cy++)
            {
                for (var cx = low.X; cx <= high.X; cx++)
                {
                    if (!_cells.TryGetValue((cx, cy), out var list))
                    {
                        continue;
                    }
                    foreach (var i in list)
                    {
                        var at = _at(i);
                        var (dx, dy) = (at.X - x, at.Y - y);
                        if (dx * dx + dy * dy <= radius * radius)
                        {
                            yield return i;
                        }
                    }
                }
            }
        }
    }
}
