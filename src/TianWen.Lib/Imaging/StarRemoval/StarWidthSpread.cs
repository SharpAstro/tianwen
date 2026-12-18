using System;
using System.Collections.Immutable;
using System.Linq;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// Each drawn star at a width of its own (#2824, docs/plans/star-remover-training.md, "Drawn star widths"): a factor
/// on its field width, log-normal about 1 and held within [1 / <see cref="MaxFactor"/>, <see cref="MaxFactor"/>], the same
/// for all its colours, its light kept (its peak divided by the factor squared, its halo table scaled with it). Without it
/// every star of a tile is drawn at one width while the knots a remover must keep start at
/// <see cref="NarrowestKnotWidths"/> field widths, and the control learned the line between them: a faint star 1.1 times
/// as wide as the stars around it was left 33 to 55 % of the time, at 1.3 times 67 to 92 % (against 20 to 34 % as drawn).
/// A real frame's stars span about 0.87 to 1.20 times its median width (the field's edges, their brightness, the colours).
/// The rig's outer halo (<see cref="OuterHalo"/>) is the scattered light of the optics, not the star's width, and is not
/// widened; it dims with the peak.
/// </summary>
public sealed record StarWidthSpread
{
    /// <summary>The narrowest synthetic knot, in field widths (a round knot's least, <see cref="SyntheticBackground"/>):
    /// a spread reaches under it, so a drawn star never stands where a knot the target keeps does.</summary>
    public const double NarrowestKnotWidths = 1.6;

    /// <param name="sigma">The natural log's spread, in (0, 0.5].</param>
    /// <param name="maxFactor">The widest a star is drawn, in field widths, in (1, <see cref="NarrowestKnotWidths"/>); the
    /// narrowest is its inverse.</param>
    public StarWidthSpread(double sigma, double maxFactor)
    {
        if (!(sigma > 0.0 && sigma <= 0.5))
        {
            throw new ArgumentOutOfRangeException(nameof(sigma), sigma, "a width spread's sigma is in (0, 0.5]");
        }
        if (!(maxFactor > 1.0 && maxFactor < NarrowestKnotWidths))
        {
            throw new ArgumentOutOfRangeException(nameof(maxFactor), maxFactor, $"a width spread's widest factor is in (1, {NarrowestKnotWidths}), under the narrowest knot");
        }
        Sigma = sigma;
        MaxFactor = maxFactor;
    }

    /// <summary>The natural log's spread.</summary>
    public double Sigma { get; }

    /// <summary>The widest a star is drawn, in field widths; the narrowest is its inverse.</summary>
    public double MaxFactor { get; }

    /// <summary>One star's factor, two numbers from <paramref name="rng"/>.</summary>
    public double Draw(Random rng)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = rng.NextDouble();
        var z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        var limit = Math.Log(MaxFactor);
        return Math.Exp(Math.Clamp(Sigma * z, -limit, limit));
    }

    /// <summary><paramref name="profiles"/> drawn <paramref name="factor"/> times as wide (the halo table follows the width).</summary>
    public static ImmutableArray<StarProfile> Widen(ImmutableArray<StarProfile> profiles, double factor)
        => factor == 1.0 ? profiles : [.. profiles.Select(p => p with { FwhmPx = p.FwhmPx * factor })];

    /// <summary>The peaks that keep a star's light at <paramref name="factor"/> times its width.</summary>
    public static ImmutableArray<double> KeepLight(ImmutableArray<double> amplitudes, double factor)
        => factor == 1.0 ? amplitudes : [.. amplitudes.Select(a => a / (factor * factor))];
}
