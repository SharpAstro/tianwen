using System;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Linq;
using TianWen.Lib.Imaging;

namespace TianWen.Cli;

/// <summary>
/// The two options that say how a picture gets its colours, <c>--colours</c> and <c>--white</c>, written once for every verb that has them
/// (<c>stack</c>, <c>image render</c>, <c>image sharpen</c>, <c>image white-balance</c>), so one word means one thing (#3062).
/// </summary>
internal static class PictureColoursOption
{
    /// <summary>How the picture is coloured (<see cref="PictureColours"/>).</summary>
    public static Option<PictureColours> Colours(string more) => new("--colours", "--colors")
    {
        Description = "How the picture is coloured: 'measured' shows the balance measured from the stars, one stretch for all colours, so a nebula "
            + "has the colour the camera saw; 'separate' stretches each colour by itself, which brings the faint light of every colour up equally "
            + "far and cancels any balance. The others are palettes for a filter that passes hydrogen and oxygen, a look and no measurement: the two lines are "
            + "taken apart, made equally bright and coloured, " + Palettes + ". Left out ('auto') it is measured where there is a balance to show, else separate." + more,
        DefaultValueFactory = static _ => PictureColours.Auto,
    };

    /// <summary>Every palette for two lines by the word that asks for it, with what it makes of them.</summary>
    public static string Palettes { get; } = string.Join("; ", LinePalette.All.Select(static palette => $"'{palette.ToString().ToLowerInvariant()}' {palette.Words}"));

    /// <summary>
    /// The stretch <c>image render --viewer</c> sets for <paramref name="colours"/>, which wins over what the file states.
    /// <see cref="PictureColours.Measured"/> with no balance to show draws each colour by itself, as the headless render does; only a choice
    /// left out keeps <paramref name="unchosen"/>.
    /// </summary>
    public static StretchMode ViewerStretch(PictureColours colours, bool hasBalance, StretchMode unchosen) => colours switch
    {
        PictureColours.Separate => StretchMode.Unlinked,
        PictureColours.Measured => hasBalance ? StretchMode.Linked : StretchMode.Unlinked,
        _ => colours.Palette?.Mode ?? unchosen,
    };

    /// <summary>What the balance holds to be white (<see cref="ColourWhite"/>); null where the line leaves it out.</summary>
    public static Option<ColourWhite?> White(string more) => new("--white")
    {
        Description = "What the balance measured from the stars holds to be white: 'galaxy', the light of an average spiral galaxy, or 'sun', a star "
            + "like the Sun. Left out it is the galaxy, and the Sun behind a filter that passes emission lines only." + more,
        HelpName = "galaxy|sun",
        CustomParser = Parse,
    };

    private static ColourWhite? Parse(ArgumentResult result)
    {
        var word = result.Tokens.Count == 1 ? result.Tokens[0].Value : string.Empty;
        if (string.Equals(word, "galaxy", StringComparison.OrdinalIgnoreCase))
        {
            return ColourWhite.AverageSpiralGalaxy;
        }

        if (string.Equals(word, "sun", StringComparison.OrdinalIgnoreCase))
        {
            return ColourWhite.SunLikeStar;
        }

        result.AddError($"--white is galaxy or sun, not '{word}'");
        return null;
    }
}
