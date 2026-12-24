using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics.Tensors;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// The light of a giant star and the nebula round it, taken apart. Both lie on the same pixels; what tells them apart is how they go. The
/// star's light is what the photo's other giants have (<see cref="SharedGlow"/>) to a few hundredths of itself: what that is off by is as
/// steep as the light, and goes up and down a few times round the star. A nebula goes on next to the star the way it does further out
/// (<see cref="NebulaTexture"/>), and the star may light it up: smoothly, and the same all the way round. The colours say it together: a
/// nebula keeps its colour and the light keeps the star's, so what is off in all of them alike is the light, and what has the nebula's
/// colour is nebula. The likeliest two that make up the photo are one linear solve (a Gaussian process over all colours). So the nebula gets
/// no edge where the star's light becomes too strong to be sure of, and it goes on under the burnt middle from all sides. How far off the
/// light may be, and how brightly the star may light the nebula up, is what explains the photo best.
/// </summary>
internal sealed class NebulaUnderGlare
{
    /// <summary>Out to here the two are taken apart. Further out the star's light is weak, and the photo shows the nebula itself.</summary>
    public const int ReachPx = 130;

    /// <summary>Over the last of it the photo itself takes over, from this distance to that.</summary>
    public const double HandsOverFromPx = 95, HandsOverToPx = 126;

    // The photo is read in cells: small ones next to the star, where its light falls within a few pixels, and wider ones further out. Cells
    // of 4, 7 and 13 pixels said the same and take fifteen times as long.
    private static readonly (double ToPx, int Px)[] CellSizes = [(46, 7), (82, 12), (ReachPx, 22)];

    // A cell needs so many pixels, and the star so many cells.
    private const int FewestPixels = 4, FewestCells = 60;

    // What the borrowed light is off by, as a share of itself, by how many times it goes up and down round the star; and over how much of
    // the distance's logarithm that changes. Read off a photo of the Pleiades: each of 25 giants held against the others.
    private static readonly double[] Lobes = [.030, .030, .050, .050, .030, .023, .0157, .0157, .0157, .0157, .0157, .0082, .0082];
    private const double LobeAlong = .4;

    // How much of that two colours have in common: next to each other in the spectrum, and one apart. Read off the same giants; two photos
    // through another telescope are likeliest with it too, or within a hair.
    private static readonly double[] ColoursAlike = [1, .9, .75];

    // On another photo the light is so many times more or less off. What the star itself lights up is so many times as high as the nebula is
    // uneven further out. Of 21 stars with a nebula on four photos twice is the likeliest for 14 and none for 6. Without twice here a star had
    // to do with none or eight times, which were as unlikely as each other, and the same star was given the one on one night and the other on
    // the next (Electra, a pale disc on the one and none on the other).
    private static readonly double[] OffTimes = [.125, .25, .5, 1, 2, 4], LitTimes = [0, 2, 8, 32, 128];

    // The 21st is Electra on the night with the disc, and eight times is wrong there, though e to the 3 likelier: the nebula came out as high as
    // Maia's, where on the other night, and through a small telescope whose glow hides less of it, it is half as high. A smooth light round the star is
    // also what the borrowed light is off by. So more than twice has to be this much likelier.
    private const double MoreLitCosts = 5;

    // That goes on over so many pixels, and is gone so far from the star.
    private const double LitSmoothPx = 60, LitReachPx = 90;

    // What is known before the photo is asked: the strength to a half of itself, the middle of the glow to a pixel and a half beside the
    // burnt top's, and nothing of the level (in noises) and its slope over so many pixels.
    private const double StrengthTo = .5, ShiftToPx = 1.5, LevelNoises = 400, SlopePx = 200;

    // The strength is first read out to this many times where the star can be read from.
    private const double FirstReadTo = 2.2;

    // A cell is off by twice its pixels' noise (a photo's grain is a few pixels wide) and by this many noises more.
    private const double CellNoise = .1;

    // A cell further off than this many of its errors is no nebula and no glow; it says less the further off it is, twice over.
    private const double DoubtFrom = 3.5, DoubtOver = 1.5;
    private const int DoubtRounds = 2;

    private NebulaUnderGlare(float[][] nebula, float[][] light, (double Strength, double ShiftX, double ShiftY)[] strength, (double Off, double Lit) times,
        double fromPx) => (Nebula, Light, Strength, Times, FromPx) = (nebula, light, strength, times, fromPx);

    /// <summary>The nebula with the sky it stands on, a plane per colour of the window; 0 further out than <see cref="ReachPx"/>.</summary>
    public float[][] Nebula { get; }

    /// <summary>The star's light, a plane per colour of the window.</summary>
    public float[][] Light { get; }

    /// <summary>How many times the borrowed light the star's is, per colour, and how far across and down from the star its middle lies.</summary>
    public (double Strength, double ShiftX, double ShiftY)[] Strength { get; }

    /// <summary>How many times further off than usual the light may be, and how many times as high as the nebula is uneven the star may light it
    /// up, for this star.</summary>
    public (double Off, double Lit) Times { get; }

    /// <summary>Nearer the star than this nothing was read: it is burnt there, or all the giants are that its light is held against.</summary>
    public double FromPx { get; }

    /// <summary>The two, taken apart. Null where too little of the photo can be used to say.</summary>
    /// <param name="photo">The window about the star without the small stars and the spikes, a plane per colour.</param>
    /// <param name="known">Where that can be used.</param>
    /// <param name="shared">The light the photo's other giants have.</param>
    /// <param name="window">The window, and where the star stands on it.</param>
    /// <param name="sigma">The sky's noise, per colour.</param>
    /// <param name="fromPx">Nearer the star than this nothing can be read.</param>
    /// <param name="times">What <see cref="Times"/> were found before; null to find them.</param>
    /// <param name="cancellationToken">Ends it.</param>
    public static NebulaUnderGlare? Read(float[][] photo, bool[] known, SharedGlow shared, GiantWindow window, double[] sigma, double fromPx,
        (double Off, double Lit)? times, CancellationToken cancellationToken)
    {
        // A star weaker than the others can be read nearer in than their light is known. Held against what stands for it there, half of it,
        // the star came out a sixth too strong, and the nebula under it that much too dark.
        fromPx = Math.Max(fromPx, shared.FromPx);
        var cells = new Cells(known, window, fromPx);
        if (cells.Count < FewestCells)
        {
            return null;
        }
        var colours = new Colour[photo.Length];
        var without = new float[photo.Length][];
        Parallel.For(0, colours.Length, c =>
        {
            colours[c] = new Colour(photo[c], shared, c, window, cells, sigma[c], fromPx);
            without[c] = colours[c].WithoutTheStar(photo[c], known);
        });
        using var parts = new AllColours(cells, colours, NebulaTexture.Read(without, known, window));

        // All the times there are, and once doubtful cells say less those next to the ones found.
        var best = times ?? parts.Likeliest(near: null, cancellationToken);
        for (var round = 0; round < DoubtRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            parts.Doubt(best);
            best = times ?? parts.Likeliest(near: best, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return parts.TakeApart(best, window, fromPx);
    }

    // The waves round the star, each as high as what the light is off by goes up and down that many times: the product of two directions'
    // waves is how alike that is in both.
    private static readonly int Waves = (2 * Lobes.Length) - 1;

    private static void WavesAt(double angle, Span<double> waves)
    {
        waves[0] = Lobes[0];
        for (var k = 1; k < Lobes.Length; k++)
        {
            var (sin, cos) = Math.SinCos(k * angle);
            (waves[k], waves[Lobes.Length - 1 + k]) = (Lobes[k] * cos, Lobes[k] * sin);
        }
    }

    // How alike at two distances from the star what it lights up is.
    private static double LitAlike(double r, double other)
        => Math.Exp((-((r * r) + (other * other)) / (2 * LitReachPx * LitReachPx)) - ((r - other) * (r - other) / (2 * LitSmoothPx * LitSmoothPx)));

    /// <summary>The cells the photo is read in, and where they lie from the star.</summary>
    private sealed class Cells
    {
        public Cells(bool[] known, GiantWindow window, double fromPx)
        {
            Of = new int[known.Length];
            Array.Fill(Of, -1);
            var numbers = new Dictionary<(int Size, int X, int Y), int>();
            var (sums, pixels) = (new List<(double X, double Y)>(), new List<int>());
            for (var i = 0; i < Of.Length; i++)
            {
                var r = window.Distance[i];
                if (!known[i] || r <= fromPx || r >= ReachPx)
                {
                    continue;
                }
                var (x, y) = (i % window.Side, i / window.Side);
                var px = SizeAt(r);
                if (!numbers.TryGetValue((px, x / px, y / px), out var number))
                {
                    numbers.Add((px, x / px, y / px), number = sums.Count);
                    sums.Add((0, 0));
                    pixels.Add(0);
                }
                Of[i] = number;
                sums[number] = (sums[number].X + x - window.X, sums[number].Y + y - window.Y);
                pixels[number]++;
            }
            // One with too few pixels says nothing; the others close up.
            var kept = new int[pixels.Count];
            for (var k = 0; k < kept.Length; k++)
            {
                kept[k] = pixels[k] >= FewestPixels ? Count++ : -1;
            }
            (Pixels, X, Y, Distance, Angle) = (new int[Count], new double[Count], new double[Count], new double[Count], new double[Count]);
            for (var k = 0; k < kept.Length; k++)
            {
                if (kept[k] is >= 0 and var at)
                {
                    (Pixels[at], X[at], Y[at]) = (pixels[k], sums[k].X / pixels[k], sums[k].Y / pixels[k]);
                    (Distance[at], Angle[at]) = (Math.Sqrt((X[at] * X[at]) + (Y[at] * Y[at])), Math.Atan2(Y[at], X[at]));
                }
            }
            for (var i = 0; i < Of.Length; i++)
            {
                Of[i] = Of[i] < 0 ? -1 : kept[Of[i]];
            }
        }

        private static int SizeAt(float r)
        {
            var size = 0;
            while (r >= CellSizes[size].ToPx)
            {
                size++;
            }
            return CellSizes[size].Px;
        }

        /// <summary>How many there are.</summary>
        public int Count { get; }

        /// <summary>Which cell each pixel of the window is in, -1 for none.</summary>
        public int[] Of { get; }

        public int[] Pixels { get; }

        public double[] X { get; }

        public double[] Y { get; }

        public double[] Distance { get; }

        public double[] Angle { get; }
    }

    /// <summary>One colour of the photo, in noises: what each cell holds, and the borrowed light there.</summary>
    private sealed class Colour
    {
        private readonly SharedGlow _shared;
        private readonly int _channel;
        private readonly GiantWindow _window;

        public Colour(float[] photo, SharedGlow shared, int channel, GiantWindow window, Cells cells, double sigma, double fromPx)
        {
            (_shared, _channel, _window, Sigma) = (shared, channel, window, sigma);
            var count = cells.Count;
            (Rest, Light, SlopeX, SlopeY, Round) = (new double[count], new double[count], new double[count], new double[count], new double[count]);
            for (var i = 0; i < photo.Length; i++)
            {
                if (cells.Of[i] is >= 0 and var k)
                {
                    var (light, slopeX, slopeY, round) = Borrowed(i);
                    Rest[k] += photo[i] / sigma;
                    Light[k] += light;
                    SlopeX[k] += slopeX;
                    SlopeY[k] += slopeY;
                    Round[k] += round;
                }
            }
            foreach (var plane in (double[][])[Rest, Light, SlopeX, SlopeY, Round])
            {
                for (var k = 0; k < count; k++)
                {
                    plane[k] /= cells.Pixels[k];
                }
            }
            First = FirstStrength(cells, fromPx);
            foreach (var plane in (double[][])[Light, SlopeX, SlopeY, Round])
            {
                TensorPrimitives.Multiply(plane, First, plane);
            }
            TensorPrimitives.Subtract(Rest, Light, Rest);
        }

        public double Sigma { get; }

        /// <summary>How strong the star's light is, about, in noises: over a flat sky, next to its burnt middle.</summary>
        public double First { get; }

        /// <summary>Per cell: the photo less the borrowed light.</summary>
        public double[] Rest { get; }

        /// <summary>Per cell: the borrowed light.</summary>
        public double[] Light { get; }

        /// <summary>Per cell: what a shift of a pixel across and down adds to the light.</summary>
        public double[] SlopeX { get; }

        /// <inheritdoc cref="SlopeX"/>
        public double[] SlopeY { get; }

        /// <summary>Per cell: the light's round part.</summary>
        public double[] Round { get; }

        /// <summary>The borrowed light at a pixel, how much a pixel's shift across and down adds to it, and its round part.</summary>
        public (double Light, double SlopeX, double SlopeY, double Round) Borrowed(int i)
        {
            var (dx, dy, r) = ((i % _window.Side) - _window.X, (i / _window.Side) - _window.Y, Math.Max(_window.Distance[i], 1e-3));
            var round = _shared.RoundAt(_channel, r);
            var steep = round * _shared.SteepnessAt(_channel, r) / r;
            return (_shared.LightAt(_channel, dx, dy), steep * dx, steep * dy, round);
        }

        private double FirstStrength(Cells cells, double fromPx)
        {
            var near = new List<int>();
            for (var k = 0; k < cells.Count; k++)
            {
                if (cells.Distance[k] < FirstReadTo * fromPx)
                {
                    near.Add(k);
                }
            }
            double[] Of(Func<int, double> value) => [.. near.ConvertAll(k => value(k))];
            var solved = GiantMath.Solve([Of(k => Light[k]), Of(static _ => 1)], Of(k => Rest[k]), Of(k => 1 / (Round[k] * Round[k])));
            return Math.Max(solved?[0] ?? 0, 1e-6);
        }

        /// <summary>The photo less the borrowed light, in noises, 0 where it cannot be used: what the nebula's texture is read off.</summary>
        public float[] WithoutTheStar(float[] photo, bool[] known)
        {
            var without = new float[photo.Length];
            for (var i = 0; i < without.Length; i++)
            {
                without[i] = known[i] ? (float)((photo[i] / Sigma) - (First * Borrowed(i).Light)) : 0;
            }
            return without;
        }
    }

    /// <summary>All colours of the photo, solved as one: how every two cells of every two colours go together.</summary>
    private sealed class AllColours : IDisposable
    {
        private readonly Cells _cells;
        private readonly Colour[] _colours;
        private readonly NebulaTexture _texture;

        // Cells of a colour, and of all colours one after the other.
        private readonly int _count, _all;

        // By every two cells, a line of the one with all others: how alike the nebula is, how alike what the star lights up, and per colour
        // what the light is off by in both, less the round light of the first.
        // These and the triangles are megabytes worked in only, so they are not the collector's (#2895).
        private readonly ScratchMemory<double> _nebula, _lit;
        private readonly ScratchMemory<double>[] _off;
        private readonly double[] _waves;

        // Per cell of every colour: the photo less the borrowed light, and how far off it may be by itself.
        private readonly double[] _rest, _error;

        // The triangles that were solved, for the next.
        private readonly ConcurrentBag<ScratchMemory<double>> _spare = [];

        public AllColours(Cells cells, Colour[] colours, NebulaTexture texture)
        {
            (_cells, _colours, _texture, _count, _all) = (cells, colours, texture, cells.Count, cells.Count * colours.Length);
            (_rest, _error) = (new double[_all], new double[_all]);
            for (var c = 0; c < colours.Length; c++)
            {
                colours[c].Rest.CopyTo(_rest, c * _count);
                for (var k = 0; k < _count; k++)
                {
                    _error[(c * _count) + k] = (2.0 / cells.Pixels[k]) + (CellNoise * CellNoise);
                }
            }
            (_nebula, _lit, _waves) = (ScratchMemory.Rent<double>(_count * _count), ScratchMemory.Rent<double>(_count * _count), new double[_count * Waves]);
            _off = Array.ConvertAll(colours, _ => ScratchMemory.Rent<double>(_count * _count));
            for (var k = 0; k < _count; k++)
            {
                WavesAt(cells.Angle[k], WavesOf(k));
            }
            Parallel.For(0, _count, k =>
            {
                _texture.Alike(cells.X[k], cells.Y[k], cells.X, cells.Y, Line(_nebula, k));
                var lit = Line(_lit, k);
                for (var j = 0; j < lit.Length; j++)
                {
                    lit[j] = LitAlike(cells.Distance[k], cells.Distance[j]);
                    var off = Along(cells.Distance[k], cells.Distance[j]) * TensorPrimitives.Dot<double>(WavesOf(k), WavesOf(j));
                    for (var c = 0; c < _off.Length; c++)
                    {
                        Line(_off[c], k)[j] = off * _colours[c].Round[j];
                    }
                }
            });
        }

        // How alike at two distances what the light is off by is: less the more often the one goes into the other.
        private static double Along(double r, double other) => Math.Pow(r < other ? r / other : other / r, 1 / LobeAlong);

        private static double AlikeIn(int colour, int other) => ColoursAlike[Math.Min(Math.Abs(colour - other), ColoursAlike.Length - 1)];

        public void Dispose()
        {
            foreach (var block in (ScratchMemory<double>[])[_nebula, _lit, .. _off, .. _spare])
            {
                ((IDisposable)block).Dispose();
            }
            _spare.Clear();
        }

        private Span<double> Line(ScratchMemory<double> square, int k) => square.AsSpan().Slice(k * _count, _count);

        private Span<double> WavesOf(int cell) => _waves.AsSpan(cell * Waves, Waves);

        private static Span<double> Row(Span<double> triangle, int row) => triangle.Slice(row * (row + 1) / 2, row + 1);

        /// <summary>The times the photo is likeliest with: of all there are, or of those next to some.</summary>
        public (double Off, double Lit) Likeliest((double Off, double Lit)? near, CancellationToken cancellationToken)
        {
            var tried = new List<(double Off, double Lit)>();
            for (var off = 0; off < OffTimes.Length; off++)
            {
                for (var lit = 0; lit < LitTimes.Length; lit++)
                {
                    if (near is not { } at || (Math.Abs(off - Array.IndexOf(OffTimes, at.Off)) <= 1 && Math.Abs(lit - Array.IndexOf(LitTimes, at.Lit)) <= 1))
                    {
                        tried.Add((OffTimes[off], LitTimes[lit]));
                    }
                }
            }
            var likely = new double[tried.Count];
            Parallel.For(0, likely.Length, new ParallelOptions { CancellationToken = cancellationToken }, k => likely[k] = Likelihood(tried[k]) - (tried[k].Lit > 2 ? MoreLitCosts : 0));
            var best = 0;
            for (var k = 1; k < likely.Length; k++)
            {
                best = likely[k] > likely[best] ? k : best;
            }
            return tried[best];
        }

        // How likely the photo is with these; what does not depend on them is left out.
        private double Likelihood((double Off, double Lit) times)
        {
            var triangle = Triangle();
            try
            {
                if (!Factor(triangle.AsSpan(), times))
                {
                    return double.NegativeInfinity;
                }
                var half = Halfway(triangle.AsSpan());
                var sum = -.5 * TensorPrimitives.Dot<double>(half, half);
                for (var i = 0; i < _all; i++)
                {
                    sum -= Math.Log(Row(triangle.AsSpan(), i)[i]);
                }
                return sum;
            }
            finally
            {
                _spare.Add(triangle);
            }
        }

        // A spare one holds what was solved in it last; Factor writes every cell of it before reading any.
        private ScratchMemory<double> Triangle() => _spare.TryTake(out var used) ? used : ScratchMemory.Rent<double>(_all * (_all + 1) / 2);

        /// <summary>Cells that nothing of this explains say less from now on: a star not taken out, a dust lane's edge.</summary>
        public void Doubt((double Off, double Lit) times)
        {
            var triangle = Triangle();
            if (Factor(triangle.AsSpan(), times))
            {
                var shares = Solve(triangle.AsSpan());
                Parallel.For(0, _all, () => new double[_all], (k, _, column) =>
                {
                    // The inverse's own entry: how sure a cell is once all the others are known.
                    var sum = 0.0;
                    for (var i = k; i < column.Length; i++)
                    {
                        var row = Row(triangle.AsSpan(), i);
                        column[i] = (i == k ? 1 : -TensorPrimitives.Dot<double>(row[k..i], column.AsSpan(k, i - k))) / row[i];
                        sum += column[i] * column[i];
                    }
                    var off = Math.Abs(shares[k]) / Math.Sqrt(sum);
                    if (off > DoubtFrom)
                    {
                        _error[k] *= off / DoubtOver * (off / DoubtOver);
                    }
                    return column;
                }, static _ => { });
            }
            _spare.Add(triangle);
        }

        // How every two cells go together, as the product of a triangle with itself (Cholesky). False where rounding leaves none.
        private bool Factor(Span<double> triangle, (double Off, double Lit) times)
        {
            for (var i = 0; i < _all; i++)
            {
                var row = Row(triangle, i);
                Together(i / _count, i % _count, times, row);
                row[i] += _error[i];
                for (var j = 0; j < i; j++)
                {
                    var above = Row(triangle, j);
                    row[j] = (row[j] - TensorPrimitives.Dot<double>(row[..j], above[..j])) / above[j];
                }
                var rest = row[i] - TensorPrimitives.Dot<double>(row[..i], row[..i]);
                if (!(rest > 0))
                {
                    return false;
                }
                row[i] = Math.Sqrt(rest);
            }
            return true;
        }

        // How a colour's cell goes together with all that come before it, and with itself.
        private void Together(int c, int k, (double Off, double Lit) times, Span<double> row)
        {
            for (var d = 0; d <= c; d++)
            {
                var part = row[(d * _count)..Math.Min((d + 1) * _count, row.Length)];
                TensorPrimitives.Multiply(Line(_nebula, k)[..part.Length], _texture.Together[c][d], part);
                if (times.Lit > 0)
                {
                    TensorPrimitives.MultiplyAdd(Line(_lit, k)[..part.Length], times.Lit * times.Lit * _texture.Together[c][d], part, part);
                }
                TensorPrimitives.MultiplyAdd(Line(_off[d], k)[..part.Length], times.Off * times.Off * AlikeIn(c, d) * _colours[c].Round[k], part, part);
            }

            // A colour's level, strength and shift are its own.
            var colour = _colours[c];
            var last = row[(c * _count)..];
            TensorPrimitives.Add(last, LevelNoises * LevelNoises, last);
            foreach (var (plane, share) in (ReadOnlySpan<(double[], double)>)[(_cells.X, LevelNoises / SlopePx), (_cells.Y, LevelNoises / SlopePx),
                (colour.Light, StrengthTo), (colour.SlopeX, ShiftToPx), (colour.SlopeY, ShiftToPx)])
            {
                TensorPrimitives.MultiplyAdd(plane.AsSpan(0, last.Length), share * share * plane[k], last, last);
            }
        }

        // The photo through the triangle once: its square is how far off the photo is.
        private double[] Halfway(Span<double> triangle)
        {
            var half = new double[_all];
            for (var i = 0; i < half.Length; i++)
            {
                var row = Row(triangle, i);
                half[i] = (_rest[i] - TensorPrimitives.Dot<double>(row[..i], half.AsSpan(0, i))) / row[i];
            }
            return half;
        }

        // What each cell adds to the answer.
        private double[] Solve(Span<double> triangle)
        {
            var shares = Halfway(triangle);
            for (var i = shares.Length - 1; i >= 0; i--)
            {
                var row = Row(triangle, i);
                shares[i] /= row[i];
                TensorPrimitives.MultiplyAdd(row[..i], -shares[i], shares.AsSpan(0, i), shares.AsSpan(0, i));
            }
            return shares;
        }

        /// <summary>The nebula and the star's light, planes of the window in the photo's units. Null where rounding leaves no answer.</summary>
        public NebulaUnderGlare? TakeApart((double Off, double Lit) times, GiantWindow window, double fromPx)
        {
            var triangle = Triangle();
            var solved = Factor(triangle.AsSpan(), times) ? Solve(triangle.AsSpan()) : null;
            _spare.Add(triangle);
            if (solved is not { } all)
            {
                return null;
            }
            var shares = new double[_colours.Length][];
            for (var c = 0; c < shares.Length; c++)
            {
                shares[c] = all[(c * _count)..((c + 1) * _count)];
            }
            var nebula = NebulaFrom(shares, times.Lit, window);
            var off = OffFrom(shares, times.Off, window);
            var (light, strengths) = (new float[_colours.Length][], new (double Strength, double ShiftX, double ShiftY)[_colours.Length]);
            Parallel.For(0, light.Length, c =>
            {
                var colour = _colours[c];
                var more = 1 + (StrengthTo * StrengthTo * TensorPrimitives.Dot<double>(colour.Light, shares[c]));
                var strength = Math.Max(more * colour.First * colour.Sigma, 0);
                double ShiftOf(double[] slope) => strength > 0 ? ShiftToPx * ShiftToPx * TensorPrimitives.Dot<double>(slope, shares[c]) / more : 0;
                var (shiftX, shiftY) = (ShiftOf(colour.SlopeX), ShiftOf(colour.SlopeY));
                var own = new float[window.Distance.Length];
                for (var i = 0; i < own.Length; i++)
                {
                    var (borrowed, slopeX, slopeY, round) = colour.Borrowed(i);
                    var value = strength * (borrowed + (shiftX * slopeX) + (shiftY * slopeY));
                    if (window.Distance[i] < ReachPx)
                    {
                        var end = 1 - GiantFilters.Step(HandsOverFromPx, HandsOverToPx, window.Distance[i]);
                        value += end * off(c, i) * colour.First * colour.Sigma * round;
                    }
                    own[i] = (float)Math.Max(value, 0);
                }
                (light[c], strengths[c]) = (own, (strength, shiftX, shiftY));
            });
            return new NebulaUnderGlare(nebula, light, strengths, times, fromPx);
        }

        // The likeliest nebula: read every few pixels, for it is smooth, and straight between them.
        private float[][] NebulaFrom(double[][] shares, double lit, GiantWindow window)
        {
            const int everyPx = 3;
            var across = ((window.Side + everyPx - 2) / everyPx) + 1;
            var levels = Array.ConvertAll(shares, own => (Level: TensorPrimitives.Sum<double>(own), X: TensorPrimitives.Dot<double>(_cells.X, own), Y: TensorPrimitives.Dot<double>(_cells.Y, own)));
            var places = Array.ConvertAll(shares, _ => new float[across * across]);
            Parallel.For(0, across, () => (Alike: new double[_count], Own: new double[shares.Length]), (row, _, work) =>
            {
                for (var column = 0; column < across; column++)
                {
                    var (x, y) = ((column * everyPx) - window.X, (row * everyPx) - window.Y);
                    var r = Math.Sqrt((x * x) + (y * y));
                    if (r >= ReachPx + (2 * everyPx))
                    {
                        continue;
                    }
                    _texture.Alike(x, y, _cells.X, _cells.Y, work.Alike);
                    for (var k = 0; k < _count && lit > 0; k++)
                    {
                        work.Alike[k] += lit * lit * LitAlike(r, _cells.Distance[k]);
                    }
                    for (var c = 0; c < shares.Length; c++)
                    {
                        work.Own[c] = TensorPrimitives.Dot<double>(work.Alike, shares[c]);
                    }
                    for (var c = 0; c < shares.Length; c++)
                    {
                        // What a colour shows of the nebula, and what the others say it must have.
                        places[c][(row * across) + column] = (float)(_colours[c].Sigma * (TensorPrimitives.Dot<double>(_texture.Together[c], work.Own)
                            + (LevelNoises * LevelNoises * (levels[c].Level + (((x * levels[c].X) + (y * levels[c].Y)) / (SlopePx * SlopePx))))));
                    }
                }
                return work;
            }, static _ => { });
            return Array.ConvertAll(places, own =>
            {
                var nebula = new float[window.Distance.Length];
                for (var i = 0; i < nebula.Length; i++)
                {
                    nebula[i] = window.Distance[i] < ReachPx
                        ? (float)GiantFilters.Between(own, across, across, (double)(i % window.Side) / everyPx, (double)(i / window.Side) / everyPx) : 0;
                }
                return nebula;
            });
        }

        // What the borrowed light is off by in a colour, as a share of its round part: read by direction and distance, and straight between them.
        private Func<int, int, double> OffFrom(double[][] shares, double times, GiantWindow window)
        {
            const int directions = 180;
            const double leastPx = 6, logStep = .06;
            var steps = (int)Math.Ceiling(Math.Log(ReachPx / leastPx) / logStep) + 2;
            var off = Array.ConvertAll(shares, _ => new float[steps * (directions + 1)]);
            var (waves, sums) = (new double[Waves], Array.ConvertAll(shares, _ => new double[Waves]));
            for (var step = 0; step < steps; step++)
            {
                var r = leastPx * Math.Exp(step * logStep);
                for (var c = 0; c < sums.Length; c++)
                {
                    Array.Clear(sums[c]);
                    for (var k = 0; k < _count; k++)
                    {
                        TensorPrimitives.MultiplyAdd(WavesOf(k), times * times * Along(r, _cells.Distance[k]) * _colours[c].Round[k] * shares[c][k], sums[c], sums[c]);
                    }
                }
                for (var t = 0; t <= directions; t++)
                {
                    WavesAt((t * 2 * Math.PI / directions) - Math.PI, waves);
                    for (var c = 0; c < off.Length; c++)
                    {
                        var sum = 0.0;
                        for (var d = 0; d < sums.Length; d++)
                        {
                            sum += AlikeIn(c, d) * TensorPrimitives.Dot<double>(waves, sums[d]);
                        }
                        off[c][(step * (directions + 1)) + t] = (float)sum;
                    }
                }
            }
            return (c, i) =>
            {
                var angle = Math.Atan2((i / window.Side) - window.Y, (i % window.Side) - window.X);
                return GiantFilters.Between(off[c], directions + 1, steps, (angle + Math.PI) / (2 * Math.PI) * directions,
                    Math.Log(Math.Max(window.Distance[i], leastPx) / leastPx) / logStep);
            };
        }
    }
}
