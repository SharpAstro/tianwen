using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>A spot in a giant's glare that was looked at as a small star.</summary>
/// <param name="Dx">How far right of the giant it stands, pixels.</param>
/// <param name="Dy">How far below the giant it stands, pixels.</param>
/// <param name="Share">Its height as a share of the giant's round light there, all colours together.</param>
/// <param name="IsStar">Whether it was taken for one.</param>
internal readonly record struct WeighedSpot(double Dx, double Dy, double Share, bool IsStar);

/// <summary>
/// The spots that a photo's telescope draws at the same place beside every bright star.
/// </summary>
/// <remarks>
/// A knot in a telescope's own thin spikes is as short and as round as a small star, and where its giant is strong enough it was taken for one and put
/// back: a blue-green dot 16 px right of and 17 px below eight giants on two photos of the Pleiades, where no star list has a star. Beside one giant
/// nothing tells it from a star. Beside several it stands at the same place and is the same share of the giant's light, and neither is so of stars.
/// Beside a few more of them the same spike had its knot some pixels further out.
/// </remarks>
internal sealed class SharedSpots
{
    // One place, pixels: a fitted spot's middle is known to a pixel, and so is its giant's.
    private const double SamePx = 1.5;

    // The spots are the same share of their giants' light, give or take this many times. One of the same place with more is a star that stands there.
    private const double AlikeTimes = 2.5;

    // The same spike has its knot this many times nearer or further out at the most. On those two photos it was up to 1.4 times, beside four giants; and of the
    // 85 spots there that are stars by Gaia's list none lies on it.
    private const double AlongTimes = 1.5;

    /// <summary>It takes so many giants with a spot there.</summary>
    public const int FewestGiants = 4;

    // And so many times as many as stars by chance would give in a crowded field.
    private const double TimesChance = 4;

    private readonly ImmutableArray<(double Dx, double Dy, double Share)> _places;

    private SharedSpots(ImmutableArray<(double Dx, double Dy, double Share)> places) => _places = places;

    /// <summary>How many places there are.</summary>
    public int Count => _places.Length;

    /// <summary>The places at which the telescope draws a spot; null for a photo without one that was taken for a star.</summary>
    /// <param name="giants">The spots beside each of the photo's giants.</param>
    public static SharedSpots? From(IReadOnlyList<ImmutableArray<WeighedSpot>> giants)
    {
        var all = new List<(int Giant, WeighedSpot Spot)>();
        for (var g = 0; g < giants.Count; g++)
        {
            foreach (var spot in giants[g])
            {
                all.Add((g, spot));
            }
        }
        var places = ImmutableArray.CreateBuilder<(double Dx, double Dy, double Share)>();
        foreach (var (_, spot) in all)
        {
            if (!spot.IsStar)
            {
                continue;
            }
            var alike = all.FindAll(other => IsAt(other.Spot.Dx - spot.Dx, other.Spot.Dy - spot.Dy) && IsAsStrong(other.Spot.Share, spot.Share));
            var have = new HashSet<int>();
            foreach (var (giant, _) in alike)
            {
                have.Add(giant);
            }
            if (have.Count >= FewestGiants && have.Count >= 1 + (TimesChance * ByChance(all, spot)))
            {
                places.Add((MiddleOf(static s => s.Dx), MiddleOf(static s => s.Dy), MiddleOf(static s => s.Share)));
            }

            double MiddleOf(Func<WeighedSpot, double> of) => GiantMath.Median(alike.ConvertAll(other => of(other.Spot)));
        }
        return places.Count > 0 ? new SharedSpots(places.ToImmutable()) : null;
    }

    // How many of the other giants have a spot at one spot's place by chance, as the spots about as far from their giants as it is are spread. Spots are kept
    // only from a giant's glare, which for most ends close by, so neither one spot far out nor the empty ground past the glare says anything of the crowd here.
    private static double ByChance(List<(int Giant, WeighedSpot Spot)> all, WeighedSpot spot)
    {
        var away = FromGiant(spot);
        var (inner, outer) = (away / AlongTimes, away + SamePx);
        var around = 0;
        foreach (var (_, other) in all)
        {
            if (FromGiant(other) is var at && at >= inner && at <= outer)
            {
                around++;
            }
        }
        return around * SamePx * SamePx / ((outer * outer) - (inner * inner));

        static double FromGiant(WeighedSpot of) => Math.Sqrt((of.Dx * of.Dx) + (of.Dy * of.Dy));
    }

    /// <summary>Whether a spot beside a giant is one of them, or a knot of the same spike a little nearer or further out.</summary>
    public bool Has(double dx, double dy, double share)
    {
        foreach (var place in _places)
        {
            var away = Math.Sqrt((place.Dx * place.Dx) + (place.Dy * place.Dy));
            var (along, across) = (((dx * place.Dx) + (dy * place.Dy)) / away, Math.Abs((dx * place.Dy) - (dy * place.Dx)) / away);
            if (across <= SamePx && along <= AlongTimes * away && away <= AlongTimes * along && share <= AlikeTimes * place.Share)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsAt(double dx, double dy) => (dx * dx) + (dy * dy) <= SamePx * SamePx;

    private static bool IsAsStrong(double one, double other) => one <= AlikeTimes * other && other <= AlikeTimes * one;
}
