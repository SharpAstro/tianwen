using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// Header-only handle to a FITS frame on disk. A single instance holds path,
/// shape, bit depth, and the parsed <see cref="ImageMeta"/>; a few hundred
/// bytes of state, no pixel data. Folder enumerations carry only these
/// records around, so a 1000-frame scan stays comfortably in cache.
/// </summary>
/// <param name="Path">Absolute path to the FITS file on disk.</param>
/// <param name="Width">Image width in pixels.</param>
/// <param name="Height">Image height in pixels.</param>
/// <param name="ChannelCount">Number of channel planes (1 for mono / Bayer, 3 for true RGB).</param>
/// <param name="BitDepth">Pixel bit depth as read from the FITS BITPIX header.</param>
/// <param name="Meta">Parsed <see cref="ImageMeta"/>; frame type, exposure,
/// filter, sensor type, temperature, etc. All FITS header reads needed by the
/// stacking pipeline are routed through this field.</param>
/// <param name="StackedFrameCount">How many frames the file integrates, from the count card its
/// producer writes (<c>STACK_N</c> ours, <c>NUMFRAME</c> Astro Pixel Processor's, <c>LUM_CNT</c>
/// ASTAP's), or 0 when it carries none. Non-zero marks the file as a stacking product; these must be
/// filtered out at scan time when they sit alongside lights, otherwise they get treated as fresh
/// frames and pollute the next run's groups. Ask <see cref="IsIntegration"/>, which also knows a
/// live stack that states no count.</param>
public sealed record FrameInfo(
    string Path,
    int Width,
    int Height,
    int ChannelCount,
    BitDepth BitDepth,
    ImageMeta Meta,
    int StackedFrameCount = 0)
{
    /// <summary>Convenience accessor: <c>Meta.FrameType</c>.</summary>
    public FrameType FrameType => Meta.FrameType;

    /// <summary>
    /// A copy of this file on a faster disk that the pixels are READ from, or null to read
    /// <see cref="Path"/> itself (<c>SessionStager</c>, the dataset bake's scratch staging).
    /// </summary>
    /// <remarks>
    /// Only the read is redirected. <see cref="Path"/> stays the archive file, because it is the
    /// frame's identity: session ids, ledgers, fingerprints, manifests and every store name the frame
    /// by it, and a staged copy lives in a scratch directory that is deleted when its session ends.
    /// </remarks>
    public string? StagedPath { get; init; }

    /// <summary>The file the pixels are read from: the staged copy when there is one.</summary>
    public string ReadPath => StagedPath ?? Path;

    /// <summary>
    /// A SharpCap live stack: its <c>EXPTIME</c> is the accumulated exposure of many subs, which it
    /// marks only by a <c>SUBEXP</c> card well under it, and it states no count
    /// (<c>Image.ReadIsLiveStack</c>).
    /// </summary>
    public bool IsLiveStack { get; init; }

    /// <summary>
    /// The file integrates several exposures (a count card, or a live stack), so it is never a raw
    /// sub. The one test the dataset scan and the stacker both ask; a TianWen product that carries
    /// neither mark (an enhance output) is <c>IntegrationFitsWriter.IsTianWenProduct</c>'s to catch.
    /// </summary>
    public bool IsIntegration => StackedFrameCount > 0 || IsLiveStack;

    /// <summary>
    /// The folder whose name says this frame's kind, where the file states none (<see cref="Stacking.FolderFrameKind"/>); null where the
    /// file's own cards say it, or nothing does. Set by the stack's scan, so whoever shows the kind can say where it comes from.
    /// </summary>
    public string? KindFolder { get; init; }

    /// <summary>Convenience accessor: <c>Meta.IsMaster</c>: this frame is an already-integrated
    /// MASTER calibration frame (e.g. IMAGETYP=MASTERDARK), not a raw sub. Its <see cref="FrameType"/>
    /// still reports the underlying type (Dark / Flat / Bias).</summary>
    public bool IsMaster => Meta.IsMaster;

    /// <summary>
    /// Loads the full pixel data from disk via <see cref="Image.TryReadFitsFile"/>.
    /// Runs the synchronous FITS read on the thread pool. Caller releases the
    /// returned image as soon as the pipeline stage is done with it (especially
    /// important inside <c>foreach</c> loops over an <see cref="IFrameSource"/>
    /// where each yield iteration should hold one image at a time).
    /// </summary>
    /// <exception cref="IOException">The file disappeared between enumeration
    /// and load, or could not be parsed as FITS.</exception>
    public Task<Image> LoadFullAsync(CancellationToken cancellationToken = default)
        => LoadFullAsync(pooled: false, cancellationToken);

    /// <summary>
    /// As <see cref="LoadFullAsync(CancellationToken)"/>, but with the channel arrays optionally
    /// rented from <c>Array2DPool</c> so a bulk reader recycles them instead of handing the GC a
    /// large-object array per frame.
    /// </summary>
    /// <param name="pooled">
    /// <see langword="true"/> turns the release obligation the summary above already describes into
    /// a REAL one: the frame becomes pool-owned (frame-ownership convention 3 on
    /// <see cref="Image"/>), <see cref="Image.Release"/> stops being a no-op, and touching the frame
    /// afterwards reads pixels the pool may already have lent to someone else. Pass it only from a
    /// stage that owns the frame outright for a bounded scope and releases it there -- P3 of
    /// <c>docs/plans/frame-lifecycle.md</c> has the audit of which stages those are.
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<Image> LoadFullAsync(bool pooled, CancellationToken cancellationToken = default)
    {
        await FileReads.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                if (!Image.TryReadFitsFile(ReadPath, out var image, out _, pooled))
                {
                    throw new IOException(StagedPath is null
                        ? $"Failed to read FITS file: {Path}"
                        : $"Failed to read FITS file: {Path} (staged as {StagedPath})");
                }
                return image;
            }, cancellationToken);
        }
        finally
        {
            FileReads.Release();
        }
    }

    /// <summary>
    /// The places to read a frame from: four, whoever asks, since a spinning disk or a network share gets slower with each
    /// file more that is read at once. How many frames are computed side by side is not held by this.
    /// </summary>
    internal static readonly SemaphoreSlim FileReads = new SemaphoreSlim(4, 4);

    /// <summary>
    /// Runs <paramref name="read"/>, which reads a frame's file, in one of the places of <see cref="FileReads"/>: on the caller's
    /// thread once a place is free, so it is for work that is off the render thread already. Nothing is computed in the place.
    /// </summary>
    internal static async Task<T> ReadInAPlaceAsync<T>(Func<T> read, CancellationToken cancellationToken)
    {
        await FileReads.WaitAsync(cancellationToken);
        try
        {
            return read();
        }
        finally
        {
            FileReads.Release();
        }
    }
}
