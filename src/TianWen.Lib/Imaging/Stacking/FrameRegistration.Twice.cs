using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;

namespace TianWen.Lib.Imaging.Stacking;

public static partial class FrameRegistration
{
    // So many of the brightest stars are asked for a second image of theirs, no farther off than this and as far off as the others' within that.
    private const int AskedForATwin = 100;
    private const float TwinWithinPx = 40f;
    private const float TwinsAgreeWithinPx = 1.5f;

    // By chance one or two of the hundred have a neighbour at the place where the others have theirs, however many stars there are.
    private const float LeastShareTwice = 1f / 3f;
    private const int LeastStarsTwice = 8;

    /// <summary>
    /// How far from each other a frame shows the two images of every star, where the telescope moved while it was exposed; null for a frame that shows its stars once.
    /// </summary>
    /// <remarks>
    /// The nearest star to each is then its own second image, so where the two are about as bright no shape is one of the reference's and the frame finds no place, however many of its stars are asked. That
    /// is right, for it would put every star into the stack twice. But it must say why, and it must not be the reference (<see cref="TryPickReference"/>). Of 22 lights of M33 eight are so: six show the two
    /// alike, 4 px apart, and find no place, two a second image a tenth as bright, and lie well on the others.
    /// </remarks>
    internal static Vector2? TwiceBy(IReadOnlyCollection<ImagedStar> stars)
    {
        var all = stars.ToArray();
        var asked = all.OrderByDescending(static star => star.Flux).Take(AskedForATwin).ToArray();
        var apart = new List<(int Star, Vector2 By)>();
        for (var i = 0; i < asked.Length; i++)
        {
            foreach (var other in all)
            {
                var by = new Vector2(other.XCentroid - asked[i].XCentroid, other.YCentroid - asked[i].YCentroid);
                if (by != Vector2.Zero && by.LengthSquared() <= TwinWithinPx * TwinWithinPx)
                {
                    apart.Add((i, by));
                }
            }
        }

        // The image a star is asked by is the first or the second of the two, so what lies as far the other way agrees too.
        var (most, best) = (0, Vector2.Zero);
        var has = new bool[asked.Length];
        foreach (var (_, by) in apart)
        {
            Array.Clear(has);
            var (agree, sum, pairs) = (0, Vector2.Zero, 0);
            foreach (var (star, its) in apart)
            {
                var same = Vector2.DistanceSquared(its, by) <= TwinsAgreeWithinPx * TwinsAgreeWithinPx;
                if (!same && Vector2.DistanceSquared(-its, by) > TwinsAgreeWithinPx * TwinsAgreeWithinPx)
                {
                    continue;
                }
                sum += same ? its : -its;
                pairs++;
                if (!has[star])
                {
                    has[star] = true;
                    agree++;
                }
            }
            if (agree > most)
            {
                (most, best) = (agree, sum / pairs);
            }
        }
        return most >= LeastStarsTwice && most >= LeastShareTwice * asked.Length ? best : null;
    }

    /// <summary>
    /// The frame that the others are laid on: the one of the best <see cref="ReferenceScore"/>, of two alike the first. One that shows its stars twice (<see cref="TwiceBy"/>) has twice as many to
    /// speak for it, and no other frame would find its place on it, so it is taken only where there is none but such.
    /// </summary>
    /// <param name="frames">The frames to choose from.</param>
    /// <param name="score">The score of one; one that has none (NaN) is never taken.</param>
    /// <param name="stars">The stars of one.</param>
    /// <param name="reference">The frame chosen.</param>
    /// <returns>Whether there was one to choose.</returns>
    internal static bool TryPickReference<T>(IEnumerable<T> frames, Func<T, float> score, Func<T, IReadOnlyCollection<ImagedStar>> stars, [MaybeNullWhen(false)] out T reference)
    {
        var best = frames.Where(frame => !float.IsNaN(score(frame))).OrderByDescending(score).ToList();
        if (best.Count == 0)
        {
            reference = default;
            return false;
        }
        var once = best.FindIndex(frame => TwiceBy(stars(frame)) is null);
        reference = best[Math.Max(once, 0)];
        return true;
    }
}
