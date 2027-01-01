using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>How the frames of a colour camera feed the cells of a drizzle (<see cref="DrizzleCoverage.Of"/>).</summary>
/// <param name="ThinShare">The share of its cells that hang on one photosite: without the one that gives a cell of red (or of blue) most, it would get next to nothing from all the others.</param>
/// <param name="OffMiddle">How far beside the middle of its cell the light of red (or of blue) comes from, px: of the place where a cell's light comes from on average, the root mean square over the
/// cells. 1 for a cell that gets none.</param>
public readonly record struct DrizzleFeed(float ThinShare, float OffMiddle)
{
    /// <summary>The worse answer of the two to each question.</summary>
    internal static DrizzleFeed WorseOf(DrizzleFeed one, DrizzleFeed other) => new(MathF.Max(one.ThinShare, other.ThinShare), MathF.Max(one.OffMiddle, other.OffMiddle));
}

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
    /// Two questions about a drizzle of frames that lie so. Which share of its cells hang on one photosite: without the one that gives a cell of red (or of blue) most it would get less than
    /// <see cref="LeastBeside"/> of a photosite's light from all the others. And how far beside its middle a cell's light comes from. 1 and 1 where no frame says anything.
    /// </summary>
    /// <remarks>
    /// <para><b>Why the best photosite is taken away.</b> A colour of a cell comes from one photosite in four, so frames that lie on each other feed a cell from the same one again and again. Where that is a
    /// known defect it is left out, and the cell is a hole; where it is an unknown one, nothing says so. The 21 frames of the Lobster of 2022-05-29 lie within a pixel, and their drizzle had
    /// 6,085 pixels without data inside the picture.</para>
    /// <para><b>Why so little is enough.</b> A cell with little light is not wrong, only noisier. Drawn frames of 5 to 12 photos, whose worst cells got 0.1 to 0.25 of a photosite's light, gave a star's red to
    /// 1.6 % or better, and grain that differed between the four cells of the pattern by a factor of 1.2 at most.</para>
    /// <para><b>Why the middle.</b> A cell whose light comes from its left shows what lies there, and its neighbour, fed from the right, what lies there. On a smooth sky nobody sees it. At a star's edge, where
    /// each colour is fed from other sides, single pixels come out purple, green or red. Drawn stars of 2.4 to 3.9 px, put through a drizzle with the places of the frames of 29 real nights, came out
    /// off by 13 % of this distance on every one of them, however wide the stars.</para>
    /// <para>Two by two cells at each place, for the pattern comes again after two. Blue's photosites lie as red's do, one down and one across, so what holds for red's cells holds for blue's beside them; green has
    /// twice as many.</para>
    /// </remarks>
    /// <param name="transforms">Where each frame's photosites land.</param>
    /// <param name="width">A frame's width.</param>
    /// <param name="height">Its height.</param>
    /// <param name="pixfrac">A drop's side, in photosites.</param>
    public static DrizzleFeed Of(IReadOnlyList<Matrix3x2> transforms, int width, int height, float pixfrac)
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
            return new DrizzleFeed(1f, 1f);
        }

        var (thin, squares, judged) = (0, 0.0, 0);
        var given = new Dictionary<(int, int), float>();
        foreach (var (cell, reached) in places)
        {
            if (reached < ReachedByMost * best)
            {
                continue;
            }
            for (var i = 0; i < 4; i++)
            {
                var (isThin, off) = Judge(cell + new Vector2(i % 2, i / 2), frames, width, height, pixfrac * 0.5f, given);
                judged++;
                thin += isThin ? 1 : 0;
                squares += off * off;
            }
        }
        return new DrizzleFeed((float)thin / judged, (float)Math.Sqrt(squares / judged));
    }

    /// <summary>
    /// Whether <paramref name="frames"/> give every cell about <paramref name="place"/> some light of each colour. How little does not matter, for the cell then shows what its nearest photosite saw. One frame does it, but where its
    /// photosites land on the very middle of cells, as the reference's own do: then red and blue reach one cell in four.
    /// </summary>
    /// <param name="place">A place on the drizzle's canvas.</param>
    /// <param name="frames">Where the photosites of each frame that shows something there land.</param>
    /// <param name="pixfrac">A drop's side, in photosites.</param>
    public static bool ReachesEveryCell(Vector2 place, IReadOnlyList<Matrix3x2> frames, float pixfrac)
    {
        var (cell, reached) = (new Vector2(MathF.Round(place.X), MathF.Round(place.Y)), 0);
        Span<Drop> drops = stackalloc Drop[4];
        for (var k = 0; k < frames.Count && reached < 0b1111; k++)
        {
            if (!Matrix3x2.Invert(frames[k], out var back))
            {
                continue;
            }
            for (var i = 0; i < 4; i++)
            {
                reached |= DropsIn(cell + new Vector2(i % 2, i / 2), frames[k], back, pixfrac * 0.5f, drops) > 0 ? 1 << i : 0;
            }
        }
        return reached == 0b1111;
    }

    /// <summary>What a red photosite of a frame gives a cell.</summary>
    /// <param name="Column">The photosite.</param>
    /// <param name="Row">The photosite.</param>
    /// <param name="Area">How much of its drop lies in the cell, in photosites.</param>
    /// <param name="BesideTheMiddle">Where the drop's middle lands, from the cell's.</param>
    private readonly record struct Drop(int Column, int Row, float Area, Vector2 BesideTheMiddle);

    // The red photosites of one frame that give a cell something, four at most, wherever its sensor ends; how many they are.
    private static int DropsIn(Vector2 cell, in Matrix3x2 onCanvas, in Matrix3x2 back, float halfDrop, Span<Drop> drops)
    {
        // Red stands in every second column and row, so one of the four of them about a place is the nearest.
        var at = Vector2.Transform(cell, back);
        var (column, row, count) = ((int)MathF.Floor(at.X * 0.5f), (int)MathF.Floor(at.Y * 0.5f), 0);
        for (var k = 0; k < 4; k++)
        {
            var photosite = (Column: 2 * (column + (k % 2)), Row: 2 * (row + (k / 2)));
            var lands = Vector2.Transform(new Vector2(photosite.Column, photosite.Row), onCanvas);
            var (across, down) = (Covered(lands.X, cell.X), Covered(lands.Y, cell.Y));
            if (across > 0f && down > 0f)
            {
                drops[count++] = new Drop(photosite.Column, photosite.Row, across * down, lands - cell);
            }
        }
        return count;

        float Covered(float drop, float middle) => MathF.Min(drop + halfDrop, middle + 0.5f) - MathF.Max(drop - halfDrop, middle - 0.5f);
    }

    /// <summary>Whether <paramref name="cell"/> hangs on one photosite, and how far beside its middle its light comes from. <paramref name="given"/> is only memory to work in.</summary>
    private static (bool IsThin, float OffMiddle) Judge(Vector2 cell, List<(Matrix3x2 OnCanvas, Matrix3x2 Back)> frames, int width, int height, float halfDrop, Dictionary<(int, int), float> given)
    {
        given.Clear();
        var (all, mostOfOne, from) = (0f, 0f, Vector2.Zero);
        Span<Drop> drops = stackalloc Drop[4];
        foreach (var (onCanvas, back) in frames)
        {
            foreach (ref readonly var drop in drops[..DropsIn(cell, onCanvas, back, halfDrop, drops)])
            {
                if ((uint)drop.Column >= (uint)width || (uint)drop.Row >= (uint)height)
                {
                    continue;
                }
                ref var its = ref CollectionsMarshal.GetValueRefOrAddDefault(given, (drop.Column, drop.Row), out _);
                its += drop.Area;
                all += drop.Area;
                from += drop.Area * drop.BesideTheMiddle;
                mostOfOne = MathF.Max(mostOfOne, its);
            }
        }
        return (all - mostOfOne < LeastBeside, all > 0f ? (from / all).Length() : 1f);
    }
}
