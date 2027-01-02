using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Imaging.Workbench;

// Every settings property is settable and carries its default: the JSON source generator gives an absent init-only
// property its type's default, not the declared one. A setting left out of an edit must be its default.

/// <summary>The settings of <see cref="CropOperation"/>: a rectangle, or the rule that finds one.</summary>
public sealed record CropSettings
{
    /// <summary>Find the rectangle by the coverage scan (<c>image autocrop</c>) in place of the four numbers. The
    /// rule is carried, not its answer: it is resolved against the image each time the step is made.</summary>
    public bool Auto { get; set; }

    /// <summary>Left edge of the rectangle, in pixels from the left.</summary>
    public int X { get; set; }

    /// <summary>Top edge of the rectangle, in pixels from the top.</summary>
    public int Y { get; set; }

    /// <summary>Width of the rectangle in pixels.</summary>
    public int Width { get; set; }

    /// <summary>Height of the rectangle in pixels.</summary>
    public int Height { get; set; }

    /// <summary>With <see cref="Auto"/>: the fraction of the axis an edge the scan refused loses (<c>--trim-declined</c>).</summary>
    public double TrimDeclined { get; set; } = CropOperation.DefaultTrimDeclined;

    /// <summary>With <see cref="Auto"/>: the fraction of each axis taken off every edge after the scan (<c>--margin</c>).</summary>
    public double Margin { get; set; }
}

/// <summary>The settings of <see cref="LinearFitOperation"/>.</summary>
public sealed record LinearFitSettings
{
    /// <summary>Pixels at or above this fraction of either image's peak carry no weight (<c>--reject-high</c>).</summary>
    public double RejectHigh { get; set; } = LinearFit.DefaultRejectHigh;
}

/// <summary>The settings of <see cref="GradientOperation"/>.</summary>
public sealed record GradientSettings
{
    /// <summary>Which extractor runs (<c>--backend</c>).</summary>
    public GradientBackend Backend { get; set; } = GradientBackend.Auto;

    /// <summary>Classical only: the polynomial's degree (<c>--degree</c>).</summary>
    public int Degree { get; set; } = BackgroundExtractionOptions.Default.PolynomialDegree;

    /// <summary>Classical only: the block-mean factor of the working grid (<c>--downsample</c>).</summary>
    public int Downsample { get; set; } = BackgroundExtractionOptions.Default.Downsample;

    /// <summary>Classical only: add the inpainted low-pass surface on the polynomial's residual (<c>--surface</c>).</summary>
    public bool Surface { get; set; }

    /// <summary>Classical only: divide by the background where the default subtracts it (<c>--divide</c>).</summary>
    public bool Divide { get; set; }

    /// <summary>Classical only: regions the fit must not sample (<c>--exclude</c>), each a polygon of at least three
    /// vertices in full-image pixels, written x, y, x, y and so on.</summary>
    public ImmutableArray<ImmutableArray<float>> Exclusions { get; set; } = [];
}

/// <summary>The settings of an operation that has none: its inputs say all there is to say.</summary>
public sealed record NoSettings;

/// <summary>The settings of <see cref="AddLineOperation"/>.</summary>
public sealed record AddLineSettings
{
    /// <summary>The continuum scale between the line and the broadband master (<c>--scale</c>), as <c>image continuum
    /// --dry-run</c> says it on the masters WITH their stars. There is no default: the step is refused without it.</summary>
    public double? Scale { get; set; }

    /// <summary>How much of the pure line goes in, in the broadband's own units (<c>--weight</c>).</summary>
    public double Weight { get; set; } = 1.0;
}

/// <summary>The settings of <see cref="LrgbOperation"/>.</summary>
public sealed record LrgbSettings
{
    /// <summary>The blur in pixels a channel keeps its own colour above (<c>--colour-sigma</c>).</summary>
    public float ColourSigma { get; set; } = LuminanceDetail.DefaultColourSigma;
}

/// <summary>The settings of <see cref="FillDigsOperation"/>.</summary>
public sealed record FillDigsSettings
{
    /// <summary>Leave the filled plate where it stands over the input (<c>--keep-overshoot</c>).</summary>
    public bool KeepOvershoot { get; set; }
}

/// <summary>The settings of <see cref="WhiteBalanceOperation"/>.</summary>
public sealed record WhiteBalanceSettings
{
    /// <summary>An SPCC white balance as three numbers (red, green, blue) (<c>--white-balance</c>), as the enhance's
    /// <see cref="EnhanceSettings.WhiteBalance"/>; empty is the one the master's WB cards state, else one measured from its stars.</summary>
    public ImmutableArray<float> WhiteBalance { get; set; } = [];

    /// <summary>What the balance holds to be white (<c>--white</c>); null goes by the filter (<see cref="ColourWhite.For"/>). A balance the
    /// master states is brought to it.</summary>
    public ColourWhite? White { get; set; }

    /// <summary>Go on with the colours as they are where there is no balance to apply, rather than stop with the reason
    /// (<c>--optional</c>).</summary>
    public bool Optional { get; set; }
}

/// <summary>The settings of <see cref="SeparateLinesOperation"/>.</summary>
public sealed record SeparateLinesSettings
{
    /// <summary>Go on with the picture as it is where it is not known what its colours see of each other's line, rather than stop with the reason
    /// (<c>--optional</c>).</summary>
    public bool Optional { get; set; }
}

/// <summary>The settings of <see cref="ScnrOperation"/>.</summary>
public sealed record ScnrSettings
{
    /// <summary>What green is taken down to: the mean of red and blue (average, the enhance's), or the larger of them
    /// (maximum, which takes more) (<c>--mode</c>).</summary>
    public ScnrMode Mode { get; set; } = ScnrMode.Average;

    /// <summary>How much of the way green goes, from above 0 to 1 (<c>--amount</c>).</summary>
    public float Amount { get; set; } = 1f;
}

/// <summary>The settings of <see cref="ResizeOperation"/>: exactly one of the four says the new size.</summary>
public sealed record ResizeSettings
{
    /// <summary>The new size as a share of the old: 0.5 is half as wide and half as high (<c>--scale</c>).</summary>
    public double Scale { get; set; }

    /// <summary>The new width in pixels; the height follows (<c>--width</c>).</summary>
    public int Width { get; set; }

    /// <summary>The new height in pixels; the width follows (<c>--height</c>).</summary>
    public int Height { get; set; }

    /// <summary>Average every block of this many by this many pixels into one, as a camera bins (<c>--bin</c>).</summary>
    public int Bin { get; set; }
}

/// <summary>The settings of <see cref="RotateOperation"/>: a flip, then an angle or north up.</summary>
public sealed record RotateSettings
{
    /// <summary>How far to turn, in degrees clockwise (<c>--angle</c>).</summary>
    public double Angle { get; set; }

    /// <summary>Which way the image is mirrored before it is turned (<c>--flip</c>).</summary>
    public ImageFlip Flip { get; set; } = ImageFlip.None;

    /// <summary>Turn the image so north is up, in place of an angle (<c>--north-up</c>).</summary>
    public bool NorthUp { get; set; }
}

/// <summary>The settings of <see cref="SaturateOperation"/>.</summary>
public sealed record SaturateSettings
{
    /// <summary>How strong the colours are made (<c>--amount</c>): 1 leaves them, 0 makes the image grey.</summary>
    public float Amount { get; set; } = 1.5f;

    /// <summary>Change the sky and the star cores too (<c>--everywhere</c>).</summary>
    public bool Everywhere { get; set; }
}

/// <summary>The settings of <see cref="NormalizeLinesOperation"/>.</summary>
public sealed record NormalizeLinesSettings
{
    /// <summary>How far the other lines are brought to hydrogen's brightness (<c>--strength</c>): 1 all the way.</summary>
    public double Strength { get; set; } = 1.0;

    /// <summary>The colour that holds hydrogen, which the others are measured by (<c>--hydrogen</c>): red behind a colour camera's filter.</summary>
    public ColourChannel Hydrogen { get; set; } = ColourChannel.Red;
}

/// <summary>The settings of <see cref="PaletteOperation"/>.</summary>
public sealed record PaletteSettings
{
    /// <summary>The colours that hydrogen and oxygen get (<c>--palette</c>).</summary>
    public LinePalette Palette { get; set; } = LinePalette.Foraxx;
}

/// <summary>The settings of <see cref="CompressHighlightsOperation"/>; the defaults are the enhance's step's.</summary>
public sealed record CompressHighlightsSettings
{
    /// <summary>How far the brightest parts come down (<c>--amount</c>): at 1, white ends halfway between the knee and white.</summary>
    public double Amount { get; set; } = 1.0;

    /// <summary>Where it starts (<c>--knee</c>): everything darker stays as it is.</summary>
    public double Knee { get; set; } = 0.7;
}

/// <summary>The settings of <see cref="ReduceBackgroundOperation"/>; the defaults are the enhance's step's.</summary>
public sealed record ReduceBackgroundSettings
{
    /// <summary>The share of its brightness the sky keeps (<c>--keep</c>).</summary>
    public double Keep { get; set; } = 0.36;

    /// <summary>How bright the sky is now (<c>--sky</c>); null for the brightness most pixels have.</summary>
    public double? Sky { get; set; }
}

/// <summary>The settings of <see cref="DarkenDustOperation"/>.</summary>
public sealed record DarkenDustSettings
{
    /// <summary>How much deeper the dark structures get (<c>--amount</c>): 1 makes a dust lane about twice as deep.</summary>
    public float Amount { get; set; } = 1f;

    /// <summary>The widest structure that is made darker, in pixels (<c>--widest</c>), of which one a quarter as wide or less counts in full; null for a sixth of the image's shorter side.</summary>
    public int? Widest { get; set; }
}

/// <summary>The settings of <see cref="MixOperation"/>.</summary>
public sealed record MixSettings
{
    /// <summary>How the two images are put together (<c>--form</c>).</summary>
    public MixForm Form { get; set; } = MixForm.Average;

    /// <summary>How much of it (<c>--amount</c>); null for all of it, or half for an average.</summary>
    public float? Amount { get; set; }
}

/// <summary>The settings of <see cref="StretchOperation"/>.</summary>
public sealed record StretchSettings
{
    /// <summary>How bright the sky is made, from above 0 to below 1 (<c>--background</c>): the median each channel is brought to.</summary>
    public float Background { get; set; } = 0.25f;
}

/// <summary>The settings of <see cref="BlendOperation"/>.</summary>
public sealed record BlendSettings
{
    /// <summary>How bright the comet goes on (<c>--gain</c>): 1 adds its light above its own sky, scaled per channel by the stars' sky over the comet's sky, with the sky noise gated from one to three sigma of the comet's sky.</summary>
    public float Gain { get; set; } = 1f;
}

/// <summary>The settings of <see cref="DeblurOperation"/>.</summary>
public sealed record DeblurSettings
{
    /// <summary>The brightest input pixel goes to the deblurrer at 1/headroom of its ceiling (<c>--headroom</c>).</summary>
    public float Headroom { get; set; } = NarrowbandCombination.DefaultDeblurHeadroom;
}

/// <summary>The settings of <see cref="DenoiseOperation"/>.</summary>
public sealed record DenoiseSettings
{
    /// <summary>Strength in 0 to 1 (<c>--strength</c>); left out, the denoiser's own.</summary>
    public float? Strength { get; set; }
}

/// <summary>The settings of <see cref="RemoveStarsOperation"/>.</summary>
public sealed record RemoveStarsSettings
{
    /// <summary>Keep the brightest part of each galaxy or nebula out of the stars (off: <c>--no-protect-cores</c>).</summary>
    public bool ProtectCores { get; set; } = true;

    /// <summary>The star catalogue asked for the stars inside a protected core (<c>--core-catalogue</c>).</summary>
    public CoreCatalogueChoice Catalogue { get; set; } = CoreCatalogueChoice.Auto;

    /// <summary>
    /// Take the giant stars out by measurement before TianWen's own model sees the photo (<see cref="StarRemoval.GiantStarRemoval"/>;
    /// off: <c>--no-giant-step</c>). The model leaves a stump of a star as bright as Antares.
    /// </summary>
    public bool RemoveGiants { get; set; } = true;

    /// <summary>Fill the holes TianWen's own models dig under the stars they take (off: <c>--no-fill-digs</c>).</summary>
    public bool FillDigs { get; set; } = true;

    /// <summary>Leave the plate as the remover wrote it (<c>--keep-overshoot</c>).</summary>
    public bool KeepOvershoot { get; set; }

    /// <summary>
    /// Take the discs round the bright stars off the finished plate and off the stars, whichever of the two the remover left them in (<see cref="StarRemoval.HaloRemoval"/>, #1659;
    /// on: <c>--remove-halos</c>): flat, round light with an edge, as a filter throws it. Plate plus stars is then the input without its halos.
    /// Left out of the settings' text while off, so a step that does not ask for it keeps the key it had before there was this setting.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RemoveHalos { get; set; }

    /// <summary>
    /// Give TianWen's own model the noise the stack MEASURED beside each master (its standard-error sidecar, E16c step 2's S5, #2831):
    /// its conditioning plane is read from that where the sidecar exists, each pixel held at or under the plane's estimate there,
    /// and estimated from the frame where there is none. The estimate reads the frame with its stars in, which on a crowded field
    /// states 1.1 to 2 times the noise between the stars (#1786), and a model told the noise is that high leaves faint stars as
    /// grain. On by default (the owner, 2026-12-18); <c>--no-measured-noise</c> turns it off.
    /// </summary>
    public bool MeasuredNoise { get; set; } = true;
}

/// <summary>The channel a colour composition's linear fit puts the others on.</summary>
public enum CombineLinearFit
{
    /// <summary>Green, as a rule.</summary>
    Green,

    /// <summary>Red.</summary>
    Red,

    /// <summary>Blue.</summary>
    Blue,

    /// <summary>The masters are left as they are.</summary>
    None,
}

/// <summary>The settings of <see cref="CombineOperation"/>: which steps of the recipe run, and their numbers.</summary>
public sealed record CombineSettings
{
    /// <summary>The channel red, green and blue are put on the scale of first (<c>--linear-fit</c>).</summary>
    public CombineLinearFit LinearFit { get; set; } = CombineLinearFit.Green;

    /// <summary>Deblur every master before its stars are removed (<c>--deblur</c>).</summary>
    public bool Deblur { get; set; }

    /// <summary>Blur every sharper master to the widest one's star width, for the colour only (<c>--match-psf</c>).</summary>
    public bool MatchPsf { get; set; }

    /// <summary>Stars out before the line goes in, and back last (<c>--starless</c>).</summary>
    public bool Starless { get; set; }

    /// <summary>With <see cref="Starless"/>: the star catalogue asked for the stars inside a protected core (<c>--core-catalogue</c>).</summary>
    public CoreCatalogueChoice Catalogue { get; set; } = CoreCatalogueChoice.Auto;

    /// <summary>The continuum scale against red as given (<c>--ha-scale</c>); left out, it is measured.</summary>
    public double? LineScale { get; set; }

    /// <summary>How much of the pure line goes into red, in red's own units (<c>--ha-weight</c>).</summary>
    public double LineWeight { get; set; } = 1.0;

    /// <summary>Give every channel the synthetic luminance's detail (<c>--lrgb</c>).</summary>
    public bool Lrgb { get; set; }

    /// <summary>With <see cref="Lrgb"/>: the blur in pixels the channels keep their own colour above (<c>--colour-sigma</c>).</summary>
    public float ColourSigma { get; set; } = LuminanceDetail.DefaultColourSigma;

    /// <summary>Denoise the starless planes (<c>--denoise</c>); needs <see cref="Starless"/>.</summary>
    public bool Denoise { get; set; }

    /// <summary>The strength for the planes that carry the detail (<c>--denoise-strength</c>); left out, the denoiser's own.</summary>
    public float? DenoiseStrength { get; set; }

    /// <summary>The strength for the colour when a luminance carries the detail (<c>--colour-denoise-strength</c>).</summary>
    public float ColourDenoiseStrength { get; set; } = 0.5f;
}

/// <summary>The settings of <see cref="ProtectCoresOperation"/>.</summary>
public sealed record ProtectCoresSettings
{
    /// <summary>The star catalogue asked for the stars inside a protected core (<c>--core-catalogue</c>).</summary>
    public CoreCatalogueChoice Catalogue { get; set; } = CoreCatalogueChoice.Auto;
}

/// <summary>Which measured scale a continuum subtraction uses.</summary>
public enum ContinuumMethod
{
    /// <summary>The least-deviation residual over the continuum's signal.</summary>
    Flattest,

    /// <summary>The stars' median flux ratio.</summary>
    Photometric,
}

/// <summary>The settings of <see cref="ContinuumOperation"/>.</summary>
public sealed record ContinuumSettings
{
    /// <summary>Subtract with this scale rather than a measured one (<c>--scale</c>).</summary>
    public double? Scale { get; set; }

    /// <summary>Which measured scale to subtract with (<c>--method</c>). Both are always reported.</summary>
    public ContinuumMethod Method { get; set; } = ContinuumMethod.Flattest;

    /// <summary>A continuum pixel carries the flattest fit only this many of its noise above its median (<c>--significance</c>).</summary>
    public double Significance { get; set; } = ContinuumSubtractor.DefaultSignificance;
}

// The canonical form of an operation's settings, which a step's key is made from: one line, every setting written (but one
// that came after results were stored and says so, left out at its default so their keys stay), camelCase, enums as words. A member the settings do not have is refused: a misspelt setting would otherwise run at
// its default and say nothing.
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(CropSettings))]
[JsonSerializable(typeof(LinearFitSettings))]
[JsonSerializable(typeof(GradientSettings))]
[JsonSerializable(typeof(EnhanceSettings))]
[JsonSerializable(typeof(NoSettings))]
[JsonSerializable(typeof(AddLineSettings))]
[JsonSerializable(typeof(LrgbSettings))]
[JsonSerializable(typeof(FillDigsSettings))]
[JsonSerializable(typeof(ScnrSettings))]
[JsonSerializable(typeof(ResizeSettings))]
[JsonSerializable(typeof(RotateSettings))]
[JsonSerializable(typeof(SaturateSettings))]
[JsonSerializable(typeof(SeparateLinesSettings))]
[JsonSerializable(typeof(NormalizeLinesSettings))]
[JsonSerializable(typeof(PaletteSettings))]
[JsonSerializable(typeof(CompressHighlightsSettings))]
[JsonSerializable(typeof(DarkenDustSettings))]
[JsonSerializable(typeof(ReduceBackgroundSettings))]
[JsonSerializable(typeof(MixSettings))]
[JsonSerializable(typeof(WhiteBalanceSettings))]
[JsonSerializable(typeof(ContinuumSettings))]
[JsonSerializable(typeof(ProtectCoresSettings))]
[JsonSerializable(typeof(DeblurSettings))]
[JsonSerializable(typeof(DenoiseSettings))]
[JsonSerializable(typeof(RemoveStarsSettings))]
[JsonSerializable(typeof(CombineSettings))]
[JsonSerializable(typeof(SolveSettings))]
[JsonSerializable(typeof(PlanetaryStackSettings))]
[JsonSerializable(typeof(PlanetaryComposeSettings))]
[JsonSerializable(typeof(PlanetarySharpenSettings))]
[JsonSerializable(typeof(StackSettings))]
[JsonSerializable(typeof(GradeSettings))]
[JsonSerializable(typeof(CalibrateSettings))]
[JsonSerializable(typeof(StretchSettings))]
[JsonSerializable(typeof(BlendSettings))]
[JsonSerializable(typeof(CometStackSettings))]
[JsonSerializable(typeof(ImmutableArray<FrameReassignment>))]
public sealed partial class OperationSettingsJsonContext : JsonSerializerContext
{
}

/// <summary>How an operation writes its command line (the plan's rule 3).</summary>
public static class StepCommandLine
{
    /// <summary>The program every step's command line starts with.</summary>
    public const string Program = "tianwen";

    /// <summary>A number as an option takes it, whatever the computer's language.</summary>
    public static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <inheritdoc cref="Number(double)"/>
    public static string Number(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <inheritdoc cref="Number(double)"/>
    public static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The command as a person reads and pastes it: an argument holding a space or a semicolon is quoted.</summary>
    public static string Display(IEnumerable<string> arguments)
        => string.Join(' ', arguments.Select(static argument =>
            argument.Length == 0 || argument.AsSpan().IndexOfAny(' ', ';', '&') >= 0 ? $"\"{argument}\"" : argument));
}
