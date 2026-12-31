using System;

namespace TianWen.Lib.Imaging;

/// <summary>What a colour balance measured from stars holds to be white.</summary>
public enum ColourWhite
{
    /// <summary>
    /// The light of an average spiral galaxy, all its stars together: PixInsight's and Siril's default, and the one every balance was
    /// measured against before a file said which (<see cref="ColorCalibration.Tycho2ColorCalibration.WhiteReference.AverageSpiralGalaxy"/>).
    /// </summary>
    AverageSpiralGalaxy,

    /// <summary>
    /// A star like the Sun. Through a filter that passes emission lines only it shows equally strong lines about equally bright, where the
    /// redder galaxy shows hydrogen a sixth too faint (<see cref="ColorCalibration.Tycho2ColorCalibration.WhiteReference.SunG2V"/>).
    /// </summary>
    SunLikeStar,
}

/// <summary>What the white of a balance is called: in a FITS header, on a command line and to a person.</summary>
public static class ColourWhiteExtensions
{
    /// <summary>The card beside the gains of a balance measured from stars that says what they hold to be white: <c>GALAXY</c> or <c>SUN</c>.
    /// Absent is the galaxy.</summary>
    public const string Card = "WBWHITE";

    extension(ColourWhite white)
    {
        /// <summary>What a command line says (<c>--white</c>).</summary>
        public string Option => white is ColourWhite.SunLikeStar ? "sun" : "galaxy";

        /// <summary>What <see cref="Card"/> says.</summary>
        public string CardValue => white is ColourWhite.SunLikeStar ? "SUN" : "GALAXY";

        /// <summary>What a person reads.</summary>
        public string Words => white is ColourWhite.SunLikeStar ? "a star like the Sun" : "an average spiral galaxy";
    }

    extension(ColourWhite)
    {
        /// <summary>
        /// The white <see cref="Card"/> states: the galaxy for an absent card, since every balance written before the card was
        /// measured against it.
        /// </summary>
        public static ColourWhite FromCard(string? card)
            => string.Equals(card?.Trim(), "SUN", StringComparison.OrdinalIgnoreCase) ? ColourWhite.SunLikeStar : ColourWhite.AverageSpiralGalaxy;

        /// <summary>
        /// The white a balance is measured against where nobody chose one: the galaxy, and a star like the Sun behind a filter that passes
        /// emission lines only (<paramref name="lineSelective"/>).
        /// </summary>
        public static ColourWhite For(bool lineSelective) => lineSelective ? ColourWhite.SunLikeStar : ColourWhite.AverageSpiralGalaxy;
    }
}
