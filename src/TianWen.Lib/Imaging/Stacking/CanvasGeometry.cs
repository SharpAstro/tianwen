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

    /// <summary>
    /// For each transform, computes the canvas-space AABB ("footprint") of
    /// the warped source rectangle. Also computes the convex intersection
    /// of all warped quads and returns its AABB as <c>StatsRect</c> -- the
    /// box of the region where every frame contributes, useful for stretch statistics. That box is that region
    /// only where no frame is turned against the others: <c>ReachedRect</c> is the largest rectangle that lies
    /// INSIDE it, the one to state as reached by every frame and to crop to (#2952).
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
        var intersectionPoly = new List<Vector2>
        {
            new(0f,       0f),
            new(canvasW,  0f),
            new(canvasW,  canvasH),
            new(0f,       canvasH),
        };
        // Heap-allocate quad buffer once outside the loop (CA2014).
        var quad = new Vector2[4];
        var footprints = new List<PixelRect>(transforms.Count);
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

            EnsureCwInCanvas(quad);
            intersectionPoly = ClipConvex(intersectionPoly, quad);
            if (intersectionPoly.Count == 0) break;
        }
        // If clipping bailed early, pad the remaining footprints with the
        // full canvas rect so the caller still gets one PixelRect per frame.
        while (footprints.Count < transforms.Count)
        {
            footprints.Add(new PixelRect(0, 0, canvasW, canvasH));
        }

        SnapToWholePixels(intersectionPoly);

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
        return (footprints, statsRect, LargestRectangleInside(intersectionPoly));
    }

    /// <summary>How near a whole pixel a clipped vertex counts as on it.</summary>
    private const float WholePixelTolerance = 0.01f;

    /// <summary>
    /// Puts a coordinate within <see cref="WholePixelTolerance"/> of a whole pixel on it. The clip leaves a vertex of an
    /// edge that lies on one off it by an ulp, and rounding inward from there costs both rectangles a whole row or column
    /// (#2952); an edge that was upright or level is so again.
    /// </summary>
    private static void SnapToWholePixels(List<Vector2> polygon)
    {
        for (var i = 0; i < polygon.Count; i++)
        {
            polygon[i] = new Vector2(Snap(polygon[i].X), Snap(polygon[i].Y));
        }

        static float Snap(float value)
            => MathF.Abs(value - MathF.Round(value)) <= WholePixelTolerance ? MathF.Round(value) : value;
    }

    /// <summary>
    /// The largest axis-aligned rectangle of whole pixels inside a convex polygon; empty where it holds none.
    /// </summary>
    /// <remarks>
    /// A convex polygon's lower edge is a convex function of x and its upper edge a concave one, so a rectangle from
    /// column <c>x0</c> to <c>x1</c> lies inside it exactly when it does at those two columns. For a left edge the area
    /// then rises to one peak and falls as the right edge moves out, so the right edge is found by bisection.
    /// </remarks>
    private static PixelRect LargestRectangleInside(List<Vector2> polygon)
    {
        if (polygon.Count < 3)
        {
            return PixelRect.Empty;
        }

        float xMin = float.PositiveInfinity, xMax = float.NegativeInfinity;
        foreach (var v in polygon)
        {
            xMin = MathF.Min(xMin, v.X);
            xMax = MathF.Max(xMax, v.X);
        }

        var first = (int)MathF.Ceiling(xMin);
        var columns = (int)MathF.Floor(xMax) - first + 1;
        if (columns < 2)
        {
            return PixelRect.Empty;
        }

        // The polygon's lowest and highest y at every whole column.
        var low = new float[columns];
        var high = new float[columns];
        low.AsSpan().Fill(float.PositiveInfinity);
        high.AsSpan().Fill(float.NegativeInfinity);
        for (var e = 0; e < polygon.Count; e++)
        {
            var a = polygon[e];
            var b = polygon[(e + 1) % polygon.Count];
            var from = Math.Max(0, (int)MathF.Ceiling(MathF.Min(a.X, b.X)) - first);
            var to = Math.Min(columns - 1, (int)MathF.Floor(MathF.Max(a.X, b.X)) - first);
            for (var i = from; i <= to; i++)
            {
                // An upright edge spans its two ends at its one column.
                var (y0, y1) = a.X == b.X
                    ? (MathF.Min(a.Y, b.Y), MathF.Max(a.Y, b.Y))
                    : EdgeAt(a, b, first + i);
                low[i] = MathF.Min(low[i], y0);
                high[i] = MathF.Max(high[i], y1);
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

            var top = (int)MathF.Ceiling(MathF.Max(low[left], low[lo]));
            var height = (int)MathF.Floor(MathF.Min(high[left], high[lo])) - top;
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
            => (double)(right - left) * (MathF.Min(high[left], high[right]) - MathF.Max(low[left], low[right]));

        static (float, float) EdgeAt(Vector2 a, Vector2 b, float x)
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
    /// fully outside clip.</summary>
    private static List<Vector2> ClipConvex(List<Vector2> subject, ReadOnlySpan<Vector2> clip)
    {
        var output = new List<Vector2>(subject);
        var input = new List<Vector2>(subject.Count + 2);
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
                var currIn = currSide >= 0;
                var prevIn = prevSide >= 0;
                if (currIn)
                {
                    if (!prevIn) output.Add(IntersectSegment(prev, curr, a, b));
                    output.Add(curr);
                }
                else if (prevIn)
                {
                    output.Add(IntersectSegment(prev, curr, a, b));
                }
            }
        }
        return output;
    }

    private static Vector2 IntersectSegment(Vector2 p1, Vector2 p2, Vector2 a, Vector2 b)
    {
        var dx = p2.X - p1.X;
        var dy = p2.Y - p1.Y;
        var ex = b.X - a.X;
        var ey = b.Y - a.Y;
        var denom = dx * ey - dy * ex;
        var t = ((a.X - p1.X) * ey - (a.Y - p1.Y) * ex) / denom;
        return new Vector2(p1.X + t * dx, p1.Y + t * dy);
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
    /// <param name="halo">Pixels to expand on each side for sampler safety
    /// (bilinear: 1 px; AHD: 5 px; drizzle forward-project: 1 px is sufficient
    /// since the drop covers a unit cell at most).</param>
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
