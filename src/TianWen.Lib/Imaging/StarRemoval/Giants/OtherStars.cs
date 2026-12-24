using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// The other bright stars on a giant's window, which stay. Where such a star's glow stands out, the giant's light cannot be read. But the glow does not
/// end at that line, it is some hundredths of the giant's light there. Taken for the giant's it went on the near side of the line and stayed on the far
/// one, and nobody could say of what the giant holds more beside it (a ray, a wide side of its glow) whether it goes on behind: on two photos of the
/// Pleiades an edge of 6 to 30 noises stood there. So that light is read as well, set aside while the giant is measured, and put back.
/// </summary>
internal sealed class OtherStars
{
    // A star stands out where its light is this many noises, and is read as far out as that, but no nearer and no further than these. The level it
    // stands on is read in so many rings right behind.
    private const double Least = .5;
    private const int LeastReachPx = 30, MostReachPx = 200, LevelPx = 10;

    // Every ring is read in that many directions, each off so many pixels at the least, and half of them have to be seen.
    private const int Directions = 8, LeastPixels = 5;

    // Of the directions that are seen this share may hold less light than what is taken for the star's. A star shines alike to all sides, and what else
    // lies there (a nebula, more of the giant's light towards it) only adds, and mostly to a few of them.
    private const double HoldLess = .3;

    // Where it is less than this many noises it ends.
    private const double Ends = .1;

    // The share of itself that light is off by, and of what goes on past where it is read; and the share of the giant's that may be missed: the giant's own
    // is known no better.
    private const double Wrong = .08, WrongBehind = .3, OfGiant = .05;

    // Where no more is in the giant's light than this share of what may be missed, that light is wholly believed.
    private const double Seen = .3;

    private readonly int _side;

    // The strongest first.
    private readonly ImmutableArray<GiantCandidate> _stars;

    // Whose light is the strongest at each pixel, a number into the stars; -1 where none stands out of the sky.
    private readonly int[] _whose;

    /// <param name="stars">The stars, their places on the window.</param>
    /// <param name="giant">The giant, its place on the window.</param>
    /// <param name="side">The window's side.</param>
    public OtherStars(IEnumerable<GiantCandidate> stars, GiantCandidate giant, int side)
    {
        _side = side;
        (Doubt, _whose) = (new float[side * side], new int[side * side]);
        Array.Fill(_whose, -1);
        using var strengths = ScratchMemory.Rent<float>(side * side);
        var strongest = strengths.AsSpan();
        strongest.Clear();
        var here = new List<GiantCandidate>();
        foreach (var star in stars)
        {
            var other = star.InTheLightOf(giant);
            if (other.ReachOf(Least) is var reach && other.X + reach >= 0 && other.Y + reach >= 0 && other.X - reach < side && other.Y - reach < side)
            {
                here.Add(other);
            }
        }
        here.Sort(static (a, b) => a.Glare != b.Glare ? b.Glare.CompareTo(a.Glare) : a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        _stars = [.. here];
        for (var k = 0; k < _stars.Length; k++)
        {
            var other = _stars[k];
            foreach (var (at, x, y) in Box(other, other.ReachOf(Least) + 1))
            {
                if (other.LightAt(x, y) is var light && light > Math.Max(strongest[at], Least))
                {
                    (strongest[at], _whose[at]) = ((float)light, k);
                }
            }
            foreach (var (at, x, y) in Box(other, other.ReachOf(Seen * Least) + 1))
            {
                Doubt[at] = Math.Max(Doubt[at], (float)other.HeightOver(giant, x, y, Least));
            }
        }
    }

    /// <summary>Whether there are any near enough.</summary>
    public bool Any => !_stars.IsEmpty;

    /// <summary>How much of them is in the giant's light, against what may be missed of that: more than 1 hides it. This is as far as that is known before
    /// any of them is read, by their whole glow.</summary>
    public float[] Doubt { get; }

    /// <summary>How far the giant's light is believed: not at all where it is hidden, and from there on more and more.</summary>
    public static float Believed(float doubt) => (float)(1 - GiantFilters.Step(Seen, 1, doubt));

    /// <summary>Their light, a plane per colour of the whole window; what that may be off by, which is all the glow of a star of which too little is seen to
    /// read it; and how much is in the giant's light still (<see cref="Doubt"/>) once theirs is off.</summary>
    /// <param name="light">The photo less the giant, the ground and the small stars, a plane per colour.</param>
    /// <param name="usable">Whether that can be read at a pixel.</param>
    /// <param name="giant">The giant's light, by colour and pixel.</param>
    /// <param name="sigma">The sky's noise, per colour.</param>
    public (float[][] Light, float[][] Off, float[] Doubt) Read(float[][] light, Predicate<int> usable, Func<int, int, float> giant, double[] sigma)
    {
        var (planes, off) = (Array.ConvertAll(light, static plane => new float[plane.Length]), Array.ConvertAll(light, static plane => new float[plane.Length]));
        for (var k = 0; k < _stars.Length; k++)
        {
            // Each one's light is off before the next is read.
            var star = _stars[k];
            var reach = (int)Math.Clamp(star.ReachOf(Least), LeastReachPx, MostReachPx);
            var start = new int[((reach + LevelPx) * Directions) + 1];
            using var order = ByRingAndDirection(k, usable, start);
            Parallel.For(0, planes.Length, c =>
            {
                if (FallOf(star, order.AsSpan(), start, reach, light[c], planes[c], sigma[c]) is { } fall)
                {
                    Draw(star, fall, planes[c], off[c]);
                }
                else
                {
                    Leave(star, off[c], sigma[c]);
                }
            });
        }
        var doubt = new float[_whose.Length];
        for (var c = 0; c < planes.Length; c++)
        {
            for (var i = 0; i < doubt.Length; i++)
            {
                if (off[c][i] > 0)
                {
                    doubt[i] = Math.Max(doubt[i], (float)(off[c][i] / Math.Max(Least * sigma[c], OfGiant * giant(c, i))));
                }
            }
        }
        return (planes, off, doubt);
    }

    // How a star's light falls, a ring a pixel, and how much of it there is where the level is read.
    private sealed record Fall(double[] Rings, double Behind);

    // All of a star that is not read is in the giant's light, by what is known of its glow.
    private void Leave(GiantCandidate star, float[] off, double sigma)
    {
        foreach (var (at, x, y) in Box(star, star.ReachOf(Seen * Least) + 1))
        {
            off[at] += (float)(sigma * star.LightAt(x, y));
        }
    }

    // The pixels round a star, ring by ring and in each direction by direction, but for those where a weaker star is the brightest: that one's light is
    // not off yet, a stronger one's is. A ring is two pixels wide, so each is in two of them. Written to start: where each of these places begins.
    private ScratchMemory<int> ByRingAndDirection(int k, Predicate<int> usable, int[] start)
    {
        var star = _stars[k];
        var rings = (start.Length - 1) / Directions;
        EachPlace((_, place) => start[place + 1]++);
        for (var place = 1; place < start.Length; place++)
        {
            start[place] += start[place - 1];
        }
        var order = ScratchMemory.Rent<int>(start[^1]);
        var next = start.AsSpan().ToArray();
        EachPlace((at, place) => order.AsSpan()[next[place]++] = at);
        return order;

        void EachPlace(Action<int, int> here)
        {
            foreach (var (at, x, y) in Box(star, rings + 1))
            {
                if (_whose[at] <= k && usable(at))
                {
                    var (dx, dy) = (x - star.X, y - star.Y);
                    var ring = (int)(Math.Sqrt((dx * dx) + (dy * dy)) + .5);
                    var direction = (int)((Math.Atan2(dy, dx) + Math.PI) / (2 * Math.PI) * Directions) % Directions;
                    for (var each = Math.Max(ring - 1, 0); each <= Math.Min(ring, rings - 1); each++)
                    {
                        here(at, (each * Directions) + direction);
                    }
                }
            }
        }
    }

    // Null where too little of it is seen.
    private static Fall? FallOf(GiantCandidate star, ReadOnlySpan<int> order, int[] start, int reach, float[] light, float[] known, double sigma)
    {
        var rings = new double[(start.Length - 1) / Directions];
        var values = new List<float>();
        Span<double> each = stackalloc double[Directions];
        for (var ring = 0; ring < rings.Length; ring++)
        {
            var seen = 0;
            for (var place = ring * Directions; place < (ring + 1) * Directions; place++)
            {
                if (start[place + 1] - start[place] >= LeastPixels)
                {
                    values.Clear();
                    foreach (var at in order[start[place]..start[place + 1]])
                    {
                        values.Add(light[at] - known[at]);
                    }
                    each[seen++] = GiantMath.Median(values);
                }
            }
            rings[ring] = 2 * seen >= Directions ? StatisticsHelper.NthSmallest(each[..seen], (int)(HoldLess * seen)) : double.NaN;
        }
        var levels = Array.FindAll(rings[reach..], double.IsFinite);
        var falls = rings[..reach];
        if (levels.Length == 0 || !Array.Exists(falls, double.IsFinite))
        {
            return null;
        }
        var level = StatisticsHelper.MedianFast(levels);
        falls = Array.ConvertAll(GiantMath.FillGaps(falls), fall => Math.Max(fall - level, 0));

        // From its brightest ring on a star's light only falls, so what lies round it like a ring is none of its. Taken for the star's once, it stayed so: the
        // giant's light was read that much too low under it, and a ring of 3 noises stood on the plate.
        for (var r = Array.IndexOf(falls, falls.Max()) + 1; r < falls.Length; r++)
        {
            falls[r] = Math.Min(falls[r], falls[r - 1]);
        }

        // The level holds the star's own light still, up to half a noise and more of a strong one, and that much is missing all the way in: with nine stars
        // about a giant a whole noise was. What is known of the glow says how much it is against what stands over the level at half that distance, and how it
        // goes on.
        var levelPx = reach + (LevelPx / 2);
        double Known(double r) => star.LightAt(r) / star.LightAt(levelPx);
        var behind = falls[levelPx / 2] / (Known(levelPx / 2) - 1);
        var all = new List<double>(2 * falls.Length);
        foreach (var fall in falls)
        {
            all.Add(fall + behind);
        }
        for (var r = reach; Math.Min(behind * Known(r), all[^1]) is var more && more > Ends * sigma; r++)
        {
            all.Add(more);
        }
        return new Fall([.. all], behind);
    }

    private void Draw(GiantCandidate star, Fall fall, float[] plane, float[] off)
    {
        var rings = fall.Rings;
        foreach (var (at, x, y) in Box(star, rings.Length))
        {
            var (dx, dy) = (x - star.X, y - star.Y);
            // A ring's middle lies half a pixel further out than its number says.
            var place = Math.Max(Math.Sqrt((dx * dx) + (dy * dy)) - .5, 0);
            var ring = (int)place;
            if (ring < rings.Length)
            {
                var next = ring + 1 < rings.Length ? rings[ring + 1] : 0;
                var light = rings[ring] + ((next - rings[ring]) * (place - ring));
                plane[at] += (float)light;
                off[at] += (float)((Wrong * light) + (WrongBehind * Math.Min(light, fall.Behind)));
            }
        }
    }

    // The window's pixels this near a star along x and along y.
    private IEnumerable<(int At, int X, int Y)> Box(GiantCandidate star, double reach)
    {
        for (var y = Math.Max(0, (int)(star.Y - reach)); y <= Math.Min(_side - 1, (int)(star.Y + reach) + 1); y++)
        {
            for (var x = Math.Max(0, (int)(star.X - reach)); x <= Math.Min(_side - 1, (int)(star.X + reach) + 1); x++)
            {
                yield return ((y * _side) + x, x, y);
            }
        }
    }
}
