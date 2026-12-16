using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>What <see cref="StarColours.FromWellMeasured"/> did.</summary>
/// <param name="Catalogue">The catalogue, its badly measured stars in another star's colour.</param>
/// <param name="Recoloured">How many took one.</param>
/// <param name="Donors">How many stars gave theirs; 0 where there were too few and nothing changed.</param>
public readonly record struct StarColourReading(ImmutableArray<FittedStar> Catalogue, int Recoloured, int Donors);

/// <summary>
/// The colours drawn stars have (#1241). A faint star's amplitude is fitted in each channel on its own, so its colour carries the
/// noise of three fits: on 13 masters the middle 80 % of the stars under 8 sigma spans 1.2 to 3 times the range of the stars over 30
/// in blue to green, and up to 13 % of them have a channel under a tenth of the brightest, where nearly none of the bright ones do.
/// Drawn as fitted, that noise is the star's true colour and the tile's own noise comes on top: tiny pink, red and green stars no
/// photo holds. A star found only on the second pass, in what a brighter neighbour's subtraction left, carries that neighbour's
/// residue as its colour however bright it is: such stars are 3 to 14 % of the bright ones and 32 to 100 % of the bright ones with
/// a channel missing. The colours of the stars measured well say what colours the field has.
/// </summary>
public static class StarColours
{
    /// <summary>From this significance a star's colour is its own: the spread stops falling there.</summary>
    public const double WellMeasuredFrom = 30.0;

    /// <summary>Fewer well measured stars than this say nothing about a field's colours, and nothing is changed.</summary>
    public const int MinDonors = 50;

    /// <summary>The colours come from the faintest this share of the well measured stars (never fewer than <see cref="MinDonors"/>):
    /// a field's brightest stars are bluer than its faint ones.</summary>
    public const double DonorShare = 0.25;

    /// <summary>
    /// Gives every unsaturated star of <paramref name="catalogue"/> under <see cref="WellMeasuredFrom"/>, or found on the second pass,
    /// the channel balance of one of its well measured stars, drawn from <paramref name="rng"/>, at its own light summed over the channels. A mono catalogue, and
    /// one with too few well measured stars, comes back as it is.
    /// </summary>
    public static StarColourReading FromWellMeasured(ImmutableArray<FittedStar> catalogue, int channels, Random rng)
    {
        var donors = catalogue
            .Where(s => IsDrawn(s, channels) && IsWellMeasured(s) && s.ChannelAmplitudes.All(static a => a > 0f))
            .OrderBy(static s => s.Significance)
            .ToArray();
        if (channels < 2 || donors.Length < MinDonors)
        {
            return new StarColourReading(catalogue, 0, 0);
        }
        donors = donors[..Math.Max(MinDonors, (int)(donors.Length * DonorShare))];
        var stars = catalogue.ToBuilder();
        var recoloured = 0;
        for (var i = 0; i < stars.Count; i++)
        {
            var s = stars[i];
            if (!IsDrawn(s, channels) || IsWellMeasured(s) || s.ChannelAmplitudes.Sum() is not (> 0f and var light))
            {
                continue;
            }
            var donor = donors[rng.Next(donors.Length)].ChannelAmplitudes;
            var scale = light / donor.Sum();
            stars[i] = s with { ChannelAmplitudes = [.. donor.Select(a => a * scale)] };
            recoloured++;
        }
        return new StarColourReading(stars.ToImmutable(), recoloured, donors.Length);
    }

    private static bool IsWellMeasured(FittedStar s) => s.Significance >= WellMeasuredFrom && !s.SecondPass;

    private static bool IsDrawn(FittedStar s, int channels)
        => s is { Outcome: StarFitOutcome.Subtracted, Saturated: false, Model: StarFitModel.Moffat } && s.ChannelAmplitudes.Length == channels
            && s.ChannelAmplitudes.All(float.IsFinite);
}
