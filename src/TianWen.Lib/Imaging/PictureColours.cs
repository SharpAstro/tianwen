namespace TianWen.Lib.Imaging;

/// <summary>
/// How a picture of a colour master gets its colours when it is stretched to be looked at (#3062): a choice the person makes once,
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
    /// Hydrogen and oxygen taken apart, each colour stretched by itself, the oxygen made as bright as the hydrogen and the three colours then mixed
    /// of the two: a look, and no measurement. In the palette <see cref="LinePalette.Foraxx"/>, as <see cref="StretchMode.Foraxx"/> draws it.
    /// </summary>
    Foraxx,

    /// <summary>As <see cref="Foraxx"/>, in the palette <see cref="LinePalette.RedTeal"/>.</summary>
    RedTeal,

    /// <summary>As <see cref="Foraxx"/>, in the palette <see cref="LinePalette.OrangeAzure"/>.</summary>
    OrangeAzure,

    /// <summary>As <see cref="Foraxx"/>, in the palette <see cref="LinePalette.GoldBlue"/>.</summary>
    GoldBlue,
}

/// <summary>What a choice of colours is called in a FITS header.</summary>
public static class PictureColoursExtensions
{
    /// <summary>
    /// The card that says how a master's picture is coloured: <c>MEASURED</c>, <c>SEPARATE</c>, or a palette by its name, <c>FORAXX</c>, <c>REDTEAL</c>,
    /// <c>ORANGEAZURE</c> or <c>GOLDBLUE</c>. Absent where nothing was chosen.
    /// </summary>
    public const string Card = "COLOURS";

    extension(PictureColours colours)
    {
        /// <summary>What <see cref="Card"/> says, or null for a choice that was not made and so is not stated.</summary>
        public string? CardValue => colours switch
        {
            PictureColours.Measured => "MEASURED",
            PictureColours.Separate => "SEPARATE",
            PictureColours.Foraxx => "FORAXX",
            PictureColours.RedTeal => "REDTEAL",
            PictureColours.OrangeAzure => "ORANGEAZURE",
            PictureColours.GoldBlue => "GOLDBLUE",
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
            "REDTEAL" => PictureColours.RedTeal,
            "ORANGEAZURE" => PictureColours.OrangeAzure,
            "GOLDBLUE" => PictureColours.GoldBlue,
            _ => PictureColours.Auto,
        };
    }
}
