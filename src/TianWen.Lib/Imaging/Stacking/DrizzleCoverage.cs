using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>Whether the frames of a colour camera feed all cells of a drizzle, judged by where they lie before any is added up.</summary>
internal static class DrizzleCoverage
{
    /// <summary>What a cell needs besides the light of the photosite that gives it most, in photosites, not to be thin.</summary>
    internal const float LeastBeside = 0.1f;

    /// <summary>How many places are looked at along each side.</summary>
    private const int Places = 15;

    /// <summary>A place counts where at least this share of the frames reaches it that reach the best one: at the picture's edge a stack is thin whichever way it is made.</summary>
    private const float ReachedByMost = 0.9f;

    /// <summary>
    /// The share of a drizzle's cells that hang on one photosite: without the one that gives a cell of red (or of blue) most it would get less than <see cref="LeastBeside"/> of a photosite's
    /// light from all the others. 1 where no frame says anything.
    /// </summary>
    /// <remarks>
    /// <para><b>Why the best photosite is taken away.</b> A colour of a cell comes from one photosite in four, so frames that lie on each other feed a cell from the same one again and again. Where that is a
    /// known defect it is left out, and the cell is a hole; where it is an unknown one, nothing says so. The 21 frames of the Lobster of 2022-05-29 lie within a pixel, and their drizzle had
    /// 6,085 pixels without data inside the picture.</para>
    /// <para><b>Why so little is enough.</b> A cell fed unevenly is not wrong, only noisier. Drawn frames of 5 to 12 photos, whose worst cells got 0.1 to 0.25 of a photosite's light, gave a star's red to 1.6 %
    /// or better, and grain that differed between the four cells of the pattern by a factor of 1.2 at most.</para>
    /// <para>Two by two cells at each place, for the pattern comes again after two. Blue's photosites lie as red's do, one down and one across, so what holds for red's cells holds for blue's beside them; green has
    /// twice as many.</para>
    /// </remarks>
    /// <param name="transforms">Where each frame's photosites land.</param>
    /// <param name="width">A frame's width.</param>
    /// <param name="height">Its height.</param>
    /// <param name="pixfrac">A drop's side, in photosites.</param>
    public static float ThinShare(IReadOnlyList<Matrix3x2> transforms, int width, int height, float pixfrac)
    {
        var frames = new List<(Matrix3x2 OnCanvas, Matrix3x2 Back)>(transforms.Count);
        var (least, most) = (new Vector2(float.PositiveInfinity), new Vector2(float.NegativeInfinity));
        foreach (var onCanvas in transforms)
        {
            if (!Matrix3x2.Invert(onCanvas, out var back))
            {
                continue;
            }
            frames.Add((onCanvas, back));
            foreach (var corner in (ReadOnlySpan<Vector2>)[Vector2.Zero, new(width - 1, 0), new(0, height - 1), new(width - 1, height - 1)])
            {
                var at = Vector2.Transform(corner, onCanvas);
                (least, most) = (Vector2.Min(least, at), Vector2.Max(most, at));
            }
        }

        var places = new (Vector2 Cell, int Reached)[Places * Places];
        var best = 0;
        for (var i = 0; i < places.Length; i++)
        {
            var cell = least + ((most - least) * new Vector2((i % Places) + 0.5f, (i / Places) + 0.5f) / Places);
            cell = new Vector2(MathF.Round(cell.X), MathF.Round(cell.Y));
            var reached = 0;
            foreach (var (_, back) in frames)
            {
                var at = Vector2.Transform(cell, back);
                reached += at.X >= 0f && at.Y >= 0f && at.X <= width - 1 && at.Y <= height - 1 ? 1 : 0;
            }
            places[i] = (cell, reached);
            best = Math.Max(best, reached);
        }
        if (best == 0)
        {
            return 1f;
        }

        var (thin, judged) = (0, 0);
        var given = new Dictionary<(int, int), float>();
        foreach (var (cell, reached) in places)
        {
            if (reached < ReachedByMost * best)
            {
                continue;
            }
            for (var i = 0; i < 4; i++)
            {
                judged++;
                thin += IsThin(cell + new Vector2(i % 2, i / 2), frames, width, height, pixfrac * 0.5f, given) ? 1 : 0;
            }
        }
        return (float)thin / judged;
    }

    /// <summary>Whether <paramref name="cell"/> hangs on one photosite. <paramref name="given"/> is only memory to work in.</summary>
    private static bool IsThin(Vector2 cell, List<(Matrix3x2 OnCanvas, Matrix3x2 Back)> frames, int width, int height, float halfDrop, Dictionary<(int, int), float> given)
    {
        given.Clear();
        var (all, mostOfOne) = (0f, 0f);
        foreach (var (onCanvas, back) in frames)
        {
            // Red stands in every second column and row, so one of the four of them about a place is the nearest.
            var at = Vector2.Transform(cell, back);
            var (column, row) = ((int)MathF.Floor(at.X * 0.5f), (int)MathF.Floor(at.Y * 0.5f));
            for (var k = 0; k < 4; k++)
            {
                var photosite = (Column: 2 * (column + (k % 2)), Row: 2 * (row + (k / 2)));
                if ((uint)photosite.Column >= (uint)width || (uint)photosite.Row >= (uint)height)
                {
                    continue;
                }
                var lands = Vector2.Transform(new Vector2(photosite.Column, photosite.Row), onCanvas);
                var (across, down) = (Covered(lands.X, cell.X), Covered(lands.Y, cell.Y));
                if (across <= 0f || down <= 0f)
                {
                    continue;
                }
                ref var its = ref CollectionsMarshal.GetValueRefOrAddDefault(given, photosite, out _);
                its += across * down;
                all += across * down;
                mostOfOne = MathF.Max(mostOfOne, its);
            }
            // What the others give only grows from frame to frame.
            if (all - mostOfOne >= LeastBeside)
            {
                return false;
            }
        }
        return true;

        float Covered(float drop, float middle) => MathF.Min(drop + halfDrop, middle + 0.5f) - MathF.Max(drop - halfDrop, middle - 0.5f);
    }
}
