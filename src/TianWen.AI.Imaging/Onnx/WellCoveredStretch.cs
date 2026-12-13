using System;
using TianWen.Lib;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.AI.Imaging.Onnx;

/// <summary>
/// A model's stretch statistics (each channel's black point and median) measured over
/// the frame's WELL-COVERED area only: one option for every model that takes the exporter's stretch, stated in its contract
/// (<see cref="ModelContract.StretchWellCovered"/>), off for every model trained before it.
/// </summary>
/// <remarks>
/// <para><b>Why.</b> The owner's rule (2026-12-07): models are fed only well-covered pixels, in training and at inference.
/// Measured on the 18 masters of the 2026-09-28 eval bake, each channel's minimum, which sets the black point, came from a
/// thinly covered border pixel (under 95 percent of full coverage) in 53 of 54 channels, a median 11 sky sigma (up to 59)
/// under the well-covered area's; the thin border is a median 18 percent of the covered pixels; and on eta Car 2026-02-20 a
/// border pixel is 8 times the well-covered peak. So a few junk pixels decide where a whole frame lands in the stretch. The
/// unit range is NOT measured over the area: it is <see cref="Image.ModelInputDivisor"/> over the whole frame, the one rule
/// inference uses too (#2736), which never divides by an area's peak.</para>
/// <para><b>The area</b> is the autocrop's: the coverage plane's crop (<see cref="Image.CoverageCropRectangle"/>: every frame
/// on a count plane, 0.95 of full weight on a drizzle plane) where the frame comes with one, else the edge walk's estimate
/// under the crop step's rule (<see cref="MasterAutoCrop.Scan"/>, <see cref="CropOperation.DefaultTrimDeclined"/>). A frame
/// already cropped to it measures as it did. Only the STATISTICS move: every pixel is still stretched, and one under the new
/// black point clips to it, as any pixel under a black point does.</para>
/// </remarks>
internal static class WellCoveredStretch
{
    /// <summary>The well-covered rectangle of <paramref name="image"/>: its coverage plane's crop, or the autocrop estimate.</summary>
    internal static PixelRect Area(Image image, Image? coverage)
        => coverage is not null
            ? image.CoverageCropRectangle(coverage)
            : MasterAutoCrop.Scan(image, filePath: null, MasterAutoCropRule.ForModel(CropOperation.DefaultTrimDeclined)).Rect;

    /// <summary>
    /// The mask the stretch's statistics leave out: the canvas ring (<paramref name="absent"/>) and every pixel outside
    /// <paramref name="area"/>. The ring alone where the area is the whole frame, or empty (a frame with nothing covered,
    /// whose statistics then stay what they were).
    /// </summary>
    internal static BitMatrix? Excluding(int width, int height, BitMatrix? absent, PixelRect area)
    {
        if (area.IsEmpty || (area.X <= 0 && area.Y <= 0 && area.Right >= width && area.Bottom >= height))
        {
            return absent;
        }
        var mask = new BitMatrix(height, width);
        mask.SetAll();
        var x0 = Math.Max(0, area.X);
        var x1 = Math.Min(width, area.Right);
        for (var y = Math.Max(0, area.Y); y < Math.Min(height, area.Bottom); y++)
        {
            for (var x = x0; x < x1; x++)
            {
                mask[y, x] = false;
            }
        }
        if (absent is { } ring)
        {
            var words = mask.AllWords;
            var ringWords = ring.AllWords;
            for (var i = 0; i < words.Length; i++)
            {
                words[i] |= ringWords[i];
            }
        }
        mask.ClearPadding();
        return mask;
    }

    /// <summary>The statistics mask for <paramref name="image"/> under the option: <see cref="Excluding"/> over
    /// <see cref="Area"/>, or over <paramref name="area"/> where the caller has found it already (a pair's plate is read over
    /// its master's area, never its own estimate).</summary>
    internal static BitMatrix? Excluding(Image image, BitMatrix? absent, Image? coverage, PixelRect? area = null)
        => Excluding(image.Width, image.Height, absent, area ?? Area(image, coverage));
}
