using System;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Multi-channel image: an immutable view over per-channel <see cref="Channel"/>s (each carrying
/// its own plane, filter, min/max, and optional ref-counted camera buffer) plus <see cref="ImageMeta"/>.
/// The image-wide <see cref="MaxValue"/>/<see cref="MinValue"/> are derived across the channels;
/// the raw-array constructor overload wraps legacy <c>float[][,]</c> call sites.
/// </summary>
/// <remarks>
/// <para><b>Frame ownership: own, borrow, consume.</b> This block is the one place the rules are
/// written down, and every producer of an <see cref="Image"/> points back here. The MECHANISM has
/// existed and worked for a while (<see cref="ChannelBuffer"/> refcounts, <see cref="Release"/>,
/// <see cref="TryLease"/>, <c>Array2DPool</c>); what was missing was a stated rule saying which part
/// of it applies to a given instance, so the answer was reconstructed per call site from that call
/// site's own knowledge. See <c>docs/plans/frame-lifecycle.md</c>.</para>
///
/// <para><b>Own</b> -- the frame was handed to you, so you <see cref="Release"/> it exactly once and
/// never touch it afterwards. <b>Borrow</b> -- you did not receive ownership, so take
/// <see cref="TryLease"/> if you need the pixels beyond the current frame, and dispose the
/// <see cref="ImageLease"/>, never release the original. <b>Consume</b> -- you hand your frame to a method that writes through its
/// arrays and returns a view of them; the input is spent, and only the result may be used.</para>
///
/// <para><b>Four conventions coexist and an <see cref="Image"/> carries no runtime indication of
/// which one it is</b>, which is precisely why the producer's documentation is the only place the
/// answer lives. All four are real distinctions between real situations and are deliberately kept;
/// the fifth was not a convention and has been retired (see below):</para>
/// <list type="number">
/// <item><b>Driver-owned, recycled</b> (<c>ICameraDriver.GetImageAsync</c>) -- OWN it.
/// <see cref="Release"/> hands the array back to the camera, so never read it afterwards and never
/// hold it across an <c>await</c> without <see cref="TryLease"/>.</item>
/// <item><b>Self-owned</b> (file loads by default, debayer output, synthetic frames, tests) -- nothing
/// is required of the consumer. <see cref="Release"/> is a no-op and must STAY one: several call
/// sites release an image and go on reading it, which is well defined only under this convention.</item>
/// <item><b>Pool-owned</b> (<c>TryReadFitsFile(..., pooled: true)</c>) -- OWN it, exactly as for a
/// camera frame; here <see cref="Release"/> returns the array to <c>Array2DPool</c> instead. Nobody else
/// reads it, which <see cref="IsPooled"/> tells a step that consumes it: what the step makes is the
/// pool's too, and may be made in the same planes (<see cref="HandOver"/>).</item>
/// <item><b>Consumed input</b> (<see cref="ScaleFloatValuesToUnitInPlace"/>,
/// <c>AstroImageDocument.AdoptImageAsync</c>, <c>Calibrator.Apply</c>) -- CONSUME: the input is spent
/// and only the result may be used. Some consumers hand back a view of the input's own arrays with
/// <c>Buffer = null</c> so release responsibility stays put; <c>Calibrator.Apply</c> instead takes
/// the ownership over and hands the result's back to the caller. This is the only convention that
/// MUTATES, and the only one with no runtime enforcement whatsoever: conventions 1 and 3 fail loudly
/// (a released <see cref="ChannelBuffer"/> throws), while a second reader of a consumed input fails
/// silently, in the pixels. <b>Membership is a property of the METHOD, never of an argument</b> --
/// <see cref="DebayerAsync"/> used to consume only for some sensor types and only with
/// <c>normalizeToUnit</c> set, which P4 removed.</item>
/// </list>
///
/// <para><b>Conventions 1 and 3 fail loudly, and that took a fix rather than a claim.</b> Reading a
/// frame whose arrays went back to a camera or the pool throws <see cref="ObjectDisposedException"/>
/// from the <c>Planes</c> accessor every read funnels through. It did NOT before:
/// <see cref="ChannelBuffer.Data"/> had guarded itself since it was written and had never had one
/// call site, because pixels are read through <see cref="Channel.Data"/>, a plain field -- so a
/// released camera frame returned whatever the driver had since put in that array. Convention 2 is
/// unaffected: release is a no-op there, "release and keep reading" stays correct, and the guard
/// keys on whether arrays were actually handed back rather than on release having happened.</para>
/// <list type="bullet">
/// <item><b>Convention 4 still fails silently</b>, in the pixels, and cannot be guarded the same way:
/// the hazard is a write THROUGH the array, not a swap of it, so there is no accessor to put a check
/// on. A consumed input is a discipline, not an enforced rule.</item>
/// </list>
///
/// <para><b>There was a fifth -- "identity or copy, decided at runtime" -- and it was not a
/// convention but the absence of one.</b> <c>Calibrator.Apply</c>, the <c>SharpenPipeline</c> steps
/// and <c>MaskedBoost</c> (since folded into the stretch's finish) each returned either a new image or the caller's own input
/// depending on configuration, so fourteen call sites wrote
/// <c>if (!ReferenceEquals(result, input)) input.Release();</c> longhand. P1 of
/// <c>docs/plans/frame-lifecycle.md</c> retired every one of them. <b>Do not reintroduce that
/// idiom.</b></para>
///
/// <para><b>Ownership is a property of the HANDOFF, not of reference identity</b>, which is why the
/// guard had to go rather than be tidied. <c>ReferenceEquals</c> answers "is this a different
/// instance?", which coincides with "do I own this?" only while a single thread owns the whole chain
/// -- an undocumented precondition of every site that wrote it. Getting it wrong is silent:
/// releasing a frame you did not own recycles pixels another holder is still reading, which surfaces
/// as a corrupted stack rather than an exception. In every case the answer was already in hand one
/// branch earlier (<c>Blend &lt; 1f</c>, <c>channels == 1</c>, <c>options.IsNoOp</c>, the assignment
/// that replaced an accumulator), so the fix was to ask THAT and not the reference. Where a producer
/// cannot offer such a predicate, make it CONSUME its input instead, as <c>Calibrator.Apply</c>
/// does.</para>
///
/// <para><b>Ownership transfer is visible in the name</b>, where the name is otherwise neutral about
/// it: <c>Adopt*</c> and <c>*Into*</c> take ownership of what they are given, a bare
/// <c>CreateFrom*</c> or <c>Get*</c> does not, and <c>*InPlace</c> says an instance method consumes
/// its own receiver. The one deliberate exception is <c>Calibrator.Apply</c>, an established domain
/// verb that consumes its light: renaming it buys a weaker signal than the doc plus
/// <c>CalibratorOwnershipTests</c> already give, so it is documented and pinned instead. Do not treat
/// that as licence for the next one -- it is recorded as an exception in
/// <c>docs/plans/frame-lifecycle.md</c> precisely so it stays one.</para>
///
/// <para><b>"Released" means ownership is spent, and nothing else.</b> Dropping the float planes to
/// save memory is EVICTION (<see cref="TryEvictFloatPlanes"/>, <see cref="PlanesResident"/>) -- a
/// separate, reversible fact with the opposite implication for a caller: an evicted image is
/// perfectly usable and rebuilds itself on the next read, whereas a released one must not be touched
/// at all. The two shared the word "released" until this was written down, which is the single most
/// likely way for a reader of this type to write the inverted guard.</para>
/// </remarks>
public partial class Image(ImmutableArray<Channel> initialChannels, BitDepth bitDepth, float pedestal, ImageMeta imageMeta,
    bool samplesAreUnitReferred = false, ImmutableArray<byte[]> sourceRaster = default)
{
    public int Width
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        get;
    } = ValidateSameShape(initialChannels)[0].Width;

    public int Height
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        get;
    } = initialChannels[0].Height;

    public int ChannelCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        get;
    } = initialChannels.Length;

    public (int ChannelCount, int Width, int Height) Shape => (ChannelCount, Width, Height);

    public BitDepth BitDepth => bitDepth;

    /// <summary>
    /// The samples are unit-referred (1.0 is full scale) even though <see cref="BitDepth"/> names an
    /// INTEGER container -- set by an importer that normalised integer samples on read.
    /// </summary>
    /// <remarks>
    /// <para><b>Two independent facts were riding on one field, and the collision was silent.</b>
    /// <see cref="BitDepth"/> is a statement about the SOURCE (see
    /// <c>BitDepthEx.CarriesDisplayDataOnly</c>, "a statement about FILES"), so a 16-bit PNG must keep
    /// saying Int16. But the importer also normalises its samples to <c>[0, 1]</c>, and
    /// <see cref="IsUnitScaledFloat"/> used to infer THAT from the same field by requiring
    /// <see cref="BitDepth.Float32"/>. So every PNG, JPEG and 8/16-bit TIFF read into the viewer was
    /// classified as ADU data, binned into TWO histogram buckets, and detected ZERO stars -- with no
    /// error anywhere, because the star overlay, HFD/FWHM, Boost, Calibrate and SPCC are all gated on
    /// a non-empty star list and simply went quiet. Measured on a 16-bit PNG carrying 40 planted
    /// Gaussian stars: 0 detected before, 40 after (<c>UnitReferredImportStarDetectionTests</c>).</para>
    /// <para>The rescalers could not paper over it: both early-return <c>this</c> when the peak is
    /// already at or under 1, so an image that arrives normalised never passes through the code that
    /// stamps <see cref="BitDepth.Float32"/>.</para>
    /// <para>A site that forwards another image BitDepth must forward this too -- it is copying "what
    /// scale is this data in", and that answer now has two halves.</para>
    /// </remarks>
    public bool SamplesAreUnitReferred => samplesAreUnitReferred;

    /// <summary>
    /// True when the ORIGINAL 8-bit samples of at least one channel were kept alongside the float
    /// planes, so a viewer can upload them directly instead of the widened floats.
    /// </summary>
    public bool HasSourceRaster => !sourceRaster.IsDefaultOrEmpty;

    /// <summary>
    /// The channels, as one reference that is only ever REPLACED, never edited in place.
    /// </summary>
    /// <remarks>
    /// <para>Residency is <b>derived</b> from this array rather than tracked in a flag beside it. A
    /// flag would be the same fact stored twice, and the two can disagree: whichever order the two
    /// writes land in, a reader can catch the pair mid-update and either read an evicted plane while
    /// the flag still says resident, or restore planes that are already there.</para>
    /// <para>Every transition builds the complete replacement locally and publishes it with ONE
    /// interlocked write, so a concurrent reader sees either the whole before or the whole after --
    /// never a half-restored array with some channels real and some empty. That matters because this
    /// type is documented as immutable and ships in a package: a consumer reading two channels from
    /// two threads is entitled to do so, and cannot be expected to know that a read can rebuild them.</para>
    /// <para><b>Deriving it is the expensive half, and the hoist is what pays for it.</b> Asking
    /// <see cref="IsEvicted"/> costs a second 72-byte <see cref="Channel"/> copy plus a
    /// dependent <c>.Data</c> load and a length check -- nothing once, and <b>+8.7% to +20.3%</b> on
    /// the bilinear resample loops at 12.6M samples for a 2048-square colour pass (`WarpBenchmarks`,
    /// which also shows that D1' itself, a predicted-not-taken bool, cost nothing). That is not an
    /// argument for going back to a flag: the tear a flag permits is in the array, not the flag, so
    /// <c>volatile</c> would not have bought this. It is an argument for
    /// <see cref="ResidentPlanes"/> -- resolve residency ONCE per operation and hand the loop plain
    /// <c>float[,]</c>. Under AOT, which is what ships, that returns to parity.</para>
    /// </remarks>
    private ImmutableArray<Channel> _planes = initialChannels;

    /// <summary>True when <paramref name="planes"/> is the evicted form (every plane a 0x0 stub).</summary>
    private static bool IsEvicted(ImmutableArray<Channel> planes) => planes[0].Data.Length == 0;

    /// <summary>
    /// The channels, with their float planes guaranteed present -- rebuilt from the source raster first
    /// if they were evicted.
    /// </summary>
    /// <remarks>
    /// Every READ accessor goes through here rather than touching <c>channels</c> directly: the indexer,
    /// <see cref="GetChannel"/> and <see cref="GetChannelSpan"/>. A path that bypasses it and reads a
    /// evicted plane meets an empty array and THROWS, which is the deliberate choice -- the alternative
    /// to failing loudly is failing silently, reading zeroes and drawing a plausible black picture. Of the
    /// two ways to be wrong about residency, the one that crashes is the one that gets fixed.
    /// </remarks>
    private ImmutableArray<Channel> Planes
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            // Reading a recycled frame is the one way to be wrong here that used to be SILENT, so it
            // throws. See _recycled for why the check is not simply "_released".
            //
            // The throw lives in a NoInlining helper rather than here: an inline throw carries the
            // string, the ObjectDisposedException construction and its call into this accessor's IL,
            // and the JIT sizes an inlining candidate by that IL. Keeping the cold path out of the
            // body is what lets the whole property fold into its caller, so the check costs one
            // predicted-not-taken branch over a load-acquire. Same shape as the BCL's ThrowHelper.
            if (_recycled)
            {
                ThrowRecycled();
            }

            // ONE reference read, then work off the snapshot: re-reading the field mid-method is how a
            // caller ends up mixing two generations of the array.
            var snapshot = _planes;
            return IsEvicted(snapshot) ? RestorePlanesFromRaster(snapshot) : snapshot;
        }
    }

    /// <summary>
    /// The cold half of the recycled-frame check, kept out of <see cref="Planes"/> so that accessor
    /// stays small enough to inline.
    /// </summary>
    /// <remarks>
    /// <b>Not folded into the residency check, deliberately</b>, although it could be: publishing the
    /// evicted (0x0) plane form from <see cref="Release"/> would make the resident path pay nothing at
    /// all, since <c>IsEvicted</c> is already tested there. That buys one load-acquire on a path that
    /// is per-OPERATION for every loop that hoists <see cref="ResidentPlanes"/> as it must -- and it
    /// pays for it by having ownership write to the residency field, re-entangling the two mutable
    /// facts this type spent P0 separating. Not worth it.
    /// </remarks>
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowRecycled()
        => throw new ObjectDisposedException(nameof(Image),
            "This frame's arrays went back to the camera or the pool when it was released. "
            + "Take a TryLease if you need the pixels past the owner's release.");

    /// <summary>Whether the float planes are currently resident.</summary>
    public bool PlanesResident => !IsEvicted(_planes);

    /// <summary>
    /// Drops the float planes where the source raster can rebuild them exactly, keeping geometry,
    /// metadata and extrema. False when no raster covers every channel.
    /// </summary>
    /// <remarks>
    /// <para>D1 of <c>docs/plans/viewer-memory-footprint.md</c>. For a document whose source WAS 8-bit
    /// the float planes are pure duplication: the raster holds the same information at 1 B/px and the
    /// plane was widened FROM it, so dropping them is lossless and needs no disk I/O to undo. An 8-bit
    /// RGB document goes from 12 B/px of planes + 3 of raster + 3 on the device, to 3 + 3.</para>
    /// <para>Geometry survives because <see cref="Width"/>, <see cref="Height"/> and
    /// <see cref="ChannelCount"/> are captured at construction rather than read back from the arrays,
    /// which is what makes this a policy rather than a restructure. Per-channel extrema, filter and index
    /// live on the <see cref="Channel"/> record and survive with it; only <c>Channel.Width</c>,
    /// <c>Height</c> and <c>Length</c> read zero while evicted, since those DO read the array.</para>
    /// <para>Refused for a channel carrying a recycled camera <see cref="Channel.Buffer"/>: that array
    /// belongs to the driver pool, and dropping our reference to it would hand back something still in
    /// use.</para>
    /// </remarks>
    public bool TryEvictFloatPlanes()
    {
        // A degenerate 0-px image would satisfy the length check below against a 0-length raster and
        // "evict" planes that are already empty, which then reads as evicted forever.
        var expected = Width * Height;
        if (expected == 0 || sourceRaster.IsDefaultOrEmpty || sourceRaster.Length != ChannelCount)
        {
            return false;
        }

        while (true)
        {
            var snapshot = _planes;
            if (IsEvicted(snapshot))
            {
                return true;
            }

            for (var c = 0; c < snapshot.Length; c++)
            {
                if (sourceRaster[c] is not { } raster || raster.Length != expected
                    || snapshot[c].Buffer is not null)
                {
                    return false;
                }
            }

            var evicted = ImmutableArray.CreateBuilder<Channel>(snapshot.Length);
            for (var c = 0; c < snapshot.Length; c++)
            {
                evicted.Add(snapshot[c] with { Data = EmptyPlane });
            }

            if (ImmutableInterlocked.InterlockedCompareExchange(ref _planes, evicted.MoveToImmutable(), snapshot)
                == snapshot)
            {
                return true;
            }

            // Lost the publication race, so the array we inspected is stale: someone restored (or
            // evicted) underneath us. Re-read and decide again rather than forcing our own answer on
            // top of theirs.
        }
    }

    private static readonly float[,] EmptyPlane = new float[0, 0];

    /// <summary>
    /// The stub of a plane evicted for a RELOAD. A distinct reference from <see cref="EmptyPlane"/>, so the
    /// two evicted states stay one array and the kind is read off it, never kept as a flag beside it.
    /// </summary>
    private static readonly float[,] ReloadEmptyPlane = new float[0, 0];

    /// <summary>
    /// True when the float planes were dropped to be read back from the FILE: unlike a raster-backed
    /// eviction, nothing here rebuilds them, and a read throws until <see cref="TryReloadPlanesFromFitsFile"/> ran.
    /// </summary>
    public bool PlanesNeedReload => IsEvicted(_planes) && ReferenceEquals(_planes[0].Data, ReloadEmptyPlane);

    /// <summary>
    /// Drops the float planes of an image whose file can give them back, keeping geometry, metadata and
    /// extrema. False when a plane is a recycled camera buffer, or the image is empty.
    /// </summary>
    /// <remarks>
    /// <para>The reload-backed half of D1' (<c>docs/plans/viewer-memory-footprint.md</c>, "The reload-backed
    /// release"). It is a SEPARATE state from <see cref="TryEvictFloatPlanes"/>, because the two have opposite
    /// contracts: a raster-backed image rebuilds itself in memory on the next read, whereas this one has
    /// nothing to rebuild from. A read of it THROWS rather than reading the disk inside a property getter
    /// (tens of milliseconds to seconds hidden behind <see cref="GetChannelSpan"/>, on whichever thread
    /// asked, the render thread included); the caller restores explicitly and off that thread.</para>
    /// <para>An image already evicted raster-backed is left as it is: that is the cheaper route.</para>
    /// </remarks>
    public bool TryEvictForReload()
    {
        if (Width * Height == 0)
        {
            return false;
        }

        while (true)
        {
            var snapshot = _planes;
            if (IsEvicted(snapshot))
            {
                return ReferenceEquals(snapshot[0].Data, ReloadEmptyPlane);
            }

            for (var c = 0; c < snapshot.Length; c++)
            {
                if (snapshot[c].Buffer is not null)
                {
                    return false;
                }
            }

            var evicted = ImmutableArray.CreateBuilder<Channel>(snapshot.Length);
            for (var c = 0; c < snapshot.Length; c++)
            {
                evicted.Add(snapshot[c] with { Data = ReloadEmptyPlane });
            }

            if (ImmutableInterlocked.InterlockedCompareExchange(ref _planes, evicted.MoveToImmutable(), snapshot) == snapshot)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Reads <paramref name="path"/> again, through the same reader and the same scaling to [0, 1] the
    /// document's own open used, and publishes its planes into this image, which must be evicted for reload.
    /// </summary>
    /// <remarks>
    /// Synchronous and slow by design (the read of the whole file): the caller runs it off the render thread
    /// (<c>AstroImageDocument.EnsurePlanesAsync</c>). Bit-identical to the planes that were dropped because it
    /// is the same code over the same file, which the caller guarantees is unchanged. A file of another shape,
    /// or one that will not read, returns false and leaves the image evicted. Where another thread restored
    /// first, the published planes win and this returns true.
    /// </remarks>
    public bool TryReloadPlanesFromFitsFile(string path)
        => TryReloadPlanes(() => TryReadFitsFile(path, out var read) ? read : null);

    /// <summary>
    /// <see cref="TryReloadPlanesFromFitsFile"/> for any format: <paramref name="readImage"/> is the format's own
    /// whole-file reader (an <c>IReadoutTileSource.TryReadImage</c>), returning null when the file will not read.
    /// The width, height and channel checks, the scaling to [0, 1] and the publication are the same whatever the format.
    /// </summary>
    public bool TryReloadPlanes(Func<Image?> readImage)
    {
        if (!PlanesNeedReload)
        {
            return true;
        }

        if (readImage() is not { } read
            || read.Width != Width || read.Height != Height || read.ChannelCount != ChannelCount)
        {
            return false;
        }

        var scaled = read.IsUnitReferred ? read : read.ScaleFloatValuesToUnitInPlace();
        var fresh = scaled.ResidentPlanes();

        var snapshot = _planes;
        if (!IsEvicted(snapshot))
        {
            return true;
        }

        var restored = ImmutableArray.CreateBuilder<Channel>(snapshot.Length);
        for (var c = 0; c < snapshot.Length; c++)
        {
            restored.Add(snapshot[c] with { Data = fresh[c] });
        }

        // A loser leaves the winner's planes in place, so every reader agrees on one set of arrays.
        ImmutableInterlocked.InterlockedCompareExchange(ref _planes, restored.MoveToImmutable(), snapshot);
        return true;
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowPlanesNeedReload()
        => throw new InvalidOperationException(
            "This image's float planes were released to be read back from its file, and a read does not hit the disk "
            + "by itself. Restore them first (AstroImageDocument.EnsurePlanesAsync) off the render thread.");

    private ImmutableArray<Channel> RestorePlanesFromRaster(ImmutableArray<Channel> evicted)
    {
        if (ReferenceEquals(evicted[0].Data, ReloadEmptyPlane))
        {
            ThrowPlanesNeedReload();
        }

        // The raster is the ORIGINAL 8-bit samples and the evicted plane was normalised by the
        // sample-format maximum, so this reproduces the values exactly rather than approximately: the same
        // division over the same bytes. Anything less than exact would show up as a readout that changed
        // after an eviction, which is the one thing this must never do.
        var width = Width;
        var height = Height;
        var restored = ImmutableArray.CreateBuilder<Channel>(evicted.Length);
        for (var c = 0; c < evicted.Length; c++)
        {
            var raster = sourceRaster[c];
            var plane = new float[height, width];
            for (var y = 0; y < height; y++)
            {
                var row = y * width;
                for (var x = 0; x < width; x++)
                {
                    plane[y, x] = raster[row + x] / 255f;
                }
            }

            restored.Add(evicted[c] with { Data = plane });
        }

        var built = restored.MoveToImmutable();
        var prior = ImmutableInterlocked.InterlockedCompareExchange(ref _planes, built, evicted);
        if (prior == evicted)
        {
            return built;
        }

        // Another thread published first. Prefer what IS published so every reader agrees on one set of
        // arrays, and let ours be collected: two restorers compute identical values from the same bytes,
        // so duplicating the work is wasteful rather than wrong -- and it is cheaper than making every
        // read take a lock to prevent it. Falling back to our own build if the winner somehow published
        // the evicted form keeps this from ever handing back empty planes.
        var current = _planes;
        return IsEvicted(current) ? built : current;
    }

    /// <summary>
    /// The original 8-bit samples of <paramref name="channel"/>, flat and row-major, matching the
    /// float plane's <c>[Height, Width]</c> layout. False when this image carries none.
    /// </summary>
    /// <remarks>
    /// <para><b>Why keep bytes we already widened:</b> the float plane costs 4 B/px on the host AND
    /// 4 B/px on the GPU, while these bytes cost 1 and let the texture be <c>R8Unorm</c> for a
    /// further 1 B/px there. For a document whose source WAS 8-bit that is not a quality trade at
    /// all -- the float plane was derived from these very bytes, so uploading them is lossless and
    /// skips a re-quantise. See D3' in <c>docs/plans/viewer-memory-footprint.md</c>.</para>
    /// <para><b>Only an importer sets this, and every other construction drops it. That is
    /// deliberate, not an oversight.</b> The raster describes the samples as they were READ; any
    /// transform that rescales, inverts, debayers, stacks or otherwise recomputes pixels makes it
    /// a lie. Because it is an opt-in constructor argument, a transform that builds a fresh image
    /// loses it automatically -- which is the fail-closed direction. Never forward it the way
    /// <see cref="SamplesAreUnitReferred"/> is forwarded: that describes a SCALE, which survives a
    /// copy, whereas this describes SPECIFIC BYTES, which does not.</para>
    /// <para>A shape mismatch is declined rather than thrown, because the alternative to no raster
    /// is a texture uploaded from the wrong number of bytes -- which draws a plausible-looking
    /// wrong picture instead of failing.</para>
    /// </remarks>
    public bool TryGetSourceRaster(int channel, out ReadOnlySpan<byte> raster)
    {
        if (!sourceRaster.IsDefaultOrEmpty
            && (uint)channel < (uint)sourceRaster.Length
            && (uint)channel < (uint)ChannelCount
            && sourceRaster[channel] is { } plane
            && plane.Length == Width * Height)
        {
            raster = plane;
            return true;
        }

        raster = default;
        return false;
    }

    /// <summary>
    /// Image-wide full-scale value, derived as the maximum over the channels' <see cref="Channel.MaxValue"/>.
    /// Legacy raw-array constructions stamp the same image-wide value on every channel, so this reads
    /// back exactly what was passed in; channel-typed constructions keep per-channel maxima intact
    /// (reachable via <see cref="GetChannel"/>).
    /// </summary>
    public float MaxValue { get; } = DeriveMax(initialChannels);

    /// <summary>Image-wide minimum, derived as the minimum over the channels' <see cref="Channel.MinValue"/>.</summary>
    public float MinValue { get; } = DeriveMin(initialChannels);

    /// <summary>
    /// Legacy raw-array overload: wraps each plane in a <see cref="Channel"/> carrying the
    /// image-wide <paramref name="maxValue"/>/<paramref name="minValue"/> (no per-channel stats,
    /// no buffers). Prefer the <see cref="ImmutableArray{T}"/>-of-<see cref="Channel"/> constructor
    /// for new code: it keeps per-channel min/max and lets a camera buffer travel with its channel.
    /// </summary>
    public Image(float[][,] data, BitDepth bitDepth, float maxValue, float minValue, float pedestal, ImageMeta imageMeta,
        bool samplesAreUnitReferred = false, ImmutableArray<byte[]> sourceRaster = default)
        : this(WrapRawPlanes(data, minValue, maxValue), bitDepth, pedestal, imageMeta, samplesAreUnitReferred,
            sourceRaster)
    {
    }

    private static ImmutableArray<Channel> WrapRawPlanes(float[][,] data, float minValue, float maxValue)
    {
        var builder = ImmutableArray.CreateBuilder<Channel>(data.Length);
        for (var c = 0; c < data.Length; c++)
        {
            builder.Add(new Channel(data[c], default, minValue, maxValue, (byte)c));
        }
        return builder.MoveToImmutable();
    }

    private static ImmutableArray<Channel> ValidateSameShape(ImmutableArray<Channel> channels)
    {
        if (channels.IsDefaultOrEmpty)
        {
            throw new ArgumentException("An image needs at least one channel.", nameof(channels));
        }
        var (h, w) = (channels[0].Height, channels[0].Width);
        for (var c = 1; c < channels.Length; c++)
        {
            if (channels[c].Height != h || channels[c].Width != w)
            {
                throw new ArgumentException(
                    $"Channel {c} is {channels[c].Width}x{channels[c].Height} but channel 0 is {w}x{h}.", nameof(channels));
            }
        }
        return channels;
    }

    // MathF.Max/Min propagate NaN, preserving the legacy behaviour where an image constructed
    // with maxValue = float.NaN (e.g. FromChannel's default) reads MaxValue = NaN.
    private static float DeriveMax(ImmutableArray<Channel> channels)
    {
        var max = channels[0].MaxValue;
        for (var c = 1; c < channels.Length; c++)
        {
            max = MathF.Max(max, channels[c].MaxValue);
        }
        return max;
    }

    private static float DeriveMin(ImmutableArray<Channel> channels)
    {
        var min = channels[0].MinValue;
        for (var c = 1; c < channels.Length; c++)
        {
            min = MathF.Min(min, channels[c].MinValue);
        }
        return min;
    }
    /// <summary>
    /// ADU pedestal added to pixel values to keep them non-negative after
    /// calibration subtraction (see <see cref="ImageMeta"/> remarks for the
    /// OFFSET / PEDESTAL / BZERO distinction). 0 for raw frames; the
    /// calibration <see cref="Subtract"/> path accumulates the user-supplied
    /// offset here so downstream stretch / stats can subtract it back out.
    /// </summary>
    public float Pedestal => pedestal;

    /// <summary>
    /// This image rewrapped with a ZERO pedestal and minimum, for a display stretch. Returns
    /// <c>this</c> when the pedestal is already zero (or NaN), which is the common raw case.
    /// </summary>
    /// <remarks>
    /// <para><b>For a background-EXTRACTED frame, whose pedestal no longer describes its pixels.</b>
    /// A display stretch derives its shadow point from the pedestal-subtracted median, which is a
    /// no-op on a raw master. GraXpert (and the AI gradient path generally) adds its model's median
    /// back per plane and accumulates that level onto the pedestal field, so an enhanced frame can
    /// carry a pedestal far ABOVE its own median -- measured on a 10P drizzle master, pedestal
    /// 0.019361 against a median of 0.00072, twenty-five times over. Subtracting it drives every
    /// channel negative, each channel's curve then diverges from the others, and the frame renders as
    /// a flat wash of whichever channel won. <c>ClassicalBackgroundExtractor</c> deliberately does not
    /// do this, which is why the classical path never needed the call.</para>
    /// <para>Shares the channel arrays BY REFERENCE -- no pixel copy -- so it is cheap enough to call
    /// per render. The result is a view for measuring and displaying, not a second owner: do not
    /// release both it and the original.</para>
    /// </remarks>
    /// <summary>
    /// This image rewrapped carrying <paramref name="newPedestal"/> instead of its own, sharing the
    /// same plane arrays. For an operation that does not change what the floor MEANS.
    /// </summary>
    /// <remarks>
    /// Background extraction is the case: it subtracts a model and adds each plane's own level back,
    /// so the frame ends up where it started and the pedestal field should say what it said before.
    /// <see cref="Subtract(Image, ReadOnlySpan{float})"/> accumulates its offset onto that field --
    /// correct for calibration, where the offset really is a new floor -- and the field is a single
    /// float, so with per-channel add-backs it can only carry their mean. On a narrowband frame that
    /// mean sits above the whole red plane, and a display stretch, which takes its shadow point from
    /// the pedestal-subtracted median, then clips red to black.
    /// <para>A view, not a second owner: do not release both it and the original.</para>
    /// </remarks>
    public Image WithPedestal(float newPedestal)
    {
        if (pedestal.Equals(newPedestal))
        {
            return this;
        }

        // GetChannelArray hands back the backing float[,] itself, so this shares every plane with the
        // original and allocates only the jagged wrapper. SamplesAreUnitReferred is carried through
        // explicitly, as WithZeroPedestal does: it is a statement about the SAMPLES, which a pedestal
        // relabel does not touch, and letting it fall to a constructor default would silently change
        // how MaxValue is interpreted downstream.
        var data = new float[ChannelCount][,];
        for (var c = 0; c < ChannelCount; c++)
        {
            data[c] = GetChannelArray(c);
        }
        return new Image(data, BitDepth, MaxValue, MinValue, newPedestal, imageMeta, SamplesAreUnitReferred);
    }

    /// <summary>
    /// This image's planes (shared, not copied) saying how a picture of them is to get its colours (<see cref="ImageMeta.Colours"/>).
    /// </summary>
    public Image WithColours(PictureColours colours)
    {
        var data = new float[ChannelCount][,];
        for (var c = 0; c < ChannelCount; c++)
        {
            data[c] = GetChannelArray(c);
        }

        return new Image(data, BitDepth, MaxValue, MinValue, Pedestal, imageMeta with { Colours = colours }, SamplesAreUnitReferred);
    }

    /// <summary>
    /// This image's planes (shared, not copied) saying they sit at <paramref name="alignment"/> on a stack's reference frame, or nowhere
    /// when null (#2568): for a step that moves pixels onto another grid and so knows the new origin.
    /// </summary>
    internal Image WithAlignment(AlignmentProvenance? alignment)
    {
        var data = new float[ChannelCount][,];
        for (var c = 0; c < ChannelCount; c++)
        {
            data[c] = GetChannelArray(c);
        }

        return new Image(data, BitDepth, MaxValue, MinValue, Pedestal, imageMeta with { Alignment = alignment }, SamplesAreUnitReferred);
    }

    /// <summary>This image's planes (shared, not copied) saying that they show <paramref name="name"/>.</summary>
    internal Image WithObjectName(string name)
    {
        var data = new float[ChannelCount][,];
        for (var c = 0; c < ChannelCount; c++)
        {
            data[c] = GetChannelArray(c);
        }

        return new Image(data, BitDepth, MaxValue, MinValue, Pedestal, imageMeta with { ObjectName = name }, SamplesAreUnitReferred);
    }

    /// <summary>
    /// This image's planes (shared, not copied) stating <paramref name="reached"/> as the area every frame of the stack reaches
    /// (<see cref="ImageMeta.StackSection"/>, #2952), or none where it is empty: for the two places that write a stack's masters, whose
    /// registration knows it.
    /// </summary>
    public Image WithStackSection(PixelRect reached)
    {
        var data = new float[ChannelCount][,];
        for (var c = 0; c < ChannelCount; c++)
        {
            data[c] = GetChannelArray(c);
        }

        return new Image(data, BitDepth, MaxValue, MinValue, Pedestal, imageMeta with { StackSection = reached.IsEmpty ? null : reached }, SamplesAreUnitReferred);
    }

    /// <summary>
    /// This image's planes (shared, not copied, and not turned over) labelled with <paramref name="rowOrder"/>; this image where it
    /// says so already. The label is what a FITS file's <c>ROWORDER</c> card says: which way up the rows in memory are meant, never
    /// an instruction to move them.
    /// </summary>
    /// <remarks>A view, not a second owner: do not release both it and the original.</remarks>
    public Image WithRowOrder(RowOrder rowOrder)
    {
        if (imageMeta.RowOrder == rowOrder)
        {
            return this;
        }

        var data = new float[ChannelCount][,];
        for (var c = 0; c < ChannelCount; c++)
        {
            data[c] = GetChannelArray(c);
        }

        return new Image(data, BitDepth, MaxValue, MinValue, Pedestal, imageMeta with { RowOrder = rowOrder }, SamplesAreUnitReferred);
    }

    /// <summary>
    /// This image's planes (shared, not copied) labelled with the peak and the floor they hold, at the cost of a pass over them; this image
    /// where the labels are right already, or no sample is a number. For a step whose arithmetic can leave its input's range, before its
    /// result is written: a demosaic lifts a star's edge above every raw sample, and <see cref="DebayerAsync(DebayerAlgorithm, bool, CancellationToken)"/>
    /// keeps the mosaic's labels, since a stack runs it on every frame.
    /// </summary>
    public Image WithObservedRange()
    {
        var data = new float[ChannelCount][,];
        for (var c = 0; c < ChannelCount; c++)
        {
            data[c] = GetChannelArray(c);
        }

        var (min, max) = ObservedRange(data);
        return float.IsNaN(max) || (max == MaxValue && min == MinValue)
            ? this
            : new Image(data, BitDepth, max, min, Pedestal, imageMeta, SamplesAreUnitReferred);
    }

    /// <summary>
    /// A deep copy: every plane duplicated, every label (bit depth, min, max, pedestal, metadata,
    /// unit-referral) carried across unchanged. The one way to get pixels you may mutate without
    /// touching the caller's.
    /// </summary>
    /// <remarks>
    /// <para>Planes are copied with <see cref="Array.Clone"/>, a memberwise block copy, never through
    /// the indexer: a per-sample <c>this[c, y, x]</c> copy resolves plane residency and pays two bounds
    /// checks on every one of tens of millions of samples, which is what <see cref="Crop"/> over the
    /// full rectangle used to cost the display render on every drizzle master with a hole in it.</para>
    /// <para>A new owner of unpooled arrays and nothing else: it carries no <see cref="Channel.Buffer"/>,
    /// so releasing it returns nothing anywhere, and the original is untouched.</para>
    /// </remarks>
    public Image Clone()
    {
        var data = new float[ChannelCount][,];
        for (var c = 0; c < ChannelCount; c++)
        {
            data[c] = GetChannelArray(c).Copy();
        }
        return new Image(data, BitDepth, MaxValue, MinValue, Pedestal, imageMeta, SamplesAreUnitReferred);
    }

    public Image WithZeroPedestal()
    {
        if (MinValue is 0f or float.NaN && Pedestal is 0f or float.NaN)
        {
            return this;
        }

        var data = new float[ChannelCount][,];
        for (var c = 0; c < ChannelCount; c++)
        {
            data[c] = GetChannelArray(c);
        }

        return new Image(data, BitDepth, MaxValue, 0f, 0f, ImageMeta, SamplesAreUnitReferred);
    }
    /// <summary>
    /// Image metadata such as instrument, exposure time, focal length, pixel size, ...
    /// </summary>
    public ImageMeta ImageMeta => imageMeta;

    /// <summary>
    /// Computes <see cref="ImageDim"/> from the image dimensions and whatever the frame says about
    /// its scale: <see cref="ImageMeta.DeclaredPixelScale"/> when the file stated one, otherwise
    /// derived from pixel size, binning and focal length.
    ///
    /// <para><b>A declared scale wins because FOCALLEN is only ever a hint.</b> It carries whatever
    /// was typed into a capture profile, and nothing validates it: on the 10P/Tempel 2 set it read
    /// 205 mm for a 202.5 mm rig, a 1.2% error the solver then had to work against. A frame that
    /// states its own PIXSCALE is either repeating that same guess (no worse) or reporting a solved
    /// scale (much better). The declared value is the ACTUAL image scale, so unlike the derived one
    /// it already accounts for binning and must not be multiplied by <c>BinX</c> again.</para>
    /// </summary>
    /// <returns>Image dimensions with pixel scale, or <c>null</c> if metadata is insufficient.</returns>
    public ImageDim? GetImageDim()
    {
        var meta = ImageMeta;
        if (meta.DeclaredPixelScale > 0)
        {
            return new ImageDim(meta.DeclaredPixelScale, Width, Height);
        }
        return meta.DerivedImageScale is > 0 and var pixelScale
            ? new ImageDim(pixelScale, Width, Height)
            : null;
    }

    /// <summary>
    /// As <see cref="GetImageDim()"/>, falling back to a WCS the frame already carries.
    /// </summary>
    /// <remarks>
    /// <para><b>A solved CD matrix is the BEST scale a frame can state, and the header-only overload
    /// cannot see it.</b> That overload reads <see cref="ImageMeta"/> -- <c>PIXSCALE</c>, else pixel
    /// size x binning x <c>FOCALLEN</c> -- and returns null with neither, which is the correct answer
    /// for what it can see and the wrong one for the frame as a whole: a plate-solved file knows its
    /// scale to the digit, in the CD matrix, measured from the stars rather than typed by a human.</para>
    /// <para><b>Every master TianWen writes is in exactly that state.</b> They carry a full CD matrix
    /// and no <c>FOCALLEN</c>, so <see cref="GetImageDim()"/> answers null and a solver handed that
    /// refuses before it starts -- measured at 3 ms on a 6248x4176 LDN 1089 master, with the scale
    /// sitting in the same header at 1.3814 arcsec/px. It is why "cannot solve our own stacker's
    /// output" keeps recurring.</para>
    /// <para>Ordered last deliberately. A declared <c>PIXSCALE</c> still wins, because a frame that
    /// states one is either repeating the same guess or reporting a solved scale; and the derived
    /// focal-length form still beats nothing. This only fires where both are absent, and a stale WCS
    /// is no worse a scale prior than the absent one it replaces -- the position may have drifted
    /// (one real master's was 74 px out) while the SCALE stays right, since a translation does not
    /// change it.</para>
    /// </remarks>
    /// <param name="wcs">A WCS for this frame, typically the one read from its own headers.</param>
    public ImageDim? GetImageDim(in Astrometry.WCS? wcs)
    {
        if (GetImageDim() is { } fromHeaders)
        {
            return fromHeaders;
        }

        if (wcs is { HasCDMatrix: true } solved && solved.PixelScaleArcsec is var scale && scale > 0 && !double.IsNaN(scale))
        {
            return new ImageDim(scale, Width, Height);
        }

        return null;
    }

    /// <summary>
    /// Read-only indexer to get a pixel value.
    /// </summary>
    /// <param name="h"></param>
    /// <param name="w"></param>
    /// <returns></returns>
    public float this[int c, int h, int w] => Planes[c].Data[h, w];

    /// <summary>
    /// Returns the typed <see cref="Channel"/> for a plane; per-channel filter/min/max travel here
    /// (the image-wide <see cref="MaxValue"/>/<see cref="MinValue"/> are the derived extrema).
    /// </summary>
    public Channel GetChannel(int channel) => Planes[channel];

    /// <summary>
    /// How many of this image's channels carry INDEPENDENT measurements, i.e. the count after channels
    /// that are bit-for-bit copies of an earlier one are discarded. Three for an ordinary colour frame,
    /// two for an HOO composite, one for mono.
    /// </summary>
    /// <remarks>
    /// <para><b>A synthetic narrowband palette is rank-deficient by construction</b>: HOO assigns OIII to
    /// both green and blue, so the frame holds two measurements presented as three. Nothing photometric
    /// can be fitted to that, since three gains cannot be solved from two independent values, and any
    /// colour a fit does produce is an artefact of the duplication rather than of the sky.</para>
    /// <para>Measured rather than read off a header, which is what makes it work on the frames it is for:
    /// the file this was written against is an Astro Pixel Processor composite carrying no FILTER card at
    /// all (its filter is in APP's own FILT-1), no instrument and no sensor, so every name-based and
    /// curve-based route answers nothing while its green and blue planes are identical in 100.0% of
    /// 9,477,205 pixels.</para>
    /// <para>Cheap in the case that matters: the comparison exits at the first differing pixel, so an
    /// ordinary frame costs a few elements and only a genuinely duplicated pair is scanned in full.</para>
    /// </remarks>
    public int IndependentChannelCount()
    {
        var count = ChannelCount;
        if (count <= 1)
        {
            return count;
        }

        var independent = 1;
        for (var c = 1; c < count; c++)
        {
            var isCopy = false;
            for (var earlier = 0; earlier < c && !isCopy; earlier++)
            {
                isCopy = GetChannelSpan(c).SequenceEqual(GetChannelSpan(earlier));
            }

            if (!isCopy)
            {
                independent++;
            }
        }

        return independent;
    }

    /// <summary>
    /// Returns a flat span over the pixel data for a single channel plane (height * width floats).
    /// </summary>
    public ReadOnlySpan<float> GetChannelSpan(int channel)
    {
        var plane = Planes[channel].Data;
        return MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length);
    }

    /// <summary>
    /// Returns the raw backing <c>float[,]</c> for a channel. Internal; use for low-level
    /// interop (guider tracker, FITS write) where span access is insufficient.
    /// </summary>
    internal float[,] GetChannelArray(int channel) => Planes[channel].Data;

    /// <summary>
    /// Wraps a single mono <c>float[,]</c> channel in an <see cref="Image"/> with default metadata.
    /// Convenience for guider frames and test helpers.
    /// </summary>
    public static Image FromChannel(float[,] channel, float maxValue = float.NaN, float minValue = float.NaN)
        => FromChannel(channel, BitDepth.Float32, maxValue, minValue);

    /// <summary>
    /// Channel <paramref name="channel"/> as a mono image of its own, its plane copied: how a measurement built for one plane
    /// (a limb fit, a band's fidelity) reads one colour of a colour image.
    /// </summary>
    public Image ChannelImage(int channel) => FromChannel(GetChannelArray(channel).Copy(), MaxValue, MinValue);

    /// <summary>
    /// <see cref="FromChannel(float[,], float, float)"/> with the container depth stated, for a plane
    /// that is whole numbers by construction (a label map, a 0/1 mask) and should be written as such.
    /// </summary>
    public static Image FromChannel(float[,] channel, BitDepth bitDepth, float maxValue = float.NaN, float minValue = float.NaN)
        => new Image([channel], bitDepth, maxValue, minValue, 0f, new ImageMeta { SensorType = SensorType.Monochrome });

    /// <summary>
    /// SIMD-accelerated element-wise multiply: <c>dst[i] = src[i] * scalar</c>.
    /// Supports in-place operation (src and dst may alias).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void MultiplyScalar(ReadOnlySpan<float> src, float scalar, Span<float> dst)
        => TensorPrimitives.Multiply(src, scalar, dst);

    /// <summary>
    /// The observed minimum and maximum over every plane, vectorised, with NaN skipped: a drizzle hole
    /// or an uncovered canvas cell is NaN and must not become the answer. The one scan behind an
    /// image's OBSERVED <see cref="MaxValue"/>, shared by the FITS reader and every integrated master.
    /// Returns <c>(NaN, NaN)</c> for planes with no number at all.
    /// </summary>
    /// <remarks>
    /// <b>Not <c>TensorPrimitives.MaxNumber</c>.</b> Its name reads as IEEE 754 maxNum, and this reader
    /// used it on that belief, but over a span holding a NaN it answered NaN: every plane of a real
    /// drizzle master (NaN around the canvas) scanned to NaN, so the master kept the label it was
    /// handed and was written <c>DATAMAX = 1</c> over pixels up to 9.8 in the synthetic drizzle
    /// pipeline test. The mask below is <see cref="Stacking.MeanCombiner"/>'s: <c>Vector.Equals(v, v)</c>
    /// is false exactly on NaN lanes, which are replaced by the identity of the fold.
    /// <para><b>No number is NaN, not the fold's identity.</b> An all-NaN image has no observed range, and
    /// <c>(float.MaxValue, float.MinValue)</c> read as one: the FITS reader stored it as the image's labels,
    /// a peak of <c>float.MinValue</c> that <see cref="HasUnitScalePeak"/> calls unit-referred. NaN is the
    /// codebase's "no value" here: the FITS writer emits no <c>DATAMIN</c> / <c>DATAMAX</c> card for it, so
    /// the file round-trips to the same answer.</para>
    /// </remarks>
    internal static (float Min, float Max) ObservedRange(float[][,] channels)
    {
        var min = float.MaxValue;
        var max = float.MinValue;
        foreach (var channel in channels)
        {
            var span = MemoryMarshal.CreateReadOnlySpan(ref channel[0, 0], channel.Length);
            var i = 0;
            if (Vector.IsHardwareAccelerated && span.Length >= Vector<float>.Count)
            {
                var lowest = new Vector<float>(float.MinValue);
                var highest = new Vector<float>(float.MaxValue);
                var maxVec = lowest;
                var minVec = highest;
                for (; i <= span.Length - Vector<float>.Count; i += Vector<float>.Count)
                {
                    var v = new Vector<float>(span.Slice(i, Vector<float>.Count));
                    var isNumber = Vector.Equals(v, v);
                    maxVec = Vector.Max(maxVec, Vector.ConditionalSelect(isNumber, v, lowest));
                    minVec = Vector.Min(minVec, Vector.ConditionalSelect(isNumber, v, highest));
                }

                for (var k = 0; k < Vector<float>.Count; k++)
                {
                    max = MathF.Max(max, maxVec[k]);
                    min = MathF.Min(min, minVec[k]);
                }
            }

            for (; i < span.Length; i++)
            {
                var v = span[i];
                if (!float.IsNaN(v))
                {
                    max = MathF.Max(max, v);
                    min = MathF.Min(min, v);
                }
            }
        }

        // max < min only when no lane or sample held a number: every number moves both folds.
        return max < min ? (float.NaN, float.NaN) : (min, max);
    }

    /// <summary>
    /// The range a read records: the file's stated <c>DATAMIN</c> / <c>DATAMAX</c> when it states a usable
    /// pair (<see cref="NeedsMinMaxRecalc"/>), else the <see cref="ObservedRange"/> of the planes. With
    /// <paramref name="validateRange"/> a stated pair is also checked against the samples, and a pair they
    /// leave is replaced by the observed range; a stated range WIDER than the samples stands, since a
    /// writer may state a sensor's full scale.
    /// </summary>
    /// <remarks>
    /// <para><b>Why validating is opt-in.</b> Every file TianWen writes states its range, and we believe
    /// what we wrote: checking costs a full pass over the planes on every read, measured at +22 percent
    /// on the read of a 26 MP float sub (18.0 against 22.1 ms) and of a 3 x 11 MP master (22.9 against
    /// 28.0 ms; <c>FitsRangeCheckBenchmarks</c>, win-arm64, Release). The one known liar is a 2026-08
    /// drizzle weight sidecar written with <c>DATAMAX = 1</c> over weights of 30 to 70 (#804), whose
    /// writer is fixed; a caller that must survive such a file asks for validation, and the command that
    /// checks an archive is #951.</para>
    /// <para><b>A fold, not a compare-only scan.</b> An early-exit scan for a contradicting sample was
    /// measured SLOWER than the fold that answers the whole question (5.5 against 3.8 ms on the 26 MP
    /// sub), so validation folds once and compares the two ranges.</para>
    /// </remarks>
    internal static (float Min, float Max) ResolveRange(float[][,] channels, float statedMin, float statedMax, bool validateRange)
    {
        if (NeedsMinMaxRecalc(statedMin, statedMax))
        {
            return ObservedRange(channels);
        }

        if (!validateRange)
        {
            return (statedMin, statedMax);
        }

        // NaN compares false, so a plane with no number keeps the stated range.
        var (observedMin, observedMax) = ObservedRange(channels);
        return observedMin < statedMin || observedMax > statedMax ? (observedMin, observedMax) : (statedMin, statedMax);
    }

    /// <summary>
    /// Creates a jagged channel array structure: an array of 2D float arrays, one per channel.
    /// This avoids a single huge LOH allocation for multi-channel images.
    /// </summary>
    internal static float[][,] CreateChannelData(int channelCount, int height, int width)
    {
        var channels = new float[channelCount][,];
        for (var c = 0; c < channelCount; c++)
        {
            channels[c] = new float[height, width];
        }
        return channels;
    }

    /// <summary>
    /// Ref-counted channel buffers, harvested from the channels' <see cref="Channel.Buffer"/> at
    /// construction: set when the image wraps camera-owned data (the buffer travels WITH its
    /// channel; there is no attach-after-construct step). Null for images whose channels own their
    /// arrays outright (debayer/normalize output, tests, file loads).
    /// </summary>
    private ChannelBuffer?[]? _channelBuffers = HarvestBuffers(initialChannels);

    /// <summary>
    /// Whether <see cref="Release"/> has run. Distinct from a null <see cref="_channelBuffers"/>, which
    /// is also how an image that never carried recyclable buffers looks - see <see cref="TryLease"/>,
    /// which is the only thing that needs to tell those two apart.
    /// </summary>
    private volatile bool _released;

    /// <summary>
    /// Set when <see cref="Release"/> actually handed arrays back, which makes every subsequent read
    /// through <see cref="Planes"/> throw instead of returning pixels somebody else now owns.
    /// </summary>
    /// <remarks>
    /// <para><b>Why this is not simply <see cref="_released"/>.</b> Release is a no-op for a
    /// self-owned frame, and convention 2's "release the image and go on reading it" call sites are
    /// correct -- an invariant of <c>docs/plans/frame-lifecycle.md</c> and pinned by
    /// <c>FitsPooledReadTests.UnpooledRead_CarriesNoBuffer_SoReleaseStaysANoOp</c>. Throwing on
    /// <see cref="_released"/> would break every one of them. What is never correct is reading a
    /// frame whose arrays went back to a camera or a pool, and that is exactly the case where
    /// <c>HarvestBuffers</c> found something to release.</para>
    /// <para><b>Why the check had to move here at all.</b> <see cref="ChannelBuffer.Data"/> has
    /// guarded itself since it was written -- and has never had a single call site, because every
    /// pixel read in the tree goes through <see cref="Channel.Data"/>, a plain field. So the loud
    /// failure the policy claimed for conventions 1 and 3 did not exist: reading a released camera
    /// frame returned whatever the driver had since put in that array. One choke point, one volatile
    /// read, at frame granularity for any loop that hoists <see cref="ResidentPlanes"/> as it must.</para>
    /// <para>Set BEFORE the buffers are released, so a racing reader cannot slip between the handback
    /// and the poison.</para>
    /// </remarks>
    private volatile bool _recycled;

    private static ChannelBuffer?[]? HarvestBuffers(ImmutableArray<Channel> channels)
    {
        ChannelBuffer?[]? buffers = null;
        for (var c = 0; c < channels.Length; c++)
        {
            if (channels[c].Buffer is { } buffer)
            {
                buffers ??= new ChannelBuffer?[channels.Length];
                buffers[c] = buffer;
            }
        }
        return buffers;
    }

    /// <summary>Whether <see cref="Release"/> was called on this image (also for a self-owned frame, where it frees
    /// nothing): for a test that pins who releases what.</summary>
    internal bool IsReleased => _released;

    /// <summary>
    /// Spends this image's ownership: releases all ref-counted channel buffers, and once the last
    /// holder releases, the backing <c>float[,]</c> goes back to the camera (convention 1) or to
    /// <c>Array2DPool</c> (convention 3) for reuse. A no-op for a self-owned frame (convention 2).
    /// Safe to call multiple times: idempotent.
    /// </summary>
    /// <remarks>
    /// This is the OWNERSHIP verb and the only thing "released" means on this type. Dropping the float
    /// planes to save memory is <see cref="TryEvictFloatPlanes"/> instead -- reversible, and it leaves
    /// the image perfectly usable. See the frame-ownership notes on <see cref="Image"/> for which
    /// convention a given frame arrived under.
    /// </remarks>
    public void Release()
    {
        // Set before the exchange so a concurrent TryLease that reads a null buffer array cannot then
        // read a stale "not released yet" and hand out planes this call is about to give back.
        _released = true;

        if (Interlocked.Exchange(ref _channelBuffers, null) is { } buffers)
        {
            // Before the handback, not after: a reader racing this call must meet the exception
            // rather than the window in which the array is already somebody else's.
            _recycled = true;

            for (var c = 0; c < buffers.Length; c++)
            {
                buffers[c]?.Release();
            }
        }
    }

    /// <summary>
    /// calculate image pixel value on subpixel level
    /// </summary>
    /// <param name="x1"></param>
    /// <param name="y1"></param>
    /// <returns></returns>
    /// <remarks>
    /// Convenience for a caller that samples a handful of points. Anything sampling PER PIXEL must
    /// hoist <see cref="ResidentPlanes"/> out of its loop and use the plane-taking overload instead:
    /// resolving residency is a struct copy, a dependent load and a length check, which is nothing per
    /// star and 12.6M times nothing for a 2048-square colour warp -- measured at +8.7% to +20.3% on
    /// those loops before the hoist (`WarpBenchmarks`).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.AggressiveInlining)]
    private float SubpixelValue(int channel, float x1, float y1)
        => SubpixelValue(Planes[channel].Data, x1, y1);

    /// <summary>
    /// Every channel's plane with residency resolved ONCE, for a loop that samples per pixel.
    /// </summary>
    /// <remarks>
    /// The array is a snapshot: it holds the planes themselves, so it cannot be invalidated by a
    /// release landing mid-loop the way a re-read of the channel array could. That is deliberate --
    /// a guarantee of residency must not outlive the operation that established it, and holding the
    /// arrays is what makes the guarantee true rather than merely claimed. A kernel that runs in bands takes it once,
    /// before them, so the bands never resolve residency against each other.
    /// </remarks>
    internal float[][,] ResidentPlanes()
    {
        var planes = Planes;
        var arrays = new float[planes.Length][,];
        for (var c = 0; c < planes.Length; c++)
        {
            arrays[c] = planes[c].Data;
        }

        return arrays;
    }

    /// <summary>
    /// <see cref="SubpixelValue(ReadOnlySpan{float}, int, int, float, float)"/> over a whole plane, for a
    /// caller sampling a handful of positions. A loop that samples every destination pixel should take
    /// the flat view ONCE and call the span overload, exactly as it resolves residency once through
    /// <see cref="ResidentPlanes"/>: the view is a bounds check and a length read, and per-sample work
    /// is the one place that cost shows.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.AggressiveInlining)]
    private static float SubpixelValue(float[,] channelData, float x1, float y1)
    {
        if (channelData.Length == 0)
        {
            return float.NaN;
        }

        return SubpixelValue(MemoryMarshal.CreateReadOnlySpan(ref channelData[0, 0], channelData.Length),
            channelData.GetLength(1), channelData.GetLength(0), x1, y1);
    }

    /// <summary>
    /// Bilinear sample of a row-major plane at a fractional position: the four taps around
    /// (<paramref name="x1"/>, <paramref name="y1"/>), a tap outside the plane or NaN dropping to the
    /// nearest-tap rule below. NaN when the truncated position is outside the plane.
    /// </summary>
    /// <remarks>
    /// The plane is a flat span plus its width because every bilinear warp and every planetary
    /// accumulate comes through here once per destination pixel, and the read's spelling is the cost:
    /// a <c>[y, x]</c> on a <c>float[,]</c> is a multiply plus two bounds checks per tap that a flat
    /// index pays once (<c>PlaneAccessBenchmarks</c>, <c>WarpBenchmarks</c>). The bounds are
    /// established up front, so the flat index cannot leave the plane.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.AggressiveInlining)]
    internal static float SubpixelValue(ReadOnlySpan<float> plane, int width, int height, float x1, float y1)
    {
        // assumes that maxVal < long.MaxValue
        // The cast cuts off by itself; MathF.Truncate before it is a call to a function in a program made for any x64 processor.
        var x_trunc = (long)x1;
        var y_trunc = (long)y1;

        if (x_trunc < 0 || x_trunc >= width || y_trunc < 0 || y_trunc >= height)
        {
            return float.NaN;
        }

        var i0 = (int)(y_trunc * width + x_trunc);
        if (x_trunc == x1 && y_trunc == y1)
        {
            return plane[i0];
        }

        var x_frac = x1 - x_trunc;
        var y_frac = y1 - y_trunc;
        {
            const int tl = 0;
            const int tr = 1;
            const int bl = 2;
            const int br = 3;

            byte mask = 0;
            Span<float> pixels = stackalloc float[4];
            pixels.Fill(float.NaN);

            pixels[tl] = plane[i0];
            if (x_trunc < width - 1)
            {
                pixels[tr] = plane[i0 + 1];
            }

            if (y_trunc < height - 1)
            {
                pixels[bl] = plane[i0 + width];
            }

            if (x_trunc < width - 1 && y_trunc < height - 1)
            {
                pixels[br] = plane[i0 + width + 1];
            }

            for (var i = 0; i < 4; i++)
            {
                if (!float.IsNaN(pixels[i]))
                {
                    mask |= (byte)(1 << i);
                }
            }

            if ((mask & 0b1111) == 0b1111)
            {
                return pixels[tl] * (1 - x_frac) * (1 - y_frac)
                    + pixels[tr] * x_frac * (1 - y_frac)
                    + pixels[bl] * (1 - x_frac) * y_frac
                    + pixels[br] * x_frac * y_frac;
            }
            else
            {
                int main;
                if (x_frac <= 0.5f && y_frac <= 0.5f)
                {
                    main = tl;
                }
                else if (x_frac > 0.5f && y_frac <= 0.5f)
                {
                    main = tr;
                }
                else if (x_frac <= 0.5f && y_frac > 0.5f)
                {
                    main = bl;
                }
                else
                {
                    main = br;
                }

                // if the main pixel is not lit, return NaN
                if ((mask & (1 << main)) == (1 << main))
                {
                    return pixels[main];
                }
                // for now, return NaN if any non-main pixel is NaN, a better approach would be to interpolate using only the available pixels
                else
                {
                    return float.NaN;
                }
            }
        }
    }

    /// <summary>
    /// Scales the floating-point values of the image data so the unit-space FULL SCALE (1.0) maps to
    /// <paramref name="newMaxValue"/>.
    /// </summary>
    /// <param name="missingValue">Use this value for missing pixels</param>
    /// <remarks>This method is intended for images that have been obtained via <see cref="ScaleFloatValuesToUnit"/> floating-point data (i.e., Float32 bit
    /// depth and values in [0, 1]). If the image is already denormalized or uses a different bit depth, no
    /// scaling is performed. Note the mapping is full-scale-to-full-scale, not peak-to-peak: a
    /// full-scale-normalised image (see <see cref="UnitScaleDivisor"/>) whose observed peak sits below 1.0
    /// lands with its peak proportionally below <paramref name="newMaxValue"/> -- which round-trips the
    /// original ADU values, rather than stretching the frame's own peak to <paramref name="newMaxValue"/>.</remarks>
    /// <param name="newMaxValue">The value the unit-space full scale (1.0) is mapped to. Must be greater than zero.</param>
    /// <returns>An Image instance containing the denormalized data. If the
    /// image is already denormalized or not in Float32 bit depth, the original image is returned unchanged.</returns>
    public Image ScaleFloatValues(float newMaxValue, float missingValue = float.NaN)
    {
        if (BitDepth != BitDepth.Float32 || (newMaxValue != MaxValue && !IsUnitReferred))
        {
            return ScaleFloatValuesToUnit().ScaleFloatValues(newMaxValue);
        }

        var (channelCount, width, height) = Shape;
        var denormalized = CreateChannelData(channelCount, height, width);

        for (var c = 0; c < channelCount; c++)
        {
            var src = GetChannelSpan(c);
            var dst = MemoryMarshal.CreateSpan(ref denormalized[c][0, 0], denormalized[c].Length);
            MultiplyScalar(src, newMaxValue, dst);
        }

        // The stamped MaxValue is the OBSERVED peak scaled by the same factor as the pixels (for a
        // legacy peak-normalised input MaxValue == 1 this is exactly newMaxValue, as before).
        return new Image(denormalized, BitDepth.Float32, MaxValue * newMaxValue, MinValue * newMaxValue, pedestal * newMaxValue, RescaleMeta(newMaxValue));
    }

    /// <summary>
    /// Divides image by the sensor's fixed ADU full-scale when known (<see cref="ImageMeta.SensorFullScaleAdu"/>),
    /// otherwise by <see cref="MaxValue"/> -- scaling the floating-point values into <c>[0, 1]</c>. A live
    /// camera capture normalises against its sensor's true saturation point rather than its own observed
    /// peak, so an under-exposed frame correctly lands below 1.0 instead of always stretching its own max
    /// to exactly 1.0; a source without that metadata (file imports, calibration masters, ...) falls back
    /// to the prior observed-peak behaviour unchanged.
    /// </summary>
    /// <param name="missingValue">Use this value for missing pixels</param>
    /// <returns></returns>
    public Image ScaleFloatValuesToUnit(float missingValue = float.NaN)
    {
        // NO-OP for already normalized images
        // Already unit-referred: return the image untouched rather than paying a full pass to divide
        // by something indistinguishable from 1. On a 25 MP master that pass is not free. A declared
        // unit image whose highlights stand above 1 (a deblur's, #2504) is on its scale already too:
        // dividing it by its own peak would put every step after it on another.
        if (IsUnitReferred)
        {
            return this;
        }

        return ScaledByUnitScaleDivisor();
    }

    /// <summary>
    /// The factor a model that takes <c>[0, 1]</c> needs this image divided by: its peak when it says it is on a unit
    /// scale and its highlights stand above 1.0 (a deblurred star, #2504), otherwise 1. GraXpert's background model and
    /// TianWen's ONNX denoiser, deconvolvers and star remover refuse a peak above 1.5.
    /// </summary>
    /// <remarks>
    /// A step that must write on its input's scale divides by this into the model and multiplies the model's result
    /// back by it (<see cref="MultipliedBy"/>), as <c>NarrowbandCombination</c>'s one-scale routine does for the deblur.
    /// A program that only needs its input in range (the enhance) takes <see cref="ScaleFloatValuesIntoModelRange"/>.
    /// </remarks>
    internal float ModelRangeDivisor => imageMeta.UnitReferred && float.IsFinite(MaxValue) && MaxValue > 1f ? MaxValue : 1f;

    /// <summary>
    /// <see cref="ScaleFloatValuesToUnit"/>, and an image that says it is on a unit scale whose highlights stand above
    /// 1.0 divided by its peak as well (<see cref="ModelRangeDivisor"/>), for a model that takes <c>[0, 1]</c>. That is
    /// what such an image got before it could say its scale (#2504), so the programs that hand one to their models (the
    /// enhance pipeline, at <c>SharpenPipeline.ProcessAsync</c>, for every route) are as they were; the pipeline's result is on
    /// <c>[0, 1]</c> and says what it divided by (<c>SharpenResult.ModelRangeDivisor</c>), so a writer multiplies it back (#2804).
    /// </summary>
    internal Image ScaleFloatValuesIntoModelRange() => ModelInputDivisor == 1f ? this : ScaledByUnitScaleDivisor();

    /// <summary>
    /// The one divisor a model's input gets, in training and at inference (#2736): 1, the frame as it came, where no sample
    /// stands above 1.0 (a master on <c>[0, 1]</c>), else <see cref="UnitScaleDivisor"/>, the sensor's full scale where the
    /// frame declares one (<c>SATURATE</c>), else its peak. A frame whose peak sits in <c>(1, 2]</c> with no <c>UNITREF</c>
    /// (a flat-divided or drizzled master, a saturated star off axis at 1.05) is divided by that peak, as the exporter always
    /// did: a model takes <c>[0, 1]</c> and refuses more. 1 as well where the frame has no finite peak to divide by.
    /// </summary>
    /// <remarks>
    /// <see cref="ScaleFloatValuesIntoModelRange"/> divides by exactly this, and every training exporter
    /// (<c>DatasetTileExporter.ToUnitRange</c>) takes its divisor from it: a private copy of the rule in any one of them drifts
    /// out of agreement with inference, which is what #2736 found. Public because the training projects do not see Lib's internals.
    /// </remarks>
    public float ModelInputDivisor
    {
        get
        {
            if (!float.IsFinite(MaxValue) || MaxValue <= 1f)
            {
                return 1f;
            }
            var divisor = UnitScaleDivisor;
            return float.IsFinite(divisor) && divisor > 0f ? divisor : 1f;
        }
    }

    /// <summary>
    /// <see cref="ModelInputDivisor"/> where the unit range's peak is read over <paramref name="area"/> alone: the
    /// well-covered stretch's unit range (<see cref="WellCoveredStretch"/>, the owner's rule of 2026-12-07), so a pixel of the thin
    /// border, which on eta Car 2026-02-20 stands 8 times the well-covered peak, does not decide where 1.0 lands. Asked only
    /// under <c>StretchWellCovered</c>; the whole frame's answer is <see cref="ModelInputDivisor"/>. 1 where the frame needs
    /// no division (<see cref="ModelInputDivisor"/> is 1) or nothing inside the area reaches past 1; a declared sensor full
    /// scale is the floor, as it is for the whole frame. The data's maximum inside the area, NaN-aware, the frame's label
    /// left out since it is the whole frame's. A pixel outside the area may then exceed 1, which the stretch takes to its
    /// ceiling, and no tile is cut there.
    /// </summary>
    public float ModelInputDivisorWithin(PixelRect area)
    {
        if (ModelInputDivisor == 1f)
        {
            return 1f;
        }
        var dataMax = float.NegativeInfinity;
        var width = Width;
        var x0 = Math.Max(0, area.X);
        var x1 = Math.Min(width, area.Right);
        for (var c = 0; c < ChannelCount; c++)
        {
            var span = GetChannelSpan(c);
            for (var y = Math.Max(0, area.Y); y < Math.Min(Height, area.Bottom); y++)
            {
                foreach (var v in span.Slice((y * width) + x0, Math.Max(0, x1 - x0)))
                {
                    if (!float.IsNaN(v) && v > dataMax)
                    {
                        dataMax = v;
                    }
                }
            }
        }
        var peak = imageMeta.SensorFullScaleAdu is { } adu ? MathF.Max(adu, dataMax) : dataMax;
        return float.IsFinite(peak) && peak > 1f ? peak : 1f;
    }

    /// <summary>
    /// <paramref name="model"/> (one that takes <c>[0, 1]</c>) run on this image on its own scale: divided by
    /// <see cref="ModelRangeDivisor"/> on the way in and the result multiplied back on the way out, saying it is on this
    /// image's unit scale; just the model's result where no divide is needed. The caller owns the result and this image.
    /// </summary>
    internal async Task<Image> ThroughModelRangeAsync(Func<Image, Task<Image>> model)
        => (await ThroughModelRangeAsync(async into => (await model(into), (Image?)null))).Result;

    /// <summary>
    /// <see cref="ThroughModelRangeAsync(Func{Image, Task{Image}})"/> for a model that also hands back a second image on its
    /// input's scale (a gradient model's background): both come back multiplied, on this image's scale.
    /// </summary>
    internal async Task<(Image Result, Image? Extra)> ThroughModelRangeAsync(Func<Image, Task<(Image Result, Image? Extra)>> model)
    {
        var divisor = ModelRangeDivisor;
        if (divisor <= 1f)
        {
            return await model(this);
        }

        var into = MultipliedBy(1f / divisor, imageMeta.Rescale(1f / divisor));
        var (result, extra) = await model(into);
        var back = Back(result);
        var extraBack = extra is null ? null : Back(extra);
        into.Release();
        return (back, extraBack);

        // A model that passed its input through handed back `into`, which is released above, once.
        Image Back(Image image)
        {
            var multiplied = image.MultipliedBy(divisor, image.ImageMeta.Rescale(divisor) with { UnitReferred = true });
            if (!ReferenceEquals(image, into))
            {
                image.Release();
            }
            return multiplied;
        }
    }

    /// <summary>
    /// This image, made from <paramref name="source"/> after <see cref="ScaleFloatValuesToUnit"/>, back on the scale
    /// <paramref name="source"/> came in: a new image in its ADU, or this one where <paramref name="source"/> was on a unit scale
    /// already. A step writes on its input's scale, so a file and its siblings still compare (#2202).
    /// </summary>
    internal Image BackOnTheScaleOf(Image source)
        => source.IsUnitReferred
            ? this
            : MultipliedBy(source.UnitScaleDivisor, imageMeta.Rescale(source.UnitScaleDivisor) with { UnitReferred = false }, unitReferred: false);

    /// <summary>
    /// This image, a LINEAR result of the enhance program run on <paramref name="source"/>, back on the scale <paramref name="source"/>
    /// came in (#2804). <paramref name="modelRangeDivisor"/> is <see cref="Enhancement.SharpenResult.ModelRangeDivisor"/>: what the pipeline
    /// divided a unit-referred input with a lifted star (#2504) by for its models, which this multiplies by; where it is 1 this is
    /// <see cref="BackOnTheScaleOf"/>. Not part of <see cref="BackOnTheScaleOf"/>, as flatten, the tone steps and the gradient step never
    /// divided by it (the gradient step multiplies back itself). A stretched result stays on [0, 1] and is not passed here.
    /// </summary>
    public Image BackOnTheScaleOfAnEnhanceOf(Image source, float modelRangeDivisor)
        => modelRangeDivisor > 1f
            ? MultipliedBy(modelRangeDivisor, imageMeta.Rescale(modelRangeDivisor) with { UnitReferred = true })
            : BackOnTheScaleOf(source);

    /// <summary>
    /// This image, a step's result made from <paramref name="source"/>, drawn from [0, 1] the way <paramref name="source"/> would be:
    /// every sample divided by <paramref name="source"/>'s <see cref="UnitScaleDivisor"/> (not by this image's own peak, which a
    /// step moves), as a new image; this one where <paramref name="source"/> is on a unit scale already.
    /// </summary>
    /// <param name="source">The image this one was made from.</param>
    public Image OnUnitScaleOf(Image source)
    {
        if (source.IsUnitReferred)
        {
            return this;
        }

        var inverse = 1f / source.UnitScaleDivisor;
        return MultipliedBy(inverse, RescaleMeta(inverse), unitReferred: true);
    }

    /// <summary>
    /// A new image, every sample multiplied by <paramref name="factor"/> (positive), labelled with <paramref name="meta"/>:
    /// how a model's result comes back onto the scale its input was divided from (<see cref="ModelRangeDivisor"/>).
    /// </summary>
    /// <param name="factor">What every sample is multiplied by.</param>
    /// <param name="meta">The result's metadata, on the result's scale.</param>
    /// <param name="unitReferred">Whether the result's samples are on a unit scale; null where they are when this image's are.</param>
    internal Image MultipliedBy(float factor, ImageMeta meta, bool? unitReferred = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(factor);
        var (channelCount, width, height) = Shape;
        var scaled = CreateChannelData(channelCount, height, width);
        for (var c = 0; c < channelCount; c++)
        {
            var src = GetChannelSpan(c);
            var dst = MemoryMarshal.CreateSpan(ref scaled[c][0, 0], scaled[c].Length);
            MultiplyScalar(src, factor, dst);
        }

        return new Image(scaled, BitDepth.Float32, MaxValue * factor, MinValue * factor, pedestal * factor, meta, unitReferred ?? SamplesAreUnitReferred);
    }

    /// <summary>
    /// <see cref="ScaleFloatValuesToUnit"/> for a producer that promises no sample above 1.0: it divides
    /// by the same <see cref="UnitScaleDivisor"/> whenever the peak EXCEEDS 1.0, including the band up to
    /// 2.0 that <see cref="HasUnitScalePeak"/> counts as unit-referred, and returns this image untouched
    /// otherwise.
    /// </summary>
    /// <remarks>
    /// The two ask different questions. <see cref="ScaleFloatValuesToUnit"/> asks whether the samples are
    /// ADU, and a flat-divided sub whose saturated star off axis reads 1.05 is not, so it is rightly left
    /// alone (see <see cref="UnitScaleTolerance"/>). This asks whether anything is above 1, which is what a
    /// written stacked master promises: a starless or nebula-only layer normalised to a sky of 0.5 can peak
    /// at 1.5, and the tolerant question wrote it unscaled with <c>DATAMAX = 1.5</c>, which a viewer clips
    /// above 1. A NaN peak (no finite pixel) is left alone: there is nothing to divide by.
    /// </remarks>
    internal Image ScaleFloatValuesToUnitCeiling()
    {
        if (MaxValue <= 1.0f || float.IsNaN(MaxValue))
        {
            return this;
        }

        return ScaledByUnitScaleDivisor();
    }

    /// <summary>
    /// The one body behind <see cref="ScaleFloatValuesToUnit"/> and <see cref="ScaleFloatValuesToUnitCeiling"/>,
    /// which differ only in WHEN they divide: new planes, every channel by <see cref="UnitScaleDivisor"/>.
    /// </summary>
    private Image ScaledByUnitScaleDivisor()
    {
        var (channelCount, width, height) = Shape;
        var normalized = CreateChannelData(channelCount, height, width);
        var invMax = 1.0f / UnitScaleDivisor;

        for (var c = 0; c < channelCount; c++)
        {
            var src = GetChannelSpan(c);
            var dst = MemoryMarshal.CreateSpan(ref normalized[c][0, 0], normalized[c].Length);
            MultiplyScalar(src, invMax, dst);
        }

        return new Image(normalized, BitDepth.Float32, MaxValue * invMax, MinValue * invMax, pedestal * invMax, RescaleMeta(invMax),
            samplesAreUnitReferred: true);
    }

    /// <summary>
    /// The divisor the canonical [0, 1] normalisation uses: the sensor's fixed ADU full-scale when
    /// known (<see cref="ImageMeta.SensorFullScaleAdu"/>, e.g. from a live camera's MaxADU or a FITS
    /// SATURATE card) so the conversion is stable across frames, otherwise the observed peak
    /// (<see cref="MaxValue"/>). Never below the observed peak -- a hot pixel or calibration artifact
    /// above the nominal full-scale must not map above 1.0. Single source of truth shared by
    /// <see cref="ScaleFloatValuesToUnit"/>, <see cref="ScaleFloatValuesToUnitInPlace"/>, and the
    /// TIFF export normalisation (a private divisor in any one of them drifts out of agreement with
    /// the others -- the TiffRoundTripTests comparison is the regression guard).
    /// </summary>
    internal float UnitScaleDivisor => imageMeta.SensorFullScaleAdu is { } adu ? MathF.Max(adu, MaxValue) : MaxValue;

    /// <summary>
    /// How far above 1.0 a peak may sit and still count as unit-referred.
    /// </summary>
    /// <remarks>
    /// <para>A tolerance is required, not merely nice: the exact maximum is not a property of the
    /// SCALE, it is one pixel. A quantized <c>.fz</c> decode is 1-ulp noisy, so a master written
    /// normalised reads back a hair over one -- and on the frame that exposed this, exactly ONE pixel
    /// of 24.9 million exceeded 1.0, by 15 ulps, in the BLUE channel, while <see cref="MaxValue"/> is
    /// image-wide, so it changed how the RED channel was measured.</para>
    /// <para>Decode noise is NOT the only way a unit-referred frame overshoots, which is what a
    /// 1e-3 bound got wrong, and the other way is arithmetic rather than noise: FLAT DIVISION. A
    /// saturated pixel normalises to exactly 1.0, and dividing it by a normalised flat that sits
    /// BELOW one -- which is what vignetting means -- must land above one. So every saturated star
    /// off the optical axis exceeds unit scale by construction, and the ceiling is
    /// <c>1 / min(flat)</c>.</para>
    /// <para>Measured on a 135-frame 10P/Tempel stack (QHY294C, SV 545 at f/4.5): 45 samples of 12.1
    /// million reached 1.025, twenty-five times the old bound. Each sits at a saturated star well off
    /// axis -- flat 0.9591 at (4095,1485) gives 1.0427, flat 0.9487 at (71,2303) gives 1.0541 --
    /// while the same arithmetic at the field centre (flat 1.0183) yields 0.9820 and overshoots
    /// nothing. Read back from disk that master was classified ADU, so the histogram binned [0,1]
    /// data at face value and <c>FindStarsAsync</c> returned NO stars.</para>
    /// <para>So the bound is a factor, not an epsilon: anything at or under 2.0 is unit-referred.
    /// Real vignetting reaches perhaps 30-40%, i.e. an overshoot ceiling near 1.4-1.7, and 2.0 is two
    /// orders of magnitude below the nearest competing scale (8-bit, 255) -- so it covers the physics
    /// without ever mistaking one scale for the other, while a float image carrying real ADU peaks in
    /// the thousands and is nowhere near it. It is a bound and not a guarantee: a pathological flat
    /// (this one dips to 0.0218 in an unilluminated corner, implying 45.96) could still exceed it, so
    /// a producer must not rely on this to launder an unnormalised frame.</para>
    /// </remarks>
    private const float UnitScaleTolerance = 1.0f;

    /// <summary>
    /// Are the samples on a unit scale (1.0 is full scale) rather than ADU? The image's metadata says so
    /// (<see cref="ImageMeta.UnitReferred"/>, the file's <c>UNITREF</c> card), or else its peak does
    /// (<see cref="HasUnitScalePeak"/>).
    /// </summary>
    /// <remarks>
    /// <para>The ONE answer to that question. It used to be asked in two places in two spellings --
    /// <c>Image.Histogram</c>'s <c>MaxValue &lt;= 1.0f</c> and
    /// <c>AstroImageDocument.AdoptImageAsync</c>'s <c>MaxValue &gt; 1.0f + float.Epsilon</c> -- which
    /// agreed only because they were exact complements of an exact test. Give a tolerance to one and
    /// not the other and a band opens up where an image is left un-normalised AND refused the histogram
    /// rescale, which fails the way described on <see cref="IsUnitScaledFloat"/>.</para>
    /// <para>It was then asked of the peak alone, as <see cref="HasUnitScalePeak"/>, and a peak cannot
    /// tell a deblurred star from ADU: 10P/Tempel 2's master came back from BlurXTerminator peaking at
    /// 2.995, was read as ADU, and showed no stars (#2504). So the peak is now the fallback for an
    /// image that does not say, and this is the question every consumer asks.</para>
    /// </remarks>
    internal bool IsUnitReferred => imageMeta.UnitReferred || HasUnitScalePeak;

    /// <summary>
    /// Is the peak at or near 1.0? The guess at <see cref="IsUnitReferred"/> for an image whose
    /// metadata does not say, and nothing more: a unit-referred image whose highlights stand above
    /// 2.0 does not have a unit-scale peak, and this says so.
    /// </summary>
    /// <remarks>
    /// Ask <see cref="IsUnitReferred"/> whether samples are unit-referred or ADU. Ask this only where
    /// the question really is the peak: whether the samples fit a <c>[0, 1]</c> container as they are
    /// (the float TIFF export).
    /// </remarks>
    internal bool HasUnitScalePeak => IsUnitScalePeak(MaxValue);

    /// <summary>
    /// <see cref="HasUnitScalePeak"/> for a peak that has been passed around on its own.
    /// </summary>
    /// <remarks>
    /// <see cref="StretchSolver"/> receives the max value rather than the image, and its answer has to
    /// match the image's: it produces the shader's NormFactor, while <see cref="Histogram"/> picks the
    /// divisor the CPU statistics are expressed in. The two disagreeing is a display that does not
    /// match its own histogram.
    /// </remarks>
    internal static bool IsUnitScalePeak(float maxValue) => maxValue <= 1.0f + UnitScaleTolerance;

    /// <summary>
    /// Float data already in <c>[0, 1]</c>, so a histogram may bin it into 65535 buckets.
    /// </summary>
    /// <remarks>
    /// Getting this wrong is silent and total: [0,1] samples binned at face value land in TWO bins, so
    /// <see cref="Background"/> reports a background of 0, so <c>FindStarsAsync</c> takes its "abnormal
    /// file" path and returns NO stars. No error, no warning, an empty list.
    /// </remarks>
    internal bool IsUnitScaledFloat => IsUnitReferred && (BitDepth is BitDepth.Float32 || samplesAreUnitReferred);

    /// <summary>
    /// The channel to detect stars in: green on a 3-channel image, channel 0 otherwise.
    /// </summary>
    /// <remarks>
    /// <para>Green because it carries twice the CFA sampling of red or blue, so it detects the most
    /// stars -- and because red is where the emission lives. An Ha-bright target puts most of its
    /// nebulosity in red, whose structure the detector reports as stars: measured on a Bubble Nebula
    /// master, red's MAD is 12.2 against 6.2 and 6.4 for green and blue, and a plate solve from red
    /// matched 1 of 102 detections to the catalog (rejected as noise) while green matched 10 of 109
    /// and blue 11 of 116, agreeing on the answer to about an arcsecond.</para>
    /// <para>Luminance is NOT the answer despite being 71% green by weight -- the same frame solves
    /// from green and blue and fails from a Rec.709 luma at 0 of 109, so the red term is enough to
    /// poison it. Measured, not assumed.</para>
    /// <para>Returns 0 for anything under 3 channels, which is what makes routing every caller through
    /// this safe: a mono frame or a Bayer MOSAIC (1 channel, debayered inside
    /// <see cref="FindStarsAsync"/>) is unaffected.</para>
    /// </remarks>
    public int ReferenceStarChannel => ReferenceStarChannelFor(ChannelCount);

    /// <inheritdoc cref="ReferenceStarChannel"/>
    public static int ReferenceStarChannelFor(int channelCount) => channelCount >= 3 ? 1 : 0;

    /// <summary>
    /// Convenience over <see cref="ImageMeta.Rescale"/> (the single implementation): rescales the
    /// scale-dependent metadata by the same factor applied to the pixel values. Without this,
    /// writing a normalised image to FITS would stamp a stale ADU-scale SATURATE against [0,1] data.
    /// </summary>
    private ImageMeta RescaleMeta(float pixelScaleFactor)
    {
        return imageMeta.Rescale(pixelScaleFactor);
    }

    /// <summary>
    /// In-place version of <see cref="ScaleFloatValuesToUnit"/>: divides all pixel values by the sensor's
    /// fixed ADU full-scale when known, otherwise by <see cref="MaxValue"/> (see <see cref="ScaleFloatValuesToUnit"/>),
    /// mutating the underlying channel arrays. Returns a new <see cref="Image"/> wrapping the same arrays.
    /// </summary>
    /// <remarks>
    /// <para>Internal only: callers must ensure the source image is not retained elsewhere.</para>
    /// <para><b>Frame ownership: convention 4, a CONSUMED input.</b> The result shares this image's
    /// arrays and carries <c>Buffer = null</c>, so release responsibility stays with this instance and
    /// the input must not be used again. See the frame-ownership notes on <see cref="Image"/>.</para>
    /// </remarks>
    internal Image ScaleFloatValuesToUnitInPlace(float missingValue = float.NaN) => ScaleToFullScaleInPlace(UnitScaleDivisor);

    /// <summary>
    /// <see cref="ScaleFloatValuesToUnitInPlace"/> against an EXPLICIT full scale rather than this
    /// frame's own <see cref="UnitScaleDivisor"/>.
    /// </summary>
    /// <remarks>
    /// <para>For a SEQUENCE of frames that will be integrated together, every frame has to be divided
    /// by the SAME number, or the integration sums inconsistently scaled data.
    /// <see cref="UnitScaleDivisor"/> falls back to the frame's own observed peak when nothing declares
    /// a saturation point, and that peak moves frame to frame -- a different star saturates, a cosmic
    /// ray lands, calibration divides by a different flat value at whichever pixel happens to be
    /// brightest. Normalising a sequence frame-by-frame therefore rescales each frame slightly
    /// differently, which is invisible per frame and shows up in the master as photometric scatter.</para>
    /// <para>So a caller normalising a sequence passes a scale that is a property of the CONTAINER
    /// rather than of the pixels -- <see cref="BitDepth.UnsignedFullScale"/> -- which is identical for
    /// every frame of the same source.</para>
    /// <para>Ownership is <see cref="ScaleFloatValuesToUnitInPlace"/>'s: convention 4, a CONSUMED
    /// input.</para>
    /// </remarks>
    /// <param name="fullScale">The value that maps to 1.0. Must be greater than zero.</param>
    internal Image ScaleToFullScaleInPlace(float fullScale)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fullScale);

        // Already unit-referred: return the image untouched rather than paying a full pass to divide
        // by something indistinguishable from 1. On a 25 MP master that pass is not free.
        if (IsUnitReferred)
        {
            return this;
        }

        var invMax = 1.0f / fullScale;

        // Through Planes, and ONCE: this mutates the arrays in place, so it must operate on resident
        // planes (an evicted channel is a 0x0 stub and plane[0, 0] would throw) and the rewrap below
        // has to carry the very same arrays it just scaled.
        var planes = Planes;
        for (var c = 0; c < ChannelCount; c++)
        {
            // NaN * invMax = NaN, so NaN values are preserved without branching.
            var plane = planes[c].Data;
            var span = MemoryMarshal.CreateSpan(ref plane[0, 0], plane.Length);
            MultiplyScalar(span, invMax, span);
        }

        // Rewrap the SAME arrays with rescaled per-channel min/max. Buffer deliberately NOT
        // carried over: the ref-counted release responsibility stays with the original Image
        // (callers treat the source as consumed but its Release() still owns the recycle); 
        // carrying the ref here would double-release a refcount-1 buffer.
        var rescaled = ImmutableArray.CreateBuilder<Channel>(planes.Length);
        foreach (var channel in planes)
        {
            rescaled.Add(channel with
            {
                MinValue = channel.MinValue * invMax,
                MaxValue = channel.MaxValue * invMax,
                Buffer = null,
            });
        }

        return new Image(rescaled.MoveToImmutable(), BitDepth.Float32, pedestal * invMax, RescaleMeta(invMax),
            samplesAreUnitReferred: true);
    }
}
