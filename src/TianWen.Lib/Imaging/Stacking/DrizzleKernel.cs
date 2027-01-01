using System;
using TianWen.Lib.Geometry;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Maps a source pixel <c>(xSrc, ySrc)</c> to its centre position on the drizzle canvas. Implemented as a
/// struct so the JIT monomorphises + inlines <see cref="Map"/> into the deposit loop -- the per-pixel
/// forward-scatter pays no virtual-call cost. <see cref="AffineMap"/> is the affine (deep-sky / whole-disk)
/// case; the planetary AP-mesh path supplies its own per-pixel displacement-field map.
/// </summary>
internal interface ISourceToCanvas
{
    Vector2 Map(int xSrc, int ySrc);

    /// <summary>
    /// Which columns of the frame's row <paramref name="ySrc"/>, from <paramref name="x0"/> to before <paramref name="x1"/>, <see cref="Map"/> puts between the canvas rows
    /// <paramref name="top"/> and <paramref name="bottom"/>. It may name more of them and never fewer, so a map without a quick answer names them all.
    /// </summary>
    (int From, int Before) Columns(int ySrc, int x0, int x1, float top, float bottom);

    /// <summary>The transform, where <see cref="Map"/> is one: then photosites may be placed as many at once as the processor has lanes (<see cref="DrizzleLanes"/>). Null where each has a way of
    /// its own.</summary>
    Matrix3x2? Transform { get; }
}

/// <summary>The affine source -&gt; canvas map: a single <see cref="Matrix3x2"/> applied per pixel, by the arithmetic that a graphics card can repeat (<see cref="DrizzleMath.placed"/>), which
/// <see cref="Vector2.Transform(Vector2, Matrix3x2)"/> is not: it adds with one rounding where the processor can.</summary>
internal readonly struct AffineMap(Matrix3x2 transform) : ISourceToCanvas
{
    private readonly Vector2 _perX = new(transform.M11, transform.M12);
    private readonly Vector2 _perY = new(transform.M21, transform.M22);
    private readonly Vector2 _offset = transform.Translation;

    /// <inheritdoc/>
    public Matrix3x2? Transform => transform;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector2 Map(int xSrc, int ySrc) => DrizzleMath.placed(xSrc, ySrc, _perX, _perY, _offset);

    /// <inheritdoc/>
    public (int From, int Before) Columns(int ySrc, int x0, int x1, float top, float bottom)
    {
        // The row lies on the canvas as a straight line that comes down by so much with every column.
        var (start, down) = (((double)_perY.Y * ySrc) + _offset.Y, (double)_perX.Y);
        if (!(Math.Abs(down) * (x1 - x0) >= 1))
        {
            // As good as level: all of it or nothing.
            var (left, right) = (start + (down * x0), start + (down * x1));
            return Math.Max(left, right) < top || Math.Min(left, right) > bottom ? (x0, x0) : (x0, x1);
        }
        var (atTop, atBottom) = ((top - start) / down, (bottom - start) / down);
        var from = (int)Math.Clamp(Math.Floor(Math.Min(atTop, atBottom)), x0, x1);
        return (from, (int)Math.Clamp(Math.Ceiling(Math.Max(atTop, atBottom)) + 1, from, x1));
    }
}

/// <summary>
/// Where each colour's drops land relative to where the transform alone puts them, on the canvas (#1993): a frame's
/// <see cref="ChannelShifts"/> on the canvas (<see cref="ChannelShifts.OnCanvas"/>), once per call. <c>default</c> is zero on every
/// colour, and leaves a drop's centre bit for bit, so a deposit that aligns nothing is exactly the deposit it was.
/// </summary>
internal readonly struct ChannelDeltas((Vector2 Delta, float Less) red, (Vector2 Delta, float Less) green, (Vector2 Delta, float Less) blue)
{
    public static ChannelDeltas For(ChannelShifts shifts, Matrix3x2 transform) => shifts.IsZero
        ? default
        : new ChannelDeltas(shifts.OnCanvas(0, transform), shifts.OnCanvas(1, transform), shifts.OnCanvas(2, transform));

    /// <summary>What moves <paramref name="channel"/>: by how far, and by how much smaller it is drawn.</summary>
    public (Vector2 Delta, float Less) this[int channel] => channel switch { 0 => red, 1 => green, _ => blue };

    /// <summary>Where a drop of <paramref name="channel"/> lands that the transform alone puts at <paramref name="p"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector2 Place(int channel, Vector2 p) => channel switch
    {
        0 => DrizzleMath.shifted(p, red.Delta, red.Less),
        1 => DrizzleMath.shifted(p, green.Delta, green.Less),
        _ => DrizzleMath.shifted(p, blue.Delta, blue.Less),
    };

    /// <summary>By how many rows <see cref="Place"/> moves a drop at the most that the transform puts no further than row <paramref name="furthest"/>.</summary>
    public float MostRows(float furthest)
    {
        return MathF.Max(Of(red), MathF.Max(Of(green), Of(blue)));

        float Of((Vector2 Delta, float Less) colour) => MathF.Abs(colour.Delta.Y) + (MathF.Abs(colour.Less) * furthest);
    }
}

/// <summary>
/// Shared forward-projection kernel for the drizzle family of strategies
/// (<see cref="DrizzleStrategy"/>, <see cref="TilePipelinedDrizzleStrategy"/>).
/// Per-frame, iterates a source-pixel rectangle and deposits each valid CFA
/// sample as a <c>pixfrac</c>-sized "drop" onto the per-channel
/// <c>flux</c> / <c>weight</c> planes the caller owns. The accumulator
/// arrays are not necessarily canvas-sized: the caller passes
/// <paramref name="xStart"/>/<paramref name="xEnd"/>/<paramref name="yStart"/>/<paramref name="yEnd"/>
/// to declare the canvas coordinate range the arrays cover. Drops landing
/// outside that range are clipped. This is the single mechanism that lets
/// <see cref="DrizzleStrategy"/> deposit into a full-canvas accumulator
/// and <see cref="TilePipelinedDrizzleStrategy"/> deposit into a strip-
/// local one without the kernel needing to know the difference.
/// </summary>
internal static class DrizzleKernel
{
    /// <summary>
    /// Iterate the <paramref name="sourceRect"/> sub-region of
    /// <paramref name="raw"/> (a 1-channel calibrated Bayer plane) and
    /// forward-project each valid sample onto <paramref name="flux"/> /
    /// <paramref name="weight"/>. Honours <paramref name="badPixelMask"/> via
    /// a per-64-pixel-chunk word fast-path: when the mask word is zero (which
    /// is the common case -- typical sensor hot-pixel rates are 0.02% so
    /// 99.98% of chunks are clean) the per-pixel mask check is skipped
    /// entirely.
    /// </summary>
    /// <param name="raw">Calibrated 1-channel Bayer source frame.</param>
    /// <param name="transform">Source -> canvas affine for this frame.</param>
    /// <param name="pattern">2x2 Bayer pattern in sensor coordinates;
    /// <c>pattern[ySrc &amp; 1, xSrc &amp; 1]</c> selects which output channel
    /// the source pixel feeds.</param>
    /// <param name="halfP">Half the pixfrac drop extent (i.e. <c>pixfrac/2</c>).
    /// At pixfrac=1.0 each drop is a unit cell; smaller pixfrac sharpens
    /// the output at the cost of needing more frames for coverage.</param>
    /// <param name="flux">Per-channel flux accumulator, indexed as
    /// <c>flux[ch][yCanvas - yStart, xCanvas - xStart]</c>. Must be sized
    /// at least <c>(yEnd - yStart) x (xEnd - xStart)</c> per channel.</param>
    /// <param name="weight">Per-channel coverage-weight accumulator, same
    /// shape as <paramref name="flux"/>.</param>
    /// <param name="xStart">Canvas X coordinate the first column of the
    /// accumulators corresponds to.</param>
    /// <param name="xEnd">Canvas X coordinate one past the last column of
    /// the accumulators (exclusive).</param>
    /// <param name="yStart">Canvas Y coordinate the first row of the
    /// accumulators corresponds to.</param>
    /// <param name="yEnd">Canvas Y coordinate one past the last row of the
    /// accumulators (exclusive).</param>
    /// <param name="sourceRect">Sub-rectangle of <paramref name="raw"/> to
    /// iterate. Pre-clamped to source bounds. Pass the whole frame for the
    /// full-canvas drizzle path.</param>
    /// <param name="badPixelMask">Optional hot-pixel mask. Default value
    /// (<c>!hasBadPixelMask</c>) skips the mask check entirely.</param>
    /// <param name="hasBadPixelMask">True iff <paramref name="badPixelMask"/>
    /// is populated. Hoisted out of the inner loop.</param>
    public static void IterateAndDeposit(
        Image raw,
        Matrix3x2 transform,
        int[,] pattern,
        float halfP,
        float[][,] flux,
        float[][,] weight,
        int xStart,
        int xEnd,
        int yStart,
        int yEnd,
        PixelRect sourceRect,
        BitMatrix badPixelMask,
        bool hasBadPixelMask,
        ChannelShifts shifts = default,
        CfaLevel? levelledBy = null,
        DrizzlePlaces? places = null)
        => Deposit(new Part<AlreadyLevel, AffineMap>(raw, new AlreadyLevel(levelledBy), new AffineMap(transform), ChannelDeltas.For(shifts, transform), pattern, halfP, sourceRect, badPixelMask, hasBadPixelMask,
            xStart, xEnd, yStart, yStart, yEnd), flux, weight, places);

    /// <summary>
    /// Generic over the source -&gt; canvas <paramref name="map"/> so the planetary AP-mesh path can
    /// forward-scatter through a per-pixel displacement field while the deep-sky path uses a single affine,
    /// both sharing this one deposit loop. <typeparamref name="TMap"/> is a struct constraint so the JIT
    /// inlines <see cref="ISourceToCanvas.Map"/> with no virtual dispatch. The <see cref="Matrix3x2"/>
    /// overload above is the affine entry point the deep-sky strategies call.
    /// </summary>
    public static void IterateAndDeposit<TMap>(
        Image raw,
        TMap map,
        int[,] pattern,
        float halfP,
        float[][,] flux,
        float[][,] weight,
        int xStart,
        int xEnd,
        int yStart,
        int yEnd,
        PixelRect sourceRect,
        BitMatrix badPixelMask,
        bool hasBadPixelMask)
        where TMap : struct, ISourceToCanvas
        => Deposit(new Part<AlreadyLevel, TMap>(raw, default, map, default, pattern, halfP, sourceRect, badPixelMask, hasBadPixelMask, xStart, xEnd, yStart, yStart, yEnd), flux, weight);

    /// <summary>
    /// The statistics pass of a REJECTING drizzle: deposits exactly as <see cref="IterateAndDeposit(Image, Matrix3x2, int[,], float, float[][,], float[][,], int, int, int, int, PixelRect, BitMatrix, bool)"/>
    /// does, and also accumulates each cell's area-weighted sum of squares, so the clipped pass can
    /// read every cell's mean and spread. See <see cref="DrizzleMoments"/>.
    /// </summary>
    public static void IterateAndAccumulateMoments(
        Image raw,
        Matrix3x2 transform,
        int[,] pattern,
        float halfP,
        DrizzleMoments moments,
        int xStart,
        int xEnd,
        int yStart,
        int yEnd,
        PixelRect sourceRect,
        BitMatrix badPixelMask,
        bool hasBadPixelMask,
        ChannelShifts shifts = default,
        CfaLevel? levelledBy = null)
        => Deposit(new Part<AlreadyLevel, AffineMap>(raw, new AlreadyLevel(levelledBy), new AffineMap(transform), ChannelDeltas.For(shifts, transform), pattern, halfP, sourceRect, badPixelMask, hasBadPixelMask,
            xStart, xEnd, yStart, yStart, yEnd), moments);

    /// <summary>
    /// The deposit pass of a REJECTING drizzle: every sample is tested, per cell it lands in, against
    /// that cell's statistics from <paramref name="moments"/> with the sample's OWN contribution taken
    /// out, and deposited into <paramref name="flux"/> / <paramref name="weight"/> only if it passes.
    /// See <see cref="DrizzleClip"/> for why the test leaves the sample out, and where it leaves out all of its frame: <paramref name="others"/> is then what the rest gave.
    /// </summary>
    /// <returns>How many (sample, cell) deposits were rejected, and how many were judged in all.</returns>
    public static (long Rejected, long Total) IterateAndDepositClipped(
        Image raw,
        Matrix3x2 transform,
        int[,] pattern,
        float halfP,
        DrizzleMoments moments,
        DrizzleClip clip,
        float[][,] flux,
        float[][,] weight,
        int xStart,
        int xEnd,
        int yStart,
        int yEnd,
        PixelRect sourceRect,
        BitMatrix badPixelMask,
        bool hasBadPixelMask,
        DrizzleScatter? scatter = null,
        ChannelShifts shifts = default,
        DrizzleMoments? others = null,
        CfaLevel? levelledBy = null,
        DrizzlePlaces? places = null)
        => Deposit(new Part<AlreadyLevel, AffineMap>(raw, new AlreadyLevel(levelledBy), new AffineMap(transform), ChannelDeltas.For(shifts, transform), pattern, halfP, sourceRect, badPixelMask, hasBadPixelMask,
            xStart, xEnd, yStart, yStart, yEnd), moments, clip, flux, weight, scatter, others, places);

    /// <summary>
    /// A part of a frame on its way to the canvas: the photosites of <paramref name="Source"/>, on the level that <paramref name="Level"/> puts them on, where <paramref name="Map"/> and
    /// <paramref name="Deltas"/> put them. The accumulators' origin is (<paramref name="XStart"/>, <paramref name="YStart"/>); cells are written only in rows
    /// [<paramref name="ClampY0"/>, <paramref name="ClampY1"/>), which is the whole accumulator for a serial deposit and one worker's strip for a parallel one (<see cref="ForEachStrip"/>).
    /// </summary>
    internal readonly record struct Part<TLevel, TMap>(
        Image Raw, TLevel Level, TMap Map, ChannelDeltas Deltas, int[,] Pattern, float HalfP, PixelRect Source, BitMatrix BadPixelMask, bool HasBadPixelMask,
        int XStart, int XEnd, int YStart, int ClampY0, int ClampY1)
        where TLevel : struct, IDropLevel
        where TMap : struct, ISourceToCanvas;

    /// <summary>The plain deposit of a part of a frame, colour after colour.</summary>
    internal static void Deposit<TLevel, TMap>(in Part<TLevel, TMap> part, float[][,] flux, float[][,] weight, DrizzlePlaces? places = null)
        where TLevel : struct, IDropLevel
        where TMap : struct, ISourceToCanvas
    {
        for (var c = 0; c < flux.Length; c++)
        {
            Iterate(part, c, new FluxWeightSink(flux, weight, places, c));
        }
    }

    /// <summary>The same for the statistics pass.</summary>
    internal static void Deposit<TLevel, TMap>(in Part<TLevel, TMap> part, DrizzleMoments moments)
        where TLevel : struct, IDropLevel
        where TMap : struct, ISourceToCanvas
    {
        for (var c = 0; c < moments.Sum.Length; c++)
        {
            Iterate(part, c, new MomentsSink(moments, c));
        }
    }

    /// <summary>The same for the clipped deposit, with how many contributions it left out and how many there were.</summary>
    internal static (long Rejected, long Total) Deposit<TLevel, TMap>(
        in Part<TLevel, TMap> part, DrizzleMoments moments, DrizzleClip clip, float[][,] flux, float[][,] weight, DrizzleScatter? scatter, DrizzleMoments? others = null, DrizzlePlaces? places = null)
        where TLevel : struct, IDropLevel
        where TMap : struct, ISourceToCanvas
    {
        if (clip.WithNeighbours == (others is null))
        {
            throw new ArgumentException("A cell that is judged with its neighbours is judged by what the other frames gave them, and any other by all sums.", nameof(others));
        }
        Span<long> counts = [0, 0];
        for (var c = 0; c < flux.Length; c++)
        {
            Iterate(part, c, new ClippedSink(moments, clip, others, flux, weight, counts, scatter, places, c));
        }
        return (counts[0], counts[1]);
    }

    /// <summary>Canvas rows one worker owns in a parallel deposit (<see cref="ForEachStrip"/>). Small
    /// enough that a 3,000-row canvas splits into about fifty strips for sixteen cores, large enough that
    /// the rows a strip's source rectangle shares with its neighbours (its halo) cost a few percent.</summary>
    internal const int ParallelStripRows = 64;

    /// <summary>
    /// <see cref="IterateAndDeposit(Image, Matrix3x2, int[,], float, float[][,], float[][,], int, int, int, int, PixelRect, BitMatrix, bool)"/>
    /// over the whole frame into full-canvas accumulators, split across canvas strips in parallel.
    /// Bit-identical to the serial deposit (see <see cref="ForEachStrip"/>).
    /// </summary>
    public static void IterateAndDepositParallel(
        Image raw, Matrix3x2 transform, int[,] pattern, float halfP,
        float[][,] flux, float[][,] weight, int canvasW, int canvasH,
        BitMatrix badPixelMask, bool hasBadPixelMask, ChannelShifts shifts = default, DrizzlePlaces? places = null)
        => IterateAndDepositParallel(raw, default(AlreadyLevel), LightPatches.InOnePiece(raw.Width, raw.Height, transform), pattern, halfP, flux, weight, canvasW, canvasH, badPixelMask, hasBadPixelMask, shifts,
            places);

    /// <summary>The same of a frame that lies on the canvas in one piece or bent, and whose photosites come onto the stack's <paramref name="level"/> as they are deposited.</summary>
    public static void IterateAndDepositParallel<TLevel>(
        Image raw, TLevel level, LightPatches patches, int[,] pattern, float halfP,
        float[][,] flux, float[][,] weight, int canvasW, int canvasH,
        BitMatrix badPixelMask, bool hasBadPixelMask, ChannelShifts shifts = default, DrizzlePlaces? places = null)
        where TLevel : struct, IDropLevel
    {
        ForEachPart(raw, patches, canvasW, canvasH, shifts, (map, deltas, y0, y1, source) =>
            Deposit(new Part<TLevel, AffineMap>(raw, level, map, deltas, pattern, halfP, source, badPixelMask, hasBadPixelMask, 0, canvasW, 0, y0, y1), flux, weight, places));
    }

    /// <summary>The statistics pass of a rejecting drizzle, in parallel strips; bit-identical to
    /// <see cref="IterateAndAccumulateMoments"/> over the whole canvas.</summary>
    public static void IterateAndAccumulateMomentsParallel(
        Image raw, Matrix3x2 transform, int[,] pattern, float halfP,
        DrizzleMoments moments, int canvasW, int canvasH,
        BitMatrix badPixelMask, bool hasBadPixelMask, ChannelShifts shifts = default)
        => IterateAndAccumulateMomentsParallel(raw, default(AlreadyLevel), LightPatches.InOnePiece(raw.Width, raw.Height, transform), pattern, halfP, moments, canvasW, canvasH, badPixelMask, hasBadPixelMask, shifts);

    /// <summary>The same of a frame that lies on the canvas in one piece or bent, and whose photosites come onto the stack's <paramref name="level"/> as they are deposited.</summary>
    public static void IterateAndAccumulateMomentsParallel<TLevel>(
        Image raw, TLevel level, LightPatches patches, int[,] pattern, float halfP,
        DrizzleMoments moments, int canvasW, int canvasH,
        BitMatrix badPixelMask, bool hasBadPixelMask, ChannelShifts shifts = default)
        where TLevel : struct, IDropLevel
    {
        ForEachPart(raw, patches, canvasW, canvasH, shifts, (map, deltas, y0, y1, source) =>
            Deposit(new Part<TLevel, AffineMap>(raw, level, map, deltas, pattern, halfP, source, badPixelMask, hasBadPixelMask, 0, canvasW, 0, y0, y1), moments));
    }

    /// <summary>The clipped deposit of a rejecting drizzle, in parallel strips; bit-identical to
    /// <see cref="IterateAndDepositClipped"/> over the whole canvas, counts included.</summary>
    public static (long Rejected, long Total) IterateAndDepositClippedParallel(
        Image raw, Matrix3x2 transform, int[,] pattern, float halfP,
        DrizzleMoments moments, DrizzleClip clip, float[][,] flux, float[][,] weight, int canvasW, int canvasH,
        BitMatrix badPixelMask, bool hasBadPixelMask, DrizzleScatter? scatter = null, ChannelShifts shifts = default, DrizzleMoments? others = null, DrizzlePlaces? places = null)
        => IterateAndDepositClippedParallel(raw, default(AlreadyLevel), LightPatches.InOnePiece(raw.Width, raw.Height, transform), pattern, halfP, moments, clip, flux, weight, canvasW, canvasH,
            badPixelMask, hasBadPixelMask, scatter, shifts, others, places);

    /// <summary>The same of a frame that lies on the canvas in one piece or bent, and whose photosites come onto the stack's <paramref name="level"/> as they are deposited.</summary>
    public static (long Rejected, long Total) IterateAndDepositClippedParallel<TLevel>(
        Image raw, TLevel level, LightPatches patches, int[,] pattern, float halfP,
        DrizzleMoments moments, DrizzleClip clip, float[][,] flux, float[][,] weight, int canvasW, int canvasH,
        BitMatrix badPixelMask, bool hasBadPixelMask, DrizzleScatter? scatter = null, ChannelShifts shifts = default, DrizzleMoments? others = null, DrizzlePlaces? places = null)
        where TLevel : struct, IDropLevel
    {
        long rejected = 0, total = 0;
        ForEachPart(raw, patches, canvasW, canvasH, shifts, (map, deltas, y0, y1, source) =>
        {
            // Per part: a counter shared between workers would be a race, not a count.
            var (left, judged) = Deposit(new Part<TLevel, AffineMap>(raw, level, map, deltas, pattern, halfP, source, badPixelMask, hasBadPixelMask, 0, canvasW, 0, y0, y1),
                moments, clip, flux, weight, scatter, others, places);
            Interlocked.Add(ref rejected, left);
            Interlocked.Add(ref total, judged);
        });
        return (rejected, total);
    }

    /// <summary>What deposits a part of a frame: where <paramref name="map"/> and <paramref name="deltas"/> put its photosites, the rows of the canvas that are this worker's, and which photosites.</summary>
    private delegate void DepositPart(AffineMap map, ChannelDeltas deltas, int clampY0, int clampY1, PixelRect source);

    /// <summary>
    /// Runs <paramref name="body"/> for every part of the frame, several at a time: for each of <paramref name="patches"/> of a frame that lies bent, turn after turn
    /// (<see cref="LightPatches.Turns"/>: no two of a turn reach one cell), and for each strip of the canvas (<see cref="ForEachStrip"/>) of one that lies there in one piece.
    /// </summary>
    private static void ForEachPart(Image raw, LightPatches patches, int canvasW, int canvasH, ChannelShifts shifts, DepositPart body)
    {
        if (patches.Turns is [[var all]])
        {
            var (map, deltas) = (new AffineMap(all.ToCanvas), ChannelDeltas.For(shifts, all.ToCanvas));
            ForEachStrip(raw, all.ToCanvas, canvasW, canvasH, shifts, (y0, y1, source) => body(map, deltas, y0, y1, source));
            return;
        }
        foreach (var turn in patches.Turns)
        {
            Parallel.For(0, turn.Length, i =>
            {
                var (part, toCanvas) = turn[i];
                body(new AffineMap(toCanvas), ChannelDeltas.For(shifts, toCanvas), 0, canvasH, part);
            });
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> once per canvas strip of <see cref="ParallelStripRows"/> rows, in
    /// parallel, handing it the strip's rows and the source rectangle that can reach them.
    /// </summary>
    /// <remarks>
    /// <para><b>Race-free by ownership:</b> a strip writes only its own rows (the deposit's row clamp),
    /// so no cell is ever written by two workers, and the source rectangle is widened by a halo so every
    /// photosite whose drop reaches the strip is inside it. A drop straddling two strips is iterated by
    /// both, and each deposits only its own part.</para>
    /// <para><b>Bit-identical to the serial deposit:</b> a cell's contributions arrive in row-major
    /// source order either way (the strip visits a sub-rectangle of the frame in the same order), so
    /// every cell's float sums are formed in the same order and round the same.</para>
    /// </remarks>
    private static void ForEachStrip(Image raw, Matrix3x2 transform, int canvasW, int canvasH, ChannelShifts shifts, Action<int, int, PixelRect> body)
    {
        var halo = StripProjectionHalo(transform, shifts);
        var strips = (canvasH + ParallelStripRows - 1) / ParallelStripRows;
        Parallel.For(0, strips, s =>
        {
            var y0 = s * ParallelStripRows;
            var y1 = Math.Min(canvasH, y0 + ParallelStripRows);
            var source = CanvasGeometry.ProjectCanvasRectToSourceRect(
                new PixelRect(0, y0, canvasW, y1 - y0), transform, raw.Width, raw.Height, halo);
            if (source.Width > 0 && source.Height > 0)
            {
                body(y0, y1, source);
            }
        });
    }

    /// <summary>
    /// Source pixels to widen a strip's projected rectangle by. A drop that reaches a strip has its
    /// centre at most one canvas pixel outside it (a drop is at most one cell wide), which is
    /// 1 / sigma source pixels along the transform's shortest direction, sigma its smallest singular
    /// value. Twice that, and never under the two the tile-pipelined drizzle uses; a degenerate
    /// transform takes the whole frame.
    /// </summary>
    internal static int StripProjectionHalo(Matrix3x2 transform, ChannelShifts shifts)
    {
        // A colour's drops sit its shift (in SOURCE pixels, #1993) from where the transform puts them, so a photosite
        // whose drop reaches the strip can lie that much further out than the transform alone says: widen by the longest.
        var halo = StripProjectionHalo(transform);
        return halo >= int.MaxValue / 4 ? halo : halo + (int)MathF.Ceiling(shifts.MaxLength);
    }

    internal static int StripProjectionHalo(Matrix3x2 transform)
    {
        var a = transform.M11;
        var b = transform.M12;
        var c = transform.M21;
        var d = transform.M22;
        var squares = (a * a) + (b * b) + (c * c) + (d * d);
        var det = MathF.Abs((a * d) - (b * c));
        var disc = MathF.Sqrt(MathF.Max(0f, (squares * squares) - (4f * det * det)));
        var sigmaMin = MathF.Sqrt(MathF.Max(0f, (squares - disc) / 2f));
        return sigmaMin <= 1e-3f ? int.MaxValue / 4 : Math.Max(2, (int)MathF.Ceiling(2f / sigmaMin));
    }

    /// <summary>
    /// The deposit loop, for ONE colour of <paramref name="part"/>.
    /// </summary>
    /// <remarks>
    /// Source pixels are visited row-major over the part, so any one cell receives
    /// its contributions in the same order whichever sub-rectangle of the frame contains all of them:
    /// that is what makes a parallel deposit bit-identical to a serial one. Each source row is read as
    /// one span, resolved once per call, rather than through the image's per-sample indexer.
    /// <para>Of each row only the columns that can reach the rows of the clamp are visited (<see cref="ISourceToCanvas.Columns"/>). The rectangle around a strip is far taller than the strip
    /// where the frame lies turned: 64 rows of a frame 3008 px wide become 222 at 3 degrees and 2,172 at 45, and until 2026-12-30 every strip went through all of
    /// them, 3.5 and 34 times its photosites.</para>
    /// <para><b>One colour at a time</b>, for each has planes of its own: the order in which a cell gets its contributions is still the frame's. A row of a mosaic holds two colours, and a clipped
    /// deposit reaches into eleven planes for each, twenty-two places in memory that move on together: more than a processor follows, and more than its own cache holds.</para>
    /// <para><b>And as many photosites at once as the processor has lanes</b> where their drops lie side by side (<see cref="DepositLanes"/>), which is nearly everywhere in a frame that lies
    /// straight on the canvas, or upside down as after a meridian flip.</para>
    /// </remarks>
    private static void Iterate<TLevel, TMap, TSink>(in Part<TLevel, TMap> part, int channel, TSink sink)
        where TLevel : struct, IDropLevel
        where TMap : struct, ISourceToCanvas
        where TSink : struct, IDropSink, allows ref struct
    {
        var (raw, level, map, deltas, pattern, halfP, sourceRect, badPixelMask, hasBadPixelMask, xStart, xEnd, yStart, clampY0, clampY1) = part;
        if (xEnd - xStart > sink.Width)
        {
            throw new ArgumentException($"The canvas's columns {xStart} to {xEnd} do not fit into planes {sink.Width} cells wide.", nameof(part));
        }
        var srcX0 = sourceRect.X;
        var srcX1 = sourceRect.X + sourceRect.Width;
        var srcY0 = sourceRect.Y;
        var srcY1 = sourceRect.Y + sourceRect.Height;
        var plane = raw.GetChannelSpan(0);
        var width = raw.Width;
        // How far off the clamp's rows a photosite may be put that still reaches them: half a drop and half a cell, what its colour moves, and a pixel over for the rounding.
        var reach = halfP + 1.5f + deltas.MostRows(MathF.Max(Math.Abs(clampY0), Math.Abs(clampY1)) + 16f);
        var colour = deltas[channel];
        var lanes = map.Transform is { } transform && LanePlacing.Suits(transform) ? new LanePlacing(transform, colour) : default;

        for (var ySrc = srcY0; ySrc < srcY1; ySrc++)
        {
            var (even, odd) = (pattern[ySrc & 1, 0] == channel, pattern[ySrc & 1, 1] == channel);
            if (!even && !odd) continue;
            // A colour of a mosaic stands in every second column of its rows; a frame without a mosaic is all one colour.
            var step = even && odd ? 1 : 2;
            var (xSrc, before) = map.Columns(ySrc, srcX0, srcX1, clampY0 - reach, clampY1 + reach);
            if (step == 2 && (xSrc & 1) != (odd ? 1 : 0)) xSrc++;
            var row = plane.Slice(ySrc * width, width);
            var rowPlace = (ySrc & 1) << 1;
            // From the first of those that the lanes take at once to the last.
            var columns = lanes.Suitable && step == 2 ? DrizzleLanes.Columns - 1 : int.MaxValue;
            var down = lanes.Suitable ? lanes.Down(ySrc) : default;
            while (xSrc < before)
            {
                // 64-wide horizontal chunk -- aligned to word boundary so a
                // single GetWord covers all 64 mask bits at once. ChunkEnd
                // is the next word boundary or the end of the columns,
                // whichever comes first.
                var chunkEnd = Math.Min(((xSrc >> 6) + 1) << 6, before);
                var maskWord = hasBadPixelMask ? badPixelMask.GetWord(ySrc, xSrc >> 6) : 0UL;
                // How far the photosites go one by one: to where the lanes may try again.
                var single = xSrc;
                while (xSrc < chunkEnd)
                {
                    if (xSrc >= single && columns <= chunkEnd - xSrc)
                    {
                        if (((maskWord >> (xSrc & 63)) & LanePlacing.EverySecondColumn) == 0UL
                            && DepositLanes(row.Slice(xSrc, columns), xSrc, down, lanes, level, rowPlace | (xSrc & 1), halfP, sink, xStart, xEnd, yStart, clampY0, clampY1))
                        {
                            xSrc += DrizzleLanes.Columns;
                            continue;
                        }
                        single = xSrc + DrizzleLanes.Columns;
                    }
                    var v = row[xSrc];
                    if ((maskWord & (1UL << (xSrc & 63))) == 0UL && !float.IsNaN(v))
                    {
                        DepositOne(v, level, rowPlace | (xSrc & 1), colour, xSrc, ySrc, map, halfP, sink, xStart, xEnd, yStart, clampY0, clampY1);
                    }
                    xSrc += step;
                }
            }
        }
    }

    /// <summary>
    /// Forward-project a single source pixel and deposit its area-weighted
    /// share into each canvas cell its drop covers. Coordinate convention
    /// matches <c>Image.SubpixelValue</c> / <c>WarpToReferenceGridAsync</c>:
    /// canvas cell at index <c>(xc, yc)</c> is centered on position
    /// <c>(xc, yc)</c> and occupies <c>[xc-0.5, xc+0.5] x [yc-0.5, yc+0.5]</c>.
    /// A previous version of this kernel mixed half-pixel-shift conventions
    /// and produced dumbbell-shaped stars in combined meridian-flip drizzle
    /// output -- keep this path strictly consistent with the warp path or
    /// the per-frame rotation residuals will reappear as visible artifacts.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DepositOne<TLevel, TMap, TSink>(
        float value, TLevel level, int place, (Vector2 Delta, float Less) colour, int xSrc, int ySrc,
        TMap map, float halfP,
        TSink sink,
        int xStart, int xEnd, int yStart, int clampY0, int clampY1)
        where TLevel : struct, IDropLevel
        where TMap : struct, ISourceToCanvas
        where TSink : struct, IDropSink, allows ref struct
    {
        var p = DrizzleMath.shifted(map.Map(xSrc, ySrc), colour.Delta, colour.Less);
        var xLo = p.X - halfP;
        var xHi = p.X + halfP;
        var yLo = p.Y - halfP;
        var yHi = p.Y + halfP;

        // Loop bounds: cell index i overlaps the drop iff
        //   i - 0.5 < xHi and i + 0.5 > xLo,
        // i.e. floor(xLo + 0.5) <= i <= ceil(xHi - 0.5).
        // Clamp to the [xStart, xEnd) x [yStart, yEnd) accumulator range
        // (full canvas for the streaming drizzle, strip-local for tiled).
        var x0 = Math.Max(xStart, DrizzleMath.firstCell(xLo));
        var x1 = Math.Min(xEnd - 1, DrizzleMath.lastCell(xHi));
        var y0 = Math.Max(clampY0, DrizzleMath.firstCell(yLo));
        var y1 = Math.Min(clampY1 - 1, DrizzleMath.lastCell(yHi));
        if (x1 < x0 || y1 < y0) return;
        var v = level.Of(value, place, p);
        var counts = level.Counts(place);

        for (var yc = y0; yc <= y1; yc++)
        {
            var dy = DrizzleMath.covered(yLo, yHi, yc);
            if (dy <= 0f) continue;
            var down = p.Y - yc;
            var first = ((yc - yStart) * sink.Width) - xStart;
            for (var xc = x0; xc <= x1; xc++)
            {
                var dx = DrizzleMath.covered(xLo, xHi, xc);
                if (dx <= 0f) continue;
                sink.Add(first + xc, v, dx * dy * counts, p.X - xc, down);
            }
        }
    }

    /// <summary>
    /// <see cref="DepositOne"/> for as many photosites of one colour in one row as the processor has lanes: every second value of <paramref name="columns"/>, the first in column
    /// <paramref name="xSrc"/>. <b>Only where their drops lie side by side</b>: each reaches at most two cells of a row and the next one's begin two cells further on, so together they reach twice as
    /// many cells in a row as there are lanes, and each cell has one of them. Where that is not so it says no and has done nothing, and they go one by one: at the canvas's edge, where a rounding
    /// falls the other way, at a photosite without a value.
    /// </summary>
    /// <remarks>The sums are the same to the bit: each cell gets from the same photosite what it got, by the same operations (<see cref="DrizzleLanes"/>), and none gets two of these.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DepositLanes<TLevel, TSink>(
        ReadOnlySpan<float> columns, int xSrc, Vector2 down, in LanePlacing placing, TLevel level, int place, float halfP,
        TSink sink,
        int xStart, int xEnd, int yStart, int clampY0, int clampY1)
        where TLevel : struct, IDropLevel
        where TSink : struct, IDropSink, allows ref struct
    {
        var values = EverySecond.Lanes(ref MemoryMarshal.GetReference(columns));
        if (!Vector.EqualsAll(values, values)) return false;
        var (x, y) = placing.Place(xSrc, down);
        var half = new Vector<float>(halfP);
        var (xLo, xHi, yLo, yHi) = (x - half, x + half, y - half, y + half);

        var left = DrizzleLanes.FirstCell(xLo);
        var right = left + Vector<float>.One;
        var x0 = left.ToScalar();
        if (!Vector.EqualsAll(left, new Vector<float>(x0) + DrizzleLanes.EverySecondOne) || Vector.GreaterThanAny(DrizzleLanes.LastCell(xHi), right)) return false;
        if (x0 < xStart || x0 + (2 * Vector<float>.Count) > xEnd) return false;

        // They lie on a straight line, so the first or the last of them is the highest, and the other the lowest; but for a rounding, which is asked for.
        var (top, bottom) = (DrizzleLanes.FirstCell(yLo), DrizzleLanes.LastCell(yHi));
        var highest = MathF.Min(top.ToScalar(), top.GetElement(Vector<float>.Count - 1));
        var lowest = MathF.Max(bottom.ToScalar(), bottom.GetElement(Vector<float>.Count - 1));
        if (Vector.LessThanAny(top, new Vector<float>(highest)) || Vector.GreaterThanAny(bottom, new Vector<float>(lowest))) return false;
        var y0 = Math.Max(clampY0, (int)highest);
        var y1 = Math.Min(clampY1 - 1, (int)lowest);
        if (y1 < y0) return true;
        if (!level.TryOf(placing.Turned(values), place, x, y, out var v)) return false;

        var (inLeft, inRight) = (DrizzleLanes.Covered(xLo, xHi, left), DrizzleLanes.Covered(xLo, xHi, right));
        var (hasLeft, hasRight) = (DrizzleLanes.Over(inLeft, Vector<float>.Zero), DrizzleLanes.Over(inRight, Vector<float>.Zero));
        var (v1, v2) = EverySecond.InTurn(v, v);
        var (across1, across2) = EverySecond.InTurn(x - left, x - right);
        var counts = new Vector<float>(level.Counts(place));
        for (var yc = y0; yc <= y1; yc++)
        {
            var row = new Vector<float>(yc);
            var dy = DrizzleLanes.Covered(yLo, yHi, row);
            // One by one, a photosite never asks about a row before its first or after its last, though by a rounding its drop may cover a sliver of it.
            var has = DrizzleLanes.Over(dy, Vector<float>.Zero) & DrizzleLanes.NotOver(top, row) & DrizzleLanes.NotOver(row, bottom);
            if (DrizzleLanes.Nowhere(has)) continue;
            var (area1, area2) = EverySecond.InTurn(inLeft * dy * counts, inRight * dy * counts);
            var (touched1, touched2) = EverySecond.InTurn(has & hasLeft, has & hasRight);
            var (down1, down2) = EverySecond.InTurn(y - row, y - row);
            var first = ((yc - yStart) * sink.Width) + (int)x0 - xStart;
            sink.Add(first, v1, area1, across1, down1, touched1);
            sink.Add(first + Vector<float>.Count, v2, area2, across2, down2, touched2);
        }
        return true;
    }

    /// <summary>Where a transform puts as many photosites of one colour in one row as the processor has lanes, always from left to right on the canvas.</summary>
    private readonly struct LanePlacing(Matrix3x2 transform, (Vector2 Delta, float Less) colour)
    {
        private readonly Vector2 _perX = new(transform.M11, transform.M12);
        private readonly Vector2 _perY = new(transform.M21, transform.M22);
        private readonly Vector2 _offset = transform.Translation;
        private readonly Vector<float> _steps = transform.M11 < 0f ? new Vector<float>(DrizzleLanes.Columns - 2f) - DrizzleLanes.EverySecondOne : DrizzleLanes.EverySecondOne;

        /// <summary>A bit for each photosite that they take, from the first one's.</summary>
        public static ulong EverySecondColumn => 0x5555_5555_5555_5555UL >> (64 - DrizzleLanes.Columns);

        /// <summary>Whether there is a transform that suits.</summary>
        public bool Suitable { get; } = true;

        /// <summary>
        /// Whether <paramref name="transform"/> leaves neighbours nearly as far apart on the canvas as they are in the frame, and in nearly one row. Any other one's drops seldom lie side by side,
        /// and asking them costs more than it saves.
        /// </summary>
        public static bool Suits(Matrix3x2 transform)
            => DrizzleLanes.AreThere && MathF.Abs(MathF.Abs(transform.M11) - 1f) <= 0.02f && MathF.Abs(transform.M12) * DrizzleLanes.Columns <= 3f;

        /// <summary>What the row <paramref name="ySrc"/> adds to the place of all its photosites.</summary>
        public Vector2 Down(int ySrc) => ShaderWords.product(_perY, ySrc);

        /// <summary>Where they land, the first of them in the column <paramref name="xSrc"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public (Vector<float> X, Vector<float> Y) Place(int xSrc, Vector2 down)
        {
            var x = new Vector<float>(xSrc) + _steps;
            return (DrizzleLanes.Shifted(DrizzleLanes.Placed(x, _perX.X, down.X, _offset.X), colour.Delta.X, colour.Less),
                DrizzleLanes.Shifted(DrizzleLanes.Placed(x, _perX.Y, down.Y, _offset.Y), colour.Delta.Y, colour.Less));
        }

        /// <summary>Their <paramref name="values"/> in that order.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<float> Turned(Vector<float> values) => _perX.X < 0f ? EverySecond.Backwards(values) : values;
    }

    /// <summary>
    /// Final pass: <c>master = (flux / weight) * invMaxValue</c>, with NaN
    /// where coverage is zero. Mutates <paramref name="flux"/> in place
    /// (the caller hands the buffer over and treats the result as the
    /// master). <paramref name="weight"/> stays as the coverage map.
    /// Returns the number of cells that had non-zero coverage so the
    /// caller can build the rejection-rate diagnostic.
    /// </summary>
    /// <param name="flux">Per-channel flux accumulator -- on return, holds
    /// the normalised master pixels.</param>
    /// <param name="weight">Per-channel coverage weight accumulator. Read-
    /// only here.</param>
    /// <param name="invMaxValue"><c>1 / sourceMaxValue</c> so the master
    /// lands in <c>[0, 1]</c> -- matches the Integrator's per-frame
    /// normalization output so <c>MasterPostProcessor</c>'s MaxValue=1.0
    /// fix-up and <c>Image.Histogram</c>'s MaxValue&lt;=1.0 branch both see
    /// a self-consistent (range, label) pair.</param>
    /// <param name="height">Accumulator rows.</param>
    /// <param name="width">Accumulator columns.</param>
    public static long FinaliseDivide(float[][,] flux, float[][,] weight, float invMaxValue, int height, int width)
    {
        long coveredCells = 0;
        for (var c = 0; c < flux.Length; c++)
        {
            var f = flux[c];
            var w = weight[c];
            Parallel.For(0, height, () => 0L,
                (y, _, covered) => covered + DivideRow(
                    MemoryMarshal.CreateSpan(ref f[y, 0], width),
                    MemoryMarshal.CreateReadOnlySpan(ref w[y, 0], width),
                    invMaxValue),
                covered => Interlocked.Add(ref coveredCells, covered));
        }
        return coveredCells;
    }

    /// <summary>
    /// One row of <see cref="FinaliseDivide"/>: <c>flux / weight * invMax</c> where weight is positive,
    /// NaN elsewhere, returning the covered count. Vectorised with the same two float operations, in
    /// the same order, as the scalar tail, so every lane rounds exactly as the scalar cell would.
    /// </summary>
    private static long DivideRow(Span<float> flux, ReadOnlySpan<float> weight, float invMax)
    {
        long covered = 0;
        var i = 0;
        if (Vector.IsHardwareAccelerated && flux.Length >= Vector<float>.Count)
        {
            var lanes = Vector<float>.Count;
            var scale = new Vector<float>(invMax);
            var nan = new Vector<float>(float.NaN);
            ref var f0 = ref MemoryMarshal.GetReference(flux);
            ref var w0 = ref MemoryMarshal.GetReference(weight);
            for (; i <= flux.Length - lanes; i += lanes)
            {
                var wv = Vector.LoadUnsafe(ref w0, (nuint)i);
                var fv = Vector.LoadUnsafe(ref f0, (nuint)i);
                var has = Vector.GreaterThan(wv, Vector<float>.Zero);
                Vector.ConditionalSelect(has, fv / wv * scale, nan).StoreUnsafe(ref f0, (nuint)i);
                // A true lane is all ones, which is -1 as an int.
                covered -= Vector.Sum(has);
            }
        }

        for (; i < flux.Length; i++)
        {
            var wv = weight[i];
            if (wv > 0f)
            {
                flux[i] = flux[i] / wv * invMax;
                covered++;
            }
            else
            {
                flux[i] = float.NaN;
            }
        }
        return covered;
    }
}
