// LocalSky.BlockSamples and StatisticsHelper as they are in TianWen.Lib, word for word but for the types around them.
using System.Numerics;
using System.Runtime.CompilerServices;

readonly record struct Rect(int X, int Y, int Width, int Height) { public int Right => X + Width; public int Bottom => Y + Height; }
readonly record struct Grid(int PictureWidth, int PictureHeight, int Columns, int Rows)
{
    public static Grid For(int w, int h, int px) => new(w, h, Math.Max(1, (w + px / 2) / px), Math.Max(1, (h + px / 2) / px));
    public float ColumnWidth => PictureWidth / (float)Columns; public float RowHeight => PictureHeight / (float)Rows;
}
sealed class Level(float[] subtract, float[] multiply) { [MethodImpl(MethodImplOptions.AggressiveInlining)] public float Of(float value, int place) => (value - subtract[place]) * multiply[place]; }
readonly struct Deltas(Vector2 red, Vector2 green, Vector2 blue)
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Vector2 Place(int channel, Vector2 p) => channel switch { 0 => p + (red - (p * 0f)), 1 => p + (green - (p * 0f)), _ => p + (blue - (p * 0f)) };
}

static class Old
{
    public const int Places = 4; public const double BiweightReach = 4.685;
    public static int PlaceOf(int x, int y) => ((y & 1) << 1) | (x & 1);

    public static Rect Project(Rect canvasRect, Matrix3x2 toCanvas, int srcW, int srcH, int halo)
    {
        Matrix3x2.Invert(toCanvas, out var inverse);
        Span<Vector2> corners = [new(canvasRect.X, canvasRect.Y), new(canvasRect.Right, canvasRect.Y), new(canvasRect.X, canvasRect.Bottom), new(canvasRect.Right, canvasRect.Bottom)];
        var min = new Vector2(float.PositiveInfinity); var max = new Vector2(float.NegativeInfinity);
        foreach (var c in corners) { var s = Vector2.Transform(c, inverse); min = Vector2.Min(min, s); max = Vector2.Max(max, s); }
        var x0 = Math.Max(0, (int)Math.Floor(min.X) - halo); var y0 = Math.Max(0, (int)Math.Floor(min.Y) - halo);
        var x1 = Math.Min(srcW, (int)Math.Ceiling(max.X) + halo); var y1 = Math.Min(srcH, (int)Math.Ceiling(max.Y) + halo);
        return new Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static float MedianFast(Span<float> values)
    {
        var n = values.Length;
        if (n == 0) return float.NaN;
        if (n == 1) return values[0];
        var mid = n / 2;
        QuickSelect(values, mid);
        var upper = values[mid];
        if ((n & 1) == 1) return upper;
        var lower = values[0];
        for (var i = 1; i < mid; i++) { if (values[i] > lower) lower = values[i]; }
        return (lower + upper) * 0.5f;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void QuickSelect(Span<float> v, int k)
    {
        int lo = 0, hi = v.Length - 1;
        while (lo < hi)
        {
            int m = lo + ((hi - lo) >> 1);
            if (v[lo] > v[hi]) (v[lo], v[hi]) = (v[hi], v[lo]);
            if (v[m] > v[hi]) (v[m], v[hi]) = (v[hi], v[m]);
            if (v[lo] > v[m]) (v[lo], v[m]) = (v[m], v[lo]);
            var pivot = v[m];
            int i = lo - 1, j = hi + 1;
            while (true)
            {
                while (v[++i] < pivot) { }
                while (v[--j] > pivot) { }
                if (i >= j) break;
                (v[i], v[j]) = (v[j], v[i]);
            }
            if (k <= j) hi = j; else lo = j + 1;
        }
    }

    public static void AbsoluteDeviationsInPlace(Span<float> values, float centre)
    {
        var width = Vector<float>.Count; var centreVec = new Vector<float>(centre); var i = 0;
        for (; i <= values.Length - width; i += width) { Vector.Abs(new Vector<float>(values[i..]) - centreVec).CopyTo(values[i..]); }
        for (; i < values.Length; i++) { values[i] = MathF.Abs(values[i] - centre); }
    }

    public static (float Median, double Sigma) RobustSigma(Span<float> values)
    {
        var median = MedianFast(values); AbsoluteDeviationsInPlace(values, median); var mad = MedianFast(values);
        if (mad > 0) { return (median, 1.4826 * mad); }
        var step = float.PositiveInfinity;
        foreach (var deviation in values) { if (deviation > 0 && deviation < step) { step = deviation; } }
        return (median, float.IsPositiveInfinity(step) ? 0 : 0.74 * step);
    }

    public static (float Height, float Spread) RobustPlaneAt(Vector2 middle, ReadOnlySpan<float> values, ReadOnlySpan<float> weights, ReadOnlySpan<Vector2> at, Span<float> off)
    {
        values.CopyTo(off);
        var (median, sigma) = RobustSigma(off);
        var (height, slopeX, slopeY) = ((double)median, 0d, 0d);
        for (var step = 0; step < 5 && sigma > 0; step++)
        {
            var perReach = 1.0 / (BiweightReach * sigma);
            double w = 0, x = 0, y = 0, xx = 0, xy = 0, yy = 0, v = 0, xv = 0, yv = 0;
            for (var i = 0; i < values.Length; i++)
            {
                double dx = at[i].X - middle.X, dy = at[i].Y - middle.Y;
                var residual = values[i] - height - (slopeX * dx) - (slopeY * dy);
                var u = residual * perReach;
                var inside = 1.0 - (u * u);
                if (inside <= 0) { continue; }
                var share = inside * inside * weights[i];
                w += share; x += share * dx; y += share * dy; xx += share * dx * dx; xy += share * dx * dy; yy += share * dy * dy; v += share * residual; xv += share * dx * residual; yv += share * dy * residual;
            }
            if (!(w > 0)) { break; }
            var (cxx, cxy, cyy) = (xx - (x * x / w), xy - (x * y / w), yy - (y * y / w));
            var (cxv, cyv) = (xv - (x * v / w), yv - (y * v / w));
            var determinant = (cxx * cyy) - (cxy * cxy);
            var (bx, by) = determinant > 1e-6 * w * w ? (((cxv * cyy) - (cyv * cxy)) / determinant, ((cyv * cxx) - (cxv * cxy)) / determinant) : (0d, 0d);
            height += (v - (bx * x) - (by * y)) / w; slopeX += bx; slopeY += by;
            for (var i = 0; i < values.Length; i++) { off[i] = (float)(values[i] - height - (slopeX * (at[i].X - middle.X)) - (slopeY * (at[i].Y - middle.Y))); }
            sigma = RobustSigma(off).Sigma;
        }
        return ((float)height, (float)sigma);
    }
}

class Samples
{
    protected readonly float[][] _values = [[], [], [], []]; protected readonly float[][] _weights = [[], [], [], []]; protected readonly Vector2[][] _at = [[], [], [], []];
    protected readonly int[] _count = new int[4]; protected readonly double[] _weight = new double[4]; protected readonly double[] _sumX = new double[4]; protected readonly double[] _sumY = new double[4]; protected float[] _scratch = [];

    public virtual void Gather(float[] plane, int rawWidth, int rawHeight, Level level, int[] colours, Matrix3x2 toCanvas, Deltas deltas, Grid grid, int column, int row, float scale, int halo)
    {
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
                var across = MathF.Min(p.X + reach, right) - MathF.Max(p.X - reach, left); var down = MathF.Min(p.Y + reach, bottom) - MathF.Max(p.Y - reach, top);
                if (float.IsNaN(v) || across <= 0f || down <= 0f) { continue; }
                var weight = across * down * perCell; var at = _count[place]++;
                _values[place][at] = level.Of(v, place); _weights[place][at] = weight; _at[place][at] = p; _weight[place] += weight; _sumX[place] += (double)weight * p.X; _sumY[place] += (double)weight * p.Y;
            }
        }
    }

    protected virtual void Room(int most)
    {
        if (_scratch.Length >= most) { return; }
        _scratch = new float[most]; for (var p = 0; p < 4; p++) { _values[p] = new float[most]; _weights[p] = new float[most]; _at[p] = new Vector2[most]; }
    }

    public (float Sky, float Spread, float AtX, float AtY) Read(int place, float enough)
    {
        var (n, weight) = (_count[place], _weight[place]);
        if (n == 0 || weight < enough) { return (float.NaN, float.NaN, float.NaN, float.NaN); }
        var middle = new Vector2((float)(_sumX[place] / weight), (float)(_sumY[place] / weight));
        var (sky, spread) = Plane(middle, place, n);
        return (sky, spread, middle.X, middle.Y);
    }

    protected virtual (float, float) Plane(Vector2 middle, int place, int n) => Old.RobustPlaneAt(middle, _values[place].AsSpan(0, n), _weights[place].AsSpan(0, n), _at[place].AsSpan(0, n), _scratch.AsSpan(0, n));
}
