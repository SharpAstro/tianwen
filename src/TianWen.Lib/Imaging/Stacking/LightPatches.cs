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
    private readonly Matrix3x2[] _fromCanvas; // of each patch
    private readonly int _middle; // the number of the patch that Whole is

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
        _middle = ((rows / 2) * columns) + (columns / 2);
        _fromCanvas = Back(ChannelShifts.None, 0);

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
    public Matrix3x2 Whole => _patches[_middle].ToCanvas;

    /// <summary>How many patches there are: one for a light in one piece.</summary>
    public int Count => _patches.Length;

    /// <summary>By how many pixels at most a place on the light lies beside where <see cref="Whole"/> has it; 0 for one in one piece.</summary>
    public float Bend
    {
        get
        {
            var (whole, most) = (Whole, 0f);
            foreach (var patch in _patches)
            {
                foreach (var corner in Corners(patch.Part))
                {
                    most = Math.Max(most, Vector2.Distance(Vector2.Transform(corner, patch.ToCanvas), Vector2.Transform(corner, whole)));
                }
            }
            return most;
        }
    }

    /// <summary>The smallest box of whole pixels of the canvas that holds all of the light.</summary>
    public PixelRect Reach
    {
        get
        {
            var (first, last) = (new Vector2(float.PositiveInfinity), new Vector2(float.NegativeInfinity));
            foreach (var patch in _patches)
            {
                foreach (var corner in Corners(patch.Part))
                {
                    var at = Vector2.Transform(corner, patch.ToCanvas);
                    (first, last) = (Vector2.Min(first, at), Vector2.Max(last, at));
                }
            }
            var (left, top) = ((int)MathF.Floor(first.X), (int)MathF.Floor(first.Y));
            return new PixelRect(left, top, (int)MathF.Ceiling(last.X) - left + 1, (int)MathF.Ceiling(last.Y) - top + 1);
        }
    }

    /// <summary>The same light on a canvas that begins at (<paramref name="x"/>, <paramref name="y"/>) of this one, as a window of it does.</summary>
    public LightPatches From(int x, int y)
        => new(_side, _columns, _rows, Array.ConvertAll(_patches, patch => patch with { ToCanvas = patch.ToCanvas * Matrix3x2.CreateTranslation(-x, -y) }));

    // A pixel's middle has whole numbers, so a patch reaches half a pixel past its first and its last.
    private static ReadOnlySpan<Vector2> Corners(PixelRect part)
        => new Vector2[] { new(part.X - 0.5f, part.Y - 0.5f), new(part.Right - 0.5f, part.Y - 0.5f), new(part.X - 0.5f, part.Bottom - 0.5f), new(part.Right - 0.5f, part.Bottom - 0.5f) };

    /// <summary>The patch of the photosite at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public LightPatch Of(int x, int y) => _patches[((y / _side) * _columns) + (x / _side)];

    /// <summary>The patch at <paramref name="onCanvas"/>. Beside the light it is the nearest.</summary>
    public LightPatch Near(Vector2 onCanvas) => _patches[NumberNear(onCanvas)];

    /// <summary>The number of the patch at <paramref name="onCanvas"/>, as <see cref="Back"/> counts them.</summary>
    public int NumberNear(Vector2 onCanvas)
    {
        // The middle's patch says about where on the light that is, some pixels off in a corner, and the patch there says it exactly.
        var about = NumberOf(Vector2.Transform(onCanvas, _fromCanvas[_middle]));
        return about == _middle ? about : NumberOf(Vector2.Transform(onCanvas, _fromCanvas[about]));

        int NumberOf(Vector2 onLight)
            => (Math.Clamp((int)MathF.Floor(onLight.Y / _side), 0, _rows - 1) * _columns) + Math.Clamp((int)MathF.Floor(onLight.X / _side), 0, _columns - 1);
    }

    /// <summary>For each patch, by its number, where a pixel of the canvas lies on the light's <paramref name="channel"/>, which the lens put beside the reference colour by <paramref name="shifts"/>.</summary>
    /// <exception cref="ArgumentException">A patch lies on a line or in a point.</exception>
    public Matrix3x2[] Back(ChannelShifts shifts, int channel)
        => Array.ConvertAll(_patches, patch => Matrix3x2.Invert(shifts.Compose(channel, patch.ToCanvas), out var back)
            ? back : throw new ArgumentException($"the light's transform to the canvas has no inverse at {patch.Part}"));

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
