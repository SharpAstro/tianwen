using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging.StarRemoval.Scoring;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// The form of a photo's own stars, per colour: how high a star stands at every place about its centre, 1 in the centre. Read
/// off the photo's clean, unburnt stars (up to <see cref="MostStars"/>), whatever the lens made of them, so the small stars round
/// a giant can be set aside while the giant is measured.
/// </summary>
internal sealed class StarForm
{
    /// <summary>How far from its centre a star has light, pixels.</summary>
    public const double ReachPx = 11;

    /// <summary>The stamp a star is drawn on: this many pixels either side of its middle one.</summary>
    public const int StampHalf = (int)ReachPx + 1;

    /// <summary>The most stars the form is read off, and the fewest it can be.</summary>
    public const int MostStars = 140;

    /// <inheritdoc cref="MostStars"/>
    public const int FewestStars = 12;

    // The table's points per pixel, and its side.
    private const int Fine = 16;
    private const int TableSide = (2 * StampHalf * Fine) + 1;

    // How wrong the form is at least: that much near its middle, and further out less and less, as a star's own light. What the form lacks
    // out there shows only on a very bright star, and beside a giant it would be taken for one of the giant's rays.
    private const double LeastWrong = .0004, LeastWrongFall = 3;
    private const int LeastWrongRings = 7;

    // Close together where a star is steep, wide apart in its wings.
    private static readonly CubicSplines Splines = new([-ReachPx, -8, -6, -4.5, -3.25, -2.25, -1.5, -.75, 0, .75, 1.5, 2.25, 3.25, 4.5, 6, 8, ReachPx]);

    // Per colour: the height, and its slopes along x and y, on the table's points.
    private readonly float[][] _height, _slopeX, _slopeY;
    private double[][] _wrong = [];

    private StarForm(double[][] numbers)
    {
        var side = Splines.Count;
        var firsts = new int[TableSide];
        var values = new double[TableSide * 4];
        for (var k = 0; k < TableSide; k++)
        {
            firsts[k] = Splines.At(((double)k / Fine) - StampHalf, values.AsSpan(k * 4, 4));
        }
        _height = new float[numbers.Length][];
        _slopeX = new float[numbers.Length][];
        _slopeY = new float[numbers.Length][];
        Parallel.For(0, numbers.Length, c =>
        {
            var table = new double[TableSide * TableSide];
            for (var y = 0; y < TableSide; y++)
            {
                for (var x = 0; x < TableSide; x++)
                {
                    var (dx, dy) = (((double)x / Fine) - StampHalf, ((double)y / Fine) - StampHalf);
                    var fade = Math.Clamp((ReachPx - Math.Sqrt((dx * dx) + (dy * dy))) / 1.5, 0, 1);
                    if (fade <= 0)
                    {
                        continue;
                    }
                    var sum = 0.0;
                    for (var i = 0; i < 4; i++)
                    {
                        var row = (firsts[x] + i) * side;
                        for (var j = 0; j < 4; j++)
                        {
                            sum += numbers[c][row + firsts[y] + j] * values[(x * 4) + i] * values[(y * 4) + j];
                        }
                    }
                    // A star adds light and takes none. Beside a star with a burnt middle, thousands of times the noise high, a wing a hair
                    // under nothing would be a dark rim.
                    table[(y * TableSide) + x] = Math.Max(sum * fade, 0);
                }
            }
            var middle = table[table.Length / 2];
            _height[c] = Array.ConvertAll(table, v => (float)(v / middle));
            _slopeX[c] = SlopeOf(_height[c], 1);
            _slopeY[c] = SlopeOf(_height[c], TableSide);
        });
    }

    // The change over a pixel, by the points on either side (the one there is at the table's rim).
    private static float[] SlopeOf(float[] table, int stride)
    {
        var result = new float[table.Length];
        for (var y = 0; y < TableSide; y++)
        {
            for (var x = 0; x < TableSide; x++)
            {
                var at = (y * TableSide) + x;
                var along = stride == 1 ? x : y;
                var (before, after) = (along > 0 ? at - stride : at, along < TableSide - 1 ? at + stride : at);
                result[at] = (table[after] - table[before]) * Fine * stride / (after - before);
            }
        }
        return result;
    }

    /// <summary>How many colours.</summary>
    public int Channels => _height.Length;

    /// <summary>The height at a place about the centre, every colour.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void At(double dx, double dy, Span<double> height)
    {
        var place = new Place(dx, dy);
        for (var c = 0; c < height.Length; c++)
        {
            height[c] = place.Read(_height[c]);
        }
    }

    /// <summary>The height at a place about the centre and its slopes along x and y, every colour.</summary>
    public void At(double dx, double dy, Span<double> height, Span<double> slopeX, Span<double> slopeY)
    {
        var place = new Place(dx, dy);
        for (var c = 0; c < height.Length; c++)
        {
            height[c] = place.Read(_height[c]);
            slopeX[c] = place.Read(_slopeX[c]);
            slopeY[c] = place.Read(_slopeY[c]);
        }
    }

    // A place on the table: its four points and their shares.
    private readonly struct Place
    {
        private readonly int _at, _right, _down;
        private readonly double _fx, _fy;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Place(double dx, double dy)
        {
            var x = Math.Clamp((dx + StampHalf) * Fine, 0, TableSide - 1);
            var y = Math.Clamp((dy + StampHalf) * Fine, 0, TableSide - 1);
            var (left, up) = ((int)x, (int)y);
            (_fx, _fy) = (x - left, y - up);
            _at = (up * TableSide) + left;
            _right = left < TableSide - 1 ? 1 : 0;
            _down = up < TableSide - 1 ? TableSide : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double Read(float[] table)
            => (((table[_at] * (1 - _fx)) + (table[_at + _right] * _fx)) * (1 - _fy))
                + (((table[_at + _down] * (1 - _fx)) + (table[_at + _down + _right] * _fx)) * _fy);
    }

    /// <summary>How wrong the form is at <paramref name="r"/> px from a star's centre, as a share of the star's height.</summary>
    public double WrongAt(int channel, double r)
    {
        var rings = _wrong[channel];
        if (r > rings.Length - .5)
        {
            return 0;
        }
        var place = Math.Max(0, r - .5);
        var ring = Math.Min((int)place, rings.Length - 1);
        return rings[ring] + ((rings[Math.Min(ring + 1, rings.Length - 1)] - rings[ring]) * (place - ring));
    }

    /// <summary>Reads the form off a photo. Null where it holds too few clean stars to say.</summary>
    /// <param name="planes">The photo less its ground, a plane per colour.</param>
    /// <param name="width">The planes' width.</param>
    /// <param name="height">The planes' height.</param>
    /// <param name="sigma">The sky's noise, per colour.</param>
    /// <param name="leftOut">Pixels with no data, and burnt ones.</param>
    /// <param name="top">The height at which a star is burnt, per colour.</param>
    /// <param name="distance">Each pixel's distance from the giant; stars in its glare are not used.</param>
    /// <param name="starsUsed">How many stars were found clean.</param>
    public static StarForm? Measure(float[][] planes, int width, int height, double[] sigma, bool[] leftOut, double[] top, float[] distance, out int starsUsed)
    {
        var places = CleanStars(planes, width, height, sigma, leftOut, top, distance);
        starsUsed = places.Count;
        return places.Count < FewestStars ? null : new Reading(planes, width, sigma, places).Run();
    }

    private const double GlarePx = 150;

    // The brightest stars that stand alone, are not burnt and lie in no glare, brightest first.
    private static List<(int X, int Y)> CleanStars(float[][] planes, int width, int height, double[] sigma, bool[] leftOut, double[] top, float[] distance)
    {
        var sum = new float[width * height];
        for (var i = 0; i < sum.Length; i++)
        {
            if (!leftOut[i])
            {
                var s = 0.0;
                for (var c = 0; c < planes.Length; c++)
                {
                    s += planes[c][i] / sigma[c];
                }
                sum[i] = (float)s;
            }
        }
        var smooth = DigFill.Gaussian(sum, width, height, .7);
        var peaks = NumpyParity.MaximumFilter(smooth, width, height, 9);
        var alone = NumpyParity.MaximumFilter(smooth, width, height, (2 * StampHalf) + 1);
        var found = new List<(int X, int Y, double Height)>();
        Span<double> heights = stackalloc double[planes.Length];
        for (var y = StampHalf + 1; y < height - StampHalf - 1; y++)
        {
            for (var x = StampHalf + 1; x < width - StampHalf - 1; x++)
            {
                var i = (y * width) + x;
                if (smooth[i] != peaks[i] || !(distance[i] > GlarePx) || leftOut[i] || !(smooth[i] > 40) || alone[i] > smooth[i] * 1.001)
                {
                    continue;
                }
                var burnt = 0.0;
                for (var c = 0; c < planes.Length; c++)
                {
                    heights[c] = planes[c][i] / sigma[c];
                    burnt = Math.Max(burnt, planes[c][i] / top[c]);
                }
                var middle = StatisticsHelper.MedianFast(heights);
                if (middle > 40 && burnt < .45)
                {
                    found.Add((x, y, middle));
                }
            }
        }
        // The place breaks a tie, so the order never depends on the sort.
        found.Sort(static (a, b) => a.Height != b.Height ? b.Height.CompareTo(a.Height) : (a.Y, a.X).CompareTo((b.Y, b.X)));
        var ownPx = OwnPx(found, smooth, width);
        var clean = new List<(int X, int Y)>();
        foreach (var (x, y, _) in found)
        {
            if (StandsAlone(x, y))
            {
                clean.Add((x, y));
                if (clean.Count == MostStars)
                {
                    break;
                }
            }
        }
        return clean;

        bool StandsAlone(int x, int y)
        {
            var most = .35 * smooth[(y * width) + x];
            for (var dy = -StampHalf; dy <= StampHalf; dy++)
            {
                for (var dx = -StampHalf; dx <= StampHalf; dx++)
                {
                    var i = ((y + dy) * width) + x + dx;
                    if (leftOut[i] || ((dx * dx) + (dy * dy) >= ownPx * ownPx && smooth[i] > most))
                    {
                        return false;
                    }
                }
            }
            return true;
        }
    }

    // How far from its middle a star of this photo comes down to a quarter: what is bright further out is another star's. Where a photo
    // draws its stars wide, 4 px off is still a star's own light, and none of them would seem to stand alone.
    private static int OwnPx(List<(int X, int Y, double Height)> stars, float[] smooth, int width)
    {
        const int leastPx = 4, mostPx = 8;
        const double quarter = .25;
        var r = leastPx;
        while (r < mostPx && stars.Count > 0)
        {
            var left = new float[stars.Count];
            for (var k = 0; k < left.Length; k++)
            {
                var i = (stars[k].Y * width) + stars[k].X;
                Span<float> beside = [smooth[i - r], smooth[i + r], smooth[i - (r * width)], smooth[i + (r * width)]];
                left[k] = StatisticsHelper.MedianFast(beside) / smooth[i];
            }
            if (StatisticsHelper.MedianFast(left) <= quarter)
            {
                break;
            }
            r++;
        }
        return r;
    }

    // The form, the stars' places and their heights, read in turns from the stars' own pixels.
    private sealed class Reading
    {
        private const int Side = (2 * StampHalf) + 1;
        private const int Pixels = Side * Side;
        private const int Rounds = 5;

        private readonly double[] _sigma;
        private readonly int _stars;
        private readonly int _channels;

        // Star after star, colour after colour, its stamp less the sky round it.
        private readonly double[] _stamps;
        private readonly double[] _x, _y;
        private readonly double[] _light;

        // Star after star, whether a pixel is believed: one that is off in any colour is another star's.
        private readonly bool[] _believed;

        public Reading(float[][] planes, int width, double[] sigma, List<(int X, int Y)> places)
        {
            (_sigma, _stars, _channels) = (sigma, places.Count, planes.Length);
            _stamps = new double[_stars * _channels * Pixels];
            _x = new double[_stars];
            _y = new double[_stars];
            _light = new double[_stars * _channels];
            _believed = new bool[_stars * Pixels];
            Array.Fill(_believed, true);
            Parallel.For(0, _stars, k =>
            {
                Cut(planes, width, places[k], k);
                Centre(k);
                for (var c = 0; c < _channels; c++)
                {
                    var stamp = Stamp(k, c);
                    var most = double.NegativeInfinity;
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            most = Math.Max(most, stamp[((StampHalf + dy) * Side) + StampHalf + dx]);
                        }
                    }
                    _light[(k * _channels) + c] = most;
                }
            });
        }

        private Span<double> Stamp(int star, int channel) => _stamps.AsSpan(((star * _channels) + channel) * Pixels, Pixels);

        private static (int X, int Y) PlaceOf(int pixel) => ((pixel % Side) - StampHalf, (pixel / Side) - StampHalf);

        private void Cut(float[][] planes, int width, (int X, int Y) place, int star)
        {
            var sky = new List<double>(Pixels);
            for (var c = 0; c < _channels; c++)
            {
                var stamp = Stamp(star, c);
                sky.Clear();
                for (var i = 0; i < Pixels; i++)
                {
                    var (dx, dy) = PlaceOf(i);
                    stamp[i] = planes[c][((place.Y + dy) * width) + place.X + dx];
                    if (Math.Sqrt((dx * dx) + (dy * dy)) is > 8.5 and < ReachPx)
                    {
                        sky.Add(stamp[i]);
                    }
                }
                var level = GiantMath.Median(sky);
                for (var i = 0; i < Pixels; i++)
                {
                    stamp[i] -= level;
                }
            }
        }

        // The star's middle, by its light under a narrow window that follows it.
        private void Centre(int star)
        {
            Span<double> light = stackalloc double[Pixels];
            light.Clear();
            for (var c = 0; c < _channels; c++)
            {
                var stamp = Stamp(star, c);
                for (var i = 0; i < Pixels; i++)
                {
                    light[i] += stamp[i] / _sigma[c];
                }
            }
            var (x, y) = (0.0, 0.0);
            for (var round = 0; round < 4; round++)
            {
                double sum = 0, sumX = 0, sumY = 0;
                for (var i = 0; i < Pixels; i++)
                {
                    var (px, py) = PlaceOf(i);
                    var (dx, dy) = (px - x, py - y);
                    var w = Math.Max(light[i], 0) * Math.Exp(-.5 * ((dx * dx) + (dy * dy)) / (1.6 * 1.6));
                    (sum, sumX, sumY) = (sum + w, sumX + (w * dx), sumY + (w * dy));
                }
                (x, y) = (Math.Clamp(x + (2 * sumX / sum), -1.2, 1.2), Math.Clamp(y + (2 * sumY / sum), -1.2, 1.2));
            }
            (_x[star], _y[star]) = (x, y);
        }

        public StarForm Run()
        {
            var form = Fit();
            for (var round = 1; round < Rounds; round++)
            {
                Parallel.For(0, _stars, k => Refine(form, k, lastRound: false));
                form = Fit();
            }
            // How wrong it is, at the heights it gives the stars in the places it was fitted at.
            Parallel.For(0, _stars, k => Refine(form, k, lastRound: true));
            form._wrong = Wrong(form);
            return form;
        }

        // The form that fits every star's pixels best, a smooth one where they leave it open.
        private StarForm Fit()
        {
            var side = Splines.Count;
            var unknowns = side * side;
            var bends = Splines.Bends();
            var numbers = new double[_channels][];
            var firsts = new int[_stars * Side * 2];
            var values = new double[_stars * Side * 8];
            for (var k = 0; k < _stars; k++)
            {
                for (var i = 0; i < Side; i++)
                {
                    var at = ((k * Side) + i) * 2;
                    firsts[at] = Splines.At(i - StampHalf - _x[k], values.AsSpan(at * 4, 4));
                    firsts[at + 1] = Splines.At(i - StampHalf - _y[k], values.AsSpan((at + 1) * 4, 4));
                }
            }
            Parallel.For(0, _channels, c =>
            {
                var normal = new double[unknowns, unknowns];
                var right = new double[unknowns];
                Span<double> products = stackalloc double[16];
                Span<int> which = stackalloc int[16];
                for (var k = 0; k < _stars; k++)
                {
                    var light = _light[(k * _channels) + c];
                    var noise = _sigma[c] / light;
                    var weight = 1 / ((noise * noise) + (.02 * .02));
                    var stamp = Stamp(k, c);
                    for (var i = 0; i < Pixels; i++)
                    {
                        var (px, py) = PlaceOf(i);
                        var (dx, dy) = (px - _x[k], py - _y[k]);
                        if (!_believed[(k * Pixels) + i] || Math.Sqrt((dx * dx) + (dy * dy)) >= ReachPx)
                        {
                            continue;
                        }
                        var column = ((k * Side) + (i % Side)) * 2;
                        var row = (((k * Side) + (i / Side)) * 2) + 1;
                        for (var a = 0; a < 4; a++)
                        {
                            for (var b = 0; b < 4; b++)
                            {
                                products[(a * 4) + b] = values[(column * 4) + a] * values[(row * 4) + b];
                                which[(a * 4) + b] = ((firsts[column] + a) * side) + firsts[row] + b;
                            }
                        }
                        // The products' numbers rise, so only the half under the diagonal is summed.
                        for (var a = 0; a < 16; a++)
                        {
                            var share = weight * products[a];
                            right[which[a]] += share * stamp[i] / light;
                            for (var b = 0; b <= a; b++)
                            {
                                normal[which[a], which[b]] += share * products[b];
                            }
                        }
                    }
                }
                var mean = 0.0;
                for (var i = 0; i < unknowns; i++)
                {
                    mean += normal[i, i] / unknowns;
                }
                for (var i = 0; i < unknowns; i++)
                {
                    for (var j = 0; j < i; j++)
                    {
                        normal[i, j] += 3e-3 * mean * BendOf(i, j);
                        normal[j, i] = normal[i, j];
                    }
                    normal[i, i] += (3e-3 * mean * BendOf(i, i)) + (1e-9 * mean);
                }
                numbers[c] = PolynomialLeastSquares.SolveNormalEquations(normal, right)
                    ?? throw new InvalidOperationException("the star form's own smoothing makes this solvable");
            });
            return new StarForm(numbers);

            double BendOf(int i, int j)
            {
                var ((a, b), (p, q)) = ((i / side, i % side), (j / side, j % side));
                return (b == q ? bends[a, p] : 0) + (a == p ? bends[b, q] : 0);
            }
        }

        // One star's height and place on the form, and which of its pixels to believe; its height alone in the last round.
        private void Refine(StarForm form, int star, bool lastRound)
        {
            Span<double> h = stackalloc double[_channels];
            Span<double> sx = stackalloc double[_channels];
            Span<double> sy = stackalloc double[_channels];
            Span<double> own = stackalloc double[_channels];
            Span<double> square = stackalloc double[_channels];
            own.Clear();
            square.Clear();
            var light = _light.AsSpan(star * _channels, _channels);
            for (var i = 0; i < Pixels; i++)
            {
                var (px, py) = PlaceOf(i);
                var (dx, dy) = (px - _x[star], py - _y[star]);
                if (!_believed[(star * Pixels) + i] || Math.Sqrt((dx * dx) + (dy * dy)) >= 4.5)
                {
                    continue;
                }
                form.At(dx, dy, h);
                for (var c = 0; c < _channels; c++)
                {
                    var share = .05 * light[c] * h[c];
                    var weight = 1 / ((_sigma[c] * _sigma[c]) + (share * share));
                    own[c] += weight * h[c] * Stamp(star, c)[i];
                    square[c] += weight * h[c] * h[c];
                }
            }
            Span<double> before = stackalloc double[_channels];
            light.CopyTo(before);
            for (var c = 0; c < _channels; c++)
            {
                light[c] = Math.Max(own[c] / Math.Max(square[c], 1e-12), 1e-9);
            }
            if (lastRound)
            {
                return;
            }

            // The place: how the star's pixels are off, against how they would change if it moved.
            double xx = 0, yy = 0, xy = 0, bx = 0, by = 0;
            for (var i = 0; i < Pixels; i++)
            {
                var (px, py) = PlaceOf(i);
                var (dx, dy) = (px - _x[star], py - _y[star]);
                var within = Math.Sqrt((dx * dx) + (dy * dy)) < 4.5 && _believed[(star * Pixels) + i];
                form.At(dx, dy, h, sx, sy);
                var worst = 0.0;
                for (var c = 0; c < _channels; c++)
                {
                    var off = Stamp(star, c)[i] - (light[c] * h[c]);
                    var error = .06 * light[c] * h[c];
                    worst = Math.Max(worst, Math.Abs(off) / Math.Sqrt((_sigma[c] * _sigma[c]) + (error * error)));
                    if (within)
                    {
                        var share = .05 * before[c] * h[c];
                        var weight = 1 / ((_sigma[c] * _sigma[c]) + (share * share));
                        var (gx, gy) = (-light[c] * sx[c], -light[c] * sy[c]);
                        xx += weight * gx * gx;
                        yy += weight * gy * gy;
                        xy += weight * gx * gy;
                        bx += weight * gx * off;
                        by += weight * gy * off;
                    }
                }
                _believed[(star * Pixels) + i] = worst < 5;
            }
            var determinant = (xx * yy) - (xy * xy) + 1e-12;
            _x[star] = Math.Clamp(_x[star] + Math.Clamp(((yy * bx) - (xy * by)) / determinant, -.3, .3), -1.5, 1.5);
            _y[star] = Math.Clamp(_y[star] + Math.Clamp(((xx * by) - (xy * bx)) / determinant, -.3, .3), -1.5, 1.5);
        }

        // Ring by ring, the stars' scatter about the form over what their noise explains, never rising outwards.
        private double[][] Wrong(StarForm form)
        {
            var wrong = new double[_channels][];
            Parallel.For(0, _channels, c =>
            {
                var off = new List<double>[(int)ReachPx];
                var noise = new List<double>[off.Length];
                for (var ring = 0; ring < off.Length; ring++)
                {
                    (off[ring], noise[ring]) = ([], []);
                }
                Span<double> h = stackalloc double[_channels];
                for (var k = 0; k < _stars; k++)
                {
                    var light = _light[(k * _channels) + c];
                    var stamp = Stamp(k, c);
                    for (var i = 0; i < Pixels; i++)
                    {
                        var (px, py) = PlaceOf(i);
                        var (dx, dy) = (px - _x[k], py - _y[k]);
                        var ring = (int)Math.Sqrt((dx * dx) + (dy * dy));
                        if (ring < off.Length)
                        {
                            form.At(dx, dy, h);
                            off[ring].Add(Math.Abs((stamp[i] / light) - h[c]));
                            noise[ring].Add(_sigma[c] / light);
                        }
                    }
                }
                wrong[c] = new double[off.Length];
                var least = double.PositiveInfinity;
                for (var ring = 0; ring < off.Length; ring++)
                {
                    var scatter = GiantMath.MadToSigma * GiantMath.Median(off[ring]);
                    var known = GiantMath.Median(noise[ring]);
                    least = Math.Min(least, Math.Sqrt(Math.Max(0, (scatter * scatter) - (known * known))));
                    wrong[c][ring] = Math.Max(least, LeastWrong * Math.Pow((double)LeastWrongRings / Math.Max(ring, LeastWrongRings), LeastWrongFall));
                }
            });
            return wrong;
        }
    }
}
