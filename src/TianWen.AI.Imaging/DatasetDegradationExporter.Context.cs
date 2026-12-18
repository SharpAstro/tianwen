using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.AI.Imaging;

/// <summary>
/// R15's context (docs/plans/star-remover-training.md, "R15: a wider view (2026-12-10)", #2702): with
/// <see cref="Options.ContextPx"/> a synthetic cell is drawn over its whole window, the tile cut from the window's middle so
/// tile and context share one draw, and beside each draw go its context and its context plane by
/// <see cref="ContextWindow"/>'s rule, the runner's own.
/// </summary>
public static partial class DatasetDegradationExporter
{
    /// <summary>The extension of a draw's context, beside its tile: <c>&lt;stem&gt;.ctx.f16</c>, the draw's channels of
    /// <see cref="ContextWindow.Side"/> squared fp16 values, row-major, as a tile is stored.</summary>
    public const string ContextTileExtension = ".ctx.f16";

    /// <summary>The extension of a draw's context plane, beside its tile: <c>&lt;stem&gt;.ctx.sigma.f16</c>, one channel in
    /// the plane's units (<see cref="StretchedNoise.PlaneScale"/>).</summary>
    public const string ContextSigmaTileExtension = ".ctx.sigma.f16";

    /// <summary>
    /// The window is drawn this much wider on every side than the context reads. The conditioning plane low-passes the level
    /// at 2 px and then itself at 4 px, each kernel three sigma wide (18 px in all), so with 32 px round the window no context
    /// pixel's plane meets the edge of the draw, as no window of a whole frame meets the edge of its frame but at the frame's
    /// own edge.
    /// </summary>
    public const int DefaultContextMarginPx = 32;

    /// <summary>The window asked for does not hold the bake's tile; thrown by <c>RunAsync</c> before anything is written, so a
    /// verb can print it as one line.</summary>
    public sealed class ContextWindowRefusedException(string message, string? paramName) : ArgumentException(message, paramName);

    /// <summary>The context file of the tile at <paramref name="tilePath"/>, beside it (<see cref="ContextTileExtension"/>).</summary>
    public static string ContextPathFor(string tilePath) => WithTileExtension(tilePath, ContextTileExtension);

    /// <summary>The context plane file of the tile at <paramref name="tilePath"/>, beside it
    /// (<see cref="ContextSigmaTileExtension"/>).</summary>
    public static string ContextSigmaPathFor(string tilePath) => WithTileExtension(tilePath, ContextSigmaTileExtension);

    private static string WithTileExtension(string tilePath, string extension)
        => tilePath.EndsWith(DatasetTileExporter.TileExtension, StringComparison.Ordinal)
            ? string.Concat(tilePath.AsSpan(0, tilePath.Length - DatasetTileExporter.TileExtension.Length), extension)
            : throw new ArgumentException($"{tilePath} is not a {DatasetTileExporter.TileExtension} tile", nameof(tilePath));

    /// <summary>
    /// Why <paramref name="options"/> cannot draw contexts, or null when it can or does not ask to. A context is drawn round a
    /// Stars-mode cell on the synthetic background (a real pair's context, the master's own surroundings, is the full
    /// round's); the window and the downsampling are given together and make a window (<see cref="ContextWindow.Refusal"/>,
    /// read here against the smallest tile the window must hold, the window itself; the bake's largest tile is checked up front
    /// in <c>RunAsync</c>, before anything is written, and the cell's own tile again as it is drawn).
    /// </summary>
    public static string? ContextRefusal(Options options)
    {
        if (options.ContextPx is null && options.ContextDown is null)
        {
            return null;
        }
        if (options.ContextPx is not { } px || options.ContextDown is not { } down)
        {
            return "a context is cut by a window and a downsampling; give both";
        }
        if (options.Mode != DegradationMode.Stars || !options.SyntheticBackground || options.RealPairs)
        {
            return "a context is drawn round a Stars-mode cell on the synthetic background; give --mode stars --background synthetic";
        }
        if (options.ContextMarginPx < 0)
        {
            return $"a margin of {options.ContextMarginPx} px round the window; it is 0 or more";
        }
        return ContextWindow.Refusal(2, px, down) is { } refusal ? refusal : null;
    }

    /// <summary>
    /// Why an export with <paramref name="contextPx"/> and <paramref name="contextDown"/> cannot go into a folder whose tile
    /// manifest already holds draws cut <paramref name="exported"/> ways, or null. One folder holds one context rule, as it
    /// holds one black point: a resumed export under another would leave cells with and without a context in one cache.
    /// </summary>
    internal static string? AnotherContextRefusal(IReadOnlyCollection<(int? Px, int? Down)> exported, int? contextPx, int? contextDown)
    {
        foreach (var (px, down) in exported)
        {
            if (px != contextPx || down != contextDown)
            {
                return $"the folder holds draws {DescribeContextRule(px, down)} and this export draws them {DescribeContextRule(contextPx, contextDown)}; "
                    + "one folder holds one rule, so export into an empty folder";
            }
        }
        return null;
    }

    private static string DescribeContextRule(int? px, int? down)
        => px is { } p && down is { } d ? $"with a context of {p} px at {d} times down" : "with no context";

    /// <summary>The context rules the draws of the tile manifest at <paramref name="manifestPath"/> were cut with.</summary>
    private static async Task<HashSet<(int? Px, int? Down)>> ReadExportedContextsAsync(string manifestPath, CancellationToken cancellationToken)
    {
        var rules = new HashSet<(int? Px, int? Down)>();
        if (!File.Exists(manifestPath))
        {
            return rules;
        }
        foreach (var line in await File.ReadAllLinesAsync(manifestPath, cancellationToken))
        {
            if (line.Length == 0)
            {
                continue;
            }
            DatasetTileExporter.TileManifestRow? row;
            try
            {
                row = JsonSerializer.Deserialize(line, DatasetDegradationJsonContext.Default.TileManifestRow);
            }
            catch (JsonException)
            {
                // A torn last line from a killed run; the manifest's own reader skips it the same way.
                continue;
            }
            if (row is not null && row.Frame != FrameClean)
            {
                rules.Add((row.ContextPx, row.ContextDown));
            }
        }
        return rules;
    }

    /// <summary>
    /// Where a context export draws one cell (R15): the window of <see cref="ContextPx"/> round the tile on the frame's
    /// <see cref="ContextDown"/> px grid (<see cref="ContextWindow.FirstBlock"/>), grown by the margin on every side, and the
    /// tile's place in it. The draw is a square of <see cref="Size"/> at (<see cref="X"/>, <see cref="Y"/>) on the frame,
    /// which may reach past the frame's edge.
    /// </summary>
    internal sealed record ContextDraw(int X, int Y, int Size, int TileX, int TileY, int TileSize, int FrameWidth, int FrameHeight, int ContextPx, int ContextDown)
    {
        /// <summary>The tile's left column in the draw.</summary>
        public int OffsetX => TileX - X;

        /// <summary>The tile's top row in the draw.</summary>
        public int OffsetY => TileY - Y;

        /// <summary>The tile's place in the draw, where a source drawn once per cell is placed (<see cref="TileInDraw"/>).</summary>
        public TileInDraw Tile => new(TileSize, OffsetX, OffsetY);

        /// <summary>The draw for the tile of <paramref name="tileSize"/> at (<paramref name="tileX"/>, <paramref name="tileY"/>)
        /// on a frame <paramref name="frameWidth"/> by <paramref name="frameHeight"/>.</summary>
        public static ContextDraw For(int tileX, int tileY, int tileSize, int frameWidth, int frameHeight, int contextPx, int contextDown, int marginPx)
        {
            if (ContextWindow.Refusal(tileSize, contextPx, contextDown) is { } refusal)
            {
                throw new InvalidOperationException($"the cell at x{tileX} y{tileY}: {refusal}");
            }
            var x = (ContextWindow.FirstBlock(tileX, tileSize, contextPx, contextDown) * contextDown) - marginPx;
            var y = (ContextWindow.FirstBlock(tileY, tileSize, contextPx, contextDown) * contextDown) - marginPx;
            return new ContextDraw(x, y, contextPx + (2 * marginPx), tileX, tileY, tileSize, frameWidth, frameHeight, contextPx, contextDown);
        }

        /// <summary>Whether a source drawn at (<paramref name="x"/>, <paramref name="y"/>) in the draw lies on the tile or
        /// within <paramref name="marginPx"/> of it: the region a tile drawn alone places its stars in.</summary>
        public bool NearTile(double x, double y, int marginPx)
            => x >= OffsetX - marginPx && x < OffsetX + TileSize + marginPx && y >= OffsetY - marginPx && y < OffsetY + TileSize + marginPx;
    }

    /// <summary>The stream a context draw's stars round its tile are drawn from (the tile's own are a tile drawn alone's).</summary>
    private const int ContextStarsStream = 0x27d4eb2f;

    /// <summary>The stream a context draw's faint stars round its tile are drawn from.</summary>
    private const int ContextFaintStream = 0x165667b1;

    /// <summary>The stream the widths (<see cref="Options.StarWidthSpread"/>) of a context draw's stars round its tile are drawn from.</summary>
    private const int ContextWidthStream = 0x4cf5ad43;

    /// <summary>The stream the spikes (R14, <see cref="Options.StarSpikes"/>) of a context draw's saturated stars round its tile
    /// are drawn from; the tile's own stars' spikes are a tile drawn alone's.</summary>
    private const int ContextSpikesStream = 0x61c88647;

    /// <summary>
    /// The stars of a plan over a context draw's whole square that lie off its tile's own region (the tile and
    /// <see cref="InjectionMarginPx"/> round it, where the tile's own plan places its stars), in the draw's coordinates
    /// (the square's origin on the frame at (<paramref name="drawX"/>, <paramref name="drawY"/>)). A lobe goes with the star
    /// before it.
    /// </summary>
    private static InjectedStar[] RoundTheTile(IEnumerable<InjectedStar> stars, ContextDraw context, int drawX, int drawY)
    {
        var kept = new List<InjectedStar>();
        var keep = false;
        foreach (var star in stars)
        {
            var local = star with { X = star.X - drawX, Y = star.Y - drawY };
            if (!star.Lobe)
            {
                keep = !context.NearTile(local.X, local.Y, InjectionMarginPx);
            }
            if (keep)
            {
                kept.Add(local);
            }
        }
        return [.. kept];
    }

    /// <summary>The tile at (<paramref name="x0"/>, <paramref name="y0"/>) of <paramref name="image"/>, a new image of its own.</summary>
    private static Image CutTile(Image image, int x0, int y0, int size)
    {
        var (channels, width, _) = image.Shape;
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var src = image.GetChannelSpan(c);
            var plane = new float[size, size];
            var dst = MemoryMarshal.CreateSpan(ref plane[0, 0], size * size);
            for (var y = 0; y < size; y++)
            {
                src.Slice(((y0 + y) * width) + x0, size).CopyTo(dst.Slice(y * size, size));
            }
            planes[c] = plane;
        }
        return new Image(planes, BitDepth.Float32, image.MaxValue, image.MinValue, image.Pedestal, image.ImageMeta);
    }

    /// <summary>
    /// A draw's context and context plane beside its tile at <paramref name="tilePath"/>: the context of the tile in the
    /// stretched draw <paramref name="stretchedDraw"/> (the values its tile holds), and of the conditioning plane computed as
    /// the draw's own (<see cref="StretchedNoise.Plane"/> of the stretched noise-free level <paramref name="levelStretched"/>
    /// at <paramref name="depthScale"/>) over the part of the draw inside the frame, where a whole frame's plane would be
    /// computed. Both by <see cref="ContextWindow"/>'s rule, so beyond the frame each takes the frame's nearest pixel.
    /// </summary>
    private static void WriteContexts(Image stretchedDraw, Image levelStretched, ContextDraw draw, float[] origMin, double[] balances,
        IReadOnlyList<LinearDegradation.NoiseCalibration> calibrations, double depthScale, string tilePath)
    {
        var channels = stretchedDraw.ChannelCount;
        var side = ContextWindow.Side(draw.ContextPx, draw.ContextDown);
        var n = side * side;
        var context = new float[channels * n];
        for (var c = 0; c < channels; c++)
        {
            ContextWindow.Cut(new ContextSource(stretchedDraw.GetChannelSpan(c), draw.X, draw.Y, draw.Size, draw.Size, draw.FrameWidth, draw.FrameHeight),
                draw.TileX, draw.TileY, draw.TileSize, draw.ContextPx, draw.ContextDown, context.AsSpan(c * n, n));
        }
        WriteHalfFile(context, ContextPathFor(tilePath));

        // The plane over the draw's part inside the frame, so its low-passes meet the frame's edge where a whole frame's do.
        var left = Math.Max(draw.X, 0);
        var top = Math.Max(draw.Y, 0);
        var width = Math.Min(draw.X + draw.Size, draw.FrameWidth) - left;
        var height = Math.Min(draw.Y + draw.Size, draw.FrameHeight) - top;
        var planes = new float[channels][];
        var stretches = new StretchedNoise.ChannelStretch[channels];
        for (var c = 0; c < channels; c++)
        {
            var src = levelStretched.GetChannelSpan(c);
            var cut = new float[width * height];
            for (var y = 0; y < height; y++)
            {
                src.Slice(((top - draw.Y + y) * draw.Size) + left - draw.X, width).CopyTo(cut.AsSpan(y * width, width));
            }
            planes[c] = cut;
            stretches[c] = new StretchedNoise.ChannelStretch(balances[c], origMin[c]);
        }
        var plane = StretchedNoise.Plane(planes, width, height, stretches, calibrations, depthScale);
        var contextPlane = new float[n];
        ContextWindow.Cut(new ContextSource(plane, left, top, width, height, draw.FrameWidth, draw.FrameHeight),
            draw.TileX, draw.TileY, draw.TileSize, draw.ContextPx, draw.ContextDown, contextPlane);
        WritePlaneFile(contextPlane, ContextSigmaPathFor(tilePath));
    }

    /// <summary>Raw little-endian fp16, the tiles' own format, of every value in order.</summary>
    private static void WriteHalfFile(ReadOnlySpan<float> values, string path)
    {
        var halfs = new Half[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            halfs[i] = (Half)values[i];
        }
        File.WriteAllBytes(path, MemoryMarshal.AsBytes<Half>(halfs).ToArray());
    }
}
