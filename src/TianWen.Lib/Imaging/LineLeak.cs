using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.ColorCalibration;

namespace TianWen.Lib.Imaging;

/// <summary>
/// What the colours of a camera see of each other's line behind a filter that passes two (#535): green and blue see some of the red line, hydrogen or
/// sulphur, and red sees a little of oxygen. <see cref="Image.WithLinesApart"/> takes it out.
/// </summary>
/// <remarks>
/// <para><b>Read off the curves.</b> What two colours see of ONE line is the ratio of their curves there, whatever the filter lets through of it. How
/// strongly the pixels hold each colour is another matter: a flat gave each a level of its own, and the air and the lens took their part. A balance
/// measured on the stars says that, so the shares are told for colours in which the balance's white is equally bright, and <see cref="Gains"/> is what
/// the pixels still lack for it.</para>
/// <para><b>It takes no more than is there.</b> On 13 drizzled stacks of open nights through a 3 nm filter (two cameras, 2027-01-01) the least green a
/// nebula shows beside its red is 1.5 times or more what the curves say of pure hydrogen, and its least blue 1.16 times or more. Stacks whose balance
/// is wrong (#2787) went below it, down to 0.76 in blue, so a picture is asked too (<see cref="NoMoreThanIn"/>).</para>
/// </remarks>
/// <param name="RedLine">The line at the red end: <see cref="Bandpass.Ha"/> or <see cref="Bandpass.SII"/>.</param>
/// <param name="InGreen">What green sees of the red line, beside what red sees of it.</param>
/// <param name="InBlue">What blue sees of the red line, beside what red sees of it.</param>
/// <param name="OxygenInRed">What red sees of oxygen, beside what green sees of it.</param>
/// <param name="Gains">What each colour of the pixels still has to be multiplied by for white to be equal in all three; all 1 where that is done.</param>
public readonly record struct LineLeak(Bandpass RedLine, double InGreen, double InBlue, double OxygenInRed, (double R, double G, double B) Gains)
{
    /// <summary>The FITS card a picture says it with that its lines are apart (<see cref="ImageMeta.LinesApart"/>).</summary>
    public const string Card = "LINESEP";

    // In Angstrom: H-alpha, the middle of the pair of sulphur, and the stronger line of oxygen's pair.
    private const double HydrogenAlpha = 6562.8, Sulphur = 6723.6, Oxygen = 5006.8;

    /// <summary>A filter passes a line where it lets at least this part of its best through.</summary>
    private const double Passes = 0.2;

    /// <summary>
    /// What <paramref name="meta"/>'s camera and filter mix, or null with the reason in words that follow "the picture:".
    /// </summary>
    /// <param name="meta">The picture's header: its camera, its filter and the balance measured on its stars.</param>
    /// <param name="channelCount">How many colours it has.</param>
    /// <param name="cancellationToken">Cancels the wait for the curves.</param>
    public static async ValueTask<(LineLeak? Leak, string Why)> OfAsync(ImageMeta meta, int channelCount, CancellationToken cancellationToken = default)
    {
        if (channelCount < 3)
        {
            return (null, "it is not colour, so there is no other line in it to take out");
        }

        if (meta.LinesApart)
        {
            return (null, "its lines are apart already");
        }

        await FilterCurveDatabase.LoadAsync(cancellationToken);
        if (!FilterCurveDatabase.TryGetColourCurves(meta, out var camera))
        {
            return (null, "nothing is known of how its camera sees colour");
        }

        if (!TryBehindTheFilter(meta, camera, out var behind, out var red, out var why))
        {
            return (null, why);
        }

        var (r, g, b) = behind;
        if (meta.ColourCalibration is not { Source: ColourCalibrationSource.Spcc } balance)
        {
            return (null, "it states no white balance measured from its stars, which says how strongly its colours stand beside each other (image white-balance)");
        }

        if (!FilterCurveDatabase.TryGetSedByName(Tycho2ColorCalibration.WhiteReference.Of(balance.White).SedName, out var white))
        {
            return (null, "the spectrum its white balance holds to be white is not at hand");
        }

        // What each colour sees of the white, and beside that of one line.
        var ofWhite = Sees(white);
        var (ofRed, ofOxygen) = (At(red), At(Oxygen));
        var leak = new LineLeak(red == HydrogenAlpha ? Bandpass.Ha : Bandpass.SII, ofRed.G / ofRed.R, ofRed.B / ofRed.R, ofOxygen.R / ofOxygen.G,
            balance.Applied ? (1, 1, 1) : (balance.R, balance.G, balance.B));
        return leak is { InGreen: >= 0 and < 0.9, InBlue: >= 0 and < 0.9, OxygenInRed: >= 0 and < 0.9 }
            ? (leak, string.Empty)
            : (null, "its camera's colours do not tell the two lines apart");
        (double R, double G, double B) Sees(FilterCurve light)
            => (FilterCurve.IntegrateSedThroughput(light, r), FilterCurve.IntegrateSedThroughput(light, g), FilterCurve.IntegrateSedThroughput(light, b));

        (double R, double G, double B) At(double line)
            => (r.Interpolate(line) / ofWhite.R, g.Interpolate(line) / ofWhite.G, b.Interpolate(line) / ofWhite.B);
    }

    /// <summary>
    /// Whether <paramref name="meta"/> is of a colour camera behind a filter that passes both a red line and oxygen and no continuum, by the curves: a
    /// product's name states no bandpass (<see cref="Filter.FromName"/>). The curves must be loaded (<see cref="FilterCurveDatabase.LoadAsync"/>).
    /// </summary>
    internal static bool PassesTwoLines(in ImageMeta meta)
        => FilterCurveDatabase.TryGetColourCurves(meta, out var camera) && TryBehindTheFilter(meta, camera, out _, out _, out _);

    // The camera's colours behind the picture's filter, where that passes two lines, with the line at the red end; else why not.
    private static bool TryBehindTheFilter(in ImageMeta meta, (FilterCurve R, FilterCurve G, FilterCurve B) camera,
        out (FilterCurve R, FilterCurve G, FilterCurve B) behind, out double red, out string why)
    {
        (behind, red, why) = (default, 0, string.Empty);
        var name = meta.Filter.FilterNameForFits;
        if (name is not { Length: > 0 } || name == meta.Filter.DisplayName || !FilterCurveDatabase.TryMatchFilter(name, out var filter))
        {
            why = "it names no filter whose curve is known here, and the filter decides which lines a picture holds";
            return false;
        }

        var least = Passes * filter.Throughputs.Max();
        red = filter.Interpolate(HydrogenAlpha) >= filter.Interpolate(Sulphur) ? HydrogenAlpha : Sulphur;
        if (filter.Interpolate(red) < least || filter.Interpolate(Oxygen) < least)
        {
            why = $"its filter ({name}) does not pass both a red line and oxygen";
            return false;
        }

        behind = (Behind(camera.R), Behind(camera.G), Behind(camera.B));
        if (!FilterCurveDatabase.IsLineSelective(behind.R, behind.G, behind.B))
        {
            why = $"its filter ({name}) lets more through than emission lines, and that light cannot be told from a line's";
            return false;
        }

        return true;

        FilterCurve Behind(FilterCurve colour) => FilterCurve.Combine(colour.Name, [colour, filter]);
    }

    /// <summary>The numbers that take this out of a picture whose skies stand at <paramref name="skies"/>, in the picture's own units.</summary>
    internal LinesTakenApart From(ReadOnlySpan<float> skies)
    {
        var red = Out(OxygenInRed, Gains.G / Gains.R, skies[0], skies[1]);
        var green = Out(InGreen, Gains.R / Gains.G, skies[1], skies[0]);
        var blue = Out(InBlue, Gains.R / Gains.B, skies[2], skies[0]);
        return new LinesTakenApart((red.Own, green.Own, blue.Own), (red.Other, green.Other, blue.Other), (red.Added, green.Added, blue.Added));

        // own' = sky + ((own - sky) - share * unit * (other - its sky)) / (1 - share), as one line in the two.
        static (float Own, float Other, float Added) Out(double share, double unit, float sky, float skyOfOther)
        {
            var (own, other) = ((float)(1 / (1 - share)), (float)(-share * unit / (1 - share)));
            return (own, other, Finite(sky) - (own * Finite(sky)) - (other * Finite(skyOfOther)));
        }

        static float Finite(float sky) => float.IsFinite(sky) ? sky : 0f;
    }

    /// <summary>What a person calls the line at the red end.</summary>
    public string RedLineName => RedLine is Bandpass.SII ? "sulphur" : "hydrogen";

    /// <summary>What <see cref="Image.WithLinesApart"/> does with it, for a person.</summary>
    public string Words => string.Create(CultureInfo.InvariantCulture,
        $"{RedLineName} taken out of green ({InGreen:P1} of what red sees of it) and of blue ({InBlue:P1}), oxygen out of red ({OxygenInRed:P1} of what green sees of it)");

    /// <summary>
    /// This leak, no larger than <paramref name="picture"/> itself allows. Nowhere can green hold less of the red line than its leak, so where a nebula
    /// shows less green beside its red than the curves say, its balance or its camera is another than was taken, and what it shows counts.
    /// </summary>
    public LineLeak NoMoreThanIn(Image picture)
    {
        var blocks = new PictureBlocks(picture);
        return this with
        {
            InGreen = Least(InGreen, blocks.LeastBeside(0, 1), Gains.G / Gains.R),
            InBlue = Least(InBlue, blocks.LeastBeside(0, 2), Gains.B / Gains.R),
            OxygenInRed = Least(OxygenInRed, blocks.LeastBeside(1, 0), Gains.R / Gains.G),
        };

        static double Least(double curves, double? shown, double unit) => shown is { } slope ? Math.Clamp(slope * unit, 0, curves) : curves;
    }
}
