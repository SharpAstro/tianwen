using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The plane through the photosites of one block that a few of them, a star's, do not move: each value weighted by its share times Tukey's biweight of how far it stands off the plane, which
/// moves step by step from a level near the median until it comes to rest. A block that leaves that in doubt is fitted again with more care. One worker's, for it holds the buffers.
/// </summary>
/// <remarks>
/// <para><b>A frame has some 36,000 of these fits with about 290 values each</b>, so they are made eight values at a time and in single precision. Nothing is lost by that: each step fits what
/// the plane before it leaves of the values, so what one step rounds off the next one finds.</para>
/// <para><b>Two steps do for nineteen blocks in twenty.</b> The first starts from a few of the values (<see cref="StartFromEvery"/>), each goes further than its sums say (<see cref="Further"/>),
/// and one that hardly moves the plane is the last (<see cref="Enough"/>). On two real frames and a drawn one of 9 megapixels the skies lie 0.0004 to 0.0015 of the frame's noise from where a
/// hundred steps lead, and the noise of 290 values moves a sky by forty times that (2026-12-31).</para>
/// <para><b>A block that a bright, sharp-edged object covers by about half has two places where the fit rests</b>, one on the sky and one on the object or part way up it, and a start from few
/// values with long steps finds the second far more often than a plain fit does. There the spread about the plane is not what the noise from one photosite to the next says, which an edge or a
/// star hardly moves (<see cref="Noise"/>). Such a block (<see cref="Careful"/>) is fitted again from the median of all its values, in <see cref="CarefulSteps"/> plain steps, each about the
/// middle of what it leaves. Few blocks of clean sky, under a slope or not, are one (2026-12-31).</para>
/// <para><b>Each sum is eight partial sums</b>, a value going to the one of its number modulo eight, and those are added up in one order (<see cref="PlaneSamples.Sum"/>), so the fit is the same
/// on every processor (<c>RobustPlaneTests</c> holds it as a plain loop).</para>
/// <para><b>How far the values spread is asked about the plane itself</b>, one median a step, and about where that lies is known from the step before, or from the block before, so
/// <see cref="StatisticsHelper.MedianNear"/> looks there. What is remembered changes how soon a fit is done and never what it comes to.</para>
/// </remarks>
internal sealed class RobustPlane
{
    /// <summary>Every so many eights of a block's values say where the fit of it starts. That need not be exact where the steps lead to one place from anywhere near it, as they do over sky: a hundred
    /// values put it within an eighth of their spread. Where they do not, the block is in doubt (<see cref="Doubt"/>).</summary>
    internal const int StartFromEvery = 3;

    /// <summary>No fewer values than these are started from, so a block with few starts from all it has.</summary>
    internal const int FewestToStartFrom = 64;

    /// <summary>How far from the last block's start a block's is looked for, in robust sigmas.</summary>
    private const float FromBlockToBlock = 0.6f;

    /// <summary>How far from the spread before it each step's is looked for, in the same. The first one's is that of the few at the start, with the slope in it; from then on the plane moves less and
    /// less.</summary>
    private static ReadOnlySpan<float> FromStepToStep => [0.5f, 0.12f, 0.08f, 0.06f];

    /// <summary>One more than there are spreads to look for between them.</summary>
    internal const int MostSteps = 5;

    /// <summary>How much further than its sums say each step goes. What a value counts changes as the plane moves, so the sums alone go 83 hundredths of the way (for even noise; 1 less the sum of
    /// the biweight's slope over that of its weights).</summary>
    internal const float Further = 1.2f;

    /// <summary>A step that moves the plane by less than this part of the values' spread, at the edge of the block, is the last: what is left of the way is about a twentieth of it.</summary>
    internal const float Enough = 0.05f;

    /// <summary>A fit whose spread is more than this many times the noise from photosite to photosite, or less than one part in as many of it, is in doubt: it may rest on an object. The noise is
    /// read off some 85 pairs, which is known to an eighth.</summary>
    internal const float Doubt = 1.6f;

    /// <summary>The steps of the fit of a block in doubt.</summary>
    internal const int CarefulSteps = 5;

    /// <summary>How far from the median before it each careful step's is looked for, in robust sigmas.</summary>
    private static ReadOnlySpan<float> FromCarefulStepToStep => [0.3f, 0.12f, 0.08f, 0.06f, 0.06f];

    /// <summary>From the middle of a block to its edge, on the canvas.</summary>
    internal const float ToTheEdge = LocalSky.BlockPx / 2f;

    // What the last start of each kind (LocalSky: of each place in the pattern) had for its values' median and deviation.
    private readonly (float Median, float Mad)[] _last;

    private float[] _far = [], _near = [];

    /// <param name="kinds">How many kinds of blocks take turns, each with a level of its own.</param>
    public RobustPlane(int kinds)
    {
        _last = new (float, float)[kinds];
        Array.Fill(_last, (float.NaN, float.NaN));
    }

    /// <summary>How many steps the last fit took, the one whose answer was given.</summary>
    public int Steps { get; private set; }

    /// <summary>Whether the last block was in doubt and was fitted again.</summary>
    public bool Careful { get; private set; }

    /// <summary>
    /// The height of the plane through the <paramref name="samples"/> at the middle that they share, and how far they spread about it (a robust sigma), the slope not in it.
    /// </summary>
    /// <param name="samples">The photosites, about their own middle (<see cref="PlaneSamples.Centre"/>).</param>
    /// <param name="kind">Which kind of block it is.</param>
    public (float Height, float Spread) At(PlaneSamples samples, int kind)
    {
        var room = samples.Values.Length;
        if (_far.Length < room)
        {
            (_far, _near) = (new float[room], new float[room]);
        }
        var (level, mad, sigma) = Start(samples, kind, samples.Count >= StartFromEvery * FewestToStartFrom ? StartFromEvery : 1);
        if (!(sigma > 0))
        {
            // The few are all one value, which the others need not be.
            (level, mad, sigma) = Start(samples, kind, 1);
        }

        var plane = new Plane(level, 0f, 0f);
        Steps = 0;
        while (sigma > 0 && ToGo(samples, plane, 1f / ((float)StatisticsHelper.BiweightReach * (float)sigma)) is { } way)
        {
            plane = plane.Moved(way);
            Steps++;
            // Never the first, whose spread is a few values' and has the slope in it.
            if (Steps == MostSteps || (Steps > 1 && way.AtTheEdge < Enough * (float)sigma))
            {
                break;
            }
            HowFar(samples, plane);
            (mad, sigma) = StatisticsHelper.SigmaNear(_far.AsSpan(0, samples.Count), mad, FromStepToStep[Steps - 1], _near);
        }
        var noise = Noise(samples);
        Careful = !(noise > 0 && sigma <= Doubt * noise && sigma * Doubt >= noise);
        return Careful ? Carefully(samples, kind) : (plane.Height, (float)sigma);
    }

    // The fit of a block in doubt: from the median of all its values, in plain steps, none of them the last before its time.
    private (float Height, float Spread) Carefully(PlaneSamples samples, int kind)
    {
        var (median, mad, sigma) = Start(samples, kind, 1);
        var plane = new Plane(median, 0f, 0f);
        var near = 0f; // of what is left of the values, which the plane goes through the middle of
        for (Steps = 0; Steps < CarefulSteps && sigma > 0; Steps++)
        {
            if (ToGo(samples, plane, 1f / ((float)StatisticsHelper.BiweightReach * (float)sigma)) is not { } way)
            {
                break;
            }
            plane = plane.Plus(way);
            Left(samples, plane);
            (near, mad, sigma) = StatisticsHelper.RobustSigmaNear(_far.AsSpan(0, samples.Count), near, mad, FromCarefulStepToStep[Steps], _near);
        }
        // What is said of it is how far the values spread about the plane, as of every block.
        HowFar(samples, plane);
        return (plane.Height, (float)StatisticsHelper.SigmaNear(_far.AsSpan(0, samples.Count), mad, FromStepToStep[0], _near).Sigma);
    }

    // The noise of one value, from how far one of a block's stands off the next, in the eights that a start reads: an object's edge and a star are in few of those pairs, and a slope adds little.
    private float Noise(PlaneSamples samples)
    {
        var values = samples.Values.AsSpan(0, samples.Count);
        var every = samples.Count >= StartFromEvery * FewestToStartFrom ? StartFromEvery : 1;
        var pairs = 0;
        for (var first = 0; first + Vector256<float>.Count <= values.Length; first += every * Vector256<float>.Count)
        {
            for (var i = first + 1; i < first + Vector256<float>.Count; i++)
            {
                _near[pairs++] = MathF.Abs(values[i] - values[i - 1]);
            }
        }
        // The difference of two values of even noise spreads by the root of two times theirs.
        return pairs == 0 ? 0f : (float)(1.4826 / Math.Sqrt(2)) * StatisticsHelper.MedianFast(_near.AsSpan(0, pairs));
    }

    // The middle of every so many eights of the values and how far those spread about it.
    private (float Level, float Mad, double Sigma) Start(PlaneSamples samples, int kind, int every)
    {
        var n = samples.Count;
        if (every == 1)
        {
            samples.Values.AsSpan(0, n).CopyTo(_far);
        }
        else
        {
            var eights = MemoryMarshal.Cast<float, Vector256<float>>(samples.Values.AsSpan(0, n));
            n = 0;
            for (var i = 0; i < eights.Length; i += every)
            {
                eights[i].CopyTo(_far, n);
                n += Vector256<float>.Count;
            }
        }
        var (median, mad, sigma) = StatisticsHelper.RobustSigmaNear(_far.AsSpan(0, n), _last[kind].Median, _last[kind].Mad, FromBlockToBlock, _near);
        _last[kind] = (median, mad);
        return (median, mad, sigma);
    }

    // The plane's height at the middle that the photosites share, and how much it rises for a pixel across and down.
    private readonly record struct Plane(float Height, float SlopeX, float SlopeY)
    {
        /// <summary>How high it stands at the edge of a block, where it stands highest.</summary>
        public float AtTheEdge => MathF.Abs(Height) + (ToTheEdge * (MathF.Abs(SlopeX) + MathF.Abs(SlopeY)));

        /// <summary>This one with <paramref name="way"/> added to it.</summary>
        public Plane Plus(Plane way) => new(Height + way.Height, SlopeX + way.SlopeX, SlopeY + way.SlopeY);

        /// <summary>This one after a step of <paramref name="way"/>, and a little further.</summary>
        public Plane Moved(Plane way) => new(Height + (Further * way.Height), SlopeX + (Further * way.SlopeX), SlopeY + (Further * way.SlopeY));

        /// <summary>What it leaves of <paramref name="values"/>.</summary>
        public Vector256<float> TakenOff(Vector256<float> values, Vector256<float> x, Vector256<float> y)
            => values - Vector256.Create(Height) - (x * SlopeX) - (y * SlopeY);
    }

    // The plane through what this one leaves of the values: how far it has still to go, by their sums. Null where none of them counts.
    private static Plane? ToGo(PlaneSamples samples, Plane plane, float perReach)
    {
        var values = samples.Eights(samples.Values);
        var weights = samples.Eights(samples.Weights);
        var xs = samples.Eights(samples.X);
        var ys = samples.Eights(samples.Y);
        // The sums of what each value counts, times nothing else, x, y, what is left of it (v), and the products of two of those.
        Vector256<float> one = default, byX = default, byY = default, byV = default, byXx = default, byXy = default, byYy = default, byXv = default, byYv = default;
        for (var i = 0; i < values.Length; i++)
        {
            var (x, y) = (xs[i], ys[i]);
            var left = plane.TakenOff(values[i], x, y);
            // Tukey's biweight, and 0 where a value stands too far off.
            var u = left * perReach;
            var inside = Vector256.MaxNative(Vector256<float>.One - (u * u), Vector256<float>.Zero);
            var share = inside * inside * weights[i];
            var (shareX, shareY) = (share * x, share * y);
            one += share;
            byX += shareX;
            byY += shareY;
            byV += share * left;
            byXx += shareX * x;
            byXy += shareX * y;
            byYy += shareY * y;
            byXv += shareX * left;
            byYv += shareY * left;
        }
        var w = PlaneSamples.Sum(one);
        if (!(w > 0f))
        {
            return null;
        }
        // 3 by 3 and symmetric, solved about their own middle.
        var (sumX, sumY, sumV) = (PlaneSamples.Sum(byX), PlaneSamples.Sum(byY), PlaneSamples.Sum(byV));
        var (xx, xy, yy) = (PlaneSamples.Sum(byXx) - (sumX * sumX / w), PlaneSamples.Sum(byXy) - (sumX * sumY / w), PlaneSamples.Sum(byYy) - (sumY * sumY / w));
        var (xv, yv) = (PlaneSamples.Sum(byXv) - (sumX * sumV / w), PlaneSamples.Sum(byYv) - (sumY * sumV / w));
        var determinant = (xx * yy) - (xy * xy);
        // Photosites on one line say nothing across it, whether it goes along the rows, where they lie a rounding apart, or slanting, where the two products are each a rounding off.
        var (slopeX, slopeY) = determinant > MathF.Max(1e-6f * w * w, 1e-4f * xx * yy) ? (((xv * yy) - (yv * xy)) / determinant, ((yv * xx) - (xv * xy)) / determinant) : (0f, 0f);
        return new Plane((sumV - (slopeX * sumX) - (slopeY * sumY)) / w, slopeX, slopeY);
    }

    // What the plane leaves of each value.
    private void Left(PlaneSamples samples, Plane plane)
    {
        var values = samples.Eights(samples.Values);
        var xs = samples.Eights(samples.X);
        var ys = samples.Eights(samples.Y);
        var left = MemoryMarshal.Cast<float, Vector256<float>>(_far.AsSpan());
        for (var i = 0; i < values.Length; i++)
        {
            left[i] = plane.TakenOff(values[i], xs[i], ys[i]);
        }
    }

    // How far each value stands off the plane, to either side.
    private void HowFar(PlaneSamples samples, Plane plane)
    {
        var values = samples.Eights(samples.Values);
        var xs = samples.Eights(samples.X);
        var ys = samples.Eights(samples.Y);
        var far = MemoryMarshal.Cast<float, Vector256<float>>(_far.AsSpan());
        for (var i = 0; i < values.Length; i++)
        {
            far[i] = Vector256.Abs(plane.TakenOff(values[i], xs[i], ys[i]));
        }
    }
}
