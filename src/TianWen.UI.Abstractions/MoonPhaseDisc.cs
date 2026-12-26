using System;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Astrometry.Lunar;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The Moon's phase as the sky shows it: a dark disc, its lit half clipped to one side, and a terminator ellipse
/// |1 - 2k| of the diameter wide, which carves the crescent out of the lit half (k under a half) or carries the
/// gibbous into the dark one (k over it). The lit area is k of the disc, exactly, for every k.
/// </summary>
/// <remarks>
/// Drawn wherever an emoji cannot say it: in the cells of the night calendar, and on the planner's chart at night. A glyph
/// in the night's tint is as bright as its own brightest pixels, so a new Moon came out as a full one.
/// </remarks>
public static class MoonPhaseDisc
{
    /// <summary>Draws the disc in the middle of <paramref name="rect"/>, as large as fits there.</summary>
    /// <param name="renderer">Where to.</param>
    /// <param name="rect">The room it has.</param>
    /// <param name="illumination">The lit part of the disc: 0 is new, 1 is full.</param>
    /// <param name="litOnRight">Which limb is lit AS SEEN, <see cref="MeeusMoon.IsLitOnRight"/>.</param>
    /// <param name="lit">The colour of the lit part.</param>
    /// <param name="dark">The colour of the rest.</param>
    /// <param name="edge">A line round the whole disc, for a ground on which <paramref name="dark"/> alone is not seen; null for none.</param>
    /// <param name="edgeWidth">How wide that line is, in pixels.</param>
    public static void Draw<TSurface>(Renderer<TSurface> renderer, in RectF32 rect, double illumination, bool litOnRight,
        RGBAColor32 lit, RGBAColor32 dark, RGBAColor32? edge = null, float edgeWidth = 1f)
    {
        var whole = MathF.Min(rect.Width, rect.Height);
        var inset = edge is null ? 0f : edgeWidth;
        var d = whole - (2f * inset);
        if (d <= 0f)
        {
            return;
        }

        var x = rect.X + ((rect.Width - d) / 2f);
        var y = rect.Y + ((rect.Height - d) / 2f);
        var half = d / 2f;
        var cx = x + half;
        var k = (float)Math.Clamp(illumination, 0.0, 1.0);
        var litX = litOnRight ? cx : x;
        var darkX = litOnRight ? x : cx;
        var terminatorW = MathF.Abs(1f - (2f * k)) * d;

        if (edge is { } line)
        {
            Ellipse(x - inset, y - inset, whole, whole, line);
        }
        Ellipse(x, y, d, d, dark);

        renderer.PushClip(Pixels(litX, y, half, d));
        Ellipse(x, y, d, d, lit);
        if (k < 0.5f)
        {
            Ellipse(cx - (terminatorW / 2f), y, terminatorW, d, dark);
        }
        renderer.PopClip();

        if (k > 0.5f)
        {
            renderer.PushClip(Pixels(darkX, y, half, d));
            Ellipse(cx - (terminatorW / 2f), y, terminatorW, d, lit);
            renderer.PopClip();
        }

        void Ellipse(float left, float top, float width, float height, RGBAColor32 color)
        {
            if (width > 0f && height > 0f)
            {
                renderer.FillEllipse(Pixels(left, top, width, height), color);
            }
        }
    }

    // Each edge cut down to its pixel, as a widget's own fills and clips take theirs.
    private static RectInt Pixels(float x, float y, float width, float height)
        => new(new PointInt((int)(x + width), (int)(y + height)), new PointInt((int)x, (int)y));
}
