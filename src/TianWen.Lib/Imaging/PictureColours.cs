using System;

namespace TianWen.Lib.Imaging;

/// <summary>
/// How a picture of a colour master gets its colours when it is stretched to be looked at (#534): a choice the person makes once,
/// with <c>tianwen stack --colours</c>, and the master then states in its header (<see cref="PictureColoursExtensions.Card"/>), so the
/// viewer, the workbench and a later render draw it the same way. It is about the picture only and never touches the linear pixels.
/// </summary>
/// <remarks>
/// Resolved to a <see cref="StretchMode"/> by <see cref="StretchModeExtensions.ResolveAuto"/>, the one place that does, and only where the
/// stretch is <see cref="StretchMode.Auto"/>: a stretch chosen by hand is what the person sees.
/// </remarks>
public enum PictureColours
{
    /// <summary>Nothing was chosen: the balance measured from the stars where there is one, else every colour by itself.</summary>
    Auto,

    /// <summary>
    /// The balance measured from the stars and ONE stretch for all colours (<see cref="StretchMode.Linked"/>), so what the balance says of
    /// a nebula's colour is what is seen.
    /// </summary>
    Measured,

    /// <summary>
    /// Each colour stretched by itself (<see cref="StretchMode.Unlinked"/>): the sky and the faint light of every colour come up equally
    /// far, which cancels any balance.
    /// </summary>
    Separate,

    /// <summary>
    /// Each colour stretched by itself and green then mixed from hydrogen and oxygen pixel by pixel (<see cref="StretchMode.Foraxx"/>): a
    /// look, and no measurement.
    /// </summary>
    Foraxx,
}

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

/// <summary>What the two choices are called in a FITS header, and what they come to.</summary>
public static class PictureColoursExtensions
{
    /// <summary>The card that says how a master's picture is coloured: <c>MEASURED</c>, <c>SEPARATE</c> or <c>FORAXX</c>. Absent where nothing was chosen.</summary>
    public const string Card = "COLOURS";

    /// <summary>The card beside the gains of a balance measured from stars that says what they hold to be white: <c>GALAXY</c> or <c>SUN</c>.
    /// Absent is the galaxy.</summary>
    public const string WhiteCard = "WBWHITE";

    extension(PictureColours colours)
    {
        /// <summary>What <see cref="Card"/> says, or null for a choice that was not made and so is not stated.</summary>
        public string? CardValue => colours switch
        {
            PictureColours.Measured => "MEASURED",
            PictureColours.Separate => "SEPARATE",
            PictureColours.Foraxx => "FORAXX",
            _ => null,
        };
    }

    extension(PictureColours)
    {
        /// <summary>The choice <see cref="Card"/> states; <see cref="PictureColours.Auto"/> for an absent card and for a word nobody here wrote.</summary>
        public static PictureColours FromCard(string? card) => card?.Trim().ToUpperInvariant() switch
        {
            "MEASURED" => PictureColours.Measured,
            "SEPARATE" => PictureColours.Separate,
            "FORAXX" => PictureColours.Foraxx,
            _ => PictureColours.Auto,
        };
    }

    extension(ColourWhite white)
    {
        /// <summary>What a command line says (<c>--white</c>).</summary>
        public string Option => white is ColourWhite.SunLikeStar ? "sun" : "galaxy";

        /// <summary>What <see cref="WhiteCard"/> says.</summary>
        public string CardValue => white is ColourWhite.SunLikeStar ? "SUN" : "GALAXY";

        /// <summary>What a person reads.</summary>
        public string Words => white is ColourWhite.SunLikeStar ? "a star like the Sun" : "an average spiral galaxy";
    }

    extension(ColourWhite)
    {
        /// <summary>
        /// The white <see cref="WhiteCard"/> states: the galaxy for an absent card, since every balance written before the card was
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
