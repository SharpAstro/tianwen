// The arithmetic of the drizzle, written once for the processor and for a graphics card.
//
// This file is compiled twice: by the C# compiler as it stands, and by the shader compiler once tools/BakeShaders has taken away the class around it, the attributes and the words "public static"
// (a shader asks for it with "//! shared <path>"). So it keeps to what C# and GLSL have in common: float, int, bool and vec2, plain functions with one return, and the names in ShaderWords.cs,
// which gives C# the shader's functions. No "var", casts, "out", arrays or parts of a vec2. It is ASCII, for the shader compiler reads the comments too.
//
// The card gives the processor's sums TO THE BIT, and that only because every operation here is exactly rounded on both: adding, subtracting, multiplying, floor, ceil, min, max and comparing. A
// division or a root is not on a graphics card, so there is none.
//
// DrizzleLanes.cs says the same once more, for many photosites at once on the processor. A change here is a change there.
//
// product(a, b) is a * b, rounded before anything is added to it. A graphics card works out a * b + c with one rounding instead of two where its driver sees them, which is another last digit, and
// NVIDIA's does so even where the shader forbids it. So EVERY PRODUCT THAT SOMETHING IS ADDED TO OR TAKEN FROM IS WRITTEN AS product(a, b), here and in the shaders around it.
using System.Runtime.CompilerServices;
using static TianWen.Lib.Imaging.Stacking.ShaderWords;
using vec2 = System.Numerics.Vector2;

namespace TianWen.Lib.Imaging.Stacking;

internal static class DrizzleMath
{
    // Where the frame's transform puts a photosite on the canvas: perX and perY are how far one step along the frame's row and down its column go.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static vec2 placed(float x, float y, vec2 perX, vec2 perY, vec2 offset)
    {
        return product(perX, x) + product(perY, y) + offset;
    }

    // The same for a colour that the lens puts elsewhere than green: by a shift, and by how much smaller it draws the colour.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static vec2 shifted(vec2 p, vec2 delta, float less)
    {
        return p + (delta - product(p, less));
    }

    // How much of a cell a drop from lo to hi covers on one axis, under 0 where it does not reach it. A cell spans half a pixel to each side of its index.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float covered(float lo, float hi, int cell)
    {
        return min(hi, toFloat(cell) + 0.5f) - max(lo, toFloat(cell) - 0.5f);
    }

    // The first and the last cell that a drop reaches on one axis.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int firstCell(float lo)
    {
        return toInt(floor(lo + 0.5f));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int lastCell(float hi)
    {
        return toInt(ceil(hi - 0.5f));
    }

    // Where a place on the canvas lies among the middles of the sky's blocks. Past the edge the edge's value holds: a photosite there lands on no pixel, and a line drawn that far says nothing.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static vec2 amongBlocks(vec2 p, vec2 blocksPerPixel, vec2 blocks)
    {
        return clamp(product(p + both(0.5f), blocksPerPixel), both(0.0f), blocks) - both(0.5f);
    }

    // The block before that place, column and row; the last but one at most, for the one after it is read too.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static vec2 blockBefore(vec2 among, vec2 blocks)
    {
        return clamp(floor(among), both(0.0f), max(blocks - both(2.0f), both(0.0f)));
    }

    // Between the values of four blocks, by how far the place is past the middle of the first.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float between(float first, float right, float below, float belowRight, float across, float down)
    {
        float top = first + product(across, right - first);
        float bottom = below + product(across, belowRight - below);
        return top + product(down, bottom - top);
    }

    // A photosite's value on its stack's level, less the frame's own sky where it lands.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float levelled(float value, float subtract, float multiply, float sky)
    {
        return product(value - subtract, multiply) - sky;
    }

    // Whether a contribution of value at area stays, judged against the OTHERS in its cell, whose sums with it are sum, weight and squares: at most lowSigma of their spread under their mean and
    // highSigma over it, and beyond that by what the cell's slope allows. Under minOthers nobody judges, and others that are all alike have no spread to judge by.
    // Everything is multiplied by the others' weight, and the comparison squared, so there is no division and no root: d <= k * sd + a is (d * n - a * n)^2 <= k^2 * (squares * n - sum^2).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool keeps(float value, float area, float sum, float weight, float squares, float slope, float lowSigma, float highSigma, float minOthers, float slopeScale)
    {
        float others = weight - area;
        float weighted = product(value, area);
        float otherSum = sum - weighted;
        float otherSquares = squares - product(value, weighted);
        float spread = product(otherSquares, others) - product(otherSum, otherSum);
        float off = product(value, others) - otherSum;
        float allowed = product(slopeScale * slope, others);
        float over = off - allowed;
        float under = -off - allowed;
        bool notTooHigh = over <= 0.0f || over * over <= highSigma * highSigma * spread;
        bool notTooLow = under <= 0.0f || under * under <= lowSigma * lowSigma * spread;
        return others < minOthers || spread <= 0.0f || (notTooHigh && notTooLow);
    }
}
