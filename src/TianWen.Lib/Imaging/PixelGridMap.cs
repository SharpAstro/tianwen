using System;
using System.Numerics;
using TianWen.Lib.Geometry;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Where each pixel of an image goes when the image is turned or flipped: pixel <c>(x, y)</c> lands at
/// <c>(M11 x + M12 y + Dx, M21 x + M22 y + Dy)</c> of an image <see cref="Width"/> by <see cref="Height"/>. Pixel coordinates are the
/// 0-based centres every image and <see cref="Astrometry.WCS"/> in memory uses; row 0 is the top, as TianWen shows every image, so a
/// positive turn is clockwise to the eye.
/// </summary>
/// <remarks>
/// One map moves the pixels (<see cref="Image.Reoriented"/>, <see cref="Image.RotatedAsync"/>), the plate solution
/// (<see cref="Astrometry.WCS.ReorientedBy"/>) and what the metadata says in pixels, so the three cannot disagree. A map also states the
/// size of the image it was made for (<see cref="SourceWidth"/>, <see cref="SourceHeight"/>), so an image of another size is refused.
/// </remarks>
public readonly record struct PixelGridMap(double M11, double M12, double M21, double M22, double Dx, double Dy, int Width, int Height, int SourceWidth, int SourceHeight)
{
    /// <summary>The image as it is.</summary>
    public static PixelGridMap Identity(int width, int height) => new(1, 0, 0, 1, 0, 0, width, height, width, height);

    /// <summary>
    /// A flip, then a turn by <paramref name="clockwiseDegrees"/>, of an image <paramref name="width"/> by <paramref name="height"/>. The
    /// new image holds the whole old one. A turn by a multiple of 90 degrees is exact: every pixel lands on a pixel.
    /// </summary>
    public static PixelGridMap For(int width, int height, ImageFlip flip, double clockwiseDegrees)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!double.IsFinite(clockwiseDegrees))
        {
            throw new ArgumentOutOfRangeException(nameof(clockwiseDegrees), clockwiseDegrees, "A turn is a finite number of degrees.");
        }

        // Quarter turns take their sine and cosine from here, not from Math.Sin, which is 1e-16 off and would make an exact turn a resample.
        var quarters = clockwiseDegrees / 90;
        var (sin, cos) = quarters == Math.Round(quarters)
            ? (((long)Math.IEEERemainder(quarters, 4) + 4) % 4) switch { 0 => (0d, 1d), 1 => (1d, 0d), 2 => (0d, -1d), _ => (-1d, 0d) }
            : Math.SinCos(double.DegreesToRadians(clockwiseDegrees));

        var (flipX, flipY) = (flip == ImageFlip.Horizontal ? -1 : 1, flip == ImageFlip.Vertical ? -1 : 1);
        var (m11, m12, m21, m22) = (cos * flipX, -sin * flipY, sin * flipX, cos * flipY);

        // Less a thousandth of a pixel, so a size that is whole in theory is not rounded up by the arithmetic's last bit.
        var newWidth = Math.Max(1, (int)Math.Ceiling(Math.Abs(width * m11) + Math.Abs(height * m12) - 1e-3));
        var newHeight = Math.Max(1, (int)Math.Ceiling(Math.Abs(width * m21) + Math.Abs(height * m22) - 1e-3));

        // The middle stays the middle.
        var (oldX, oldY) = ((width - 1) / 2.0, (height - 1) / 2.0);
        return new PixelGridMap(m11, m12, m21, m22,
            ((newWidth - 1) / 2.0) - ((m11 * oldX) + (m12 * oldY)),
            ((newHeight - 1) / 2.0) - ((m21 * oldX) + (m22 * oldY)), newWidth, newHeight, width, height);
    }

    /// <summary>Whether every pixel lands on a pixel: a flip, a quarter turn, or both.</summary>
    public bool IsExact => (M11, M22) is (0, 0) && Math.Abs(M12) == 1 && Math.Abs(M21) == 1
        || (M12, M21) is (0, 0) && Math.Abs(M11) == 1 && Math.Abs(M22) == 1;

    /// <summary>Whether nothing moves.</summary>
    public bool IsIdentity => this == Identity(Width, Height);

    /// <summary>Whether columns become rows, so a pixel's width becomes its height.</summary>
    public bool SwapsAxes => M11 == 0 && M22 == 0;

    /// <summary>Where the old image's pixel (<paramref name="x"/>, <paramref name="y"/>) is in the new one.</summary>
    public (double X, double Y) Apply(double x, double y) => ((M11 * x) + (M12 * y) + Dx, (M21 * x) + (M22 * y) + Dy);

    /// <summary>A rectangle of the old image in the new one, or null where it is no rectangle there (a turn that is not exact) or is empty.</summary>
    public PixelRect? Apply(PixelRect? rect)
    {
        if (rect is not { IsEmpty: false } old || !IsExact)
        {
            return null;
        }

        var (x0, y0) = Apply(old.Left, old.Top);
        var (x1, y1) = Apply(old.Right - 1, old.Bottom - 1);
        var (left, top) = ((int)Math.Round(Math.Min(x0, x1)), (int)Math.Round(Math.Min(y0, y1)));
        return new PixelRect(left, top, (int)Math.Round(Math.Abs(x1 - x0)) + 1, (int)Math.Round(Math.Abs(y1 - y0)) + 1);
    }

    /// <summary>The same map for the resampler, which works in single precision.</summary>
    internal Matrix3x2 ToMatrix3x2() => new((float)M11, (float)M21, (float)M12, (float)M22, (float)Dx, (float)Dy);
}

/// <summary>Which way an image is mirrored.</summary>
public enum ImageFlip
{
    /// <summary>Not at all.</summary>
    None,

    /// <summary>Left and right change places.</summary>
    Horizontal,

    /// <summary>Top and bottom change places.</summary>
    Vertical,
}
