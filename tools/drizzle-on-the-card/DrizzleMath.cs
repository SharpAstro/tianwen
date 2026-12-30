// The arithmetic of the drizzle, written once for the processor and for the graphics card.
//
// This file is compiled twice: by the C# compiler as it stands, and by the shader compiler after ToShader.Translate has taken away the class around it and the word "static". So it keeps
// to what C# and GLSL have in common: float, int and bool, plain functions with one return, the names below for the usual functions (Glsl.cs gives them to C#), and no vectors, arrays,
// "var", casts or "out". It is ASCII, for the shader compiler reads the comments too.
//
// Both sides give the same bits only because every operation here is exactly rounded on both: addition, subtraction, multiplication, floor, ceil, min, max and comparing. A division or a
// square root is not on a graphics card, so there is none.
//
// product(a, b) is a * b, rounded before anything is added to it. A card may work out a * b + c with one rounding instead of two, which gives another last digit, so every product that
// something is added to or taken from is written this way.
using static Glsl;

static class DrizzleMath
{
    // Where a photosite lands on one axis of the canvas: the frame's transform, then its colour's distance from green there (a shift, and how much smaller the lens draws it).
    public static float landing(float x, float y, float perX, float perY, float offset, float delta, float less)
    {
        float across = product(x, perX);
        float down = product(y, perY);
        float p = across + down + offset;
        return p + (delta - product(p, less));
    }

    // How much of a cell a drop from lo to hi covers on one axis. A cell spans half a pixel to each side of its index.
    public static float covered(float lo, float hi, int cell)
    {
        float left = max(lo, cell - 0.5f);
        float right = min(hi, cell + 0.5f);
        return right - left;
    }

    // The first and the last cell that a drop reaches on one axis.
    public static int firstCell(float lo) { return toInt(floor(lo + 0.5f)); }
    public static int lastCell(float hi) { return toInt(ceil(hi - 0.5f)); }

    // Where p lies among the middles of the sky's blocks on one axis; perPixel is the blocks for each pixel.
    public static float amongBlocks(float p, float perPixel, int blocks)
    {
        float at = (p + 0.5f) * perPixel;
        return clamp(at, 0.0f, toFloat(blocks)) - 0.5f;
    }

    // The block before that place. One block alone has none after it, and its value holds everywhere.
    public static int blockBefore(float at, int blocks) { return blocks == 1 ? 0 : clamp(toInt(floor(at)), 0, blocks - 2); }
    public static float pastBlock(float at, int before, int blocks) { return blocks == 1 ? 0.0f : at - before; }

    // Between four blocks' values.
    public static float between(float a, float b, float c, float d, float across, float down)
    {
        float top = a + product(across, b - a);
        float bottom = c + product(across, d - c);
        return top + product(down, bottom - top);
    }

    // A photosite's value on the stack's level, less the frame's own sky there.
    public static float levelled(float value, float subtract, float multiply, float sky) { return product(value - subtract, multiply) - sky; }

    // Whether one contribution stays, judged against the others in its cell: at most lowSigma of their spread under their mean and highSigma over it, and beyond that what the cell's slope
    // allows. Everything is multiplied by the others' weight (and its square), so nothing is divided and no root is drawn.
    public static bool keeps(float value, float area, float sum, float weight, float squares, float slope, float lowSigma, float highSigma, float minOtherWeight, float slopeScale)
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
        bool high = over <= 0.0f || over * over <= highSigma * highSigma * spread;
        bool low = under <= 0.0f || under * under <= lowSigma * lowSigma * spread;
        return others < minOtherWeight || spread <= 0.0f || (high && low);
    }
}
