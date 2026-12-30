using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// The f-number a frame was taken at, where its folder's name or its cards state one, and whether two frames were taken at the same one. A lens that is stopped down shades its corners less, so a flat
/// belongs to the f-number it was shot at (docs/architecture/stacking-render-pipeline.md, "The f-number of a flat").
/// </summary>
/// <remarks>
/// A camera lens is stopped down by hand, and no capture program hears of it. Every photo of the mosaic this was written for says <c>FOCRATIO</c> 2.8, and the folders of its first two panels are called
/// "Panel 1 f3.2" and "Panel 2 f3.2". Their flats bear the folders out. So what a person wrote into a folder's name goes before the card.
/// </remarks>
internal static partial class FocalRatio
{
    // Of a stop. A lens is set in thirds of one, and a card gives a telescope's own number as 5.9 or as 6.03.
    private const double Same = 1 / 6.0;

    /// <summary>The f-number of <paramref name="frame"/>: what the nearest of its folders says that says one, else what its cards say; null where neither does.</summary>
    public static double? Of(FrameInfo frame) => InTheNamesOf(frame.Path) ?? OnTheCardsOf(frame.Meta);

    /// <summary>What the folders of <paramref name="path"/> say, the nearest one first ("2025-12-17 Panel 1 f3.2"); null where none of them says one.</summary>
    public static double? InTheNamesOf(string path)
    {
        for (var folder = Path.GetDirectoryName(path); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
        {
            var found = InAName().Matches(Path.GetFileName(folder));
            if (found.Count > 0 && double.TryParse(found[^1].Groups[1].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) && IsOne(number))
            {
                return number;
            }
        }
        return null;
    }

    /// <summary>What the cards say: <c>FOCRATIO</c>, else the focal length by the aperture; null where they state neither.</summary>
    public static double? OnTheCardsOf(in ImageMeta meta)
        => meta.StatedFRatio is { } stated && IsOne(stated) ? stated : IsOne(meta.DerivedFRatio) ? meta.DerivedFRatio : null;

    /// <summary>Whether both are known and they are two settings of a lens. One that nobody stated differs from nothing.</summary>
    public static bool Differ(double? one, double? other) => one is { } a && other is { } b && Math.Abs(2 * Math.Log2(a / b)) > Same;

    /// <summary>
    /// The f-numbers <paramref name="frames"/> were taken at, one for each setting of the lens (<see cref="Differ"/>), the widest first whatever order the frames come in. Empty where none of them states one.
    /// </summary>
    public static List<double> AmongThem(IReadOnlyList<FrameInfo> frames)
    {
        var all = new List<double>();
        foreach (var frame in frames)
        {
            if (Of(frame) is { } number)
            {
                all.Add(number);
            }
        }

        all.Sort();
        var settings = new List<double>();
        foreach (var number in all)
        {
            if (settings.Count == 0 || Differ(settings[^1], number))
            {
                settings.Add(number);
            }
        }

        return settings;
    }

    /// <summary><c>f/2.8 and f/3.2</c>.</summary>
    public static string Words(IReadOnlyList<double> numbers) => string.Join(" and ", numbers.Select(static number => Words(number)));

    /// <summary>What a flat is grouped by beside its other settings, so that two f-numbers never share a master; null for every other kind of frame, which sees no lens.</summary>
    public static double? GroupOf(FrameInfo frame) => frame.FrameType is FrameType.Flat && Of(frame) is { } number ? Math.Round(number, 1) : null;

    /// <summary><c>f/3.2</c>.</summary>
    public static string Words(double number) => string.Create(CultureInfo.InvariantCulture, $"f/{number:0.##}");

    private static bool IsOne(double number) => number is >= 0.7 and <= 64;

    // A number with a decimal after an f that stands by itself: a whole one counts something, a field ("f1") or the frames AutoStakkert kept ("AS_F4"). Not one behind a focal length: "135mm f2.0" names the lens and not how it was set.
    [GeneratedRegex(@"(?<![A-Za-z0-9.,])(?<!mm[-_ ])[fF][-_ ]?(\d{1,2}[.,]\d{1,2})(?![A-Za-z0-9]|[.,]\d)")]
    private static partial Regex InAName();
}
