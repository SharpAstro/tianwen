using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

/// <summary>The same numbers to the bit, sooner: the medians are looked for near where the round before found them, and the nine sums of a round are formed three vectors at a time, each in its old order.</summary>
sealed class Faster : Samples
{
    private double[] _x = [], _y = [], _v = [], _w = [], _off = [], _q = []; private float[] _some = [];
    private readonly float[] _median = [float.NaN, float.NaN, float.NaN, float.NaN]; private readonly float[] _mad = new float[4];
    public static long Looked, Missed, Kept; public static readonly long[] Ticks = new long[6]; private static readonly bool Split = Environment.GetEnvironmentVariable("SPLIT") == "1";
    private static long Lap(int part, long since) { if (!Split) { return 0; } var now = System.Diagnostics.Stopwatch.GetTimestamp(); Ticks[part] += now - since; return now; }

    protected override void Room(int most)
    {
        if (_scratch.Length >= most) { return; }
        base.Room(most); (_x, _y, _v, _w, _off, _q, _some) = (new double[most + 4], new double[most + 4], new double[most + 4], new double[most + 4], new double[most + 4], new double[8 * most + 32], new float[most + 8]);
    }

    protected override (float, float) Plane(Vector2 middle, int place, int n)
    {
        var values = _values[place].AsSpan(0, n); var weights = _weights[place].AsSpan(0, n); var at = _at[place].AsSpan(0, n); var off = _scratch.AsSpan(0, n);
        var lap = Lap(5, 0); values.CopyTo(off);
        var (median, mad, sigma) = SigmaNear(off, _median[place], _mad[place], First);
        (_median[place], _mad[place]) = (median, mad); lap = Lap(0, lap);
        var (height, slopeX, slopeY) = ((double)median, 0d, 0d);
        if (!(sigma > 0)) { return ((float)height, (float)sigma); }

        var dx = _x.AsSpan(0, n); var dy = _y.AsSpan(0, n); var v = _v.AsSpan(0, n); var w = _w.AsSpan(0, n); var r = _off.AsSpan(0, n); var q = _q.AsSpan(0, 8 * n);
        for (var i = 0; i < n; i++)
        {
            (dx[i], dy[i], v[i], w[i]) = (at[i].X - middle.X, at[i].Y - middle.Y, values[i], weights[i]);
            var row = q.Slice(8 * i, 8); (row[0], row[1], row[2], row[4], row[5], row[6]) = (1, dx[i], dy[i], dx[i], dy[i], dy[i]);
        }
        Residuals(v, dx, dy, height, slopeX, slopeY, r, off);
        var near = 0f; lap = Lap(1, lap);
        for (var step = 0; step < 5 && sigma > 0; step++)
        {
            var perReach = 1.0 / (Old.BiweightReach * sigma);
            // Each sample's share, four at a time; 0 where it stands too far off to count, which adds nothing to any sum.
            var share = MemoryMarshal.Cast<double, Vector256<double>>(_shares(n)); var (one, per) = (Vector256.Create(1d), Vector256.Create(perReach));
            var rs = MemoryMarshal.Cast<double, Vector256<double>>(_off.AsSpan(0, (n + 3) & ~3)); var ws = MemoryMarshal.Cast<double, Vector256<double>>(_w.AsSpan(0, (n + 3) & ~3));
            for (var i = 0; i < share.Length; i++) { var u = rs[i] * per; var inside = Vector256.Max(one - (u * u), Vector256<double>.Zero); share[i] = inside * inside * ws[i]; }
            lap = Lap(2, lap); var (a, b, c) = (Vector256<double>.Zero, Vector256<double>.Zero, Vector256<double>.Zero); var rows = MemoryMarshal.Cast<double, Vector256<double>>(q); var shares = MemoryMarshal.Cast<Vector256<double>, double>(share);
            for (var i = 0; i < n; i++)
            {
                var part = Vector256.Create(shares[i]) * rows[2 * i];               // the share times 1, dx, dy
                a += part;                                                           // w, x, y
                b += part * Vector256.Create(r[i]);                                  // v, xv, yv
                c += Vector256.Shuffle(part, Vector256.Create(1L, 1, 2, 3)) * rows[(2 * i) + 1]; // xx, xy, yy: (share dx) dx, (share dx) dy, (share dy) dy
            }
            lap = Lap(3, lap); var (sw, x, y, sv, xv, yv, xx, xy, yy) = (a[0], a[1], a[2], b[0], b[1], b[2], c[0], c[1], c[2]);
            if (!(sw > 0)) { break; }
            var (cxx, cxy, cyy) = (xx - (x * x / sw), xy - (x * y / sw), yy - (y * y / sw));
            var (cxv, cyv) = (xv - (x * sv / sw), yv - (y * sv / sw));
            var determinant = (cxx * cyy) - (cxy * cxy);
            var (bx, by) = determinant > 1e-6 * sw * sw ? (((cxv * cyy) - (cyv * cxy)) / determinant, ((cyv * cxx) - (cxv * cxy)) / determinant) : (0d, 0d);
            height += (sv - (bx * x) - (by * y)) / sw; slopeX += bx; slopeY += by;
            Residuals(v, dx, dy, height, slopeX, slopeY, r, off); lap = Lap(1, lap);
            (near, mad, sigma) = SigmaNear(off, step == 0 ? 0f : near, mad, Reach[step]); lap = Lap(4, lap);
        }
        return ((float)height, (float)sigma);
    }

    private double[] _share = [];
    private static readonly bool Wide = Environment.GetEnvironmentVariable("WIDE") == "1", Careful = Environment.GetEnvironmentVariable("CAREFUL") == "1";
    private static readonly float First = Wide ? 0.5f : 0.3f; private static readonly float[] Reach = Wide ? [0.35f, 0.15f, 0.15f, 0.15f, 0.15f] : [0.3f, 0.12f, 0.08f, 0.06f, 0.06f];

    public override void Gather(float[] plane, int rawWidth, int rawHeight, Level level, int[] colours, Matrix3x2 toCanvas, Deltas deltas, Grid grid, int column, int row, float scale, int halo)
    {
        if (Careful) { base.Gather(plane, rawWidth, rawHeight, level, colours, toCanvas, deltas, grid, column, row, scale, halo); return; }
        Array.Clear(_count); Array.Clear(_weight); Array.Clear(_sumX); Array.Clear(_sumY);
        var (left, right) = ((column * grid.ColumnWidth) - 0.5f, ((column + 1) * grid.ColumnWidth) - 0.5f);
        var (top, bottom) = ((row * grid.RowHeight) - 0.5f, ((row + 1) * grid.RowHeight) - 0.5f);
        var (x0, y0) = ((int)MathF.Floor(left), (int)MathF.Floor(top));
        var source = Old.Project(new Rect(x0, y0, (int)MathF.Ceiling(right) - x0, (int)MathF.Ceiling(bottom) - y0), toCanvas, rawWidth, rawHeight, halo);
        Room(((source.Width / 2) + 1) * ((source.Height / 2) + 1));
        var reach = scale; var perCell = 1f / (4f * reach * reach);
        for (var y = source.Y; y < source.Bottom; y++)
        {
            var line = plane.AsSpan(y * rawWidth, rawWidth);
            for (var x = source.X; x < source.Right; x++)
            {
                var v = line[x]; var place = Old.PlaceOf(x, y); var p = deltas.Place(colours[place], Vector2.Transform(new Vector2(x, y), toCanvas));
                var across = float.MinNative(p.X + reach, right) - float.MaxNative(p.X - reach, left); var down = float.MinNative(p.Y + reach, bottom) - float.MaxNative(p.Y - reach, top);
                if (float.IsNaN(v) || across <= 0f || down <= 0f) { continue; }
                var weight = across * down * perCell; var at = _count[place]++;
                _values[place][at] = level.Of(v, place); _weights[place][at] = weight; _at[place][at] = p; _weight[place] += weight; _sumX[place] += (double)weight * p.X; _sumY[place] += (double)weight * p.Y;
            }
        }
    }
    private Span<double> _shares(int n) { if (_share.Length < n + 4) { _share = new double[_off.Length]; } return _share.AsSpan(0, (n + 3) & ~3); }

    /// <summary>How far each value stands off the plane, as a double and as a float.</summary>
    private static void Residuals(ReadOnlySpan<double> v, ReadOnlySpan<double> dx, ReadOnlySpan<double> dy, double height, double slopeX, double slopeY, Span<double> r, Span<float> off)
    {
        var (h, sx, sy) = (Vector256.Create(height), Vector256.Create(slopeX), Vector256.Create(slopeY)); var i = 0;
        for (; i <= v.Length - 8; i += 8)
        {
            var one = Vector256.Create(v[i..]) - h - (sx * Vector256.Create(dx[i..])) - (sy * Vector256.Create(dy[i..]));
            var two = Vector256.Create(v[(i + 4)..]) - h - (sx * Vector256.Create(dx[(i + 4)..])) - (sy * Vector256.Create(dy[(i + 4)..]));
            one.CopyTo(r[i..]); two.CopyTo(r[(i + 4)..]); Vector256.Narrow(one, two).CopyTo(off[i..]);
        }
        for (; i < v.Length; i++) { r[i] = v[i] - height - (slopeX * dx[i]) - (slopeY * dy[i]); off[i] = (float)r[i]; }
    }

    /// <summary>RobustSigma, its two medians looked for near the ones that are expected; <paramref name="reach"/> is how far, in robust sigmas.</summary>
    private (float Median, float Mad, double Sigma) SigmaNear(Span<float> values, float median, float mad, float reach)
    {
        if (!(mad > 0) || float.IsNaN(median)) { (median, mad) = (Old.MedianFast(values), 0f); }
        else { median = MedianNear(values, median, reach * 1.4826f * mad); }
        Old.AbsoluteDeviationsInPlace(values, median);
        mad = mad > 0 ? MedianNear(values, mad, 0.6f * reach * mad) : Old.MedianFast(values);
        if (mad > 0) { return (median, mad, 1.4826 * mad); }
        var step = float.PositiveInfinity;
        foreach (var deviation in values) { if (deviation > 0 && deviation < step) { step = deviation; } }
        return (median, mad, float.IsPositiveInfinity(step) ? 0 : 0.74 * step);
    }

    /// <summary>The median of <paramref name="values"/>: only those within <paramref name="reach"/> of <paramref name="near"/> are sorted, where the middle ranks prove to be among them, else all.</summary>
    private float MedianNear(Span<float> values, float near, float reach)
    {
        Looked++;
        var (from, to) = (near - reach, near + reach); var (low, high) = (Vector256.Create(from), Vector256.Create(to)); var (below, count, i) = (0, 0, 0); var some = _some;
        for (; i <= values.Length - 8; i += 8)
        {
            var x = Vector256.Create((ReadOnlySpan<float>)values[i..]); below += BitOperations.PopCount(Vector256.LessThan(x, low).ExtractMostSignificantBits());
            for (var hits = (Vector256.GreaterThanOrEqual(x, low) & Vector256.LessThanOrEqual(x, high)).ExtractMostSignificantBits(); hits != 0; hits &= hits - 1) { some[count++] = values[i + BitOperations.TrailingZeroCount(hits)]; }
        }
        for (; i < values.Length; i++) { var x = values[i]; if (x < from) { below++; } else if (x <= to) { some[count++] = x; } }
        Kept += count; var middle = values.Length / 2 - below;
        if (middle < 1 || middle >= count) { Missed++; return Old.MedianFast(values); }
        var found = some.AsSpan(0, count); Old.QuickSelect(found, middle); var upper = found[middle];
        if ((values.Length & 1) == 1) { return upper; }
        var lower = found[0]; for (var k = 1; k < middle; k++) { if (found[k] > lower) { lower = found[k]; } }
        return (lower + upper) * 0.5f;
    }
}
