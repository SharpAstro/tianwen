using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using TianWen.Lib.Geometry;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>A part of a light, and where it lies on the canvas.</summary>
/// <param name="Part">Which of the light's photosites.</param>
/// <param name="ToCanvas">From the light's pixels, not the part's, to the canvas's.</param>
internal readonly record struct LightPatch(PixelRect Part, Matrix3x2 ToCanvas);

/// <summary>
/// Where a light lies on its canvas: in one piece (<see cref="InOnePiece"/>), as in a stack of lights that show the same sky, or bent, as in a mosaic of a round sky, and then in patches that are
/// each only shifted, turned, scaled and sheared (<see cref="Bent"/>). So whatever adds photosites up keeps its arithmetic (docs/plans/wcs-reprojection.md, "The exact place needs the sky").
/// </summary>
internal sealed class LightPatches
{
    /// <summary>
    /// The side of a patch in photosites. Within one the sky and the lens bend a light by 0.02 px at 135 mm and 7.6 degrees from the canvas's middle, and by 0.07 px where the lens draws the corners
    /// 0.3 % farther out as well. Even, so that every patch begins at the same place of the colour pattern.
    /// </summary>
    public const int Side = 128;

    private readonly int _side;
    private readonly int _columns;
    private readonly int _rows;
    private readonly LightPatch[] _patches; // row by row
    private readonly Matrix3x2 _fromCanvas; // about

    private LightPatches(int side, int columns, int rows, LightPatch[] patches)
    {
        (_side, _columns, _rows, _patches) = (side, columns, rows, patches);
        var turns = ImmutableArray.CreateBuilder<ImmutableArray<LightPatch>>(4);
        for (var turn = 0; turn < 4; turn++)
        {
            if (Turn(turn).ToImmutableArray() is { Length: > 0 } some)
            {
                turns.Add(some);
            }
        }
        Turns = turns.ToImmutable();
        Whole = _patches[((rows / 2) * columns) + (columns / 2)].ToCanvas;
        if (!Matrix3x2.Invert(Whole, out _fromCanvas))
        {
            throw new ArgumentException("the light's transform to the canvas has no inverse", nameof(patches));
        }

        IEnumerable<LightPatch> Turn(int turn)
        {
            for (var row = turn >> 1; row < _rows; row += 2)
            {
                for (var column = turn & 1; column < _columns; column += 2)
                {
                    yield return _patches[(row * _columns) + column];
                }
            }
        }
    }

    /// <summary>
    /// The patches, turn by turn, in the order in which they are added up. Two of one turn have a whole patch between them, so no cell of the canvas is reached by both, and they can be added up at the
    /// same time. What lies where four of them meet gets its share turn after turn, whoever adds up.
    /// </summary>
    public ImmutableArray<ImmutableArray<LightPatch>> Turns { get; }

    /// <summary>Where the light's middle lies, and about where all of it does.</summary>
    public Matrix3x2 Whole { get; }

    /// <summary>The patch of the photosite at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public LightPatch Of(int x, int y) => _patches[((y / _side) * _columns) + (x / _side)];

    /// <summary>The patch at <paramref name="onCanvas"/>, or the one next to it: a patch is as good as exact a few pixels past its edge. Beside the light it is the nearest.</summary>
    public LightPatch Near(Vector2 onCanvas)
    {
        var at = Vector2.Transform(onCanvas, _fromCanvas) / _side;
        return _patches[(Math.Clamp((int)MathF.Floor(at.Y), 0, _rows - 1) * _columns) + Math.Clamp((int)MathF.Floor(at.X), 0, _columns - 1)];
    }

    /// <summary>A light of <paramref name="width"/> by <paramref name="height"/> pixels that is only shifted, turned, scaled and sheared: one patch.</summary>
    public static LightPatches InOnePiece(int width, int height, Matrix3x2 toCanvas)
        => new(Math.Max(width, height), 1, 1, [new LightPatch(new PixelRect(0, 0, width, height), toCanvas)]);

    /// <summary>Cuts a light of <paramref name="width"/> by <paramref name="height"/> pixels up.</summary>
    /// <param name="width">The light's width.</param>
    /// <param name="height">Its height.</param>
    /// <param name="toCanvas">Where a pixel of the light lies on the canvas; null for one that has no place on it, over 90 degrees from its middle.</param>
    /// <param name="side">The side of a patch, an even number, and long enough that what the lens does to a colour is nothing beside it.</param>
    /// <returns>The patches; null where a part of the light has no place on the canvas.</returns>
    public static LightPatches? Bent(int width, int height, Func<double, double, (double X, double Y)?> toCanvas, int side = Side)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(side % 2, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(side, 32);
        var (columns, rows) = ((width + side - 1) / side, (height + side - 1) / side);
        var patches = new LightPatch[columns * rows];
        for (var i = 0; i < patches.Length; i++)
        {
            var (left, top) = ((i % columns) * side, (i / columns) * side);
            var part = new PixelRect(left, top, Math.Min(side, width - left), Math.Min(side, height - top));
            if (Fit(part, toCanvas) is not { } place)
            {
                return null;
            }
            patches[i] = new LightPatch(part, place);
        }
        return new LightPatches(side, columns, rows, patches);
    }

    // The least squares of an affine over a patch's corners, the middles of its sides and its own: nine places on a grid, so what they are weighed by is known beforehand.
    private static Matrix3x2? Fit(PixelRect part, Func<double, double, (double X, double Y)?> toCanvas)
    {
        // A pixel's middle has whole numbers, so a patch reaches half a pixel past its first and its last.
        var (halfWidth, halfHeight) = (part.Width / 2.0, part.Height / 2.0);
        var (middleX, middleY) = (part.X - 0.5 + halfWidth, part.Y - 0.5 + halfHeight);
        double sumX = 0, sumY = 0, xAcross = 0, yAcross = 0, xDown = 0, yDown = 0;
        for (var down = -1; down <= 1; down++)
        {
            for (var across = -1; across <= 1; across++)
            {
                if (toCanvas(middleX + (across * halfWidth), middleY + (down * halfHeight)) is not { } at)
                {
                    return null;
                }
                (sumX, sumY) = (sumX + at.X, sumY + at.Y);
                (xAcross, yAcross) = (xAcross + (across * at.X), yAcross + (across * at.Y));
                (xDown, yDown) = (xDown + (down * at.X), yDown + (down * at.Y));
            }
        }
        // Six of the nine lie one step to either side.
        var (perXx, perXy) = (xAcross / (6 * halfWidth), yAcross / (6 * halfWidth));
        var (perYx, perYy) = (xDown / (6 * halfHeight), yDown / (6 * halfHeight));
        return new Matrix3x2((float)perXx, (float)perXy, (float)perYx, (float)perYy,
            (float)((sumX / 9) - (middleX * perXx) - (middleY * perYx)), (float)((sumY / 9) - (middleX * perXy) - (middleY * perYy)));
    }
}
