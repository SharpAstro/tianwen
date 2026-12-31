using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// How each frame's sky lies over the one that the frames of a stack have together, and so what that one is where some of the frames end (<see cref="BlockSurface.LevelOf"/>).
/// </summary>
/// <remarks>
/// <para>Past the place where some frames end the sky is a mean of fewer, and what those have of their own shows as a step. After the meridian flip the camera sees the sky the other way round, so what the flat leaves of the
/// lens's shading lies the other way round on it, and the mount seldom points where it did: on a night of a mosaic of Vela the photos lay 420 px further on then, and where the first ones ended the sky stepped by 1 to 2 %
/// (2026-12-31).</para>
/// <para><b>Two things are taken off a frame that reads on.</b> Its slope over the common sky, seen in the blocks that all of the frames read, for there each stands beside the same others. And what it still lies off that sky
/// beside the place where the others end: from there it goes on as its own sky runs, without a step. The blocks that all of them read keep their value.</para>
/// <para>Chosen on five nights of other fields, 12 photos from either side of the meridian each: a strip that both lots read was hidden from one of them, and what the level says there held against the one made of all. The frames'
/// heights alone were 1.7 % of the sky off in the first 128 px and 1.9 % further out, their slopes 0.14 and 0.19, slopes and curves 0.14 and 0.21, and these two steps are 0.08 and 0.15; of lots mixed at random they are 0.06.</para>
/// <para><b>A block counts by what is left there once the slopes are off.</b> By how far the frames lie apart with their slopes still on, the blocks where these are large counted less, and among them those whose noise makes
/// them look small counted most: of two photos before the meridian and two after it the sky past the edge lay half as far off again. All alike, a few giant stars whose light follows the seeing tilt everything.</para>
/// <para><b>A frame without a part in the level goes on too.</b> Under a bright sky the shading stands far above the noise of a block, and of 12 photos before the meridian and 4 after it the 4 have no part; past the 12 there is
/// no other to ask. Its slope is taken off if that takes most of what it lies off by, for a cloud's light is no slope, and followed outwards it would be anything. And it counts by how little it lies off then, so that beside
/// the 4 a cloud says nothing. One that read none of the blocks that all of them read counts next to nothing beside any other, for nothing tells how far off it lies.</para>
/// </remarks>
internal static class SharedSky
{
    /// <summary>1, x, y.</summary>
    private const int Terms = 3;

    /// <summary>How often the blocks' weights are taken from the slopes and the slopes from them. The third time moves nothing any more.</summary>
    private const int Rounds = 3;

    /// <summary>How far out a slope is followed, in halves of the width and height of what all frames read; from there on it is held, for a strip tells little of how a frame lies far off it.</summary>
    private const double Followed = 1.5;

    /// <summary>What all frames read has to be so much of a frame, or nothing is told from it.</summary>
    private const double LeastOfAFrame = 0.25;

    /// <summary>How wide the surroundings of a place at the edge are that say how far a frame lies off there: the sigma of a Gaussian, in blocks.</summary>
    private const double Beside = 4.0;

    /// <summary>What a frame without a part counts at the most: next to nothing beside one that has a part.</summary>
    private const double WithoutAPart = 1e-3;

    /// <summary>The least that one of those counts that is known to lie far off, however far: of them one that lies 100 times as far off as usual counts 1e-7.</summary>
    private const double LeastMeasured = 1e-12;

    /// <summary>What one of those counts that read none of what all of them read: next to nothing beside any measured one, and more than nothing, for its own blocks keep a sky.</summary>
    private const double Unmeasured = 1e-6 * LeastMeasured;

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
        var (middleX, middleY, halfX, halfY) = (0.5 * (left + right), 0.5 * (top + bottom), 0.5 * Math.Max(1, right - left), 0.5 * Math.Max(1, bottom - top));
        var over = new Over(shared, [.. shared.Select(TermsAt)], sky, frames, height);
        var (slopes, part) = SlopesOf(over, parts, usual);
        var ordinary = StatisticsHelper.MedianFast([.. parts.AsParallel().Select(f => (float)over.LeftOf(f, slopes[f], part))]);
        double[] counts = [.. weight];
        Parallel.For(0, frames.Length, f =>
        {
            if (slopes[f] is not null || weight[f] <= 0.0)
            {
                return;
            }
            var (rest, slope) = (over.LeftOf(f, null, part), over.SlopeOf(f, part));
            if (slope is not null && over.LeftOf(f, slope, part) is var less && less < 0.5 * rest)
            {
                (slopes[f], rest) = (slope, less);
            }
            // NaN where it read none of the shared blocks: how little it lies off is not known then, and nothing takes its height off the others'.
            counts[f] = double.IsNaN(rest) ? Unmeasured : Math.Max(LeastMeasured, WithoutAPart * (rest > ordinary ? ordinary / rest * (ordinary / rest) : 1.0));
        });

        // For every block that not all of them read the nearest that they did, and for each of those what lies about it.
        int[] others = [.. Enumerable.Range(0, sky.Length).Where(i => !isShared[i])];
        var nearest = NearestOf(others, isShared, grid);
        int[] edge = [.. nearest.Distinct().Order()];
        var about = AboutEach(edge, shared, grid);
        var off = new double[frames.Length][];
        Parallel.For(0, frames.Length, f => off[f] = Array.ConvertAll(about, near => over.OffBeside(f, slopes[f], near)));
        Parallel.For(0, others.Length, o =>
        {
            var i = others[o];
            var (terms, at) = (TermsAt(i), Array.BinarySearch(edge, nearest[o]));
            var (sum, total) = (0.0, 0.0);
            for (var f = 0; f < frames.Length; f++)
            {
                if (frames[f][i] is var own && !float.IsNaN(own))
                {
                    sum += counts[f] * (own - height[f] - (slopes[f] is { } slope ? At(slope, terms) : 0.0) - off[f][at]);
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
            return [1.0, x, y];
        }
    }

    // The slopes of those with a part, and what each of the shared blocks counts.
    private static (double[]?[] Slopes, double[] Part) SlopesOf(Over over, int[] parts, float[] usual)
    {
        var unit = Array.ConvertAll(over.Shared, i => usual[i]);
        var part = new double[unit.Length];
        var slopes = new double[over.Frames.Length][];
        for (var round = 0; ; round++)
        {
            // The usual distance of few frames may come out as next to nothing.
            var least = Math.Max(0.25f * StatisticsHelper.MedianFast([.. unit]), float.Epsilon);
            for (var s = 0; s < part.Length; s++)
            {
                part[s] = 1.0 / ((double)Math.Max(unit[s], least) * Math.Max(unit[s], least));
            }
            Parallel.ForEach(parts, f => slopes[f] = over.SlopeOf(f, part) ?? new double[Terms]);
            if (round == Rounds - 1)
            {
                return (slopes, part);
            }
            Parallel.For(0, part.Length, () => new float[parts.Length], (s, _, left) =>
            {
                for (var p = 0; p < parts.Length; p++)
                {
                    left[p] = (float)Math.Abs(over.Off(parts[p], s) - At(slopes[parts[p]], over.Terms[s]));
                }
                unit[s] = StatisticsHelper.MedianFast(left);
                return left;
            }, static _ => { });
        }
    }

    // The nearest shared block to each of the others: one at the rim of what is shared.
    private static int[] NearestOf(int[] others, bool[] isShared, BlockGrid grid)
    {
        int[] rim = [.. Enumerable.Range(0, isShared.Length).Where(i => isShared[i] && HasOtherBeside(i))];
        var nearest = new int[others.Length];
        Parallel.For(0, others.Length, o => nearest[o] = rim.MinBy(i => Apart(i, others[o], grid)));
        return nearest;

        bool HasOtherBeside(int i)
        {
            var (x, y) = (i % grid.Columns, i / grid.Columns);
            return (x > 0 && !isShared[i - 1]) || (x < grid.Columns - 1 && !isShared[i + 1]) || (y > 0 && !isShared[i - grid.Columns]) || (y < grid.Rows - 1 && !isShared[i + grid.Columns]);
        }
    }

    // The square of how many blocks two of them lie apart.
    private static int Apart(int a, int b, BlockGrid grid)
    {
        var (x, y) = ((a % grid.Columns) - (b % grid.Columns), (a / grid.Columns) - (b / grid.Columns));
        return (x * x) + (y * y);
    }

    // The shared blocks about each block of the edge (their places in the list of the shared), and what each counts there.
    private static (int[] Blocks, double[] Counts)[] AboutEach(int[] edge, int[] shared, BlockGrid grid)
    {
        const double Reach = 3.0 * Beside;
        var about = new (int[], double[])[edge.Length];
        Parallel.For(0, edge.Length, e =>
        {
            int[] near = [.. Enumerable.Range(0, shared.Length).Where(s => Apart(shared[s], edge[e], grid) <= Reach * Reach)];
            about[e] = (near, [.. near.Select(s => Math.Exp(Apart(shared[s], edge[e], grid) / (-2.0 * Beside * Beside)))]);
        });
        return about;
    }

    private static double At(double[] slope, double[] terms) => slope[0] + (slope[1] * terms[1]) + (slope[2] * terms[2]);

    /// <summary>The frames over the sky that they have together, in the blocks that all of those with a part read.</summary>
    private sealed record Over(int[] Shared, double[][] Terms, float[] Sky, float[][] Frames, float[] Height)
    {
        /// <summary>How far a frame lies over it in one of these; NaN where it did not read it.</summary>
        public double Off(int frame, int shared) => (double)Frames[frame][Shared[shared]] - Height[frame] - Sky[Shared[shared]];

        /// <summary>Its slope, each block counting as <paramref name="part"/> says; null where it read too few of them to tell.</summary>
        public double[]? SlopeOf(int frame, double[] part)
        {
            var (normal, says, n) = (new double[SharedSky.Terms, SharedSky.Terms], new double[SharedSky.Terms], 0);
            for (var s = 0; s < Shared.Length; s++)
            {
                var off = Off(frame, s);
                if (double.IsNaN(off))
                {
                    continue;
                }
                n++;
                for (var a = 0; a < SharedSky.Terms; a++)
                {
                    var counted = part[s] * Terms[s][a];
                    says[a] += counted * off;
                    for (var b = 0; b < SharedSky.Terms; b++)
                    {
                        normal[a, b] += counted * Terms[s][b];
                    }
                }
            }
            return 2 * n < Shared.Length ? null : PolynomialLeastSquares.SolveNormalEquations(normal, says);
        }

        /// <summary>How far it lies off, root mean square, once its slope is taken off if one is given. NaN where it read none of them.</summary>
        public double LeftOf(int frame, double[]? slope, double[] part)
        {
            var (sum, total) = (0.0, 0.0);
            for (var s = 0; s < Shared.Length; s++)
            {
                if (Off(frame, s) - (slope is null ? 0.0 : At(slope, Terms[s])) is var left && !double.IsNaN(left))
                {
                    (sum, total) = (sum + (part[s] * left * left), total + part[s]);
                }
            }
            return Math.Sqrt(sum / total);
        }

        /// <summary>How far it still lies off beside a place, on average; 0 where it read nothing there.</summary>
        public double OffBeside(int frame, double[]? slope, (int[] Blocks, double[] Counts) near)
        {
            var (sum, total) = (0.0, 0.0);
            for (var n = 0; n < near.Blocks.Length; n++)
            {
                var s = near.Blocks[n];
                if (Off(frame, s) - (slope is null ? 0.0 : At(slope, Terms[s])) is var left && !double.IsNaN(left))
                {
                    (sum, total) = (sum + (near.Counts[n] * left), total + near.Counts[n]);
                }
            }
            return total > 0.0 ? sum / total : 0.0;
        }
    }
}
