using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using nom.tam.fits;

namespace TianWen.Lib.Imaging;

/// <summary>One part (HDU) of a FITS file as its header states it.</summary>
/// <param name="Index">Its place in the file; 0 is the primary one.</param>
/// <param name="Holds">What it holds, in words: "image, 6248 x 4176 x 3, 32-bit float".</param>
/// <param name="Cards">Its header cards in the file's order, each as its 80-character line with the padding off.</param>
public sealed record FitsHeaderPart(int Index, string Holds, ImmutableArray<string> Cards);

/// <summary>
/// Every header of a FITS file as text, its pixels passed over (<c>tianwen image info</c>, #513). A tile-compressed (<c>.fz</c>) image's
/// header is the image's own, as every reader here sees it, not the table's that carries its tiles.
/// </summary>
public static class FitsHeaderListing
{
    /// <summary>The parts of the FITS file at <paramref name="path"/>, in order.</summary>
    public static ImmutableArray<FitsHeaderPart> Read(string path)
    {
        using var fits = Image.OpenFitsHeader(path);
        var parts = ImmutableArray.CreateBuilder<FitsHeaderPart>();
        // A gzip stream only goes forward, and FITS.Lib's header-only read asks it to seek, which it refuses: its samples are read past.
        var forwardOnly = Image.IsGzipped(path);
        while ((forwardOnly ? fits.ReadHDU() : fits.ReadHDUHeaderOnly()) is { } hdu)
        {
            var cards = ImmutableArray.CreateBuilder<string>();
            var cursor = hdu.Header.GetCursor();
            while (cursor.MoveNext())
            {
                if (cursor.Current is DictionaryEntry { Value: HeaderCard card })
                {
                    cards.Add(card.ToString().TrimEnd());
                }
            }

            parts.Add(new FitsHeaderPart(parts.Count, HoldsOf(hdu), cards.ToImmutable()));
        }

        return parts.ToImmutable();
    }

    private static string HoldsOf(BasicHDU hdu)
    {
        // Axes are in array order, so the width is last; none, or one of length zero, is a part with no samples.
        if (hdu.Axes is not { Length: > 0 } axes || axes.Any(static length => length <= 0))
        {
            return "no data";
        }

        if (hdu is not ImageHDU)
        {
            return string.Create(CultureInfo.InvariantCulture, $"table, {axes[0]} rows");
        }

        var size = string.Join(" x ", axes.Reverse().Select(static length => length.ToString(CultureInfo.InvariantCulture)));
        var bits = hdu.BitPix;
        return string.Create(CultureInfo.InvariantCulture, $"image, {size}, {System.Math.Abs(bits)}-bit {(bits < 0 ? "float" : "integer")}");
    }
}
