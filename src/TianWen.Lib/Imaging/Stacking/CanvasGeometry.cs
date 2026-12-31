using System;
using System.Collections.Generic;
using TianWen.Lib.Geometry;
using System.Numerics;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Pure-geometry helpers used by <see cref="StackingPipeline"/> to lay out
/// the integration canvas from a set of per-frame reference-space affine
/// transforms. No I/O, no <c>Image</c> access -- everything operates on
/// (transform, source-extent) pairs and returns rectangles. Lives next to
/// the pipeline because it has no other callers, but is fully testable in
/// isolation.
/// </summary>
internal static class CanvasGeometry
{
    /// <summary>
    /// Computes the axis-aligned union bounding box of every transformed
    /// source frame in reference space, plus a translation that shifts the
    /// box's top-left to canvas origin (0, 0). The reference frame itself
    /// is included in the union (corners at <c>(0, 0)</c> -- <c>(refW, refH)</c>),
    /// so the canvas is always at least as big as the reference.
    /// </summary>
    /// <param name="transforms">Per-frame reference-space affine matrices
    /// (source-grid -> reference-grid). Order doesn't matter -- output is
    /// purely a union.</param>
    /// <param name="refW">Reference frame width in pixels.</param>
    /// <param name="refH">Reference frame height in pixels.</param>
    public static (Matrix3x2 CanvasShift, int OriginX, int OriginY, int Width, int Height)
        ComputeUnionCanvas(IReadOnlyList<Matrix3x2> transforms, int refW, int refH)
    {
        float minX = 0f, minY = 0f;
        float maxX = refW, maxY = refH;
        Span<Vector2> corners = stackalloc Vector2[4]
        {
            Vector2.Zero,
            new Vector2(refW, 0f),
            new Vector2(0f, refH),
            new Vector2(refW, refH),
        };
        for (var f = 0; f < transforms.Count; f++)
        {
            var mt = transforms[f];
            for (var i = 0; i < 4; i++)
            {
                var p = Vector2.Transform(corners[i], mt);
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
            }
        }
        var outOriginX = (int)MathF.Floor(minX);
        var outOriginY = (int)MathF.Floor(minY);
        var outWidth = (int)MathF.Ceiling(maxX) - outOriginX;
        var outHeight = (int)MathF.Ceiling(maxY) - outOriginY;
        var canvasShift = Matrix3x2.CreateTranslation(-outOriginX, -outOriginY);
        return (canvasShift, outOriginX, outOriginY, outWidth, outHeight);
    }

    /// <summary>The share of its picture that a frame at <paramref name="place"/> has in common with the reference, both of them <paramref name="width"/> by <paramref name="height"/>.</summary>
    public static float ShareInCommon(Matrix3x2 place, int width, int height)
    {
        Span<Vector2> quad = [Vector2.Zero, new Vector2(width, 0f), new Vector2(width, height), new Vector2(0f, height)];
        foreach (ref var corner in quad)
        {
            corner = Vector2.Transform(corner, place);
        }
        EnsureCwInCanvas(quad);
        Span<(double X, double Y)> clip = [(quad[0].X, quad[0].Y), (quad[1].X, quad[1].Y), (quad[2].X, quad[2].Y), (quad[3].X, quad[3].Y)];
        var common = ClipConvex<double>([(0d, 0d), (width, 0d), (width, height), (0d, height)], clip);
        var twice = 0.0;
        for (var i = 0; i < common.Count; i++)
        {
            var (a, b) = (common[i], common[(i + 1) % common.Count]);
            twice += (a.X * b.Y) - (b.X * a.Y);
        }
        return (float)(Math.Abs(twice) / 2.0 / ((double)width * height));
    }

    /// <summary>
    /// For each transform, computes the canvas-space AABB ("footprint") of
    /// the warped source rectangle. Also computes the convex intersection
    /// of all warped quads and returns its AABB as <c>StatsRect</c> -- the
    /// box of the region where every frame contributes, useful for stretch statistics. That box is that region
    /// only where no frame is turned against the others and no edge of it is rounded outward: <c>ReachedRect</c> is a
    /// rectangle that lies INSIDE it, about the largest one, the one to state as reached by every frame and to crop
    /// to (#2952).
    /// </summary>
    /// <param name="transforms">Per-frame reference-space affine matrices.
    /// Must already be left-multiplied or composed with <paramref name="canvasShift"/>
    /// by the caller -- no, wait, the caller passes the original ref-space
    /// transforms and we compose with <paramref name="canvasShift"/> here
    /// to mirror the production warp path.</param>
    /// <param name="canvasShift">Reference-to-canvas translation
    /// (from <see cref="ComputeUnionCanvas"/>).</param>
    /// <param name="footprintMargin">Whole pixels every footprint (not the stats rect) is widened by: a colour plane placed on
    /// green by its own shift (<see cref="ChannelShifts"/>, #1993) lands up to that far outside the quad the transform alone
    /// draws, and a footprint-staged strategy writes nothing outside its footprint.</param>
    public static (List<PixelRect> Footprints, PixelRect StatsRect, PixelRect ReachedRect)
        ComputeFootprintsAndStatsRect(
            IReadOnlyList<Matrix3x2> transforms,
            Matrix3x2 canvasShift,
            int srcW, int srcH,
            int canvasW, int canvasH,
            int footprintMargin = 0)
    {
        var intersectionPoly = new List<(float X, float Y)>
        {
            (0f,      0f),
            (canvasW, 0f),
            (canvasW, canvasH),
            (0f,      canvasH),
        };
        // The same region clipped in double, for the rectangle inside it, and exactly on upright and level edges: a vertex of
        // an edge that lies on a whole pixel must not come out an ulp off it, since rounding inward from there costs a whole
        // row or column (#2952). No tolerance does instead: the warp samples nothing outside a frame, so a gap of a hundredth
        // of a pixel is an empty column.
        var reachedPoly = new List<(double X, double Y)>
        {
            (0d,      0d),
            (canvasW, 0d),
            (canvasW, canvasH),
            (0d,      canvasH),
        };
        // Heap-allocate quad buffer once outside the loop (CA2014).
        var quad = new Vector2[4];
        var clipFloat = new (float X, float Y)[4];
        var clipDouble = new (double X, double Y)[4];
        var footprints = new List<PixelRect>(transforms.Count);
        // A sub held twice registers to the very same transform. Its copy changes nothing about what every frame reaches,
        // and clipping by the same quad again crosses edges with their own line, so neither clip takes it twice.
        var clippedBy = new HashSet<Matrix3x2>(transforms.Count);
        for (var f = 0; f < transforms.Count; f++)
        {
            var t = transforms[f] * canvasShift;
            quad[0] = Vector2.Transform(new Vector2(0f,   0f),   t);
            quad[1] = Vector2.Transform(new Vector2(srcW, 0f),   t);
            quad[2] = Vector2.Transform(new Vector2(srcW, srcH), t);
            quad[3] = Vector2.Transform(new Vector2(0f,   srcH), t);
            float fxMin = quad[0].X, fxMax = quad[0].X;
            float fyMin = quad[0].Y, fyMax = quad[0].Y;
            for (var i = 1; i < 4; i++)
            {
                if (quad[i].X < fxMin) fxMin = quad[i].X;
                if (quad[i].X > fxMax) fxMax = quad[i].X;
                if (quad[i].Y < fyMin) fyMin = quad[i].Y;
                if (quad[i].Y > fyMax) fyMax = quad[i].Y;
            }
            var ffX = Math.Max(0, (int)MathF.Floor(fxMin) - footprintMargin);
            var ffY = Math.Max(0, (int)MathF.Floor(fyMin) - footprintMargin);
            var ffR = Math.Min(canvasW, (int)MathF.Ceiling(fxMax) + footprintMargin);
            var ffB = Math.Min(canvasH, (int)MathF.Ceiling(fyMax) + footprintMargin);
            footprints.Add(new PixelRect(ffX, ffY, Math.Max(0, ffR - ffX), Math.Max(0, ffB - ffY)));

            if (!clippedBy.Add(transforms[f]))
            {
                continue;
            }

            EnsureCwInCanvas(quad);
            for (var i = 0; i < 4; i++)
            {
                clipFloat[i] = (quad[i].X, quad[i].Y);
                clipDouble[i] = (quad[i].X, quad[i].Y);
            }
            // Each clip answers for itself: the float one collapsing says nothing about the area inside the double one.
            intersectionPoly = ClipConvex<float>(intersectionPoly, clipFloat);
            reachedPoly = ClipConvex<double>(reachedPoly, clipDouble, onAxisLines: true);
        }

        PixelRect statsRect;
        if (intersectionPoly.Count == 0)
        {
            statsRect = PixelRect.Empty;
        }
        else
        {
            float xMin = float.PositiveInfinity, yMin = float.PositiveInfinity;
            float xMax = float.NegativeInfinity, yMax = float.NegativeInfinity;
            foreach (var v in intersectionPoly)
            {
                if (v.X < xMin) xMin = v.X;
                if (v.X > xMax) xMax = v.X;
                if (v.Y < yMin) yMin = v.Y;
                if (v.Y > yMax) yMax = v.Y;
            }
            var rx = (int)MathF.Ceiling(xMin);
            var ry = (int)MathF.Ceiling(yMin);
            var rw = (int)MathF.Floor(xMax) - rx;
            var rh = (int)MathF.Floor(yMax) - ry;
            statsRect = new PixelRect(rx, ry, Math.Max(0, rw), Math.Max(0, rh));
        }
        return (footprints, statsRect, LargestRectangleInside(reachedPoly));
    }

    /// <summary>
    /// About the largest axis-aligned rectangle of whole pixels inside a convex polygon; empty where it holds none.
    /// </summary>
    /// <remarks>
    /// A convex polygon's lower edge is a convex function of x and its upper edge a concave one, so a rectangle from
    /// column <c>x0</c> to <c>x1</c> lies inside it exactly when it does at those two columns. For a left edge the area
    /// then rises to one peak and falls as the right edge moves out, so the right edge is found by bisection. The peak is
    /// that of the area before its rows are rounded to whole ones, so where an edge is tilted a rectangle a few pixels
    /// larger can exist; the one returned always lies inside.
    /// </remarks>
    private static PixelRect LargestRectangleInside(List<(double X, double Y)> polygon)
    {
        if (polygon.Count < 3)
        {
            return PixelRect.Empty;
        }

        double xMin = double.PositiveInfinity, xMax = double.NegativeInfinity;
        foreach (var v in polygon)
        {
            xMin = Math.Min(xMin, v.X);
            xMax = Math.Max(xMax, v.X);
        }

        var first = (int)Math.Ceiling(xMin);
        var columns = (int)Math.Floor(xMax) - first + 1;
        if (columns < 2)
        {
            return PixelRect.Empty;
        }

        // The polygon's lowest and highest y at every whole column.
        var low = new double[columns];
        var high = new double[columns];
        low.AsSpan().Fill(double.PositiveInfinity);
        high.AsSpan().Fill(double.NegativeInfinity);
        for (var e = 0; e < polygon.Count; e++)
        {
            var a = polygon[e];
            var b = polygon[(e + 1) % polygon.Count];
            var from = Math.Max(0, (int)Math.Ceiling(Math.Min(a.X, b.X)) - first);
            var to = Math.Min(columns - 1, (int)Math.Floor(Math.Max(a.X, b.X)) - first);
            for (var i = from; i <= to; i++)
            {
                // An upright edge spans its two ends at its one column.
                var (y0, y1) = a.X == b.X
                    ? (Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y))
                    : EdgeAt(a, b, first + i);
                low[i] = Math.Min(low[i], y0);
                high[i] = Math.Max(high[i], y1);
            }
        }

        var best = PixelRect.Empty;
        long bestArea = 0;
        for (var left = 0; left < columns - 1; left++)
        {
            int lo = left + 1, hi = columns - 1;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (Area(left, mid) < Area(left, mid + 1))
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            var top = (int)Math.Ceiling(Math.Max(low[left], low[lo]));
            var height = (int)Math.Floor(Math.Min(high[left], high[lo])) - top;
            var area = (long)(lo - left) * height;
            if (height > 0 && area > bestArea)
            {
                bestArea = area;
                best = new PixelRect(first + left, top, lo - left, height);
            }
        }

        return best;

        // Not rounded to whole rows: rounding would leave steps for the bisection to stop on.
        double Area(int left, int right)
            => (double)(right - left) * (Math.Min(high[left], high[right]) - Math.Max(low[left], low[right]));

        static (double, double) EdgeAt((double X, double Y) a, (double X, double Y) b, double x)
        {
            var y = a.Y + ((b.Y - a.Y) * ((x - a.X) / (b.X - a.X)));
            return (y, y);
        }
    }

    /// <summary>
    /// Reverses <paramref name="quad"/> in place if its winding is CCW in
    /// canvas-y-down axes, so downstream <see cref="ClipConvex"/>, which
    /// expects CW-in-canvas, gets a consistently oriented quad. A
    /// 180-degree-rotated frame (post-meridian-flip) flips winding to
    /// CCW-in-canvas and needs reversing.
    /// </summary>
    private static void EnsureCwInCanvas(Span<Vector2> quad)
    {
        double area = 0;
        for (var i = 0; i < quad.Length; i++)
        {
            var a = quad[i];
            var b = quad[(i + 1) % quad.Length];
            area += (double)(b.X - a.X) * (b.Y + a.Y);
        }
        if (area > 0)
        {
            quad.Reverse();
        }
    }

    /// <summary>Sutherland-Hodgman polygon clip: clip <paramref name="subject"/>
    /// against the convex <paramref name="clip"/> polygon, both wound CW
    /// in canvas (y-down) axes. Returns the empty list when subject is
    /// fully outside clip. <typeparamref name="T"/> is the precision the clip is done in;
    /// <paramref name="onAxisLines"/> is <see cref="IntersectSegment"/>'s.</summary>
    private static List<(T X, T Y)> ClipConvex<T>(List<(T X, T Y)> subject, ReadOnlySpan<(T X, T Y)> clip,
        bool onAxisLines = false)
        where T : IFloatingPointIeee754<T>
    {
        var output = new List<(T X, T Y)>(subject);
        var input = new List<(T X, T Y)>(subject.Count + 2);
        for (var i = 0; i < clip.Length; i++)
        {
            if (output.Count == 0) return output;
            input.Clear();
            input.AddRange(output);
            output.Clear();
            var a = clip[i];
            var b = clip[(i + 1) % clip.Length];
            var edgeDx = b.X - a.X;
            var edgeDy = b.Y - a.Y;
            for (var j = 0; j < input.Count; j++)
            {
                var curr = input[j];
                var prev = input[(j - 1 + input.Count) % input.Count];
                var currSide = edgeDx * (curr.Y - a.Y) - edgeDy * (curr.X - a.X);
                var prevSide = edgeDx * (prev.Y - a.Y) - edgeDy * (prev.X - a.X);
                var currIn = currSide >= T.Zero;
                var prevIn = prevSide >= T.Zero;
                if (currIn)
                {
                    if (!prevIn) output.Add(IntersectSegment(prev, curr, a, b, onAxisLines));
                    output.Add(curr);
                }
                else if (prevIn)
                {
                    output.Add(IntersectSegment(prev, curr, a, b, onAxisLines));
                }
            }
        }
        return output;
    }

    /// <summary>Where the segment <paramref name="p1"/>-<paramref name="p2"/> crosses the line <paramref name="a"/>-<paramref name="b"/>.
    /// With <paramref name="onAxisLines"/>, a crossing of an upright or level line takes that coordinate from the line:
    /// computed, it is an ulp off it in either precision, and rounding inward from there costs a row or column (#2952).
    /// The crossing is always held to the segment: of two edges that are nearly parallel the divisor is about 0, and the
    /// vertex computed from it lies anywhere up to infinity, so the area came out beyond the canvas.</summary>
    private static (T X, T Y) IntersectSegment<T>((T X, T Y) p1, (T X, T Y) p2, (T X, T Y) a, (T X, T Y) b,
        bool onAxisLines)
        where T : IFloatingPointIeee754<T>
    {
        var dx = p2.X - p1.X;
        var dy = p2.Y - p1.Y;
        var ex = b.X - a.X;
        var ey = b.Y - a.Y;
        var denom = dx * ey - dy * ex;
        var t = ((a.X - p1.X) * ey - (a.Y - p1.Y) * ex) / denom;
        t = T.IsFinite(t) ? T.Clamp(t, T.Zero, T.One) : T.Zero;
        return (
            onAxisLines && ex == T.Zero ? a.X : p1.X + t * dx,
            onAxisLines && ey == T.Zero ? a.Y : p1.Y + t * dy);
    }

    /// <summary>
    /// Inverse-transform a canvas rectangle to its bounding box in source-frame
    /// coordinates, then expand by <paramref name="halo"/> pixels (sampler /
    /// numerical cushion) and clamp to source bounds. Used by tile-pipelined
    /// strategies to figure out how much of the source frame needs to be
    /// touched for a given canvas strip -- only those pixels can project into
    /// the strip, the rest can be skipped entirely.
    /// </summary>
    /// <param name="canvasRect">Strip rectangle on the output canvas.</param>
    /// <param name="transformToCanvas">Frame's source -> canvas affine.</param>
    /// <param name="srcW">Source frame width.</param>
    /// <param name="srcH">Source frame height.</param>
    /// <param name="halo">Pixels to expand on each side: as far as the kernel that
    /// samples the rect reads. A bilinear warp: 1 px. A Lanczos-3 warp: 3 px (its
    /// six taps run from floor(p) - 2 to floor(p) + 3). Drizzle forward-project:
    /// 1 px, since the drop covers a unit cell at most. A demosaic into the rect
    /// needs none of its own: it reads the source as far as it has to.</param>
    public static PixelRect ProjectCanvasRectToSourceRect(
        PixelRect canvasRect, Matrix3x2 transformToCanvas, int srcW, int srcH, int halo)
    {
        if (!Matrix3x2.Invert(transformToCanvas, out var inverse))
        {
            // Non-invertible transform shouldn't happen for affine fits we
            // ship -- fall back to the whole source so the caller still gets
            // a non-empty result rather than dropping the frame silently.
            return new PixelRect(0, 0, srcW, srcH);
        }

        Span<Vector2> corners = stackalloc Vector2[4];
        corners[0] = new Vector2(canvasRect.X, canvasRect.Y);
        corners[1] = new Vector2(canvasRect.Right, canvasRect.Y);
        corners[2] = new Vector2(canvasRect.X, canvasRect.Bottom);
        corners[3] = new Vector2(canvasRect.Right, canvasRect.Bottom);

        var min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
        for (var i = 0; i < 4; i++)
        {
            var srcPos = Vector2.Transform(corners[i], inverse);
            min = Vector2.Min(min, srcPos);
            max = Vector2.Max(max, srcPos);
        }

        var x0 = Math.Max(0, (int)Math.Floor(min.X) - halo);
        var y0 = Math.Max(0, (int)Math.Floor(min.Y) - halo);
        var x1 = Math.Min(srcW, (int)Math.Ceiling(max.X) + halo);
        var y1 = Math.Min(srcH, (int)Math.Ceiling(max.Y) + halo);
        return new PixelRect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }
}
