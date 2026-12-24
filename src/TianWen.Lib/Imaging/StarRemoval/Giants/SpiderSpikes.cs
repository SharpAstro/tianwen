using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// The thin straight lines a spider's vanes draw through a bright star (a Newtonian's cross), read off the photo. A vane bends
/// light square to itself, so a line runs through the star, is as narrow as a star all the way out, and its light falls with the
/// distance in bands of colour, alike on both sides. Each side is one arm: a nearly straight middle line, one smooth curve of
/// light along it and one across it.
/// </summary>
internal sealed class SpiderSpikes
{
    // Where an arm ends: it fades out over the last pixels, short of the window's edge.
    private const double FadeFromPx = 500, EndPx = 556;
    private const double StartPx = 8;

    // How far from its middle line an arm has light, and as far out its image is asked for.
    private const double HalfWidthPx = 10, StripPx = HalfWidthPx + 2;

    private readonly GiantWindow _window;
    private readonly double[] _sigma;
    private readonly double _fromPx;
    private readonly Arm[] _arms;

    /// <param name="window">The whole window.</param>
    /// <param name="sigma">The sky's noise, per colour.</param>
    /// <param name="lines">The lines <see cref="Lines"/> found.</param>
    /// <param name="fromPx">
    /// The arms are read from this distance on, clear of the giant's burnt middle. Right beside it the photo is no arm's light at
    /// all, and arms read there took any value: a millionth more or less light in the photo then changed the plate by several
    /// times its noise.
    /// </param>
    public SpiderSpikes(GiantWindow window, double[] sigma, (double One, double Other)[] lines, double fromPx)
    {
        (_window, _sigma, _fromPx) = (window, sigma, Math.Max(fromPx, StartPx));
        _arms = new Arm[lines.Length * 2];
        for (var k = 0; k < lines.Length; k++)
        {
            _arms[2 * k] = new Arm(window, sigma, lines[k].One, _fromPx);
            _arms[(2 * k) + 1] = new Arm(window, sigma, lines[k].Other, _fromPx);
        }
    }

    /// <summary>The arms' directions, degrees from right over down.</summary>
    public double[] Directions => Array.ConvertAll(_arms, static arm => ((arm.Direction * 180 / Math.PI) + 360) % 360);

    // Two stars' lines whose directions lie this close are one vane's.
    private const double SameLineDegrees = 2;

    /// <summary>Whether two stars' lines are the same vane's.</summary>
    public static bool Same((double One, double Other) line, (double One, double Other) other)
        => Math.Abs(Math.IEEERemainder(line.One - other.One, Math.PI)) < double.DegreesToRadians(SameLineDegrees);

    /// <summary>Whether a star's lines are the spider's. One line alone may be a wisp of a nebula or a neighbour's glow.</summary>
    public static bool IsCross((double One, double Other)[] lines) => lines.Length >= 2;

    /// <summary>A star's own lines, and those of the photo's spider it does not show by itself.</summary>
    public static (double One, double Other)[] With((double One, double Other)[] own, (double One, double Other)[] spider)
        => spider.Length == 0 ? own : [.. own, .. Array.FindAll(spider, line => !Array.Exists(own, one => Same(line, one)))];

    /// <summary>
    /// The thin lines through the star: the directions of both arms of each. None where no line stands out on both sides.
    /// </summary>
    /// <param name="light">The photo less the round light, a plane per colour.</param>
    /// <param name="window">The whole window.</param>
    /// <param name="leftOut">Pixels with no data.</param>
    /// <param name="sigma">The sky's noise, per colour.</param>
    public static (double One, double Other)[] Lines(float[][] light, GiantWindow window, bool[] leftOut, double[] sigma)
    {
        const int angles = 3600;
        const int fromPx = 40, toPx = 300, besidePx = 8, fewest = 61;
        const int apart = 25, near = 6, nearest = 4;
        const double leastHeight = 3, leastClear = 6;

        // All colours together, each in its own noise; no data is no number, and stays none in every reading.
        var sum = new float[leftOut.Length];
        for (var i = 0; i < sum.Length; i++)
        {
            var s = leftOut[i] ? double.NaN : 0.0;
            for (var c = 0; c < light.Length; c++)
            {
                s += light[c][i] / sigma[c];
            }
            sum[i] = (float)(s / Math.Sqrt(light.Length));
        }

        // How high the photo stands along each direction over what lies just beside it.
        var height = new double[angles];
        Parallel.For(0, angles, a =>
        {
            var (sin, cos) = Math.SinCos(a * 2 * Math.PI / angles);
            Span<double> along = stackalloc double[toPx - fromPx];
            var count = 0;
            double Read(double u, double v)
                => GiantFilters.Between(sum, window.Side, window.Side, window.X + (u * cos) - (v * sin), window.Y + (u * sin) + (v * cos));
            for (var u = fromPx; u < toPx; u++)
            {
                if (Read(u, 0) - (.5 * (Read(u, -besidePx) + Read(u, besidePx))) is var over && double.IsFinite(over))
                {
                    along[count++] = over;
                }
            }
            height[a] = count >= fewest ? StatisticsHelper.MedianFast(along[..count]) : double.NaN;
        });
        var known = Array.FindAll(height, double.IsFinite);
        if (known.Length == 0)
        {
            return [];
        }
        var (level, spread) = StatisticsHelper.MedianAndMad(known.AsSpan());
        height = Array.ConvertAll(height, h => h - level);

        // Both sides asked: a line is as high as the lower of its arms (the one there is, where the frame ends on the other side).
        var both = new double[angles / 2];
        for (var a = 0; a < both.Length; a++)
        {
            var (one, other) = (Highest(a, nearest), Highest(a + both.Length, nearest));
            both[a] = double.IsNaN(one) ? (double.IsNaN(other) ? -1 : other) : double.IsNaN(other) ? one : Math.Min(one, other);
        }
        var order = new int[both.Length];
        for (var a = 0; a < order.Length; a++)
        {
            order[a] = a;
        }
        Array.Sort(order, (a, b) => both[a] != both[b] ? both[b].CompareTo(both[a]) : a.CompareTo(b));
        var least = Math.Max(leastHeight, leastClear * GiantMath.MadToSigma * spread);
        var found = new List<int>();
        foreach (var a in order)
        {
            if (both[a] < least)
            {
                break;
            }
            if (found.TrueForAll(b => Math.Min(Math.Abs(a - b), both.Length - Math.Abs(a - b)) > apart) && IsPeak(a))
            {
                found.Add(a);
            }
        }
        return [.. found.ConvertAll(a => (PeakBy(a), PeakBy(a + both.Length)))];

        // Beside a strong line on a photo cut close about its star a direction is still half on it: a slope, and no line of its own.
        bool IsPeak(int at)
        {
            for (var k = -apart; k <= apart; k++)
            {
                if (both[(at + k + both.Length) % both.Length] > both[at])
                {
                    return false;
                }
            }
            return true;
        }

        double Highest(int at, int reach)
        {
            var most = double.NaN;
            for (var k = -reach; k <= reach; k++)
            {
                var h = height[(at + k + angles) % angles];
                most = !(h <= most) && double.IsFinite(h) ? h : most;
            }
            return most;
        }

        double PeakBy(int at)
        {
            var (most, best) = (double.NegativeInfinity, at);
            for (var k = -near; k <= near; k++)
            {
                if (height[(at + k + angles) % angles] is var h && h > most)
                {
                    (most, best) = (h, (at + k + angles) % angles);
                }
            }
            return best * 2 * Math.PI / angles;
        }
    }

    /// <summary>
    /// Fits every arm to the photo, from where the last fit left it.
    /// </summary>
    /// <param name="light">The photo less the round light, a plane per colour.</param>
    /// <param name="leftOut">Where the photo is not to be used.</param>
    /// <param name="unread">Where that is because it has no data, or a bright neighbour's glow is there.</param>
    /// <param name="starsAreOut">
    /// Whether the small stars are out of <paramref name="light"/> already. Where they are not, a star that sits on an arm is told
    /// by the opposite arm, which has no light there. So is the light of an arm that a neighbour's glow hides for a stretch.
    /// </param>
    public void Fit(float[][] light, bool[] leftOut, bool[] unread, bool starsAreOut)
    {
        Parallel.For(0, _arms.Length, k => _arms[k].Fit(light, leftOut, unread));
        var held = new (bool[] Rows, double[][] Instead)?[_arms.Length];
        Parallel.For(0, _arms.Length, k => held[k] = starsAreOut && !_arms[k].IsHiddenSomewhere ? null : _arms[k].HeldTo(_arms[k ^ 1], lookForStars: !starsAreOut));
        Parallel.For(0, _arms.Length, k =>
        {
            if (held[k] is var (rows, instead))
            {
                _arms[k].FitAround(rows, instead, andTheEnds: !starsAreOut);
            }
            _arms[k].JudgeItself();
        });
    }

    /// <summary>The arms' light on the window, and how far it may be off, a plane per colour each.</summary>
    public (float[][] Light, float[][] Doubt) Draw()
    {
        var side = _window.Side;
        var light = Array.ConvertAll(_sigma, _ => new float[side * side]);
        var doubt = Array.ConvertAll(_sigma, _ => new float[side * side]);
        Parallel.For(0, side, y =>
        {
            for (var x = 0; x < side; x++)
            {
                foreach (var arm in _arms)
                {
                    if (arm.PlaceOf(x - _window.X, y - _window.Y) is not (true, var u, var w))
                    {
                        continue;
                    }
                    var fade = Math.Clamp((u - _fromPx - 1) / 6, 0, 1) * Math.Clamp((EndPx - u) / (EndPx - FadeFromPx), 0, 1);
                    for (var c = 0; c < light.Length; c++)
                    {
                        var (own, noise) = arm.LightAt(c, u, w);
                        own *= fade;
                        light[c][(y * side) + x] += (float)own;
                        noise *= Math.Clamp((7 - Math.Abs(w)) / 3, 0, 1);
                        var off = 1.3 * arm.Wrong(c) * Math.Abs(own);
                        doubt[c][(y * side) + x] = Math.Max(doubt[c][(y * side) + x], (float)Math.Sqrt((noise * noise) + (off * off)));
                    }
                }
            }
        });
        return (light, doubt);
    }

    /// <summary>
    /// What still runs along the arms: at each distance from an arm's middle line the middle value along it, over the ground on
    /// both sides. Only what is long and thin, so neither a star nor a nebula is in it.
    /// </summary>
    /// <param name="rest">The photo less everything fitted, a plane per colour, on <paramref name="window"/>.</param>
    /// <param name="leftOut">Where it is not to be used.</param>
    /// <param name="spikes">The arms' light on that window.</param>
    /// <param name="window">The window the planes are on, which need not be the one the arms were fitted on.</param>
    public float[][] Leftover(float[][] rest, bool[] leftOut, float[][] spikes, GiantWindow window)
    {
        const int half = 6, columns = 49, middle = columns / 2;
        const int groundFrom = 11, groundTo = 19, thinTo = 9;
        var result = Array.ConvertAll(_sigma, _ => new float[rest[0].Length]);
        foreach (var arm in _arms)
        {
            var strip = new List<(int At, double U, int Row, int Column)>();
            var rows = 0;
            for (var i = 0; i < leftOut.Length; i++)
            {
                if (arm.PlaceOf((i % window.Side) - window.X, (i / window.Side) - window.Y) is (true, var u, var w))
                {
                    var row = (int)Math.Round(u);
                    strip.Add((i, u, row, (int)Math.Round(2 * w)));
                    rows = Math.Max(rows, row + half + 2);
                }
            }
            Parallel.For(0, rest.Length, c =>
            {
                // The arm laid out straight: half a pixel to a column, a pixel to a row.
                var grid = new float[rows * columns];
                Array.Fill(grid, float.NaN);
                var highest = new double[rows];
                foreach (var (at, _, row, column) in strip)
                {
                    if (Math.Abs(column) <= middle)
                    {
                        grid[(row * columns) + column + middle] = leftOut[at] ? float.NaN : rest[c][at];
                    }
                    highest[row] = Math.Max(highest[row], spikes[c][at]);
                }
                var along = new float[grid.Length];
                var values = new float[((2 * half) + 1) * columns];
                for (var row = 0; row < rows; row++)
                {
                    float Middle(Func<int, bool> asked)
                    {
                        var count = 0;
                        for (var r = Math.Max(0, row - half); r <= Math.Min(rows - 1, row + half); r++)
                        {
                            for (var k = 0; k < columns; k++)
                            {
                                if (asked(k) && grid[(r * columns) + k] is var v && float.IsFinite(v))
                                {
                                    values[count++] = v;
                                }
                            }
                        }
                        return count > 0 ? StatisticsHelper.MedianFast(values.AsSpan(0, count)) : float.NaN;
                    }
                    var ground = Middle(static k => Math.Abs(k - middle) is >= groundFrom and <= groundTo);
                    for (var k = middle - thinTo; k <= middle + thinTo; k++)
                    {
                        var over = Middle(j => Math.Abs(j - k) <= 1) - ground;
                        along[(row * columns) + k] = float.IsFinite(over) ? over * Math.Clamp((9 - Math.Abs(k - middle)) / 4f, 0, 1) : 0;
                    }
                }
                foreach (var (at, u, row, column) in strip)
                {
                    var (low, share) = ((int)u, u - (int)u);
                    var arms = highest[low] + ((highest[Math.Min(low + 1, rows - 1)] - highest[low]) * share);
                    if (Math.Abs(column) <= middle && arms > 2 * _sigma[c])
                    {
                        result[c][at] += along[(row * columns) + column + middle];
                    }
                }
            });
        }
        return result;
    }

    // One side of a line.
    private sealed class Arm
    {
        // The strip read: the arm and the ground on both its sides.
        private const double GroundFromPx = 9, GroundToPx = 14, ReadPx = GroundToPx + 2;
        private const int GroundBinPx = 8, NoiseBinPx = 12;

        // How far from the middle line the arm's light and place are fitted.
        private const double FitPx = 6;

        // The model is trusted to this share of its light.
        private const double Trust = .03;

        // The curve across is read in zones of the distance, and between their middles it changes smoothly.
        private static readonly double[] LogZones = Array.ConvertAll((double[])[16, 28, 50, 90, 160, 300], Math.Log);

        private static readonly CubicSplines AlongSplines = new(PlacesAlong());
        private static readonly CubicSplines AcrossSplines = new([-10, -9, -8, -7, -6, -5, -4, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
        private static readonly double[,] AlongBends = AlongSplines.Bends();

        // A star's width, the curve across to start from.
        private static readonly double[] StarWide = StarWideCurve();

        private readonly GiantWindow _window;
        private readonly double[] _sigma;
        private readonly double _sin, _cos, _fromPx;

        // What is fitted: the middle line's shift, turn and bend, per colour the light along and (per zone) the curve across.
        private readonly double[] _line = new double[3];
        private readonly double[][] _along;
        private readonly double[][][] _across;
        private readonly double[] _wrong;

        // The strip's pixels of this fit.
        private double[] _u = [], _w = [];
        private double[][] _light = [];
        private int[] _alongAt = [], _zoneAt = [];
        private double[] _alongBy = [], _zoneShare = [];
        private bool[] _doubted = [];
        private double[][] _model = [], _left = [];
        private double[][] _noise = [];

        // Whole pixels along the arm: whether its middle can be read there, this far to both sides; and where it is not read but held to a light it has
        // instead, under a star that sits on it and where a neighbour's glow hides it and it is seen again further out. The faint side of an arm says little
        // of its light: beside a bright neighbour, whose glow hid the middle, it said up to twice as much.
        private const int Rows = (int)(EndPx - StartPx);
        private const double MiddlePx = 2;
        private readonly bool[] _shown = new bool[Rows];
        private bool[] _held = new bool[Rows];
        private double[][]? _instead;

        public Arm(GiantWindow window, double[] sigma, double direction, double fromPx)
        {
            (_window, _sigma, Direction, _fromPx) = (window, sigma, direction, fromPx);
            (_sin, _cos) = Math.SinCos(direction);
            _along = Array.ConvertAll(sigma, static _ => new double[AlongSplines.Count]);
            _across = Array.ConvertAll(sigma, static _ => Array.ConvertAll(LogZones, static _ => StarWide.AsSpan().ToArray()));
            _wrong = Array.ConvertAll(sigma, static _ => .06);
        }

        public double Direction { get; }

        /// <summary>How far the arm's own light is off, as a share of it.</summary>
        public double Wrong(int channel) => _wrong[channel];

        private static double[] PlacesAlong()
        {
            var places = new List<double>();
            foreach (var (from, to, step) in ((double, double, double)[])[(8, 60, 4), (60, 150, 5), (150, 300, 8), (300, EndPx - 6, 12)])
            {
                for (var place = from; place < to; place += step)
                {
                    places.Add(place);
                }
            }
            places.Add(EndPx);
            return [.. places];
        }

        private static double[] StarWideCurve()
        {
            const int points = 161;
            var columns = new double[AcrossSplines.Count][];
            for (var k = 0; k < columns.Length; k++)
            {
                columns[k] = new double[points];
            }
            var (values, weights) = (new double[points], new double[points]);
            Span<double> four = stackalloc double[4];
            for (var i = 0; i < points; i++)
            {
                var x = (i * 2 * HalfWidthPx / (points - 1)) - HalfWidthPx;
                var first = AcrossSplines.At(x, four);
                for (var k = 0; k < 4; k++)
                {
                    columns[first + k][i] = four[k];
                }
                (values[i], weights[i]) = (Math.Exp(-.5 * (x / 1.8) * (x / 1.8)), 1);
            }
            return GiantMath.Solve(columns, values, weights) ?? throw new InvalidOperationException("every spline has points of its own here");
        }

        // The light along an arm is written as this fall times a slowly changing curve.
        private static double Fall(double u) => Math.Pow(20 / Math.Max(u, StartPx), 1.5) + .02;

        private static (int At, double Share) ZoneOf(double u)
        {
            var place = Math.Log(u);
            if (place <= LogZones[0])
            {
                return (0, 0);
            }
            for (var z = 0; z < LogZones.Length - 1; z++)
            {
                if (place < LogZones[z + 1])
                {
                    return (z, (place - LogZones[z]) / (LogZones[z + 1] - LogZones[z]));
                }
            }
            return (LogZones.Length - 2, 1);
        }

        // How far the middle line lies beside the direction at u.
        private double LineAt(double u) => _line[0] + (u / 100 * (_line[1] + (u / 100 * _line[2])));

        /// <summary>Whether a place about the star is on this arm's strip, how far along and how far beside its middle line.</summary>
        public (bool On, double U, double W) PlaceOf(double dx, double dy)
        {
            var (u, w) = ((dx * _cos) + (dy * _sin), (dy * _cos) - (dx * _sin));
            return u > _fromPx && u < EndPx - 1 && Math.Abs(w) < StripPx ? (true, u, w - LineAt(u)) : default;
        }

        /// <summary>The arm's light at a place on its strip, and the noise read there.</summary>
        public (double Light, double Noise) LightAt(int channel, double u, double w)
        {
            var (zone, share) = ZoneOf(u);
            var light = Math.Max(AlongSplines.Curve(_along[channel], u) * Fall(u), 0) * AcrossAt(channel, zone, share, w);
            return (light, BinRead(_noise[channel], NoiseBinPx, u));
        }

        // A number read per bin along the arm, straight between the bins' middles.
        private static double BinRead(double[] bins, int binPx, double u)
        {
            var place = Math.Clamp(((u - StartPx) / binPx) - .5, 0, bins.Length - 1);
            var low = Math.Min((int)place, bins.Length - 2);
            return bins[low] + ((bins[low + 1] - bins[low]) * (place - low));
        }

        private static double Ends(double w) => Math.Clamp((HalfWidthPx - Math.Abs(w)) / 2.5, 0, 1);

        private double AcrossAt(int channel, int zone, double share, double w)
        {
            if (!(Math.Abs(w) < HalfWidthPx))
            {
                return 0;
            }
            Span<double> four = stackalloc double[4];
            return Mixed(channel, zone, share, AcrossSplines.At(w, four), four) * Ends(w);
        }

        private double Mixed(int channel, int zone, double share, int first, ReadOnlySpan<double> four)
        {
            var (near, far) = (_across[channel][zone], _across[channel][zone + 1]);
            var sum = 0.0;
            for (var k = 0; k < 4; k++)
            {
                sum += four[k] * ((near[first + k] * (1 - share)) + (far[first + k] * share));
            }
            return sum;
        }

        public void Fit(float[][] light, bool[] leftOut, bool[] unread)
        {
            var first = _light.Length == 0;
            Load(light, leftOut, unread);
            (_held, _instead) = (new bool[Rows], null);
            for (var round = 0; round < (first ? 5 : 4); round++)
            {
                Step(readShape: !first || round > 0);
            }
        }

        /// <summary>Whether it is hidden somewhere and seen again further out.</summary>
        public bool IsHiddenSomewhere => Array.IndexOf(Hidden(), true) >= 0;

        private bool[] Hidden()
        {
            var hidden = new bool[Rows];
            for (var row = Math.Max(Array.IndexOf(_shown, true), 0); row < Array.LastIndexOf(_shown, true); row++)
            {
                hidden[row] = !_shown[row];
            }
            return hidden;
        }

        /// <param name="held">Where it is not to be read but held to another light.</param>
        /// <param name="instead">That light.</param>
        /// <param name="andTheEnds">Whether to hold it to that too where the photo shows nothing of it nearer in or further out.</param>
        public void FitAround(bool[] held, double[][] instead, bool andTheEnds)
        {
            (_held, _instead) = (held, instead);
            for (var row = 0; row < Rows; row++)
            {
                _held[row] |= andTheEnds && !_shown[row];
            }
            Step(readShape: true);
            Step(readShape: true);
        }

        // The pixels of the strip, and what of each never changes in the fit.
        private void Load(float[][] light, bool[] leftOut, bool[] unread)
        {
            var at = new List<int>();
            var (along, beside) = (new List<double>(), new List<double>());
            var shown = new int[Rows];
            for (var i = 0; i < leftOut.Length; i++)
            {
                var (dx, dy) = ((i % _window.Side) - _window.X, (i / _window.Side) - _window.Y);
                var (u, w) = ((dx * _cos) + (dy * _sin), (dy * _cos) - (dx * _sin));
                if (!(u > _fromPx && u < EndPx && Math.Abs(w) < ReadPx))
                {
                    continue;
                }
                if (!leftOut[i])
                {
                    at.Add(i);
                    along.Add(u);
                    beside.Add(w);
                }
                if (!unread[i] && Math.Abs(w - LineAt(u)) < MiddlePx && (int)(u - StartPx + .5) is var row && row < Rows)
                {
                    shown[row]++;
                }
            }
            for (var row = 0; row < Rows; row++)
            {
                _shown[row] = shown[row] >= MiddlePx;
            }
            (_u, _w) = ([.. along], [.. beside]);
            _light = Array.ConvertAll(light, plane => at.ConvertAll(i => (double)plane[i]).ToArray());
            (_alongAt, _alongBy) = (new int[_u.Length], new double[_u.Length * 4]);
            (_zoneAt, _zoneShare) = (new int[_u.Length], new double[_u.Length]);
            for (var i = 0; i < _u.Length; i++)
            {
                var four = _alongBy.AsSpan(i * 4, 4);
                _alongAt[i] = AlongSplines.At(_u[i], four);
                var fall = Fall(_u[i]);
                for (var k = 0; k < 4; k++)
                {
                    four[k] *= fall;
                }
                (_zoneAt[i], _zoneShare[i]) = ZoneOf(_u[i]);
            }
            _doubted = new bool[_u.Length];
            _model = Array.ConvertAll(light, _ => new double[_u.Length]);
            _left = Array.ConvertAll(light, _ => new double[_u.Length]);
        }

        // Whether the arm is not to be read at u.
        private bool IsHeldAt(double u)
        {
            var place = Math.Min(u - StartPx, Rows - 1);
            var low = (int)place;
            return (_held[low] ? 1 - (place - low) : 0) + (_held[Math.Min(low + 1, Rows - 1)] ? place - low : 0) > .01;
        }

        // One round: the light along, the curve across, then the middle line, each with the others held.
        private void Step(bool readShape)
        {
            const double leastSeen = 400;
            const int moveFromPx = 10, moveBinPx = 10, moveBins = 24;
            var (count, unknowns, wide) = (_u.Length, AlongSplines.Count, AcrossSplines.Count);
            var beside = new double[count];
            var use = new bool[count];
            for (var i = 0; i < count; i++)
            {
                beside[i] = _w[i] - LineAt(_u[i]);
                use[i] = !_doubted[i] && !IsHeldAt(_u[i]);
            }
            var ground = Ground(beside);
            var (pull, hold) = (new double[moveBins], new double[moveBins]);
            var (shape, slope, along) = (new double[count], new double[count], new double[count]);
            var (acrossAt, acrossBy) = (new int[count], new double[count * 4]);
            for (var i = 0; i < count; i++)
            {
                acrossAt[i] = AcrossSplines.At(beside[i], acrossBy.AsSpan(i * 4, 4));
            }
            Span<double> four = stackalloc double[4];
            for (var c = 0; c < _sigma.Length; c++)
            {
                var light = _light[c];
                double Over(int i) => light[i] - ground[c][i];
                double AlongAt(int i)
                {
                    var sum = 0.0;
                    for (var k = 0; k < 4; k++)
                    {
                        sum += _along[c][_alongAt[i] + k] * _alongBy[(i * 4) + k];
                    }
                    return sum;
                }
                double Weight(int i)
                {
                    var doubt = Trust * along[i] * shape[i];
                    return 1 / ((_sigma[c] * _sigma[c]) + (doubt * doubt));
                }
                void ReadCurves()
                {
                    for (var i = 0; i < count; i++)
                    {
                        shape[i] = Math.Abs(beside[i]) < HalfWidthPx
                            ? Mixed(c, _zoneAt[i], _zoneShare[i], acrossAt[i], acrossBy.AsSpan(i * 4, 4)) * Ends(beside[i]) : 0;
                    }
                }

                // The light along it.
                ReadCurves();
                var normal = new double[unknowns, unknowns];
                var right = new double[unknowns];
                for (var i = 0; i < count; i++)
                {
                    along[i] = AlongAt(i);
                    if (!use[i] || !(Math.Abs(beside[i]) < FitPx))
                    {
                        continue;
                    }
                    var weight = Weight(i);
                    for (var k = 0; k < 4; k++)
                    {
                        var own = _alongBy[(i * 4) + k] * shape[i];
                        right[_alongAt[i] + k] += weight * own * Over(i);
                        for (var j = 0; j <= k; j++)
                        {
                            normal[_alongAt[i] + k, _alongAt[i] + j] += weight * own * _alongBy[(i * 4) + j] * shape[i];
                        }
                    }
                }
                var diagonal = new List<double>();
                for (var k = 0; k < unknowns; k++)
                {
                    if (normal[k, k] > 0)
                    {
                        diagonal.Add(normal[k, k]);
                    }
                }
                var typical = diagonal.Count > 0 ? GiantMath.Median(diagonal) : 0;
                if (_instead is not null)
                {
                    Hold(_instead[c], normal, right, .5 * typical);
                }
                var trace = 0.0;
                for (var k = 0; k < unknowns; k++)
                {
                    trace += normal[k, k];
                }
                var smooth = typical > 0 ? .004 * .1 * typical : .1;
                for (var k = 0; k < unknowns; k++)
                {
                    for (var j = 0; j <= k; j++)
                    {
                        normal[k, j] += (smooth * AlongBends[k, j]) + (j == k ? 1e-9 * trace / unknowns : 0);
                        normal[j, k] = normal[k, j];
                    }
                }
                PolynomialLeastSquares.SolveNormalEquations(normal, right)?.CopyTo(_along[c], 0);
                for (var i = 0; i < count; i++)
                {
                    along[i] = AlongAt(i);
                }

                // The curve across it, zone by zone; one too faint to say takes the zone's inside it.
                if (readShape)
                {
                    var (squares, sums, seen) = (new double[LogZones.Length][,], new double[LogZones.Length][], new double[LogZones.Length]);
                    for (var z = 0; z < squares.Length; z++)
                    {
                        (squares[z], sums[z]) = (new double[wide, wide], new double[wide]);
                    }
                    for (var i = 0; i < count; i++)
                    {
                        if (!use[i] || !(Math.Abs(beside[i]) < HalfWidthPx) || !(Math.Abs(along[i]) > 1e-12))
                        {
                            continue;
                        }
                        var weight = Weight(i) * along[i] * along[i];
                        for (var side = 0; side < 2; side++)
                        {
                            var z = _zoneAt[i] + side;
                            var h = weight * (side == 0 ? 1 - _zoneShare[i] : _zoneShare[i]);
                            seen[z] += Math.Abs(beside[i]) < 2 ? h : 0;
                            for (var k = 0; k < 4; k++)
                            {
                                var own = h * acrossBy[(i * 4) + k];
                                sums[z][acrossAt[i] + k] += own * Over(i) / along[i];
                                for (var j = 0; j <= k; j++)
                                {
                                    squares[z][acrossAt[i] + k, acrossAt[i] + j] += own * acrossBy[(i * 4) + j];
                                }
                            }
                        }
                    }
                    for (var z = 0; z < squares.Length; z++)
                    {
                        if (seen[z] < leastSeen)
                        {
                            if (z > 0)
                            {
                                _across[c][z - 1].CopyTo(_across[c][z], 0);
                            }
                            continue;
                        }
                        var total = 0.0;
                        for (var k = 0; k < wide; k++)
                        {
                            total += squares[z][k, k];
                        }
                        for (var k = 0; k < wide; k++)
                        {
                            for (var j = 0; j < k; j++)
                            {
                                squares[z][j, k] = squares[z][k, j];
                            }
                            squares[z][k, k] += 1e-6 * total / wide;
                        }
                        if (PolynomialLeastSquares.SolveNormalEquations(squares[z], sums[z]) is not { } curve)
                        {
                            continue;
                        }
                        // Its middle is 1: the light itself is the curve along.
                        var middle = 0.0;
                        for (var k = 0; k < 13; k++)
                        {
                            middle += AcrossSplines.Curve(curve, (k * .25) - 1.5) / 13;
                        }
                        if (middle > .2)
                        {
                            for (var k = 0; k < wide; k++)
                            {
                                _across[c][z][k] = curve[k] / middle;
                            }
                        }
                    }
                    ReadCurves();
                }

                // What is left, and which way it says the line lies.
                for (var i = 0; i < count; i++)
                {
                    _model[c][i] = along[i] * shape[i];
                    _left[c][i] = Over(i) - _model[c][i];
                    var bin = (int)Math.Floor((_u[i] - moveFromPx) / moveBinPx);
                    if (use[i] && Math.Abs(beside[i]) < FitPx && bin >= 0 && bin < moveBins)
                    {
                        slope[i] = Mixed(c, _zoneAt[i], _zoneShare[i], AcrossSplines.SlopesAt(beside[i], four), four) * Ends(beside[i]);
                        var (weight, move) = (Weight(i), -along[i] * slope[i]);
                        pull[bin] += weight * move * _left[c][i];
                        hold[bin] += weight * move * move;
                    }
                }
            }

            ReadNoise(beside);
            for (var i = 0; i < count; i++)
            {
                var off = 0;
                for (var c = 0; c < _sigma.Length; c++)
                {
                    off += _left[c][i] > 4.5 * BinRead(_noise[c], NoiseBinPx, _u[i]) ? 1 : 0;
                }
                _doubted[i] = off >= Math.Min(2, _sigma.Length) && Math.Abs(beside[i]) > 1.5;
            }
            MoveLine(pull, hold, moveFromPx + (moveBinPx / 2), moveBinPx);
        }

        // Where it is not read the arm is held to the light it has there instead.
        private void Hold(double[] instead, double[,] normal, double[] right, double weight)
        {
            Span<double> four = stackalloc double[4];
            for (var row = 0; row < Rows; row++)
            {
                if (_held[row])
                {
                    var u = StartPx + row;
                    var first = AlongSplines.At(u, four);
                    var fall = Fall(u);
                    for (var k = 0; k < 4; k++)
                    {
                        right[first + k] += weight * four[k] * fall * instead[row];
                        for (var j = 0; j <= k; j++)
                        {
                            normal[first + k, first + j] += weight * four[k] * fall * four[j] * fall;
                        }
                    }
                }
            }
        }

        private void MoveLine(double[] pull, double[] hold, double firstPx, double binPx)
        {
            const double leastHold = 25, mostHold = 2e4, bendCost = 20, noBend = 1e12;
            var (places, moves, holds) = (new List<double>(), new List<double>(), new List<double>());
            for (var bin = 0; bin < pull.Length; bin++)
            {
                if (hold[bin] > leastHold)
                {
                    places.Add((firstPx + (bin * binPx)) / 100);
                    moves.Add(Math.Clamp(pull[bin] / hold[bin], -1, 1));
                    holds.Add(Math.Min(hold[bin], mostHold));
                }
            }
            if (places.Count < 5)
            {
                return;
            }
            // One more line in the equations says the bend is none, so a few far places do not make one. Of an arm that is seen only up to
            // where another star hides it, it says so for good: read off 50 px, the bend put the line 2.5 px beside the arm 150 px further out,
            // and what stood beside the line there was masked as a star's and never read.
            var count = places.Count;
            var columns = new double[3][];
            for (var k = 0; k < columns.Length; k++)
            {
                columns[k] = new double[count + 1];
                for (var i = 0; i < count; i++)
                {
                    columns[k][i] = Math.Pow(places[i], k);
                }
            }
            columns[2][count] = 1;
            double[] values = [.. moves, 0];
            var weights = new double[count + 1];
            holds.CopyTo(weights);
            weights[count] = Array.LastIndexOf(Hidden(), true) is >= 0 and var row && StartPx + row > 100 * places[^1] ? noBend : bendCost * bendCost;
            double[]? line = null;
            for (var round = 0; round < 4; round++)
            {
                if (GiantMath.Solve(columns, values, weights) is not { } solved)
                {
                    return;
                }
                line = solved;
                for (var i = 0; i < count; i++)
                {
                    var off = Math.Abs(values[i] - line[0] - (places[i] * (line[1] + (places[i] * line[2]))));
                    weights[i] = holds[i] / Math.Max(1, off / .1);
                }
            }
            for (var k = 0; line is not null && k < line.Length; k++)
            {
                _line[k] += line[k];
            }
        }

        // The ground under the arm: the middle value on either side of it, straight across between them.
        private double[][] Ground(double[] beside)
        {
            var bins = (int)Math.Ceiling((EndPx - StartPx) / GroundBinPx);
            var ground = new double[_sigma.Length][];
            var inBin = new List<int>[2 * bins];
            for (var k = 0; k < inBin.Length; k++)
            {
                inBin[k] = [];
            }
            for (var i = 0; i < _u.Length; i++)
            {
                if (Math.Abs(beside[i]) is > GroundFromPx and < GroundToPx)
                {
                    inBin[(beside[i] > 0 ? bins : 0) + Math.Min((int)((_u[i] - StartPx) / GroundBinPx), bins - 1)].Add(i);
                }
            }
            for (var c = 0; c < ground.Length; c++)
            {
                var sides = new double[2][];
                for (var s = 0; s < 2; s++)
                {
                    var read = new double[bins];
                    for (var k = 0; k < bins; k++)
                    {
                        var own = inBin[(s * bins) + k];
                        read[k] = own.Count > 12 ? GiantMath.Median(own.ConvertAll(i => _light[c][i])) : double.NaN;
                    }
                    GiantMath.FillGaps(read);
                    // The middle of three bins: one with a star in it does not count.
                    sides[s] = new double[bins];
                    for (var k = 0; k < bins; k++)
                    {
                        var (a, b, d) = (read[Math.Max(k - 1, 0)], read[k], read[Math.Min(k + 1, bins - 1)]);
                        sides[s][k] = Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), d));
                    }
                }
                ground[c] = new double[_u.Length];
                for (var i = 0; i < _u.Length; i++)
                {
                    var (one, other) = (BinRead(sides[0], GroundBinPx, _u[i]), BinRead(sides[1], GroundBinPx, _u[i]));
                    ground[c][i] = one + ((other - one) * Math.Clamp((beside[i] + 11.5) / 23, 0, 1));
                }
            }
            return ground;
        }

        private void ReadNoise(double[] beside)
        {
            var bins = (int)Math.Ceiling((EndPx - StartPx) / NoiseBinPx);
            var inBin = new List<int>[bins];
            for (var k = 0; k < bins; k++)
            {
                inBin[k] = [];
            }
            for (var i = 0; i < _u.Length; i++)
            {
                if (Math.Abs(beside[i]) < 4)
                {
                    inBin[Math.Min((int)((_u[i] - StartPx) / NoiseBinPx), bins - 1)].Add(i);
                }
            }
            _noise = new double[_sigma.Length][];
            for (var c = 0; c < _noise.Length; c++)
            {
                _noise[c] = Array.ConvertAll(inBin, own => own.Count > 10
                    ? Math.Max(GiantMath.MadToSigma * GiantMath.Median(own.ConvertAll(i => Math.Abs(_left[c][i]))), _sigma[c]) : _sigma[c]);
            }
        }

        /// <summary>How far the arm's own light is off, read along its brightest line.</summary>
        public void JudgeItself()
        {
            for (var c = 0; c < _sigma.Length; c++)
            {
                var off = new List<double>();
                for (var i = 0; i < _u.Length; i++)
                {
                    if (Math.Abs(_w[i] - LineAt(_u[i])) < 1.3 && _model[c][i] > 15 * _sigma[c] && !_doubted[i])
                    {
                        off.Add(Math.Abs(_left[c][i]) / _model[c][i]);
                    }
                }
                _wrong[c] = off.Count > 40 ? Math.Clamp(GiantMath.MadToSigma * GiantMath.Median(off), .03, .15) : .06;
            }
        }

        private double[][] LightByRow() => Array.ConvertAll(_along, numbers =>
        {
            var rows = new double[Rows];
            for (var row = 0; row < Rows; row++)
            {
                rows[row] = AlongSplines.Curve(numbers, StartPx + row) * Fall(StartPx + row);
            }
            return rows;
        });

        private double[][] NoiseByRow() => Array.ConvertAll(_noise, bins =>
        {
            var rows = new double[Rows];
            for (var row = 0; row < Rows; row++)
            {
                rows[row] = .5 * BinRead(bins, NoiseBinPx, StartPx + row);
            }
            return rows;
        });

        /// <summary>
        /// The stars that sit on this arm, and the light it has under them. A star is a bump as short as a star, in every colour at
        /// one place, that the opposite arm lacks; a band of colour is long and never peaks in all colours at once. Under a star
        /// the arm has the opposite arm's light, scaled to meet its own on both sides of the star, and so it has where it is hidden.
        /// </summary>
        public (bool[] Rows, double[][] Instead) HeldTo(Arm other, bool lookForStars)
        {
            const int shortPx = 17, besidePx = 6;
            var (own, noise, mate, mateNoise) = (LightByRow(), NoiseByRow(), other.LightByRow(), other.NoiseByRow());
            var agree = Math.Min(2, own.Length);
            var scaled = Scaled(own, noise, mate, mateNoise, other);

            var over = Array.ConvertAll(own, line => Bumps(line, shortPx));
            var mateOver = scaled is null ? null : Array.ConvertAll(scaled, line => Bumps(line, shortPx));
            var (hit, wide) = (new bool[Rows], new bool[Rows]);
            for (var row = 0; row < Rows; row++)
            {
                var (all, clear, most, some, lacks) = (true, 0, true, 0, 0);
                for (var c = 0; c < own.Length; c++)
                {
                    var low = own[c][row] - over[c][row];
                    var t = over[c][row] / Math.Sqrt((noise[c][row] * noise[c][row]) + (.08 * low * (.08 * low)));
                    all &= t > 3;
                    most &= t > .5;
                    clear += t > 5 ? 1 : 0;
                    some += t > .8 ? 1 : 0;
                    lacks += mateOver is null || mateOver[c][row] < .5 * over[c][row] ? 1 : 0;
                }
                hit[row] = lookForStars && (all || (clear >= agree && most)) && (lacks >= agree || !other._shown[row]) && _shown[row] && StartPx + row > 14;
                wide[row] = some >= agree;
            }
            var held = Hidden();
            for (var row = 0; row < Rows; row++)
            {
                if (!hit[row])
                {
                    continue;
                }
                var (from, to) = (row, row);
                while (from > 0 && (wide[from - 1] || hit[from - 1]))
                {
                    from--;
                }
                while (to < Rows - 1 && (wide[to + 1] || hit[to + 1]))
                {
                    to++;
                }
                for (var k = Math.Max(0, from - 2); k <= Math.Min(Rows - 1, to + 2); k++)
                {
                    held[k] |= _shown[k];
                }
            }

            // With too little of both arms seen to match them, the opposite one's light as it is.
            var (like, instead) = (scaled ?? mate, Array.ConvertAll(scaled ?? own, static line => line.AsSpan().ToArray()));
            for (var from = 0; from < Rows; from++)
            {
                if (!held[from])
                {
                    continue;
                }
                var to = from;
                while (to < Rows && held[to])
                {
                    to++;
                }
                for (var c = 0; c < own.Length; c++)
                {
                    double Before(double[] line) => MedianOf(line, Math.Max(0, from - besidePx), from);
                    double After(double[] line) => MedianOf(line, to, Math.Min(Rows, to + besidePx));
                    var (hasBefore, hasAfter) = (from > 2, to < Rows - 2);
                    var ownBefore = hasBefore || !hasAfter ? Before(own[c]) : After(own[c]);
                    var ownAfter = hasAfter ? After(own[c]) : ownBefore;
                    var (mateBefore, mateAfter) = (hasBefore ? Before(like[c]) : 0, hasAfter ? After(like[c]) : 0);
                    var seen = mateBefore > 3 * mateNoise[c][from] && mateAfter > 3 * mateNoise[c][Math.Min(to, Rows - 1)];
                    for (var row = from; row < to; row++)
                    {
                        var x = (row - from + 1.0) / (to - from + 1);
                        if (seen)
                        {
                            var (one, two) = (Math.Clamp(ownBefore / mateBefore, .4, 2.5), Math.Clamp(ownAfter / mateAfter, .4, 2.5));
                            instead[c][row] = like[c][row] * (one + ((two - one) * x));
                        }
                        else
                        {
                            instead[c][row] = ownBefore + ((ownAfter - ownBefore) * x);
                        }
                    }
                }
                from = to;
            }
            return (held, instead);
        }

        private static double MedianOf(double[] line, int from, int to)
            => to > from ? StatisticsHelper.MedianFast(line.AsSpan(from, to - from).ToArray().AsSpan()) : 0;

        // What of a line stands over its own running median.
        private static double[] Bumps(double[] line, int size)
        {
            var values = Array.ConvertAll(line, static v => (float)v);
            var middle = new float[values.Length];
            GiantFilters.RunningMedian(values, middle, size, LineEdge.Nearest);
            var result = new double[line.Length];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = line[i] - middle[i];
            }
            return result;
        }

        // The opposite arm's light, shifted and scaled to fit this arm's best. Null where too little of both is seen.
        private double[][]? Scaled(double[][] own, double[][] noise, double[][] mate, double[][] mateNoise, Arm other)
        {
            const int fromPx = 25, toPx = 200, fewest = 60;
            var rows = new List<int>();
            for (var row = 0; row < Rows; row++)
            {
                if (StartPx + row is > fromPx and < toPx && _shown[row] && other._shown[row])
                {
                    rows.Add(row);
                }
            }
            if (rows.Count < fewest)
            {
                return null;
            }
            double[][]? best = null;
            var least = double.PositiveInfinity;
            for (var step = -16; step <= 16; step++)
            {
                var shifted = Array.ConvertAll(mate, line =>
                {
                    var result = new double[Rows];
                    for (var row = 0; row < Rows; row++)
                    {
                        var place = Math.Clamp(row + (step * .25), 0, Rows - 1);
                        var low = Math.Min((int)place, Rows - 2);
                        result[row] = line[low] + ((line[low + 1] - line[low]) * (place - low));
                    }
                    return result;
                });
                var cost = 0.0;
                for (var c = 0; c < own.Length; c++)
                {
                    var ratios = rows.FindAll(row => shifted[c][row] > 5 * mateNoise[c][row]).ConvertAll(row => own[c][row] / shifted[c][row]);
                    var scale = ratios.Count > 15 ? Math.Clamp(GiantMath.Median(ratios), .5, 2) : 1;
                    cost += GiantMath.Median(rows.ConvertAll(row =>
                    {
                        var share = .05 * shifted[c][row];
                        return Math.Min(Math.Abs(own[c][row] - (scale * shifted[c][row])) / Math.Sqrt((noise[c][row] * noise[c][row]) + (share * share)), 30);
                    })) / own.Length;
                    for (var row = 0; row < Rows; row++)
                    {
                        shifted[c][row] *= scale;
                    }
                }
                if (cost < least)
                {
                    (least, best) = (cost, shifted);
                }
            }
            return best;
        }
    }
}
