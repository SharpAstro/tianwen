using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Imaging;

/// <summary>A star found in a frame, and the catalogue's star at its place where there is one.</summary>
/// <param name="X">Its centre, 0-based, pixel centres at integers (the <see cref="ImagedStar"/> convention).</param>
/// <param name="Y">Its centre.</param>
/// <param name="Significance">How far it stands above the noise, in the noise of the filtered frame.</param>
/// <param name="Catalogue">The catalogued star it is, at the place the plate solution puts that star; null for none.</param>
public readonly record struct StarMark(float X, float Y, float Significance, FrameStar? Catalogue);

/// <summary>
/// What the star overlay shows of a frame (#2206): every star found in it, and every star the catalogue puts on it, as
/// nova.astrometry.net's annotated plots do. Not what the frame is MEASURED by: that is <see cref="FrameFindings.Stars"/>,
/// which leaves out every star whose size cannot be trusted.
/// </summary>
/// <param name="Found">The stars found, the most significant first.</param>
/// <param name="CatalogueOnly">The catalogued stars on the frame with nothing found at their place, the brightest first.</param>
/// <param name="Wcs">The plate solution the catalogue was placed by; null while there was none.</param>
/// <param name="WhyNoCatalogue">Why there is no catalogue in this, in words for a person; null where there is.</param>
public sealed record StarMarks(
    ImmutableArray<StarMark> Found, ImmutableArray<FrameStar> CatalogueOnly, WCS? Wcs, string? WhyNoCatalogue)
{
    /// <summary>The closest a catalogued star has to be to a found one, in pixels, however sharp the frame: what a plate
    /// solution without distortion terms is off by at a wide frame's corners.</summary>
    public const float LeastMatchPx = 3f;

    /// <summary>How many of the found stars are the catalogue's.</summary>
    public int Matched { get; } = Found.Count(static star => star.Catalogue is not null);

    /// <summary>How many stars the catalogue puts on the frame.</summary>
    public int Catalogued => Matched + CatalogueOnly.Length;

    /// <summary>The stars of a frame alone, before or without a catalogue.</summary>
    public static StarMarks OfFrame(ImmutableArray<StarMark> found, WCS? wcs, string whyNoCatalogue)
        => new StarMarks(
            // What an earlier solution's catalogue said of these stars is dropped: with no catalogue none of them is one.
            [.. found.Select(static star => star with { Catalogue = null })], ImmutableArray<FrameStar>.Empty, wcs, whyNoCatalogue);

    /// <summary>
    /// Puts each star of <paramref name="catalogue"/> on the nearest found star within <paramref name="fwhm"/> pixels (never
    /// closer than <see cref="LeastMatchPx"/>), the brightest first, each found star taken once. What these marks said of an
    /// earlier catalogue is dropped.
    /// </summary>
    /// <remarks>
    /// <b>Entries at one place are one star.</b> The catalogue gives a bright star once for each designation it goes by (its
    /// Hipparcos number, its Tycho-2 one), and the second found its star taken: on a real master all 47 stars "not found in
    /// this frame", down from magnitude 6.4, were in it. Closer than half the reach two stars are one to the picture too.
    /// </remarks>
    public StarMarks WithCatalogue(IReadOnlyList<FrameStar> catalogue, WCS wcs, float fwhm)
    {
        var reach = float.IsFinite(fwhm) ? MathF.Max(LeastMatchPx, fwhm) : LeastMatchPx;
        var found = Found.Select(static star => star with { Catalogue = null }).ToArray();

        // The found stars by the cell of one reach they stand in, so a catalogued star asks nine cells and not the list.
        var cells = new Dictionary<(int X, int Y), List<int>>(found.Length);
        for (var i = 0; i < found.Length; i++)
        {
            var cell = CellOf(found[i].X, found[i].Y, reach);
            if (!cells.TryGetValue(cell, out var here))
            {
                cells[cell] = here = new List<int>(1);
            }
            here.Add(i);
        }

        // The catalogued stars taken so far, by cells of half a reach.
        var apart = reach * 0.5f;
        var placed = new Dictionary<(int X, int Y), List<FrameStar>>(catalogue.Count);

        var missing = ImmutableArray.CreateBuilder<FrameStar>();
        foreach (var star in catalogue.OrderBy(static s => float.IsNaN(s.Magnitude) ? float.MaxValue : s.Magnitude))
        {
            if (IsPlaced(star))
            {
                continue;
            }

            var (cx, cy) = CellOf(star.X, star.Y, reach);
            var best = -1;
            var bestSq = reach * reach;
            for (var y = cy - 1; y <= cy + 1; y++)
            {
                for (var x = cx - 1; x <= cx + 1; x++)
                {
                    if (!cells.TryGetValue((x, y), out var here))
                    {
                        continue;
                    }
                    foreach (var i in here)
                    {
                        var (dx, dy) = (found[i].X - star.X, found[i].Y - star.Y);
                        var sq = (dx * dx) + (dy * dy);
                        if (sq <= bestSq && found[i].Catalogue is null)
                        {
                            (best, bestSq) = (i, sq);
                        }
                    }
                }
            }

            if (best >= 0)
            {
                found[best] = found[best] with { Catalogue = star };
            }
            else
            {
                missing.Add(star);
            }
        }

        return new StarMarks(ImmutableArray.Create(found), missing.ToImmutable(), wcs, WhyNoCatalogue: null);

        // Whether a brighter entry stands at the star's place; the star is placed where none does.
        bool IsPlaced(FrameStar star)
        {
            var (cx, cy) = CellOf(star.X, star.Y, apart);
            for (var y = cy - 1; y <= cy + 1; y++)
            {
                for (var x = cx - 1; x <= cx + 1; x++)
                {
                    if (placed.TryGetValue((x, y), out var near)
                        && near.Exists(other => ((other.X - star.X) * (other.X - star.X)) + ((other.Y - star.Y) * (other.Y - star.Y)) < apart * apart))
                    {
                        return true;
                    }
                }
            }

            if (!placed.TryGetValue((cx, cy), out var own))
            {
                placed[(cx, cy)] = own = new List<FrameStar>(1);
            }
            own.Add(star);
            return false;
        }
    }

    /// <summary>
    /// The catalogue's star at a place on the frame, within <see cref="LeastMatchPx"/> or <paramref name="fwhm"/>: the one of the
    /// nearest found star where that has one, else the nearest that was not found. Null for none.
    /// </summary>
    public FrameStar? CatalogueAt(float x, float y, float fwhm)
    {
        var reach = float.IsFinite(fwhm) ? MathF.Max(LeastMatchPx, fwhm) : LeastMatchPx;
        var bestSq = reach * reach;
        FrameStar? best = null;
        foreach (var star in Found.AsSpan())
        {
            if (DistanceSq(star.X, star.Y) is var sq && sq <= bestSq)
            {
                (best, bestSq) = (star.Catalogue, sq);
            }
        }
        foreach (var star in CatalogueOnly.AsSpan())
        {
            if (DistanceSq(star.X, star.Y) is var sq && sq <= bestSq)
            {
                (best, bestSq) = (star, sq);
            }
        }
        return best;

        float DistanceSq(float starX, float starY) => ((starX - x) * (starX - x)) + ((starY - y) * (starY - y));
    }

    private static (int X, int Y) CellOf(float x, float y, float reach) => ((int)MathF.Floor(x / reach), (int)MathF.Floor(y / reach));
}
