using System;
using System.Collections.Generic;
using System.Numerics.Tensors;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Sources;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>One small star near a giant.</summary>
/// <param name="X">Its place on the window.</param>
/// <param name="Y">Its place on the window.</param>
/// <param name="FitPx">How far from its middle it is fitted: more for a star with a burnt middle, which is read by its rim.</param>
/// <param name="Light">Its height in the middle, per colour.</param>
internal sealed record NearStar(double X, double Y, double FitPx, double[] Light)
{
    /// <summary>How far out a star without a burnt middle is fitted.</summary>
    public const double PlainFitPx = 4;

    /// <summary>Whether its middle is burnt.</summary>
    public bool IsBurnt => FitPx > PlainFitPx;

    /// <summary>Its light past the reach of the photo's star form: per colour, a ring a pixel from <see cref="NearStarFit.WingFromPx"/> on.
    /// Empty for a star that shows none.</summary>
    public float[][] Wing { get; init; } = [];
}

/// <summary>
/// Finds the small stars round a giant and fits them all at once with the photo's own <see cref="StarForm"/>: one place and one
/// light per colour each. They stay in the photo; they are only set aside while the giant is measured, so that no star's light
/// is taken for a ray.
/// </summary>
internal sealed class NearStarFit(StarForm form, int side, CancellationToken cancellationToken)
{
    // A star is looked for with this much of its form, pixels either side.
    private const int FinderHalf = 4;

    // Two stars closer than this are one.
    private const double SameStarPx = 1.3;

    // A star's own light is trusted to this share when another is looked for on it, and to this one when it is fitted.
    private const double FinderDoubt = .15, FitDoubt = .05;

    /// <summary>
    /// The star form ends where the stars it is read off sink into the noise. A star a thousand times as bright goes on, and what of
    /// its light the form does not hold came out as a ring of false small stars round it, which the remover left as a ring of dots. So
    /// the light of a star over <see cref="WingLeast"/> is read off the photo from here on, ring by ring.
    /// </summary>
    public const int WingFromPx = 6;

    // How many noises high such a star is at least. What a star has there is at most two thousandths of it, so a weaker one shows none.
    // Asked for from 300 noises on, a giant's own light was taken for it: 8 noises 16 px out from a star of 1,700, more at every pass.
    private const double WingLeast = 3000;

    // How far out that is read at the most, and by what share it may be wrong.
    private const int WingToPx = 20;
    private const double WingDoubt = .2;

    // A place may move this far in a round, and is held to where it was found by this much.
    private const double MostMovePx = .6, PlaceDoubtPx = .35;

    private readonly int _channels = form.Channels;

    /// <summary>
    /// Finds and fits, <paramref name="rounds"/> times over: what one star hid comes up once it is out.
    /// </summary>
    /// <param name="light">The photo less the giant and the ground, a plane per colour.</param>
    /// <param name="noise">What that is off by, a plane per colour.</param>
    /// <param name="usable">The pixels to look at.</param>
    /// <param name="known">The stars of the last search; null for the first.</param>
    /// <param name="burnt">The burnt middles of small stars, asked in the first search.</param>
    /// <param name="rounds">How often to look.</param>
    /// <param name="threshold">How far a star has to stand out of the noise.</param>
    public NearStar[] Search(float[][] light, float[][] noise, bool[] usable, NearStar[]? known, bool[] burnt, int rounds, double threshold)
    {
        var typical = Array.ConvertAll(noise, static plane => (double)StatisticsHelper.MedianFast(plane.AsSpan().ToArray()));
        var stars = known ?? Seeds(light, burnt);
        stars = WithWings(light, usable, Fit(light, noise, usable, stars, known is null ? 3 : 1, typical), typical);
        for (var round = 0; round < rounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var added = Find(light, noise, usable, stars, threshold);
            if (added.Count == 0)
            {
                break;
            }
            stars = WithWings(light, usable, Fit(light, noise, usable, [.. stars, .. added], 2, typical), typical);
        }
        return stars;
    }

    /// <summary>The stars' light, a plane per colour.</summary>
    public float[][] Draw(NearStar[] stars) => Draw(stars, wrong: false);

    /// <summary>How far the stars' light may be off, a plane per colour.</summary>
    public float[][] DrawDoubt(NearStar[] stars) => Draw(stars, wrong: true);

    private float[][] Draw(NearStar[] stars, bool wrong)
    {
        const int half = StarForm.StampHalf;
        var planes = new float[_channels][];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = new float[side * side];
        }
        Span<double> height = stackalloc double[_channels];
        foreach (var star in stars)
        {
            var (mx, my) = ((int)Math.Round(star.X), (int)Math.Round(star.Y));
            for (var y = Math.Max(0, my - half); y <= Math.Min(side - 1, my + half); y++)
            {
                for (var x = Math.Max(0, mx - half); x <= Math.Min(side - 1, mx + half); x++)
                {
                    var (dx, dy) = (x - star.X, y - star.Y);
                    if (!wrong)
                    {
                        form.At(dx, dy, height);
                    }
                    for (var c = 0; c < planes.Length; c++)
                    {
                        var share = wrong ? form.WrongAt(c, Math.Sqrt((dx * dx) + (dy * dy))) : height[c];
                        planes[c][(y * side) + x] += (float)(share * star.Light[c]);
                    }
                }
            }
            AddWing(planes, star, wrong ? WingDoubt : 1);
        }
        return planes;
    }

    private void AddWing(float[][] planes, NearStar star, double share)
    {
        if (star.Wing is not { Length: > 0 } wing)
        {
            return;
        }
        var rings = wing[0].Length;
        var reach = WingFromPx + rings;
        for (var y = Math.Max(0, (int)star.Y - reach); y <= Math.Min(side - 1, (int)star.Y + reach + 1); y++)
        {
            for (var x = Math.Max(0, (int)star.X - reach); x <= Math.Min(side - 1, (int)star.X + reach + 1); x++)
            {
                var (dx, dy) = (x - star.X, y - star.Y);
                var place = Math.Sqrt((dx * dx) + (dy * dy)) - WingFromPx;
                if (place <= -1 || place >= rings)
                {
                    continue;
                }
                var ring = (int)Math.Floor(place);
                for (var c = 0; c < planes.Length; c++)
                {
                    double within = ring >= 0 ? wing[c][ring] : 0, beyond = ring + 1 < rings ? wing[c][ring + 1] : 0;
                    planes[c][(y * side) + x] += (float)(share * (within + ((beyond - within) * (place - ring))));
                }
            }
        }
    }

    // The bright stars with what light of theirs the form does not hold: every ring's middle value over the last ring's, as far out as any
    // colour shows some. The brightest first, each one's taken off before the next is read. The small stars stay in: a few do not move a
    // ring's middle value, and false ones, found together with the bright star itself, would hide the very light looked for.
    private NearStar[] WithWings(float[][] light, bool[] usable, NearStar[] stars, double[] typical)
    {
        const double leastSeen = 1, leastOfRing = .4;
        const int rings = WingToPx - WingFromPx + 1, fewest = 3, mostHeld = 4;
        double Brightness(NearStar star)
        {
            var most = 0.0;
            for (var c = 0; c < _channels; c++)
            {
                most = Math.Max(most, star.Light[c] / typical[c]);
            }
            return most;
        }
        stars = Array.ConvertAll(stars, static star => star with { Wing = [] });
        var bright = new List<(double Brightness, int At)>();
        for (var k = 0; k < stars.Length; k++)
        {
            if (Brightness(stars[k]) is > WingLeast and var most)
            {
                bright.Add((most, k));
            }
        }
        if (bright.Count == 0)
        {
            return stars;
        }
        bright.Sort(static (a, b) => a.Brightness != b.Brightness ? b.Brightness.CompareTo(a.Brightness) : a.At.CompareTo(b.At));
        var left = Draw([.. bright.ConvertAll(b => stars[b.At])]);
        Parallel.For(0, _channels, c => TensorPrimitives.Subtract(light[c], left[c], left[c]));
        foreach (var (_, k) in bright)
        {
            var star = stars[k];
            var (pixels, inside) = (new List<int>[rings], new int[rings]);
            for (var ring = 0; ring < rings; ring++)
            {
                pixels[ring] = [];
            }
            for (var y = (int)star.Y - WingToPx; y <= (int)star.Y + WingToPx + 1; y++)
            {
                for (var x = (int)star.X - WingToPx; x <= (int)star.X + WingToPx + 1; x++)
                {
                    var (dx, dy) = (x - star.X, y - star.Y);
                    if ((int)Math.Round(Math.Sqrt((dx * dx) + (dy * dy))) - WingFromPx is >= 0 and < rings and var ring)
                    {
                        inside[ring]++;
                        if (x >= 0 && y >= 0 && x < side && y < side && usable[(y * side) + x])
                        {
                            pixels[ring].Add((y * side) + x);
                        }
                    }
                }
            }
            if (Array.Exists(pixels, static ring => ring.Count == 0) || pixels[^1].Count < leastOfRing * inside[^1])
            {
                continue;
            }
            var wing = new float[_channels][];
            for (var c = 0; c < _channels; c++)
            {
                wing[c] = Array.ConvertAll(pixels, ring => StatisticsHelper.MedianFast(ring.ConvertAll(i => left[c][i]).ToArray()));
                TensorPrimitives.Add(wing[c], -wing[c][^1], wing[c]);
                TensorPrimitives.Max(wing[c], 0f, wing[c]);
            }
            // Closest in the form may hold all there is.
            var first = 0;
            while (first < mostHeld && !Shows(first))
            {
                first++;
            }
            var seen = first;
            while (seen < rings && pixels[seen].Count >= leastOfRing * inside[seen] && Shows(seen))
            {
                seen++;
            }
            if (seen - first < fewest)
            {
                continue;
            }
            stars[k] = star with { Wing = Array.ConvertAll(wing, plane => plane[..seen]) };
            AddWing(left, stars[k], -1);

            bool Shows(int ring)
            {
                for (var c = 0; c < _channels; c++)
                {
                    if (wing[c][ring] > leastSeen * typical[c])
                    {
                        return true;
                    }
                }
                return false;
            }
        }
        return stars;
    }

    // A first place and light for every star with a burnt middle, by the light just outside it.
    private NearStar[] Seeds(float[][] light, bool[] burnt)
    {
        const double mostBurntPx = 4.5;
        var labels = new int[burnt.Length];
        var count = SourceSegmentation.LabelConnected(burnt, side, side, labels);
        var (pixels, sumX, sumY) = (new int[count + 1], new long[count + 1], new long[count + 1]);
        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i] is > 0 and var label)
            {
                pixels[label]++;
                sumX[label] += i % side;
                sumY[label] += i / side;
            }
        }
        var seeds = new List<NearStar>();
        var rim = new List<double>[_channels];
        Span<double> height = stackalloc double[_channels];
        for (var label = 1; label <= count; label++)
        {
            var (x, y) = ((double)sumX[label] / pixels[label], (double)sumY[label] / pixels[label]);
            var radius = Math.Sqrt(pixels[label] / Math.PI);
            if (radius > mostBurntPx)
            {
                continue;
            }
            for (var c = 0; c < rim.Length; c++)
            {
                rim[c] = [];
            }
            for (var py = Math.Max(0, (int)y - 9); py <= Math.Min(side - 1, (int)y + 9); py++)
            {
                for (var px = Math.Max(0, (int)x - 9); px <= Math.Min(side - 1, (int)x + 9); px++)
                {
                    var (dx, dy) = (px - x, py - y);
                    var r = Math.Sqrt((dx * dx) + (dy * dy));
                    var i = (py * side) + px;
                    if (r > radius + .4 && r < radius + 2.6 && !burnt[i])
                    {
                        form.At(dx, dy, height);
                        for (var c = 0; c < rim.Length; c++)
                        {
                            rim[c].Add(light[c][i] / Math.Max(height[c], .004));
                        }
                    }
                }
            }
            if (rim[0].Count >= 6)
            {
                seeds.Add(new NearStar(x, y, radius + mostBurntPx, Array.ConvertAll(rim, static values => Math.Max(GiantMath.Median(values), 0))));
            }
        }
        return [.. seeds];
    }

    // Where a star of this form stands out of what the known ones leave, the clearest first.
    private List<NearStar> Find(float[][] light, float[][] noise, bool[] usable, NearStar[] stars, double threshold)
    {
        const int finder = (2 * FinderHalf) + 1;
        const int apart = 2;
        var known = Draw(stars);
        var left = new float[_channels][];
        var weight = new float[_channels][];
        var weighted = new float[_channels][];
        var shapes = new double[_channels][];
        for (var c = 0; c < _channels; c++)
        {
            shapes[c] = new double[finder * finder];
        }
        Span<double> height = stackalloc double[_channels];
        for (var i = 0; i < finder * finder; i++)
        {
            form.At((i % finder) - FinderHalf, (i / finder) - FinderHalf, height);
            for (var c = 0; c < _channels; c++)
            {
                shapes[c][i] = height[c];
            }
        }
        Parallel.For(0, _channels, c =>
        {
            (left[c], weight[c], weighted[c]) = (new float[usable.Length], new float[usable.Length], new float[usable.Length]);
            for (var i = 0; i < usable.Length; i++)
            {
                left[c][i] = light[c][i] - known[c][i];
                if (usable[i])
                {
                    var doubt = FinderDoubt * known[c][i];
                    var variance = ((double)noise[c][i] * noise[c][i]) + (doubt * doubt);
                    weight[c][i] = (float)(1 / variance);
                    // One far too dark pixel must not hide the stars round it.
                    weighted[c][i] = (float)(Math.Max(left[c][i], -20 * Math.Sqrt(variance)) / variance);
                }
            }
        });

        var clear = new float[usable.Length];
        Array.Fill(clear, float.NegativeInfinity);
        Parallel.For(0, side, y =>
        {
            for (var x = 0; x < side; x++)
            {
                if (!UsableWithin(x, y, apart))
                {
                    continue;
                }
                double own = 0, square = 0;
                for (var dy = Math.Max(-FinderHalf, -y); dy <= Math.Min(FinderHalf, side - 1 - y); dy++)
                {
                    var row = ((y + dy) * side) + x;
                    var shapeRow = ((dy + FinderHalf) * finder) + FinderHalf;
                    for (var c = 0; c < _channels; c++)
                    {
                        var (w, v, shape) = (weight[c], weighted[c], shapes[c]);
                        for (var dx = Math.Max(-FinderHalf, -x); dx <= Math.Min(FinderHalf, side - 1 - x); dx++)
                        {
                            var h = shape[shapeRow + dx];
                            own += v[row + dx] * h;
                            square += w[row + dx] * h * h;
                        }
                    }
                }
                clear[(y * side) + x] = square > 0 ? (float)(own / Math.Sqrt(square)) : 0;
            }
        });

        var found = new List<(float Clear, int At)>();
        for (var i = 0; i < usable.Length; i++)
        {
            if (usable[i] && clear[i] > threshold && IsPeak(i % side, i / side) && !IsKnown(i % side, i / side))
            {
                found.Add((clear[i], i));
            }
        }
        found.Sort(static (a, b) => a.Clear != b.Clear ? b.Clear.CompareTo(a.Clear) : a.At.CompareTo(b.At));
        return found.ConvertAll(place => new NearStar(place.At % side, place.At / side, NearStar.PlainFitPx,
            Array.ConvertAll(left, plane => Math.Max((double)plane[place.At], 0))));

        bool UsableWithin(int x, int y, int reach)
        {
            for (var ny = Math.Max(0, y - reach); ny <= Math.Min(side - 1, y + reach); ny++)
            {
                if (usable.AsSpan((ny * side) + Math.Max(0, x - reach), Math.Min(side - 1, x + reach) - Math.Max(0, x - reach) + 1).Contains(true))
                {
                    return true;
                }
            }
            return false;
        }

        bool IsPeak(int x, int y)
        {
            var own = clear[(y * side) + x];
            for (var ny = Math.Max(0, y - apart); ny <= Math.Min(side - 1, y + apart); ny++)
            {
                for (var nx = Math.Max(0, x - apart); nx <= Math.Min(side - 1, x + apart); nx++)
                {
                    if (clear[(ny * side) + nx] > own)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        bool IsKnown(int x, int y)
        {
            foreach (var star in stars)
            {
                var (dx, dy) = (star.X - x, star.Y - y);
                if (Math.Sqrt((dx * dx) + (dy * dy)) <= SameStarPx)
                {
                    return true;
                }
            }
            return false;
        }
    }

    // One star's pixels for a round of the fit: how each changes with the star's light and place, how much it counts, and what is left there.
    private sealed class Stamp(int x0, int y0, int side, int channels)
    {
        public readonly int X0 = x0, Y0 = y0, Side = side;
        public readonly double[] Height = new double[side * side * channels];
        public readonly double[] AlongX = new double[side * side * channels];
        public readonly double[] AlongY = new double[side * side * channels];
        public readonly double[] Weight = new double[side * side * channels];
        public readonly double[] Left = new double[side * side * channels];
    }

    private Stamp StampOf(NearStar star, float[][] light, float[][] noise, float[][] model, bool[] usable)
    {
        var half = (int)star.FitPx + 1;
        var stamp = new Stamp((int)Math.Round(star.X) - half, (int)Math.Round(star.Y) - half, (2 * half) + 1, _channels);
        Span<double> h = stackalloc double[_channels];
        Span<double> sx = stackalloc double[_channels];
        Span<double> sy = stackalloc double[_channels];
        for (var k = 0; k < stamp.Side * stamp.Side; k++)
        {
            var (x, y) = (stamp.X0 + (k % stamp.Side), stamp.Y0 + (k / stamp.Side));
            var (dx, dy) = (x - star.X, y - star.Y);
            if (x < 0 || y < 0 || x >= side || y >= side || Math.Sqrt((dx * dx) + (dy * dy)) >= star.FitPx || !usable[(y * side) + x])
            {
                continue;
            }
            form.At(dx, dy, h, sx, sy);
            var at = (y * side) + x;
            for (var c = 0; c < _channels; c++)
            {
                var i = (k * _channels) + c;
                stamp.Height[i] = h[c];
                stamp.AlongX[i] = -star.Light[c] * sx[c];
                stamp.AlongY[i] = -star.Light[c] * sy[c];
                var left = (double)light[c][at] - model[c][at];
                var doubt = FitDoubt * model[c][at];
                var weight = 1 / (((double)noise[c][at] * noise[c][at]) + (doubt * doubt));
                stamp.Weight[i] = weight / Math.Max(1, Math.Abs(left) * Math.Sqrt(weight) / 4);
                stamp.Left[i] = left;
            }
        }
        return stamp;
    }

    // How two stars' numbers (light per colour, then x and y) go together, summed over the pixels they share.
    private double[] Shared(Stamp a, Stamp b)
    {
        var numbers = _channels + 2;
        var block = new double[numbers * numbers];
        for (var y = Math.Max(a.Y0, b.Y0); y < Math.Min(a.Y0 + a.Side, b.Y0 + b.Side); y++)
        {
            for (var x = Math.Max(a.X0, b.X0); x < Math.Min(a.X0 + a.Side, b.X0 + b.Side); x++)
            {
                var (i, j) = (((((y - a.Y0) * a.Side) + x - a.X0) * _channels), ((((y - b.Y0) * b.Side) + x - b.X0) * _channels));
                for (var c = 0; c < _channels; c++, i++, j++)
                {
                    var (h, ax, ay) = (a.Weight[i] * a.Height[i], a.Weight[i] * a.AlongX[i], a.Weight[i] * a.AlongY[i]);
                    block[(c * numbers) + c] += h * b.Height[j];
                    block[(c * numbers) + _channels] += h * b.AlongX[j];
                    block[(c * numbers) + _channels + 1] += h * b.AlongY[j];
                    block[(_channels * numbers) + c] += ax * b.Height[j];
                    block[((_channels + 1) * numbers) + c] += ay * b.Height[j];
                    block[(_channels * numbers) + _channels] += ax * b.AlongX[j];
                    block[(_channels * numbers) + _channels + 1] += ax * b.AlongY[j];
                    block[((_channels + 1) * numbers) + _channels] += ay * b.AlongX[j];
                    block[((_channels + 1) * numbers) + _channels + 1] += ay * b.AlongY[j];
                }
            }
        }
        return block;
    }

    // All the stars' lights and places at once: stars that share pixels share their answer.
    private NearStar[] Fit(float[][] light, float[][] noise, bool[] usable, NearStar[] stars, int rounds, double[] typical)
    {
        var numbers = _channels + 2;
        for (var round = 0; round < rounds && stars.Length > 0; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // From left to right, so stars that share pixels stand close together in the list.
            stars = [.. stars];
            Array.Sort(stars, static (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            var model = Draw(stars);
            var stamps = new Stamp[stars.Length];
            var pairs = new List<(int Star, double[] Block)>[stars.Length];
            var right = new double[stars.Length * numbers];
            var current = stars;
            Parallel.For(0, stars.Length, k => stamps[k] = StampOf(current[k], light, noise, model, usable));
            Parallel.For(0, stars.Length, k =>
            {
                var a = stamps[k];
                var own = right.AsSpan(k * numbers, numbers);
                for (var i = 0; i < a.Weight.Length; i++)
                {
                    var pull = a.Weight[i] * a.Left[i];
                    own[i % _channels] += pull * a.Height[i];
                    own[_channels] += pull * a.AlongX[i];
                    own[_channels + 1] += pull * a.AlongY[i];
                }
                pairs[k] = [];
                for (var other = k - 1; other >= 0 && current[k].X - current[other].X < 2 * StarForm.ReachPx; other--)
                {
                    var b = stamps[other];
                    if (a.X0 < b.X0 + b.Side && b.X0 < a.X0 + a.Side && a.Y0 < b.Y0 + b.Side && b.Y0 < a.Y0 + a.Side)
                    {
                        pairs[k].Add((other, Shared(a, b)));
                    }
                }
                pairs[k].Add((k, Shared(a, a)));
            });
            var solved = SolveTogether(pairs, right, numbers);
            var kept = new List<NearStar>(stars.Length);
            for (var k = 0; k < stars.Length; k++)
            {
                var own = solved.AsSpan(k * numbers, numbers);
                var next = new double[_channels];
                var clear = 0.0;
                for (var c = 0; c < _channels; c++)
                {
                    next[c] = Math.Max(stars[k].Light[c] + own[c], 0);
                    clear += next[c] / typical[c];
                }
                var x = stars[k].X + Math.Clamp(own[_channels], -MostMovePx, MostMovePx);
                var y = stars[k].Y + Math.Clamp(own[_channels + 1], -MostMovePx, MostMovePx);
                if (clear > 3 && x > -1 && y > -1 && x < side && y < side)
                {
                    kept.Add(stars[k] with { X = x, Y = y, Light = next });
                }
            }
            stars = [.. kept];
        }
        return stars;
    }

    // The joint equations by Cholesky, each row kept only from the first star it shares a pixel with: with the stars in order
    // from left to right that is a narrow band.
    private double[] SolveTogether(List<(int Star, double[] Block)>[] pairs, double[] right, int numbers)
    {
        var greatest = 0.0;
        foreach (var row in pairs)
        {
            var own = row[^1].Block;
            for (var p = 0; p < numbers; p++)
            {
                greatest = Math.Max(greatest, own[(p * numbers) + p]);
            }
        }
        var rows = new double[pairs.Length * numbers][];
        var first = new int[rows.Length];
        for (var k = 0; k < pairs.Length; k++)
        {
            var from = k;
            foreach (var (other, _) in pairs[k])
            {
                from = Math.Min(from, other);
            }
            for (var p = 0; p < numbers; p++)
            {
                var r = (k * numbers) + p;
                first[r] = from * numbers;
                rows[r] = new double[r + 1 - first[r]];
                foreach (var (other, block) in pairs[k])
                {
                    for (var q = 0; q < (other == k ? p + 1 : numbers); q++)
                    {
                        rows[r][(other * numbers) + q - first[r]] = block[(p * numbers) + q];
                    }
                }
                rows[r][^1] += (1e-6 * rows[r][^1]) + (1e-9 * greatest) + (p >= _channels ? 1 / (PlaceDoubtPx * PlaceDoubtPx) : 0);
            }
        }
        var solved = right.AsSpan().ToArray();
        for (var r = 0; r < rows.Length; r++)
        {
            var own = rows[r];
            for (var q = first[r]; q <= r; q++)
            {
                var from = Math.Max(first[r], first[q]);
                var rest = own[q - first[r]]
                    - TensorPrimitives.Dot<double>(own.AsSpan(from - first[r], q - from), rows[q].AsSpan(from - first[q], q - from));
                own[q - first[r]] = q < r ? rest / rows[q][^1] : Math.Sqrt(Math.Max(rest, 1e-300));
            }
            solved[r] = (solved[r] - TensorPrimitives.Dot<double>(own.AsSpan(0, r - first[r]), solved.AsSpan(first[r], r - first[r]))) / own[^1];
        }
        for (var r = rows.Length - 1; r >= 0; r--)
        {
            solved[r] /= rows[r][^1];
            var above = solved.AsSpan(first[r], r - first[r]);
            TensorPrimitives.MultiplyAdd(rows[r].AsSpan(0, above.Length), -solved[r], above, above);
        }
        return solved;
    }
}
