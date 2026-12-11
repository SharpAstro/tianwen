using System;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// The context a star remover's tile is shown beside itself (R15, docs/plans/star-remover-training.md, "R15: a wider view
/// (2026-12-10)", #2702): the window of <c>contextPx</c> round the tile, <c>down</c> times down by block mean, on the frame's
/// own grid. One rule, here and nowhere else, for the contexts the degradation exporter writes beside its draws and the ones
/// the runner feeds a context model (<c>OnnxTianWenStarRemover</c>), so the two cannot drift.
/// </summary>
/// <remarks>
/// <para><b>The rule</b>, the format agreed with the trainer. A tile of <c>T</c> px at (<c>x0</c>, <c>y0</c>) on a frame
/// <c>W x H</c>, a window of <c>P</c> px at <c>D</c> times down, so the context is <c>P / D</c> px square. The window's grid
/// is the frame's <c>D</c> px grid: its first block row is <c>floor((y0 + T/2 - P/2) / D)</c> and its first block column
/// <c>floor((x0 + T/2 - P/2) / D)</c>, floored toward minus infinity, so a window off the top-left edge has negative blocks
/// (<see cref="FirstBlock"/>). Context pixel (<c>i</c>, <c>j</c>) is the mean of the <c>D x D</c> pixels
/// <c>(D (by0 + i) + a, D (bx0 + j) + b)</c>, each coordinate first clamped into the frame, so beyond the frame a pixel
/// takes the nearest one's. The mean is taken in float32, the rows of a block in order and the pixels of a row in order,
/// and divided by <c>D x D</c> (<see cref="BlockMean"/>). With <c>T = 256</c>, <c>P = 1024</c>, <c>D = 4</c> and an origin
/// on the 4 px grid the tile sits in context pixels 96 to 159.</para>
/// <para><b>Once per frame or once per tile, the same values.</b> The grid is the frame's whatever the tile, so a tile's
/// context is a cut of the frame's block grid (<see cref="ContextBlocks"/>), and both are made by the one
/// <see cref="BlockMean"/>.</para>
/// <para><b>A NaN counts as 0</b>, as a stored tile holds it (<c>DatasetTileExporter.ExtractTileHalfs</c>): the context is
/// the mean of the values the tile is given.</para>
/// </remarks>
public static class ContextWindow
{
    /// <summary>Why a tile of <paramref name="tile"/> px, a window of <paramref name="contextPx"/> px and a downsampling of
    /// <paramref name="down"/> make no context; null when they do. The tile and the window are even, so each has a middle; the
    /// window holds the tile; and it is a whole number of blocks.</summary>
    public static string? Refusal(int tile, int contextPx, int down)
    {
        if (tile < 2 || tile % 2 != 0)
        {
            return $"a tile of {tile} px; the context's rule takes an even tile, whose middle is a pixel edge";
        }
        if (down < 1)
        {
            return $"a context {down} times down; it is at least 1 (the window at full resolution)";
        }
        if (contextPx < tile || contextPx % 2 != 0)
        {
            return $"a window of {contextPx} px round a {tile} px tile; the window is even and holds the tile, so it is at least {tile} px";
        }
        if (contextPx % down != 0)
        {
            return $"a window of {contextPx} px is not a whole number of {down} px blocks";
        }
        return null;
    }

    /// <summary>The side of a context in its own pixels: the window over the downsampling.</summary>
    public static int Side(int contextPx, int down) => contextPx / down;

    /// <summary>The first block row (for <paramref name="origin"/> a tile's <c>y0</c>) or column (its <c>x0</c>) of the tile's
    /// window on the frame's grid: <c>floor((origin + tile/2 - contextPx/2) / down)</c>, toward minus infinity.</summary>
    public static int FirstBlock(int origin, int tile, int contextPx, int down)
    {
        var offset = origin + (tile / 2) - (contextPx / 2);
        var quotient = offset / down;
        return offset % down < 0 ? quotient - 1 : quotient;
    }

    /// <summary>
    /// The context of the tile at (<paramref name="x0"/>, <paramref name="y0"/>) of one plane of <paramref name="source"/>,
    /// <see cref="Side"/> squared values row-major into <paramref name="destination"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The tile, window and downsampling make no context (<see cref="Refusal"/>), the
    /// destination is not one context, or <paramref name="source"/> does not hold every pixel the context reads.</exception>
    public static void Cut(ContextSource source, int x0, int y0, int tile, int contextPx, int down, Span<float> destination)
    {
        RequireContext(tile, contextPx, down);
        var side = Side(contextPx, down);
        if (destination.Length != side * side)
        {
            throw new ArgumentException($"a context is {side} x {side} values, the destination holds {destination.Length}", nameof(destination));
        }
        BlocksInto(source, FirstBlock(y0, tile, contextPx, down), FirstBlock(x0, tile, contextPx, down), side, side, down, destination);
    }

    internal static void RequireContext(int tile, int contextPx, int down)
    {
        if (Refusal(tile, contextPx, down) is { } refusal)
        {
            throw new ArgumentException(refusal);
        }
    }

    /// <summary>Blocks [<paramref name="firstRow"/>, + <paramref name="rows"/>) by [<paramref name="firstColumn"/>, +
    /// <paramref name="columns"/>) of the frame's grid, row-major, each one <see cref="BlockMean"/>.</summary>
    internal static void BlocksInto(ContextSource source, int firstRow, int firstColumn, int rows, int columns, int down, Span<float> destination)
    {
        RequireCovers(source, firstRow, firstColumn, rows, columns, down);
        for (var i = 0; i < rows; i++)
        {
            var row = destination.Slice(i * columns, columns);
            for (var j = 0; j < columns; j++)
            {
                row[j] = BlockMean(source, firstRow + i, firstColumn + j, down);
            }
        }
    }

    /// <summary>
    /// One context pixel: the float32 mean of the <paramref name="down"/> squared pixels of block (<paramref name="blockRow"/>,
    /// <paramref name="blockColumn"/>) of the frame's grid, each coordinate clamped into the frame first, a NaN counted as 0.
    /// The one place a context value is made.
    /// </summary>
    private static float BlockMean(ContextSource source, int blockRow, int blockColumn, int down)
    {
        var pixels = source.Pixels;
        var sum = 0f;
        for (var a = 0; a < down; a++)
        {
            var y = Math.Clamp((down * blockRow) + a, 0, source.FrameHeight - 1) - source.Y;
            var rowStart = y * source.Width;
            for (var b = 0; b < down; b++)
            {
                var v = pixels[rowStart + Math.Clamp((down * blockColumn) + b, 0, source.FrameWidth - 1) - source.X];
                sum += float.IsNaN(v) ? 0f : v;
            }
        }
        return sum / (down * down);
    }

    /// <summary>Refuses a source that does not hold every (clamped) pixel the blocks read.</summary>
    private static void RequireCovers(ContextSource source, int firstRow, int firstColumn, int rows, int columns, int down)
    {
        var top = Math.Clamp(down * firstRow, 0, source.FrameHeight - 1);
        var bottom = Math.Clamp((down * (firstRow + rows)) - 1, 0, source.FrameHeight - 1);
        var left = Math.Clamp(down * firstColumn, 0, source.FrameWidth - 1);
        var right = Math.Clamp((down * (firstColumn + columns)) - 1, 0, source.FrameWidth - 1);
        if (top < source.Y || bottom >= source.Y + source.Height || left < source.X || right >= source.X + source.Width)
        {
            throw new ArgumentException(
                $"the context reads the frame's rows {top} to {bottom} and columns {left} to {right}; the source holds rows {source.Y} to "
                + $"{source.Y + source.Height - 1} and columns {source.X} to {source.X + source.Width - 1}", nameof(source));
        }
    }
}

/// <summary>
/// One plane of a frame <see cref="FrameWidth"/> by <see cref="FrameHeight"/> as <see cref="ContextWindow"/> reads it: the
/// whole frame, or the rectangle of it a caller holds (<see cref="Width"/> by <see cref="Height"/> at (<see cref="X"/>,
/// <see cref="Y"/>), row-major), which may reach past the frame's edge; the rule clamps every coordinate into the frame
/// before it reads.
/// </summary>
public readonly ref struct ContextSource
{
    /// <summary>A whole frame's plane.</summary>
    public ContextSource(ReadOnlySpan<float> pixels, int width, int height)
        : this(pixels, 0, 0, width, height, width, height)
    {
    }

    /// <summary>The rectangle of a frame's plane at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public ContextSource(ReadOnlySpan<float> pixels, int x, int y, int width, int height, int frameWidth, int frameHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(frameWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(frameHeight, 1);
        if (pixels.Length != width * height)
        {
            throw new ArgumentException($"a {width} x {height} plane is {width * height} values, got {pixels.Length}", nameof(pixels));
        }
        Pixels = pixels;
        X = x;
        Y = y;
        Width = width;
        Height = height;
        FrameWidth = frameWidth;
        FrameHeight = frameHeight;
    }

    /// <summary>The rectangle's pixels, row-major.</summary>
    public ReadOnlySpan<float> Pixels { get; }

    /// <summary>The rectangle's left column on the frame.</summary>
    public int X { get; }

    /// <summary>The rectangle's top row on the frame.</summary>
    public int Y { get; }

    /// <summary>The rectangle's width.</summary>
    public int Width { get; }

    /// <summary>The rectangle's height.</summary>
    public int Height { get; }

    /// <summary>The frame's width, the bound every column is clamped into.</summary>
    public int FrameWidth { get; }

    /// <summary>The frame's height, the bound every row is clamped into.</summary>
    public int FrameHeight { get; }
}

/// <summary>
/// A frame's block grid made once (<see cref="ContextWindow"/>'s block mean over a range of blocks wide enough for every tile
/// a pass will ask for), each tile's context then a cut of it: the same values as <see cref="ContextWindow.Cut"/>, since the
/// window's grid is the frame's and both come from one block mean.
/// </summary>
public sealed class ContextBlocks
{
    private readonly float[] _values;

    private ContextBlocks(int firstRow, int firstColumn, int rows, int columns, int down, float[] values)
    {
        FirstRow = firstRow;
        FirstColumn = firstColumn;
        Rows = rows;
        Columns = columns;
        Down = down;
        _values = values;
    }

    /// <summary>The grid's first block row on the frame (negative where it starts above the frame).</summary>
    public int FirstRow { get; }

    /// <summary>The grid's first block column on the frame.</summary>
    public int FirstColumn { get; }

    /// <summary>How many block rows the grid holds.</summary>
    public int Rows { get; }

    /// <summary>How many block columns the grid holds.</summary>
    public int Columns { get; }

    /// <summary>The downsampling: a block is this many pixels square.</summary>
    public int Down { get; }

    /// <summary>The block grid that holds the context of every tile whose origin lies in [<paramref name="minX"/>,
    /// <paramref name="maxX"/>] by [<paramref name="minY"/>, <paramref name="maxY"/>].</summary>
    public static ContextBlocks ForTiles(ContextSource source, int tile, int contextPx, int down, int minX, int maxX, int minY, int maxY)
    {
        ContextWindow.RequireContext(tile, contextPx, down);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxX, minX);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxY, minY);
        var side = ContextWindow.Side(contextPx, down);
        var firstRow = ContextWindow.FirstBlock(minY, tile, contextPx, down);
        var firstColumn = ContextWindow.FirstBlock(minX, tile, contextPx, down);
        var rows = ContextWindow.FirstBlock(maxY, tile, contextPx, down) - firstRow + side;
        var columns = ContextWindow.FirstBlock(maxX, tile, contextPx, down) - firstColumn + side;
        var values = new float[rows * columns];
        ContextWindow.BlocksInto(source, firstRow, firstColumn, rows, columns, down, values);
        return new ContextBlocks(firstRow, firstColumn, rows, columns, down, values);
    }

    /// <summary>The context of the tile at (<paramref name="x0"/>, <paramref name="y0"/>), cut from the grid into
    /// <paramref name="destination"/> (<see cref="ContextWindow.Side"/> squared, row-major).</summary>
    /// <exception cref="ArgumentException">The grid was made at another downsampling, or does not hold the tile's
    /// context.</exception>
    public void Cut(int x0, int y0, int tile, int contextPx, Span<float> destination)
    {
        ContextWindow.RequireContext(tile, contextPx, Down);
        var side = ContextWindow.Side(contextPx, Down);
        if (destination.Length != side * side)
        {
            throw new ArgumentException($"a context is {side} x {side} values, the destination holds {destination.Length}", nameof(destination));
        }
        var row0 = ContextWindow.FirstBlock(y0, tile, contextPx, Down) - FirstRow;
        var column0 = ContextWindow.FirstBlock(x0, tile, contextPx, Down) - FirstColumn;
        if (row0 < 0 || column0 < 0 || row0 + side > Rows || column0 + side > Columns)
        {
            throw new ArgumentException($"the tile at ({x0}, {y0}) has its context outside the grid of blocks this was made for");
        }
        for (var i = 0; i < side; i++)
        {
            _values.AsSpan(((row0 + i) * Columns) + column0, side).CopyTo(destination.Slice(i * side, side));
        }
    }
}
