using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// A giant's rays: how much more or less light than its round glow each direction holds, read on a grid of directions and of
/// the logarithm of the distance. A ray runs straight out from the star, and neither a nebula nor a small star does, so a
/// ray's light is the middle value along it over a stretch that grows with the distance.
/// </summary>
internal sealed class GiantRays
{
    /// <summary>How many directions: half a degree each.</summary>
    public const int Directions = 720;

    private const double FromPx = 6, ToPx = 200, LogStep = .02;

    // The stretch a ray's light is read over, as a change of the distance's logarithm, at 10, 30 and 60 px.
    private static readonly double[] StretchAt = [Math.Log(10), Math.Log(30), Math.Log(60)];
    private static readonly double[] Stretch = [.06, .14, .32];

    // Read three times, each time over a shorter stretch, on what the last one left of a ray.
    private static readonly double[] Shares = [1, .5, .35];

    // The shortest stretch, in pixels, and the distance from which on it is that long.
    private const double ShortestPx = 5, ShortestFromPx = 25;

    // A place on a ray needs this many samples along it, and takes the middle of up to this many directions either side.
    private const int NeedsAlong = 4;
    private const int MostBeside = 5;

    // Slow changes round the star, this many times round or fewer, may be a nebula to one side: past the fade what they add stays.
    private const int SlowTurns = 5;
    private const double SlowFadeFromPx = 45, SlowFadeToPx = 90;

    // The slow part of a ring is held to what the ring has near by, by sectors of this many directions and this many either side:
    // 30 degrees or a little more, half of the slowest ray's turn.
    private const int SectorDirections = 20, SectorsBeside = 3;

    // Where directions are hidden their slow part is read off the others, in this many rounds.
    private const int HiddenRounds = 12;

    // A ray's light falls on its way out, by this power of the distance or a higher one: past the first distance a direction is held to
    // what it holds nearer the star, from the second on. Nearer than that the edge of a reflection may lie, and what of it no disc
    // takes the rays do.
    private const double HeldFromPx = 70, HeldToFromPx = 45, LeastFall = 1.5;

    // Those distances are a strong giant's. A weak one's light sinks into the ground long before, and what is uneven round it there is
    // the nebula: taken for rays, it left a flat grey disc. So the slow changes are gone at the latest where the round glow falls to
    // this many noises, and a direction is held from where it falls to that many, the distances before them nearer by the same share;
    // but never nearer than this share of what they are.
    private const double SlowGoneAtNoises = 1, HeldAtNoises = 10, NearestShare = .2;

    // How much light a ray may seem to gain on its way out before it is another star's, in noises.
    private const double SureNoises = .3;

    // Beside a nebula: a spike is more than this many times as high as the star's usual rays, and all that is as fine is the star's where
    // those are this many times as high as the wisps. The spikes of six such stars, by two telescopes, are 4 to 30 times as high there.
    private const double SpikeOver = 4, RaysOutweigh = 2;

    // A ray may miss the star's middle by a pixel or so, and then its direction turns a little on its way out: one direction either
    // side every so many steps.
    private const int StepsATurn = 8;

    // Behind a hidden place a ray holds what it does beside it, over so much of the distance's logarithm.
    private const double GoesOnOver = .2;

    // Where the rays end.
    private const double EndFromPx = 120, EndToPx = 190;

    /// <summary>How many distances.</summary>
    public static readonly int Steps = (int)Math.Ceiling((Math.Log(ToPx) - Math.Log(FromPx)) / LogStep);

    // The slow turns' cosines and sines, turn after turn.
    private static readonly double[] Cosines = Turns(Math.Cos), Sines = Turns(Math.Sin);

    private static double[] Turns(Func<double, double> wave)
    {
        var values = new double[(SlowTurns + 1) * Directions];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = wave(2 * Math.PI * (i / Directions) * (i % Directions) / Directions);
        }
        return values;
    }

    private readonly int _side;
    private readonly double[] _x = new double[Steps * Directions];
    private readonly double[] _y = new double[Steps * Directions];
    private readonly float[] _distance;
    private readonly float[] _step;
    private readonly float[] _direction;

    /// <param name="window">The inner window.</param>
    public GiantRays(GiantWindow window)
    {
        var side = window.Side;
        (_side, _distance) = (side, window.Distance);
        for (var i = 0; i < Steps; i++)
        {
            var r = DistanceOf(i);
            for (var t = 0; t < Directions; t++)
            {
                var (sin, cos) = Math.SinCos((t * 2 * Math.PI / Directions) - Math.PI);
                _x[(i * Directions) + t] = window.X + (r * cos);
                _y[(i * Directions) + t] = window.Y + (r * sin);
            }
        }
        _step = new float[side * side];
        _direction = new float[side * side];
        for (var i = 0; i < _step.Length; i++)
        {
            _step[i] = (float)Math.Min((Math.Log(Math.Max(_distance[i], FromPx)) - Math.Log(FromPx)) / LogStep, Steps - 1);
            _direction[i] = (float)((Math.Atan2((i / side) - window.Y, (i % side) - window.X) + Math.PI) / (2 * Math.PI) * Directions);
        }
    }

    /// <summary>How far from the star a step is, pixels; the steps go on past the last as they went before.</summary>
    public static double DistanceOf(int step) => FromPx * Math.Exp(step * LogStep);

    /// <summary>Which step a distance is at, between two of them mostly.</summary>
    public static double PlaceOf(double r) => (Math.Log(Math.Max(r, FromPx)) - Math.Log(FromPx)) / LogStep;

    /// <summary>The first step that is this far out or further.</summary>
    public static int StepAt(double r) => (int)Math.Ceiling(PlaceOf(r));

    /// <summary>The direction on the photo, right and then down from the star, in radians.</summary>
    public static double AngleOf(int direction) => (direction * 2 * Math.PI / Directions) - Math.PI;

    /// <summary>What rays by direction and distance (<see cref="Along"/>) hold at a place, faded out towards the rays' end.</summary>
    public static double At(float[] rays, double r, double angle)
    {
        var end = 1 - GiantFilters.Step(EndFromPx, EndToPx, r);
        if (end <= 0)
        {
            return 0;
        }
        var (step, direction) = (Math.Min(PlaceOf(r), Steps - 1), (angle + Math.PI) / (2 * Math.PI) * Directions);
        var (near, left) = ((int)step, (int)direction);
        var (fr, ft) = (step - near, direction - left);
        var far = Math.Min(near + 1, Steps - 1) * Directions;
        near *= Directions;
        left %= Directions;
        var right = (left + 1) % Directions;
        return end * ((((rays[near + left] * (1 - ft)) + (rays[near + right] * ft)) * (1 - fr))
            + (((rays[far + left] * (1 - ft)) + (rays[far + right] * ft)) * fr));
    }

    /// <summary>A plane read at every direction and distance.</summary>
    public float[] Unroll(float[] plane)
    {
        var result = new float[Steps * Directions];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = (float)GiantFilters.Between(plane, _side, _side, _x[i], _y[i]);
        }
        return result;
    }

    /// <summary>Where every direction and distance is seen whole, no left-out pixel touching it.</summary>
    public bool[] Seen(bool[] leftOut)
    {
        var plane = new float[leftOut.Length];
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = leftOut[i] ? 0 : 1;
        }
        var unrolled = Unroll(plane);
        return Array.ConvertAll(unrolled, static share => share > .99f);
    }

    /// <summary>
    /// The rays in <paramref name="relative"/>, the light over the round glow (1 where there is no ray): what they add to 1 at
    /// every pixel, whole; and only what changes six times round the star or more often, which no nebula does. And how much light,
    /// ring by ring (<see cref="LiftAt"/>), the photo less the giant is too bright in its middle because of the one-sided rule below. And
    /// how much more or less than the round glow whole sides of it hold, by direction and distance, before that rule; no number where
    /// that cannot be seen.
    /// </summary>
    /// <param name="relative">The light over the round glow, by direction and distance.</param>
    /// <param name="seen">Where that was read.</param>
    /// <param name="open">Where no other star's glow hides the giant's light, nor the photo ends.</param>
    /// <param name="believed">How far what is read there is the giant's, by direction and distance: 1 wholly, 0 not at all.</param>
    /// <param name="glow">The round glow at a distance.</param>
    /// <param name="noise">The noise of the sky, one pixel's, in the glow's units.</param>
    /// <param name="shared">How much more than the round glow all of the photo's giants hold in a direction, by direction and distance: that much is
    /// the telescope's, however far out, and no nebula's. Null where that is not known.</param>
    public (float[] Rays, float[] Fine, double[] Lift, float[] Sides) Read(float[] relative, bool[] seen, bool[] open, float[] believed, Func<double, double> glow, double noise,
        float[]? shared = null)
    {
        var (whole, fine, lift, _, sides) = ByDirection(relative, seen, open, believed, glow, noise, shared);
        for (var i = 0; i < sides.Length; i++)
        {
            sides[i] = open[i] ? sides[i] : float.NaN;
        }
        return (Roll(whole), Roll(fine), lift, sides);
    }

    // A ray, or a side of the glow that is brighter than the others, does not end where another star hides it: it goes on behind that star as the same share
    // of the glow. So where what is read is not believed, it is what the same direction holds before and behind the place, the nearest of it the most; and
    // the less it is believed, the more so, or an edge stands at the place's rim, where what is left of that star passes for the giant's.
    private static void GoOnBehind(float[] rays, float[] believed)
    {
        var near = new double[Steps];
        for (var i = 0; i < Steps; i++)
        {
            near[i] = Math.Exp(-.5 * Math.Pow(i * LogStep / GoesOnOver, 2));
        }
        Parallel.For(0, Directions, () => new float[Steps], (t, _, line) =>
        {
            for (var i = 0; i < Steps; i++)
            {
                line[i] = rays[(i * Directions) + t];
            }
            for (var i = 0; i < Steps; i++)
            {
                if (believed[(i * Directions) + t] is var own && own < 1)
                {
                    var (sum, all) = (0.0, 0.0);
                    for (var k = 0; k < Steps; k++)
                    {
                        var weight = near[Math.Abs(k - i)] * believed[(k * Directions) + t];
                        (sum, all) = (sum + (weight * line[k]), all + weight);
                    }
                    rays[(i * Directions) + t] = (float)((own * line[i]) + ((1 - own) * (all > 0 ? sum / all : 0)));
                }
            }
            return line;
        }, static _ => { });
    }

    /// <summary>
    /// The fine part of <see cref="Read"/> for a star that stands in a nebula, and of that only what is the star's own.
    /// </summary>
    /// <remarks>
    /// A wisp of the nebula that points at the star is as fine as a ray and as long as one. How high they are tells them apart: the rays are a
    /// share of the star's light, the wisps as high far from it as near it. Which share and which height is what explains best how high it all
    /// is, ring by ring, and so much is taken as those two say. Beside Electra it is rays out to 120 px, beside Merope and Maia the nebula from
    /// 60 px on, and a second telescope shows the same there. With all of it taken dark lanes went.
    /// A spike is more than the star's usual rays, and stays so where the wisps outweigh those. It is known where they do not yet, and
    /// followed outwards from there, never brighter than it can have become. What is taken at the edge of a hidden place goes on behind it, as
    /// the same share of the star's light: three noises stood there as a step. Where only an end of a stretch is seen, no more of a ray is taken
    /// than that and what was taken nearer the star say both: what hides a place shows past its edge. One pixel at the far rim of a bright knot
    /// next to Merope, its light a share of a star twice as bright further in, drew a line 38 noises deep through the knot, and what the knot
    /// adds at its near rim, taken for a ray that goes on behind it, took a tenth of the knot away.
    /// </remarks>
    /// <param name="relative">The light over the round glow, by direction and distance.</param>
    /// <param name="seen">Where that was read.</param>
    /// <param name="open">Where no other star's glow hides the giant's light, nor the photo ends.</param>
    /// <param name="glow">The round glow at a distance.</param>
    /// <param name="noise">The noise of the sky, one pixel's, in the glow's units.</param>
    /// <param name="fromPx">How far out the light is known from.</param>
    /// <returns>The rays; the share they are of the light 40 px out; and how high the wisps are, in noises.</returns>
    public (float[] Fine, double Share, double Wisps) ReadAmongWisps(float[] relative, bool[] seen, bool[] open, Func<double, double> glow,
        double noise, double fromPx)
    {
        var (_, fine, _, known, _) = ByDirection(relative, seen, open, believed: null, glow, noise);
        var light = new double[Steps];
        for (var i = 0; i < Steps; i++)
        {
            light[i] = glow(DistanceOf(i)) / noise;
        }
        var from = StepAt(fromPx);
        var (share, wisps) = OwnAndWisps(fine, known, light, from);
        var fall = Math.Exp(-LeastFall * LogStep);
        var mostly = MostlySeen(seen);
        var (spike, beside, taken) = (new double[Directions], new double[Directions], new double[Directions]);
        for (var i = 0; i < Steps; i++)
        {
            var usual = share * OwnShareAt(DistanceOf(i)) * light[i];
            var rays = usual * usual / ((usual * usual) + (wisps * wisps));
            var isOfTheStar = i <= from || usual > RaysOutweigh * wisps;
            // As slowly as a ray may fade, one taken close to the burnt middle, where the light falls off steeply, was soon more than all of it.
            var hiddenFall = i == 0 ? 1 : Math.Min(fall, OwnShareAt(DistanceOf(i)) * light[i] / (OwnShareAt(DistanceOf(i - 1)) * light[i - 1]));
            for (var t = 0; t < Directions; t++)
            {
                var at = (i * Directions) + t;
                var (spikeGoesOn, takenGoesOn) = (spike[t] * fall, taken[t] * hiddenFall);
                if (known[at])
                {
                    var high = fine[at] * light[i];
                    spike[t] = isOfTheStar ? Math.Abs(high) > SpikeOver * usual ? high : 0
                        : high > 0 ? Math.Clamp(spike[t] * fall, 0, high) : Math.Clamp(spike[t] * fall, high, 0);
                    taken[t] = spike[t] + ((high - spike[t]) * rays);
                    if (!mostly[at])
                    {
                        (spike[t], taken[t]) = (WhatBothSay(spike[t], spikeGoesOn), WhatBothSay(taken[t], takenGoesOn));
                    }
                }
                else
                {
                    (spike[t], taken[t]) = (spikeGoesOn, takenGoesOn);
                }
                if (i > from)
                {
                    fine[at] = (float)(taken[t] / light[i]);
                }
            }
            // A spike's line need not go through the middle of the glow, and its direction moves a little as it goes.
            if (!isOfTheStar && i % StepsATurn == 0)
            {
                for (var t = 0; t < Directions; t++)
                {
                    var (left, right) = (spike[(t + Directions - 1) % Directions], spike[(t + 1) % Directions]);
                    beside[t] = spike[t] > 0 ? Math.Max(spike[t], Math.Max(left, right)) : spike[t] < 0 ? Math.Min(spike[t], Math.Min(left, right)) : 0;
                }
                (spike, beside) = (beside, spike);
            }
        }
        return (Roll(fine), share, wisps);
    }

    // A star's own rays as a share of its light, against the share at 40 px: a ray falls off more slowly than the glow does.
    private static double OwnShareAt(double r) => Math.Pow(r / 40, .4);

    // How big a share of the light the star's own rays are, 40 px out, and how high in noises the wisps and the grain are that are as fine.
    private static (double Share, double Wisps) OwnAndWisps(float[] fine, bool[] known, double[] light, int from)
    {
        const int eighths = 8, needs = 5;
        const double toPx = 120, leastWisps = .05, mostWisps = 20, wispsStep = 1.25;
        var rings = new List<(double Square, double Light)>();
        Span<double> each = stackalloc double[eighths];
        for (var i = from; i < Math.Min(StepAt(toPx), Steps); i++)
        {
            // The middle one of the eighths of the circle, or one bright knot would say it for the whole ring.
            var seen = 0;
            for (var e = 0; e < eighths; e++)
            {
                var (count, sum) = (0, 0.0);
                for (var t = e * Directions / eighths; t < (e + 1) * Directions / eighths; t++)
                {
                    var at = (i * Directions) + t;
                    if (known[at])
                    {
                        (count, sum) = (count + 1, sum + ((double)fine[at] * fine[at]));
                    }
                }
                if (2 * count * eighths > Directions)
                {
                    each[seen++] = sum / count * light[i] * light[i];
                }
            }
            if (seen >= needs)
            {
                rings.Add((StatisticsHelper.MedianFast(each[..seen]), OwnShareAt(DistanceOf(i)) * light[i]));
            }
        }
        var (best, least) = ((Share: 0.0, Wisps: mostWisps), double.PositiveInfinity);
        foreach (var share in (double[])[0, .005, .01, .015, .02, .03, .04, .06, .09])
        {
            for (var wisps = leastWisps; wisps < mostWisps; wisps *= wispsStep)
            {
                var unlikely = 0.0;
                foreach (var (square, own) in rings)
                {
                    var expected = (share * own * share * own) + (wisps * wisps);
                    unlikely += Math.Log(expected) + (square / expected);
                }
                if (unlikely < least)
                {
                    (best, least) = ((share, wisps), unlikely);
                }
            }
        }
        return best;
    }

    // What Read reads, by direction and distance, and where there was anything to read.
    private (float[] Whole, float[] Fine, double[] Lift, bool[] Known, float[] Sides) ByDirection(float[] relative, bool[] seen, bool[] open, float[]? believed, Func<double, double> glow,
        double noise, float[]? shared = null)
    {
        var (rays, known) = Along(relative, seen);
        // A stretch of a ray reaches a little way into a hidden place, and all it has there is the light at the edge: the light the place
        // is hidden for. Just inside, that much would be missing from the photo.
        for (var i = 0; i < known.Length; i++)
        {
            known[i] &= open[i];
        }
        var (fine, sides, whole) = (new float[rays.Length], new float[rays.Length], new float[rays.Length]);
        var (light, lift) = (new double[Steps], new double[Steps]);
        for (var i = 0; i < Steps; i++)
        {
            light[i] = glow(DistanceOf(i));
        }
        var slowShare = ShareWhere(light, SlowGoneAtNoises * noise, SlowFadeToPx);
        double Keep(int step) => 1 - GiantFilters.Step(slowShare * SlowFadeFromPx, slowShare * SlowFadeToPx, DistanceOf(step));
        // What of a brighter side is the giant's: less of it the further out, for it may be a nebula's, but no less than all giants of the photo have there.
        double Taken(double more, double keep, int at) => Math.Max(more * keep, Math.Min(more, shared is null ? 0 : shared[at]));
        Parallel.For(0, Steps, i =>
        {
            Span<double> slow = stackalloc double[Directions];
            var row = rays.AsSpan(i * Directions, Directions);
            // No direction holds less than no light. Without this a ray and a spike on the same line trade light without end, the one
            // ever further below nothing and the other ever further above the photo.
            foreach (ref var held in row)
            {
                held = Math.Max(held, 0);
            }
            var read = known.AsSpan(i * Directions, Directions);
            Slow(row, slow);
            HoldToTheRing(row, read, slow);
            if (read.Contains(false))
            {
                // Nobody sees a ray in a hidden direction (behind another star's glow, past the photo's edge), so there the ring is its
                // slow part and nothing else. Any other value would be a ray in itself: as much light as it is off the slow part would
                // stay behind, or be missing, all over the hidden place.
                for (var n = 0; n < HiddenRounds; n++)
                {
                    Fill(row, read, slow);
                    Slow(row, slow);
                    HoldToTheRing(row, read, slow);
                }
                Fill(row, read, slow);
            }
            var (more, less, beyond, keep) = (0.0, 0.0, 0.0, Keep(i));
            for (var t = 0; t < Directions; t++)
            {
                // 1 is the round glow itself: taken off here, and it is slow, so the fine part never held it.
                var at = (i * Directions) + t;
                var off = slow[t] - 1;
                (fine[at], sides[at]) = ((float)(row[t] - slow[t]), (float)off);
                more += Math.Max(off, 0);
                less += Math.Max(-off, 0);
                beyond += off > 0 ? Taken(off, keep, at) - (off * keep) : 0;
            }
            // Every ring is a little uneven both ways, and with only its lows made up for its middle stands too high by as much. A ground
            // fitted to that would rise at every pass, and the round light over it sink. A shadow has no such highs across from it. What of a high
            // is known to be the telescope's is taken like the lows are.
            lift[i] = light[i] * (1 - keep) * Math.Min(more - (beyond > 0 ? beyond / (1 - keep) : 0), less) / Directions;
        });
        if (believed is not null)
        {
            GoOnBehind(fine, believed);
            GoOnBehind(sides, believed);
        }
        for (var i = 0; i < Steps; i++)
        {
            // A nebula to one side only adds light. Where a whole side holds less than the round glow the giant's own light is less, for
            // something stands in the telescope's way, and all of the round glow taken off would leave a dark place.
            var keep = Keep(i);
            for (var at = i * Directions; at < (i + 1) * Directions; at++)
            {
                whole[at] = (float)(fine[at] + (sides[at] < 0 ? sides[at] : Taken(sides[at], keep, at)));
            }
        }
        var heldShare = ShareWhere(light, HeldAtNoises * noise, HeldFromPx);
        HoldToTheRayWithin(whole, seen, light, heldShare, SureNoises * noise);
        HoldToTheRayWithin(fine, seen, light, heldShare, SureNoises * noise);
        return (whole, fine, lift, known, sides);
    }

    /// <summary>What <see cref="Read"/> says of the light a ring is too bright by, at any distance.</summary>
    public static double LiftAt(double[] lift, double r)
    {
        var place = Math.Clamp(Math.Log(Math.Max(r, FromPx) / FromPx) / LogStep, 0, lift.Length - 1);
        var step = Math.Min((int)place, lift.Length - 2);
        return lift[step] + ((lift[step + 1] - lift[step]) * (place - step));
    }

    // How far out the round glow still holds so much light, as a share of a strong giant's distance.
    private static double ShareWhere(double[] glow, double least, double strongPx)
    {
        var last = Steps - 1;
        while (last > 0 && glow[last] < least)
        {
            last--;
        }
        return Math.Clamp(DistanceOf(last) / strongPx, NearestShare, 1);
    }

    // Between two neighbours that are left out a few pixels are seen, and what light of theirs is there would pass for a ray. It is
    // more than that direction held nearer the star, which a ray's never is.
    private static void HoldToTheRayWithin(float[] rays, bool[] seen, double[] glow, double share, double sure)
    {
        var most = new double[Directions];
        var beside = new double[Directions];
        var fall = Math.Exp(-LeastFall * LogStep);
        Array.Fill(most, double.NaN);
        for (var i = 0; i < Steps; i++)
        {
            if (DistanceOf(i) < share * HeldToFromPx)
            {
                continue;
            }
            var held = DistanceOf(i) >= share * HeldFromPx;
            for (var t = 0; t < Directions; t++)
            {
                var at = (i * Directions) + t;
                var light = rays[at] * glow[i];
                most[t] *= fall;
                if (held && light > most[t] + sure)
                {
                    light = most[t] + sure;
                    rays[at] = (float)(light / glow[i]);
                }
                if (seen[at])
                {
                    light = Math.Max(light, 0);
                    most[t] = double.IsNaN(most[t]) ? light : held ? Math.Min(most[t], light) : Math.Max(most[t], light);
                }
            }
            if (held && i % StepsATurn == 0)
            {
                for (var t = 0; t < Directions; t++)
                {
                    var (left, right) = (most[(t + Directions - 1) % Directions], most[(t + 1) % Directions]);
                    beside[t] = double.IsNaN(most[t]) ? double.NaN : Math.Max(most[t], Math.Max(double.IsNaN(left) ? 0 : left, double.IsNaN(right) ? 0 : right));
                }
                (most, beside) = (beside, most);
            }
        }
    }

    // Back onto the pixels, faded out towards the rays' end.
    private float[] Roll(float[] unrolled)
    {
        var result = new float[_step.Length];
        Parallel.For(0, _side, y =>
        {
            for (var i = y * _side; i < (y + 1) * _side; i++)
            {
                var end = 1 - GiantFilters.Step(EndFromPx, EndToPx, _distance[i]);
                if (end <= 0)
                {
                    continue;
                }
                var (near, left) = ((int)_step[i], (int)_direction[i]);
                var (fr, ft) = (_step[i] - near, _direction[i] - left);
                var far = Math.Min(near + 1, Steps - 1) * Directions;
                near *= Directions;
                left %= Directions;
                var right = (left + 1) % Directions;
                var value = (((unrolled[near + left] * (1 - ft)) + (unrolled[near + right] * ft)) * (1 - fr))
                    + (((unrolled[far + left] * (1 - ft)) + (unrolled[far + right] * ft)) * fr);
                result[i] = (float)(value * end);
            }
        });
        return result;
    }

    private static void Fill(Span<float> ring, ReadOnlySpan<bool> known, ReadOnlySpan<double> slow)
    {
        for (var t = 0; t < ring.Length; t++)
        {
            ring[t] = known[t] ? ring[t] : (float)slow[t];
        }
    }

    private static double WhatBothSay(double one, double other) => one * other <= 0 ? 0 : Math.Abs(one) < Math.Abs(other) ? one : other;

    // How many steps either side of a distance a ray's light is read over there.
    private static int ReachAt(double r, double share)
    {
        var shortest = ShortestPx * Math.Min(1, r / ShortestFromPx * (r / ShortestFromPx)) / r;
        return Math.Max(1, (int)Math.Round(Math.Max(share * GiantMath.Read(StretchAt, Stretch, Math.Log(r)), shortest) / LogStep));
    }

    // Where more than half of the stretch that a ray's light is read over can be seen.
    private static bool[] MostlySeen(bool[] seen)
    {
        var mostly = new bool[seen.Length];
        for (var i = 0; i < Steps; i++)
        {
            var reach = ReachAt(DistanceOf(i), Shares[0]);
            var (first, last) = (Math.Max(0, i - reach), Math.Min(Steps - 1, i + reach));
            for (var t = 0; t < Directions; t++)
            {
                var count = 0;
                for (var k = first; k <= last; k++)
                {
                    count += seen[(k * Directions) + t] ? 1 : 0;
                }
                mostly[(i * Directions) + t] = 2 * count > last - first + 1;
            }
        }
        return mostly;
    }

    /// <summary>The light along each ray, a middle value over a stretch of it, three times over what is left; and where there was
    /// anything to read.</summary>
    /// <param name="relative">The light over the round glow, by direction and distance.</param>
    /// <param name="seen">Where that was read.</param>
    public static (float[] Rays, bool[] Known) Along(float[] relative, bool[] seen)
    {
        var total = new float[relative.Length];
        var known = new bool[relative.Length];
        foreach (var share in Shares)
        {
            var left = new float[relative.Length];
            for (var i = 0; i < left.Length; i++)
            {
                left[i] = seen[i] ? relative[i] - total[i] : float.NaN;
            }
            var read = new double[Steps * Directions];
            Parallel.For(0, Steps, () => new float[Math.Max(Steps, Directions)], (i, _, values) =>
            {
                var r = DistanceOf(i);
                var reach = ReachAt(r, share);
                var beside = (int)Math.Clamp(Math.Round(double.RadiansToDegrees(.4 / r) * Directions / 360), 1, MostBeside);
                Span<float> along = stackalloc float[Directions];
                Span<float> few = stackalloc float[(2 * MostBeside) + 1];
                for (var t = 0; t < Directions; t++)
                {
                    var count = 0;
                    for (var k = Math.Max(0, i - reach); k <= Math.Min(Steps - 1, i + reach); k++)
                    {
                        if (left[(k * Directions) + t] is var v && float.IsFinite(v))
                        {
                            values[count++] = v;
                        }
                    }
                    along[t] = count >= NeedsAlong ? StatisticsHelper.MedianFast(values.AsSpan(0, count)) : float.NaN;
                }
                // The middle of a few directions side by side; a direction with nothing to read takes the ring's middle.
                var row = read.AsSpan(i * Directions, Directions);
                var many = 0;
                for (var t = 0; t < Directions; t++)
                {
                    var count = 0;
                    for (var j = -beside; j <= beside; j++)
                    {
                        if (along[(t + j + Directions) % Directions] is var v && float.IsFinite(v))
                        {
                            few[count++] = v;
                        }
                    }
                    row[t] = count > 0 ? StatisticsHelper.MedianFast(few[..count]) : double.NaN;
                    if (count > 0)
                    {
                        values[many++] = (float)row[t];
                        known[(i * Directions) + t] = true;
                    }
                }
                var middle = many > 0 ? StatisticsHelper.MedianFast(values.AsSpan(0, many)) : 0;
                for (var t = 0; t < Directions; t++)
                {
                    if (double.IsNaN(row[t]))
                    {
                        row[t] = middle;
                    }
                }
                GiantFilters.Smooth(row, .8, LineEdge.Wrap).CopyTo(row);
                return values;
            }, static _ => { });
            Parallel.For(0, Directions, t =>
            {
                Span<double> line = stackalloc double[Steps];
                for (var i = 0; i < Steps; i++)
                {
                    line[i] = read[(i * Directions) + t];
                }
                var smooth = GiantFilters.Smooth(line, 1, LineEdge.Nearest);
                for (var i = 0; i < Steps; i++)
                {
                    total[(i * Directions) + t] += (float)smooth[i];
                }
            });
        }
        return (total, known);
    }

    // A few turns cannot follow one narrow bright thing on the ring, a neighbour's glow or a nebula's knot: they swing under and over
    // the ring all the way round it, and wherever they swing under it, as much light again would pass for a ray. A slow change is
    // never under the least the ring has near by, nor over the most; with nothing of the ring to be seen near by it is the round glow.
    private static void HoldToTheRing(ReadOnlySpan<float> ring, ReadOnlySpan<bool> known, Span<double> slow)
    {
        const int sectors = Directions / SectorDirections;
        Span<float> least = stackalloc float[sectors];
        Span<float> most = stackalloc float[sectors];
        least.Fill(float.PositiveInfinity);
        most.Fill(float.NegativeInfinity);
        for (var t = 0; t < Directions; t++)
        {
            if (known[t])
            {
                ref var low = ref least[t / SectorDirections];
                ref var high = ref most[t / SectorDirections];
                (low, high) = (Math.Min(low, ring[t]), Math.Max(high, ring[t]));
            }
        }
        for (var s = 0; s < sectors; s++)
        {
            var (low, high) = (least[s], most[s]);
            for (var beside = -SectorsBeside; beside <= SectorsBeside; beside++)
            {
                var other = (s + beside + sectors) % sectors;
                (low, high) = (Math.Min(low, least[other]), Math.Max(high, most[other]));
            }
            if (low > high)
            {
                (low, high) = (1, 1);
            }
            foreach (ref var value in slow.Slice(s * SectorDirections, SectorDirections))
            {
                value = Math.Clamp(value, low, high);
            }
        }
    }

    // What of a ring changes at most SlowTurns times round it.
    private static void Slow(ReadOnlySpan<float> ring, Span<double> slow)
    {
        slow.Clear();
        for (var turns = 0; turns <= SlowTurns; turns++)
        {
            var cosines = Cosines.AsSpan(turns * Directions, Directions);
            var sines = Sines.AsSpan(turns * Directions, Directions);
            double cosine = 0, sine = 0;
            for (var t = 0; t < Directions; t++)
            {
                cosine += ring[t] * cosines[t];
                sine += ring[t] * sines[t];
            }
            var share = (turns == 0 ? 1.0 : 2.0) / Directions;
            for (var t = 0; t < Directions; t++)
            {
                slow[t] += share * ((cosine * cosines[t]) + (sine * sines[t]));
            }
        }
    }
}
