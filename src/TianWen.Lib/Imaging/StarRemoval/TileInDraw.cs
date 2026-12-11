namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// Where a cell's tile lies in a wider square drawn round it (R15's context, <see cref="ContextWindow"/>): the tile of
/// <see cref="TileSize"/> at (<see cref="OffsetX"/>, <see cref="OffsetY"/>) in the square. A source a cell draws once
/// (a kept core, a galaxy, a burnt core, a reflection nebula, a giant) is placed in the tile, in the tile's coordinates, by the
/// rule and the numbers of a cell drawn alone, reads the level at its place in the square, and lays its light into the whole
/// square, so what leaves the tile stands in the context. <see cref="Whole"/> is a cell drawn alone, the square its tile.
/// </summary>
/// <param name="TileSize">The tile's side, in pixels.</param>
/// <param name="OffsetX">The tile's left column in the square.</param>
/// <param name="OffsetY">The tile's top row in the square.</param>
public readonly record struct TileInDraw(int TileSize, int OffsetX, int OffsetY)
{
    /// <summary>A cell drawn alone: the square of <paramref name="size"/> is its tile.</summary>
    public static TileInDraw Whole(int size) => new(size, 0, 0);

    /// <summary>The index in a square of <paramref name="drawSize"/> (row-major) of the tile's pixel (<paramref name="x"/>,
    /// <paramref name="y"/>).</summary>
    public int Index(int x, int y, int drawSize) => ((y + OffsetY) * drawSize) + x + OffsetX;

    /// <summary>Whether the square's pixel (<paramref name="x"/>, <paramref name="y"/>) lies on the tile.</summary>
    public bool Holds(int x, int y) => x >= OffsetX && x < OffsetX + TileSize && y >= OffsetY && y < OffsetY + TileSize;
}
