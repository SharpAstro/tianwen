using System;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// How each frame's sky bends over the one that the frames of a stack have together, and so what that one is where some of the frames end (<see cref="BlockSurface.LevelOf"/>).
/// </summary>
/// <remarks>
/// <para>Past the place where some frames end the sky is a mean of fewer, and what those have of their own shows as a step. After the meridian flip the camera sees the sky the other way round, so what the flat leaves of the
/// lens's shading lies the other way round on it, and the mount seldom points where it did: on a night of a mosaic of Vela the photos lay 420 px further on then, and where the first ones ended the sky stepped by 1 to 3 %
/// (2026-12-31).</para>
/// <para><b>A bend is seen where all of the frames look</b>, for there each stands beside the same others: a height, a tilt and a curve, least squares over those blocks. Frames that read on have theirs taken off outside.
/// The blocks that all of them read keep their value: in the mean of all the bends come to nothing.</para>
/// <para><b>A block counts by what is left there once the bends are off.</b> By how far the frames lie apart with their bends still on, the blocks where these are large counted less, and among them those whose noise makes
/// them look small counted most: a tenth of the step stayed. All alike, a few giant stars whose light follows the seeing bend everything.</para>
/// <para><b>A frame without a part in the level has a bend too, if one explains it.</b> Under a bright sky the shading stands far above the noise of a block, and of 12 photos before the meridian and 4 after it the 4 have no part.
/// Past the 12 there is no other to ask. A cloud's light is no bend: what such a frame says stays as it is, and counts nothing beside any other.</para>
/// </remarks>
internal static class SkyBends
{
    /// <summary>1, x, y, x x, x y, y y.</summary>
    private const int Terms = 6;

    /// <summary>How often the blocks' weights are taken from the bends and the bends from them. The third time moves nothing any more.</summary>
    private const int Rounds = 3;

    /// <summary>How far out a bend is followed, in halves of the width and height of what all frames read; from there on it is held, for a strip tells little of how a frame bends far off it.</summary>
    private const double Followed = 1.5;

    /// <summary>What all frames read has to be so much of a frame, and so many blocks each way, or a bend is not told from it.</summary>
    private const double LeastOfAFrame = 0.25;
    private const int LeastAcross = 8;

    /// <summary>What a frame without a part counts once its bend explains it: nothing beside one that has a part, and all beside a cloud.</summary>
    private const double Explained = 1e-3;

    /// <summary>
    /// Gives <paramref name="sky"/>, the mean of the frames less their heights, in every block that some of those with a part did not read the value that it would have with all of them. A block that no frame read stays as it is.
    /// </summary>
    /// <param name="sky">The sky that the frames have together, block by block.</param>
    /// <param name="frames">Each frame's own, NaN where it read none.</param>
    /// <param name="height">How much higher each frame's lies.</param>
    /// <param name="weight">What each counts in the mean, <see cref="BlockSurface.Least"/> for one without a part.</param>
    /// <param name="usual">How far the frames usually lie off the sky in a block.</param>
    /// <param name="grid">The blocks.</param>
    public static void GoOnWhereFramesEnd(float[] sky, float[][] frames, float[] height, double[] weight, float[] usual, BlockGrid grid)
    {
        int[] parts = [.. Enumerable.Range(0, frames.Length).Where(f => weight[f] > BlockSurface.Least)];
        var isShared = new bool[sky.Length];
        Parallel.For(0, sky.Length, i => isShared[i] = Array.TrueForAll(parts, f => !float.IsNaN(frames[f][i])));
        int[] shared = [.. Enumerable.Range(0, sky.Length).Where(i => isShared[i])];
        if (parts.Length == 0 || shared.Length == sky.Length || shared.Length < LeastOfAFrame * parts.Average(f => frames[f].Count(static v => !float.IsNaN(v))))
        {
            return;
        }
        var (left, right) = (shared.Min(i => i % grid.Columns), shared.Max(i => i % grid.Columns));
        var (top, bottom) = (shared[0] / grid.Columns, shared[^1] / grid.Columns);
        if (right - left < LeastAcross || bottom - top < LeastAcross)
        {
            return;
        }

        var (middleX, middleY, halfX, halfY) = (0.5 * (left + right), 0.5 * (top + bottom), 0.5 * (right - left), 0.5 * (bottom - top));
        var (bends, counts) = BendsOver(shared, TermsAt, sky, frames, parts, height, weight, usual);
        Parallel.For(0, sky.Length, i =>
        {
            if (isShared[i])
            {
                return;
            }
            var terms = TermsAt(i);
            var (sum, total) = (0.0, 0.0);
            for (var f = 0; f < frames.Length; f++)
            {
                if (frames[f][i] is var own && !float.IsNaN(own))
                {
                    sum += counts[f] * (own - height[f] - (bends[f] is { } bend ? At(bend, terms) : 0.0));
                    total += counts[f];
                }
            }
            if (total > 0.0)
            {
                sky[i] = (float)(sum / total);
            }
        });

        double[] TermsAt(int block)
        {
            var x = Math.Clamp(((block % grid.Columns) - middleX) / halfX, -Followed, Followed);
            var y = Math.Clamp(((block / grid.Columns) - middleY) / halfY, -Followed, Followed);
            return [1.0, x, y, x * x, x * y, y * y];
        }
    }

    // Each frame's bend over the shared blocks, null for one that none explains, and what the frame counts outside them.
    private static (double[]?[] Bends, double[] Counts) BendsOver(int[] shared, Func<int, double[]> termsAt, float[] sky, float[][] frames, int[] parts, float[] height, double[] weight, float[] usual)
    {
        var terms = Array.ConvertAll(shared, i => termsAt(i));
        var unit = Array.ConvertAll(shared, i => usual[i]);
        var part = new double[shared.Length];
        var bends = new double[frames.Length][];
        for (var round = 0; round < Rounds; round++)
        {
            // The usual distance of few frames may come out as next to nothing.
            var least = Math.Max(0.25f * StatisticsHelper.MedianFast([.. unit]), float.Epsilon);
            for (var s = 0; s < part.Length; s++)
            {
                part[s] = 1.0 / ((double)Math.Max(unit[s], least) * Math.Max(unit[s], least));
            }
            Parallel.ForEach(parts, f => bends[f] = BendOf(f) ?? new double[Terms]);
            Parallel.For(0, shared.Length, () => new float[parts.Length], (s, _, left) =>
            {
                for (var p = 0; p < parts.Length; p++)
                {
                    left[p] = (float)Math.Abs(Off(parts[p], s) - At(bends[parts[p]], terms[s]));
                }
                unit[s] = StatisticsHelper.MedianFast(left);
                return left;
            }, static _ => { });
        }

        var distance = new float[frames.Length];
        Parallel.For(0, frames.Length, f => distance[f] = (bends[f] ??= weight[f] > 0.0 ? BendOf(f) : null) is { } bend ? LeftOf(f, bend) : float.NaN);
        var ordinary = StatisticsHelper.PercentileFast([.. parts.Select(f => distance[f])], BlockSurface.BetterPart);
        var counts = new double[frames.Length];
        for (var f = 0; f < frames.Length; f++)
        {
            counts[f] = weight[f];
            if (weight[f] <= BlockSurface.Least)
            {
                var explained = BlockSurface.WeightOf(distance[f], ordinary);
                (bends[f], counts[f]) = explained > BlockSurface.Least ? (bends[f], explained * Explained) : (null, weight[f]);
            }
        }
        return (bends, counts);

        double Off(int f, int s) => (double)frames[f][shared[s]] - height[f] - sky[shared[s]];

        // Null where the frame read too few of the blocks to tell.
        double[]? BendOf(int f)
        {
            var (normal, says, n) = (new double[Terms, Terms], new double[Terms], 0);
            for (var s = 0; s < shared.Length; s++)
            {
                var off = Off(f, s);
                if (double.IsNaN(off))
                {
                    continue;
                }
                n++;
                var at = terms[s];
                for (var a = 0; a < Terms; a++)
                {
                    var counted = part[s] * at[a];
                    says[a] += counted * off;
                    for (var b = 0; b <= a; b++)
                    {
                        normal[a, b] += counted * at[b];
                    }
                }
            }
            for (var a = 0; a < Terms; a++)
            {
                for (var b = 0; b < a; b++)
                {
                    normal[b, a] = normal[a, b];
                }
            }
            return 2 * n < shared.Length ? null : PolynomialLeastSquares.SolveNormalEquations(normal, says);
        }

        float LeftOf(int f, double[] bend)
        {
            var (sum, n) = (0.0, 0);
            for (var s = 0; s < shared.Length; s++)
            {
                if (Off(f, s) - At(bend, terms[s]) is var left && !double.IsNaN(left))
                {
                    sum += part[s] * left * left;
                    n++;
                }
            }
            return (float)Math.Sqrt(sum / n);
        }
    }

    private static double At(double[] bend, double[] terms)
    {
        var at = 0.0;
        for (var a = 0; a < Terms; a++)
        {
            at += bend[a] * terms[a];
        }
        return at;
    }
}
