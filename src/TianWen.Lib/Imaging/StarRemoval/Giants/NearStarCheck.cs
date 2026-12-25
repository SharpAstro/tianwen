using System;
using System.Collections.Generic;
using TianWen.Lib.Imaging.StarRemoval.Scoring;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// Tells the small stars that are surely stars from pieces of the giant's own glare. Out of the glare every one is. In it a star
/// has to be more than the giant's own error could feign, as blue or as red as this photo's stars are (never green or turquoise),
/// and of a star's form; closest in, where rays and spikes are strongest, all of that by a wide margin.
/// </summary>
/// <param name="form">The photo's star form.</param>
/// <param name="window">The inner window; the stars' places are on it.</param>
/// <param name="sigma">The sky's noise, per colour.</param>
/// <param name="burnt">The burnt pixels.</param>
/// <param name="giantWrong">The share of itself the giant's own light is off by.</param>
/// <param name="amongWisps">Whether the photo less the giant has a nebula's wisps in it, narrower than its ground is drawn. A grain on the
/// ridge of one stands as high as a small star, so a star has to stand out of what is right round it. Not closest in: there it has to be
/// more than the giant's error by a wide margin, which no grain is.</param>
internal sealed class NearStarCheck(StarForm form, GiantWindow window, double[] sigma, bool[] burnt, double giantWrong = NearStarCheck.GiantWrong,
    bool amongWisps = false)
{
    /// <summary>The glare begins where the giant's light is this many times the noise.</summary>
    public const double GlareFrom = 12;

    // Closest in is where it is that many.
    private const double StrongGlareFrom = 150, GlareToPx = 203;

    /// <summary>The share of itself a giant's own light is off by, mostly.</summary>
    public const double GiantWrong = .04;

    // How far a star has to stand over that, in the glare and closest in, and when nothing else is asked of a burnt one.
    private const double LeastClear = 3, LeastClearInside = 8, SurelyBurnt = 50;

    // How much of its light a star has over the level round it at the least, where there are wisps. A star has all of it, give or take
    // the noise, and the ridge of a wisp some ten times as wide a fifth.
    private const double LeastOver = .5;

    /// <summary>
    /// Whether each star is surely one, and how strong the giant's glare is at its place, in units of the sky's noise.
    /// </summary>
    /// <param name="stars">The stars as fitted.</param>
    /// <param name="rest">The photo less the giant, the ground and these stars, a plane per colour.</param>
    /// <param name="giant">The giant's light.</param>
    /// <param name="noise">What the photo less the giant is off by.</param>
    public (bool[] Sure, double[] Glare) Judge(IReadOnlyList<NearStar> stars, float[][] rest, float[][] giant, float[][] noise)
    {
        var channels = sigma.Length;
        var rings = new Rings(window.Distance, null, (int)(window.Side * .75) + 1);
        var typical = Array.ConvertAll(giant, rings.Medians);
        var (sure, glare) = (new bool[stars.Count], new double[stars.Count]);
        var (at, clear, far) = (new int[stars.Count], new double[stars.Count], new double[stars.Count]);

        // The giant at a place: its own light there, or its ring's middle value where that is more (between two rays).
        double GiantAt(int c, int i)
            => typical[c][(int)window.Distance[i]] is var ring && ring > giant[c][i] ? ring : giant[c][i];
        double ErrorAt(int c, int i)
        {
            var own = giantWrong * Math.Max(GiantAt(c, i), 0);
            return Math.Sqrt(((double)noise[c][i] * noise[c][i]) + (own * own));
        }

        Span<double> each = stackalloc double[channels];
        for (var k = 0; k < stars.Count; k++)
        {
            var star = stars[k];
            var (x, y) = (Math.Clamp((int)Math.Round(star.X), 0, window.Side - 1), Math.Clamp((int)Math.Round(star.Y), 0, window.Side - 1));
            at[k] = (y * window.Side) + x;
            var (dx, dy) = (star.X - window.X, star.Y - window.Y);
            far[k] = Math.Sqrt((dx * dx) + (dy * dy));
            for (var c = 0; c < channels; c++)
            {
                glare[k] = Math.Max(glare[k], GiantAt(c, at[k]) / sigma[c]);
                each[c] = star.Light[c] / ErrorAt(c, at[k]);
            }
            clear[k] = StatisticsHelper.MedianFast(each);
        }
        var colours = Colours(stars, far);
        for (var k = 0; k < stars.Count; k++)
        {
            var inGlare = glare[k] > GlareFrom && far[k] < GlareToPx;
            var strong = glare[k] > StrongGlareFrom;
            sure[k] = !inGlare
                || (clear[k] > (strong ? LeastClearInside : LeastClear)
                    && (colours is not { } range || range.Outside(stars[k].Light, sigma) < .25 + (2 / Math.Max(clear[k], 1)))
                    && AgainstItsForm(stars[k], rest, c => ErrorAt(c, at[k])).Off < Math.Sqrt((1.2 * 1.2) + (.12 * clear[k] * .12 * clear[k])))
                // A burnt patch apart from the giant's own is a star, whatever colour its clipped light has.
                || (stars[k].IsBurnt && (glare[k] < StrongGlareFrom || clear[k] > SurelyBurnt));
            sure[k] &= !amongWisps || strong || stars[k].IsBurnt || AgainstItsForm(stars[k], rest, c => ErrorAt(c, at[k])).Over > LeastOver;
        }
        return (sure, glare);
    }

    // The span of colours the photo's stars have, as logarithms of red over green and of blue over green.
    private readonly record struct ColourRange(double LeastRed, double MostRed, double LeastBlue, double MostBlue)
    {
        // A star may be this much redder or bluer than any seen away from the giant.
        private const double Beyond = .65;

        public static (double Red, double Blue) Of(double[] light, double[] sigma)
        {
            double Log(int c) => Math.Log(Math.Max(light[c], 1e-3 * sigma[c]));
            return (Log(0) - Log(1), Log(2) - Log(1));
        }

        /// <summary>How far outside the span a star's colour lies: less light in red or more in blue than any has at all, or far more red or less blue.</summary>
        public double Outside(double[] light, double[] sigma)
        {
            var (red, blue) = Of(light, sigma);
            return Math.Max(Math.Max(LeastRed - red, blue - MostBlue), Math.Max(red - MostRed - Beyond, LeastBlue - blue - Beyond));
        }
    }

    // Read off the stars well away from the giant. Null for a photo without three colours or with too few such stars.
    private ColourRange? Colours(IReadOnlyList<NearStar> stars, double[] far)
    {
        const double fromPx = 120;
        const int fewest = 20;
        if (sigma.Length != 3)
        {
            return null;
        }
        var (red, blue) = (new List<double>(), new List<double>());
        foreach (var least in (double[])[25, 8])
        {
            red.Clear();
            blue.Clear();
            for (var k = 0; k < stars.Count; k++)
            {
                var light = stars[k].Light;
                if (far[k] > fromPx && Math.Min(light[0] / sigma[0], Math.Min(light[1] / sigma[1], light[2] / sigma[2])) > least)
                {
                    var colour = ColourRange.Of(light, sigma);
                    red.Add(colour.Red);
                    blue.Add(colour.Blue);
                }
            }
            if (red.Count >= fewest)
            {
                double[] reds = [.. red], blues = [.. blue];
                return new ColourRange(NumpyParity.Percentile(reds, 1), NumpyParity.Percentile(reds, 99),
                    NumpyParity.Percentile(blues, 1), NumpyParity.Percentile(blues, 99));
            }
        }
        return null;
    }

    // How badly the photo at a star agrees with a star's form: what is left of its light after its level and its height are taken
    // out, in units of the error there. Burnt pixels do not count; a star with a burnt middle is judged by the light round it. And that
    // height, as a share of the light the star was fitted with.
    private (double Off, double Over) AgainstItsForm(NearStar star, float[][] rest, Func<int, double> errorOf)
    {
        const int half = 4;
        const double plainPx = 3.6, burntPx = 5.6;
        var (mx, my) = ((int)Math.Round(star.X), (int)Math.Round(star.Y));
        if (Math.Min(mx, my) < half || Math.Max(mx, my) >= window.Side - half)
        {
            return (0, 1);
        }
        List<int> Within(double reach, bool leaveOutBurnt)
        {
            var pixels = new List<int>();
            for (var y = my - half; y <= my + half; y++)
            {
                for (var x = mx - half; x <= mx + half; x++)
                {
                    var (dx, dy) = (x - star.X, y - star.Y);
                    var i = (y * window.Side) + x;
                    if (Math.Sqrt((dx * dx) + (dy * dy)) < reach && !(leaveOutBurnt && burnt[i]))
                    {
                        pixels.Add(i);
                    }
                }
            }
            return pixels;
        }
        var pixels = Within(plainPx, leaveOutBurnt: false);
        if (pixels.Exists(i => burnt[i]))
        {
            pixels = Within(burntPx, leaveOutBurnt: true);
        }
        var channels = sigma.Length;
        var height = new double[pixels.Count * channels];
        for (var k = 0; k < pixels.Count; k++)
        {
            form.At((pixels[k] % window.Side) - star.X, (pixels[k] / window.Side) - star.Y, height.AsSpan(k * channels, channels));
        }
        var (off, over, all) = (0.0, 0.0, 0.0);
        for (var c = 0; c < channels; c++)
        {
            double meanForm = 0, meanLight = 0;
            for (var k = 0; k < pixels.Count; k++)
            {
                var h = height[(k * channels) + c];
                meanForm += h / pixels.Count;
                meanLight += (rest[c][pixels[k]] + (h * star.Light[c])) / pixels.Count;
            }
            double own = 0, square = 0;
            for (var k = 0; k < pixels.Count; k++)
            {
                var h = height[(k * channels) + c];
                own += (h - meanForm) * (rest[c][pixels[k]] + (h * star.Light[c]) - meanLight);
                square += (h - meanForm) * (h - meanForm);
            }
            var sum = 0.0;
            for (var k = 0; k < pixels.Count; k++)
            {
                var h = height[(k * channels) + c];
                var left = rest[c][pixels[k]] + (h * star.Light[c]) - meanLight - ((h - meanForm) * own / square);
                sum += left * left / pixels.Count;
            }
            var error = errorOf(c);
            off += sum / (error * error);
            over += star.Light[c] * own / (error * error);
            all += star.Light[c] * star.Light[c] * square / (error * error);
        }
        return (Math.Sqrt(off / channels), over / Math.Max(all, 1e-30));
    }
}
