using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// Combines a group of calibration frames into a single master frame via
/// per-pixel median across the stack. Frames must share shape and bit depth
/// (the caller is expected to have pre-grouped them via <see cref="MasterGroupKey"/>).
/// <para>
/// Three entry points mirror the three calibration frame types:
/// </para>
/// <list type="bullet">
/// <item><see cref="BuildBiasMasterAsync"/>: plain median combine.</item>
/// <item><see cref="BuildDarkMasterAsync"/>: same as bias; no exposure-ratio
/// scaling (we group by exact exposure rather than scaling at master time).</item>
/// <item><see cref="BuildFlatMasterAsync"/>: per-frame normalization to mean=1
/// first (Bayer-aware for RGGB sensors), then median combine. Median rejects
/// transient star ghosts and sensor particles that would otherwise survive
/// a mean combine.</item>
/// </list>
/// <para>
/// Memory: all input frames are held in RAM simultaneously. For a typical
/// 30-frame × 3008² mono master that's ~1 GB; the per-pixel median scratch
/// uses a small <see cref="ArrayPool{T}"/> rental per worker thread, so the
/// asymptotic cost is dominated by the inputs.
/// </para>
/// </summary>
public static class MasterFrameBuilder
{
    /// <summary>Stamped into every persisted master's <c>SWCREATE</c> by
    /// <see cref="ProvenanceHeaders"/>: the builder's name, then the version and commit of the
    /// library (<see cref="BuildInfo.Program"/>, #3017). The <c>TianWen.</c> prefix is what
    /// <c>IntegrationFitsWriter.IsTianWenProduct</c> matches, so a cached calibration master parked
    /// where a scan can see it is recognised as our own output -- it used to inherit
    /// <c>SWCREATE='N.I.N.A. ...'</c> from its subs and pass as a raw calibration frame.</summary>
    public static string SoftwareCreator { get; } = $"TianWen.Imaging.Calibration.MasterFrameBuilder {BuildInfo.Program}";

    /// <summary>
    /// The provenance cards every persisted master should carry (task #25): <c>SWCREATE</c>
    /// declaring the builder, and the input capture-date SPAN as standard FITS <c>DATE-BEG</c> /
    /// <c>DATE-END</c> -- the seed metadata's DATE-OBS is one representative frame, and before
    /// epochs split the groups, that single date was all a 2021+2026 blend showed. Callers add
    /// their own cards on top (the dataset cache adds its fingerprint pair).
    /// </summary>
    public static Dictionary<string, (object Value, string Comment)> ProvenanceHeaders(IReadOnlyList<FrameInfo> inputs)
    {
        var extras = new Dictionary<string, (object Value, string Comment)>
        {
            ["SWCREATE"] = (SoftwareCreator, "Software that created this calibration master"),
        };
        var begin = default(DateTimeOffset);
        var end = default(DateTimeOffset);
        foreach (var f in inputs)
        {
            var t = f.Meta.ExposureStartTime;
            if (t == default)
            {
                continue;
            }
            if (begin == default || t < begin)
            {
                begin = t;
            }
            if (end == default || t > end)
            {
                end = t;
            }
        }
        if (begin != default)
        {
            extras["DATE-BEG"] = (begin.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), "Earliest input frame (UTC)");
            extras["DATE-END"] = (end.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), "Latest input frame (UTC)");
        }
        return extras;
    }

    /// <summary>The card a persisted master names its input set by (<see cref="InputSetFingerprint"/>),
    /// so a cache can tell a master built from THESE frames from one built from others under the same
    /// file name. The DSET prefix is historical (the dataset cache wrote it first) and stays, because
    /// renaming it would invalidate every master already on disk.</summary>
    public const string InputSetFingerprintCard = "DSETFPR";

    /// <summary>The card holding how many frames went into a persisted master.</summary>
    public const string InputCountCard = "DSETNIN";

    /// <summary>The card a master built by <c>tianwen stack</c> names its input frames' CONTENT by (<see cref="InputContentDigest"/>):
    /// frames put in the place of others under the same names and dates are other frames. A master written before 2026-12-22 has none and
    /// is trusted on <see cref="InputSetFingerprintCard"/> alone, as it was then.</summary>
    public const string InputContentCard = "DSETCON";

    // How much of each frame InputContentDigest reads: the header and the first rows, in one read of a disk that is slow to seek.
    private const int ContentBytesRead = 128 * 1024;

    /// <summary>
    /// SHA-256 digest (first 16 hex chars) of the sorted input identities. Uses each frame's
    /// path + DATE-OBS: a changed library (a night added/removed) changes the DATE-OBS set and
    /// so the digest, while a pure re-run over the same files reproduces it exactly.
    /// </summary>
    /// <remarks>
    /// Both master caches check it before trusting a file (<c>MasterCache</c> for the dataset,
    /// <c>StackingPipeline.BuildMastersAsync</c> for <c>tianwen stack</c>). A master's file name says
    /// which configuration it serves, never which frames built it: when calibration went from one
    /// set per degree to one set per temperature run (#307 <c>#96</c>), a drifting run's master took
    /// the name one degree's master already had, and a cache trusting the name served the old one.
    /// </remarks>
    /// <param name="inputs">The master's own frames.</param>
    /// <param name="pedestal">For a flat: the frames of the bias or dark-flat master taken out of each flat before it is normalised. Its
    /// fingerprint follows the flats' own: a pedestal changes the master's pixels and not its input set, so a flat built on the bias of last
    /// week was served after this week's bias frames were added.</param>
    public static string InputSetFingerprint(IReadOnlyList<FrameInfo> inputs, IReadOnlyList<FrameInfo>? pedestal = null)
        => pedestal is { Count: > 0 } ? InputSetFingerprint(inputs) + "+" + InputSetFingerprint(pedestal) : FingerprintOf(inputs);

    /// <summary>
    /// The digest of what is IN the frames a master is built from: each frame's name, size and first 128 KiB (its header and first rows;
    /// two exposures never share the noise in them), in the order of the names. Null when a frame cannot be read.
    /// </summary>
    /// <remarks>Not a digest of every byte, which would read a library of darks twice for each stack; the workbench's own key
    /// (<c>FrameDigestIndex</c>) is, and is what makes the step run at all.</remarks>
    public static string? InputContentDigest(IReadOnlyList<FrameInfo> inputs, IReadOnlyList<FrameInfo>? pedestal = null)
    {
        var text = new StringBuilder();
        foreach (var frame in inputs.OrderBy(static frame => Path.GetFileName(frame.Path), StringComparer.Ordinal).ThenBy(static frame => frame.Meta.ExposureStartTime))
        {
            if (ContentDigest.OfStart(frame.ReadPath, ContentBytesRead) is not { Length: > 0 } start)
            {
                return null;
            }

            text.Append(Path.GetFileName(frame.Path)).Append('|').Append(start).Append('\n');
        }

        var own = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
        return pedestal is not { Count: > 0 } ? own : InputContentDigest(pedestal) is { } under ? own + "+" + under : null;
    }

    /// <summary>
    /// The master at <paramref name="masterPath"/> states it was built from these very frames, and a flat from this very
    /// <paramref name="pedestal"/>: what a cache asks before it serves a file. The frames are opened only where all else agrees and the master
    /// says what was in them (<see cref="InputContentCard"/>).
    /// </summary>
    public static bool IsBuiltFrom(string masterPath, IReadOnlyList<FrameInfo> inputs, IReadOnlyList<FrameInfo>? pedestal = null)
        => File.Exists(masterPath)
            && ReadInputs(masterPath) is { } stated
            && stated.Count == inputs.Count
            && stated.Fingerprint == InputSetFingerprint(inputs, pedestal)
            && (stated.Content is not { } content || InputContentDigest(inputs, pedestal) is not { } now || content == now);

    private static string FingerprintOf(IReadOnlyList<FrameInfo> inputs)
    {
        var ids = inputs
            .Select(f => $"{Path.GetFileName(f.Path)}|{f.Meta.ExposureStartTime.UtcDateTime:O}")
            .OrderBy(s => s, StringComparer.Ordinal);
        var sb = new StringBuilder();
        // A flat's recipe changes what is built from the same frames (FlatRecipe); a bias or a dark has had one recipe.
        if (inputs.Count > 0 && inputs[0].Meta.FrameType is FrameType.Flat)
        {
            sb.Append(FlatRecipe).Append('\n');
        }
        foreach (var id in ids)
        {
            sb.Append(id).Append('\n');
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(hash)[..16];
    }

    /// <summary>Adds the input-set pair a cache checks a master by, on top of
    /// <see cref="ProvenanceHeaders"/>.</summary>
    /// <param name="headers">The cards the master is written with.</param>
    /// <param name="fingerprint">Its <see cref="InputSetFingerprint"/>.</param>
    /// <param name="count">How many frames it is built from.</param>
    /// <param name="content">Its <see cref="InputContentDigest"/>, for a cache that checks the frames' content too; null states none.</param>
    public static void AddInputSetCards(Dictionary<string, (object Value, string Comment)> headers, string fingerprint, int count, string? content = null)
    {
        headers[InputSetFingerprintCard] = (fingerprint, "TianWen master input-set fingerprint");
        headers[InputCountCard] = (count, "TianWen master input frame count");
        if (content is not null)
        {
            headers[InputContentCard] = (content, "TianWen master input content digest");
        }
    }

    /// <summary>
    /// The input set a persisted master declares (<see cref="InputSetFingerprintCard"/> and
    /// <see cref="InputCountCard"/>), or null for a file that states none, including every master
    /// written before a cache stamped them, so such a file reads as a miss and is rebuilt.
    /// </summary>
    public static (string Fingerprint, int Count)? ReadInputSet(string masterPath)
        => ReadInputs(masterPath) is { } inputs ? (inputs.Fingerprint, inputs.Count) : null;

    private static (string Fingerprint, int Count, string? Content)? ReadInputs(string masterPath)
    {
        try
        {
            using var fits = Image.OpenFitsHeader(masterPath);
            var header = fits.ReadFirstImageHduHeaderOnly()?.Header;
            // Asked as one question: a fingerprint that came back is proof the header did too, which
            // is what the second read needed and used to assert.
            if (header?.GetStringValue(InputSetFingerprintCard) is not { } fingerprint)
            {
                return null;
            }
            var count = header.GetIntValue(InputCountCard, -1);
            return (fingerprint, count, header.GetStringValue(InputContentCard) is { Length: > 0 } content ? content : null);
        }
        catch
        {
            return null; // unreadable / not a TianWen master -> treat as a miss, rebuild
        }
    }

    /// <summary>Combines bias frames via per-pixel median. Bias has no
    /// exposure-time dependence and tolerates a plain median; cosmic-ray hits
    /// on bias frames are rare enough that sigma-clip rejection isn't worth
    /// the v1 complexity.</summary>
    public static async Task<Image> BuildBiasMasterAsync(
        IReadOnlyList<FrameInfo> frames, CancellationToken cancellationToken = default, IProgress<int>? loaded = null,
        IProgress<(int Done, int Total)>? combined = null)
    {
        ValidateInput(frames);
        return await CombinePooledAsync(frames, static (images, strip) => BuildBiasMaster(images, strip), cancellationToken, loaded, combined);
    }

    /// <summary>Combines dark frames via per-pixel median. Frames must share
    /// exposure and temperature (caller groups via <see cref="MasterGroupKey"/>);
    /// no exposure-ratio scaling is applied because dark current is non-linear
    /// at short exposures and the noise model is more accurate when masters
    /// match their lights exactly.</summary>
    public static async Task<Image> BuildDarkMasterAsync(
        IReadOnlyList<FrameInfo> frames, CancellationToken cancellationToken = default, IProgress<int>? loaded = null,
        IProgress<(int Done, int Total)>? combined = null)
    {
        ValidateInput(frames);
        return await CombinePooledAsync(frames, static (images, strip) => BuildDarkMaster(images, strip), cancellationToken, loaded, combined);
    }

    /// <summary>Combines flat frames: subtract the <paramref name="pedestal"/> (master bias or
    /// master dark-flat) if one is supplied, per-frame normalize each to mean=1
    /// (Bayer-aware), then per-pixel median across the stack. The
    /// normalization step is essential: flats with different transparency
    /// or illumination level would otherwise contribute unequally to the
    /// median. Bayer flats normalize each of the four R/G/G/B Bayer
    /// positions independently so the CFA channel balance is preserved
    /// (different colours hit different cell types at different
    /// efficiencies, even on a "uniform" light source).
    ///
    /// <para><b>Why the pedestal has to come off first.</b> A recorded flat is
    /// <c>offset + signal</c>, and normalising that to mean=1 divides the offset in too, which
    /// makes the master flatter than the illumination it is meant to describe. The flat then
    /// UNDER-corrects: the correction it applies is scaled by <c>signal / (offset + signal)</c>.
    /// Measured on a real ASI533MC Pro frame, the bias sits at 788 ADU against a flat level of
    /// 38,912, so 2.03%, which leaves about 0.41% of a 20% corner vignette uncorrected. That is
    /// invisible in a finished picture and is NOT invisible to a denoiser trained on the result:
    /// it is a smooth position-dependent error identical in every sub of a session, so it
    /// survives every Noise2Noise pair intact and can be learned as signal.</para>
    ///
    /// <para>A bias is the right pedestal at typical flat exposures and a dark-flat is
    /// interchangeable with it there: on the reference archive a 1.09 s dark-flat medians 784 ADU
    /// against the bias's 788, because dark current over a second on a cooled sensor is nil. Bias
    /// is preferred because it needs no exposure match and because <c>IMAGETYP</c> is reliable for
    /// it, whereas 11% of that archive's dark-flats are written as <c>DARK</c>.</para></summary>
    /// <param name="frames">Raw flat frames to combine.</param>
    /// <param name="pedestal">Master bias or master dark-flat to remove from each flat BEFORE
    /// normalising, or null to combine the flats raw (the historical behaviour).</param>
    /// <param name="logger">Told what <see cref="FlatDefects"/> repaired, a warning past
    /// <see cref="FlatRepairWarningPhotosites"/> photosites.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="loaded">Told how many frames are read so far, after each one: the read is where a master of a hundred frames spends its time.</param>
    /// <param name="combined">Told each strip of the median combine as it is done (done, of total), on the combine's thread
    /// and in order: the combine of 200 bias frames of 2048 px stood 5.2 s with no word on DE1 (StackPhaseTimingProbe).</param>
    public static async Task<Image> BuildFlatMasterAsync(
        IReadOnlyList<FrameInfo> frames, Image? pedestal = null, ILogger? logger = null, CancellationToken cancellationToken = default, IProgress<int>? loaded = null,
        IProgress<(int Done, int Total)>? combined = null)
    {
        ValidateInput(frames);
        return await CombinePooledAsync(frames, (images, strip) => BuildFlatMaster(images, pedestal, logger, strip), cancellationToken, loaded, combined);
    }

    /// <summary>Repaired photosites past which the build warns: a few are a stray defect, this many is something
    /// that was on the sensor while the flats were taken (499 condensation droplets, 8,204 photosites, on the SV605CC
    /// flats of 2026-10-17).</summary>
    public const int FlatRepairWarningPhotosites = 100;

    /// <summary>What a flat master's recipe is called inside its fingerprint (<see cref="InputSetFingerprint"/>), so a
    /// flat cached by an earlier recipe is rebuilt rather than served: <c>flat-defects-1</c> repairs the flat's own
    /// defects (<see cref="FlatDefects"/>). Change it whenever a change to the flat recipe must reach cached masters.</summary>
    public const string FlatRecipe = "flat-defects-1";

    // ---------- Pure-math overloads (testable without FITS I/O) ----------

    internal static Image BuildBiasMaster(IReadOnlyList<Image> images, Action<int, int>? strip = null)
    {
        ValidateShapes(images);
        return CombineMedian(images, FrameType.Bias, strip);
    }

    internal static Image BuildDarkMaster(IReadOnlyList<Image> images, Action<int, int>? strip = null)
    {
        ValidateShapes(images);
        return CombineMedian(images, FrameType.Dark, strip);
    }

    internal static Image BuildFlatMaster(IReadOnlyList<Image> images, Image? pedestal = null, ILogger? logger = null, Action<int, int>? strip = null)
    {
        ValidateShapes(images);
        // Normalize each input to mean=1 in place. Inputs are throwaway; 
        // they only exist to feed this combine, and we'd otherwise pay a 2x
        // memory tax to keep originals + scaled copies in flight.
        // Each by itself, so all at once.
        Parallel.ForEach(images, image =>
        {
            // Same reason the subtraction is in place: Image.Subtract would allocate a second
            // full-frame copy per flat, and the input is about to be normalised in place anyway.
            if (pedestal is not null)
            {
                SubtractInPlace(image, pedestal);
            }
            NormalizeFlatInPlace(image);
        });
        var master = CombineMedian(images, FrameType.Flat, strip);
        // While the frames are still in hand: what was on the sensor during the run but is not the light path
        // (condensation as it cooled) is repaired from its neighbours, judged by whether it changed across the frames or
        // moves light like a lens.
        RepairFlatInPlace(master, images, logger);
        return master;
    }

    /// <summary>Repairs a flat master's own defects (<see cref="FlatDefects"/>) and says so: the one step a flat we combined and another program's
    /// finished one (<see cref="FinishedMaster"/>) both go through.</summary>
    /// <param name="master">The master, normalised; the caller's own, freshly built or read.</param>
    /// <param name="frames">The frames it was combined from, normalised as they were combined; none where they are gone.</param>
    /// <param name="logger">Told what was repaired, a warning past <see cref="FlatRepairWarningPhotosites"/> photosites.</param>
    internal static void RepairFlatInPlace(Image master, IReadOnlyList<Image> frames, ILogger? logger)
    {
        var repair = FlatDefects.RepairInPlace(master, frames);
        if (repair.RepairedPhotosites > 0)
        {
            logger?.Log(repair.RepairedPhotosites > FlatRepairWarningPhotosites ? LogLevel.Warning : LogLevel.Information,
                "  flat: {Photosites} photosites in {Groups} groups repaired from their neighbours, as they changed during the run or "
                + "moved light like a lens (condensation on the sensor while it cooled?); {Kept} steady groups kept as the light path's",
                repair.RepairedPhotosites, repair.RepairedGroups, repair.KeptGroups);
        }
    }

    /// <summary>Subtracts <paramref name="pedestal"/> from <paramref name="image"/> in place,
    /// clamped at zero. A shape mismatch is a no-op rather than a throw: the pedestal is an
    /// optional improvement resolved by header matching, so a wrongly-sized one must degrade to
    /// the previous uncalibrated behaviour instead of failing a stack that would otherwise run.
    /// Callers that can validate the shape should do so and log.</summary>
    private static void SubtractInPlace(Image image, Image pedestal)
    {
        if (pedestal.Width != image.Width || pedestal.Height != image.Height
            || pedestal.ChannelCount != image.ChannelCount)
        {
            return;
        }
        for (var c = 0; c < image.ChannelCount; c++)
        {
            var target = image.GetChannelArray(c);
            var source = pedestal.GetChannelArray(c);
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                {
                    var v = target[y, x] - source[y, x];
                    target[y, x] = v > 0f ? v : 0f;
                }
            }
        }
    }

    // ---------- Helpers ----------

    private static void ValidateInput(IReadOnlyList<FrameInfo> frames)
    {
        if (frames is null || frames.Count == 0)
        {
            throw new ArgumentException("Master builder needs at least one frame.", nameof(frames));
        }
    }

    /// <summary>
    /// Loads every frame POOLED, combines, and hands the inputs back to the pool.
    /// </summary>
    /// <remarks>
    /// <para><b>The one bulk reader in the tree whose ownership was already unambiguous</b>, which is
    /// why P3 of <c>docs/plans/frame-lifecycle.md</c> starts here. <see cref="IFrameSource"/> has
    /// always documented that a consumer "releases the returned Image as soon as they're done with
    /// it"; nothing did, and that was free while file loads owned their arrays outright. Here the
    /// contract is not merely documented but structural: the loaded frames exist only to feed the
    /// combine, <see cref="BuildFlatMaster"/> normalises them IN PLACE precisely because they are
    /// throwaway, and the combine allocates its own output. Nothing can be holding them afterwards.</para>
    /// <para>This is also where pooling pays most: a master is built from tens of same-shape frames
    /// in one pass, so the whole set is recycled between masters instead of being handed to the
    /// large-object heap once each. The pool keeps about seven frames of 9 megapixels by itself, so whoever
    /// builds several masters asks it to keep a set (<see cref="Array2DPool{T}.Hold"/>): without that, four
    /// masters of thirty frames left 3 GB behind for the collector.</para>
    /// <para><b>The release is in a finally.</b> A shape mismatch throws out of the middle of the
    /// combine, and a stack run that fails on one master goes on to build the others -- leaking a
    /// pooled frame there would be a real leak rather than a tidy-up the GC eventually performs.</para>
    /// </remarks>
    private static async Task<Image> CombinePooledAsync(
        IReadOnlyList<FrameInfo> frames, Func<IReadOnlyList<Image>, Action<int, int>?, Image> combine, CancellationToken ct,
        IProgress<int>? progress = null, IProgress<(int Done, int Total)>? combined = null)
    {
        // Several are read at once, each into its own place here, so that one which was read while another failed is released too: when the loop ends, nothing is under way any more.
        var held = new Image?[frames.Count];
        try
        {
            var atOnce = StackingPipeline.LightsAtOnce(frames[0].Width, frames[0].Height, Environment.ProcessorCount, MemoryBudget.Current.FreeBytes);
            var images = new List<Image>(frames.Count);
            await foreach (var image in SideBySide.SelectAsync([.. Enumerable.Range(0, frames.Count)], atOnce, ReadAsync, ct))
            {
                images.Add(image);
                progress?.Report(images.Count);
            }

            return combine(images, combined is null ? null : (done, total) => combined.Report((done, total)));
        }
        finally
        {
            foreach (var image in held)
            {
                image?.Release();
            }
        }

        async Task<Image> ReadAsync(int i, CancellationToken stop)
        {
            var image = await frames[i].LoadFullAsync(pooled: true, stop);
            held[i] = image;
            return image;
        }
    }

    private static void ValidateShapes(IReadOnlyList<Image> images)
    {
        if (images.Count == 0)
        {
            throw new ArgumentException("Master builder needs at least one frame.", nameof(images));
        }
        var (c, w, h) = images[0].Shape;
        for (var i = 1; i < images.Count; i++)
        {
            var s = images[i].Shape;
            if (s.ChannelCount != c || s.Width != w || s.Height != h)
            {
                throw new ArgumentException(
                    $"Frame {i} shape mismatch: expected {c}x{h}x{w}, got {s.ChannelCount}x{s.Height}x{s.Width}.",
                    nameof(images));
            }
        }
    }

    /// <summary>
    /// Per-pixel median across the stack, eight pixels at a time (<see cref="MedianNetwork"/>). Parallelized over output rows;
    /// each worker thread rents one scratch buffer of eight times length N (frame count)
    /// from <see cref="ArrayPool{T}"/> and reuses it across that row's pixels.
    /// The rows go a strip of <see cref="Integrator.StripRows"/> of a channel at a time, and
    /// <paramref name="strip"/> (done, of total) is told after each, on this thread and in order;
    /// rows are independent, so the strips change no pixel.
    /// </summary>
    private static Image CombineMedian(IReadOnlyList<Image> images, FrameType resultType, Action<int, int>? strip = null)
    {
        var (channelCount, width, height) = images[0].Shape;
        var n = images.Count;
        var output = Image.CreateChannelData(channelCount, height, width);

        // Snapshot the input channel arrays once so the inner loop is just
        // arithmetic: avoids the GetChannelArray virtual call per pixel.
        var inputChannels = new float[channelCount][][,];
        for (var c = 0; c < channelCount; c++)
        {
            inputChannels[c] = new float[n][,];
            for (var f = 0; f < n; f++)
            {
                inputChannels[c][f] = images[f].GetChannelArray(c);
            }
        }

        var network = new MedianNetwork(n);
        var stripRows = Integrator.StripRows;
        var stripsPerChannel = (height + stripRows - 1) / stripRows;
        var strips = channelCount * stripsPerChannel;
        for (var s = 0; s < strips; s++)
        {
            var c = s / stripsPerChannel;
            var firstRow = (s % stripsPerChannel) * stripRows;
            var channelInputs = inputChannels[c];
            var outChannel = output[c];

            System.Threading.Tasks.Parallel.For(firstRow, Math.Min(height, firstRow + stripRows), () => ArrayPool<float>.Shared.Rent(n * Vector256<float>.Count),
                (row, _, buffer) =>
                {
                    var values = MemoryMarshal.Cast<float, Vector256<float>>(buffer.AsSpan(0, n * Vector256<float>.Count));
                    var col = 0;
                    for (; col <= width - Vector256<float>.Count; col += Vector256<float>.Count)
                    {
                        var isNumber = Vector256<float>.AllBitsSet;
                        for (var f = 0; f < n; f++)
                        {
                            var eight = Vector256.LoadUnsafe(ref channelInputs[f][row, col]);
                            isNumber &= Vector256.Equals(eight, eight);
                            values[f] = eight;
                        }
                        if (Vector256.EqualsAll(isNumber.AsInt32(), Vector256<int>.AllBitsSet))
                        {
                            network.Of(values).StoreUnsafe(ref outChannel[row, col]);
                            continue;
                        }
                        // A pixel without a value in some frame goes by the order that sorting puts it in.
                        for (var i = col; i < col + Vector256<float>.Count; i++)
                        {
                            outChannel[row, i] = Sorted(row, i, buffer);
                        }
                    }
                    for (; col < width; col++)
                    {
                        outChannel[row, col] = Sorted(row, col, buffer);
                    }
                    return buffer;
                },
                buffer => ArrayPool<float>.Shared.Return(buffer));
            strip?.Invoke(s + 1, strips);

            float Sorted(int row, int col, float[] buffer)
            {
                for (var f = 0; f < n; f++)
                {
                    buffer[f] = channelInputs[f][row, col];
                }
                var span = buffer.AsSpan(0, n);
                span.Sort();
                return n % 2 == 1
                    ? span[n / 2]
                    : 0.5f * (span[n / 2 - 1] + span[n / 2]);
            }
        }

        // Take metadata from the first input; the master inherits sensor /
        // exposure / temperature so downstream consumers know what light
        // frames it calibrates. FrameType is overwritten to the result type
        // so a saved master shows up correctly on the next folder scan.
        var seedMeta = images[0].ImageMeta with { FrameType = resultType };
        return new Image(
            data: output,
            bitDepth: BitDepth.Float32,
            maxValue: images[0].MaxValue,
            minValue: images[0].MinValue,
            pedestal: images[0].Pedestal,
            imageMeta: seedMeta);
    }

    /// <summary>
    /// Normalizes a single flat frame to mean=1 per "logical channel". For a
    /// true 3-channel image this is per-channel. For a 1-channel RGGB Bayer
    /// frame this is per-Bayer-quadrant: the four CFA positions are scaled
    /// independently so the mosaic's R/G/G/B balance is preserved. Operates
    /// in place; the input image's pixel data is mutated.
    /// <para>Internal so the dataset builder's <c>MasterCache</c> can put a FOREIGN
    /// master flat (whose scale is arbitrary, a [0,1] Astro Pixel Processor export
    /// or raw ADU) through the SAME normalization as a built one, so both satisfy the
    /// <see cref="Calibrator"/>'s "flat divided, mean ~ 1.0" contract identically.</para>
    /// </summary>
    internal static void NormalizeFlatInPlace(Image image)
    {
        if (image.ChannelCount == 1 && image.ImageMeta.SensorType is SensorType.RGGB)
        {
            NormalizeBayerFlatInPlace(image);
        }
        else
        {
            NormalizePerChannelFlatInPlace(image);
        }
    }

    private static void NormalizePerChannelFlatInPlace(Image image)
    {
        var (channelCount, width, height) = image.Shape;
        for (var c = 0; c < channelCount; c++)
        {
            var channel = image.GetChannelArray(c);
            var span = MemoryMarshal.CreateSpan(ref channel[0, 0], channel.Length);
            var mean = ComputeMean(span);
            if (mean > 0f)
            {
                var inv = 1f / mean;
                for (var i = 0; i < span.Length; i++)
                {
                    span[i] *= inv;
                }
            }
        }
    }

    /// <summary>
    /// Bayer-aware per-quadrant normalization. For RGGB at the conventional
    /// offset (0, 0): R at even-row + even-col, G at the two mixed parities,
    /// B at odd-row + odd-col. The two green positions are pooled into a
    /// single mean (matches <see cref="Image.Histogram.cs"/>'s
    /// <c>BayerMediansInRegion</c> convention) so the resulting flat
    /// preserves the colour-channel balance of the original CFA.
    /// </summary>
    private static void NormalizeBayerFlatInPlace(Image image)
    {
        var (_, width, height) = image.Shape;
        var meta = image.ImageMeta;
        var offsetX = meta.BayerOffsetX;
        var offsetY = meta.BayerOffsetY;
        var channel = image.GetChannelArray(0);

        // Two-pass: accumulate Σ + N per Bayer position, then scale each.
        // Eight floats / four ints of state: fits in registers; no
        // allocation needed.
        double sumR = 0, sumG = 0, sumB = 0;
        long countR = 0, countG = 0, countB = 0;

        for (var y = 0; y < height; y++)
        {
            var yp = ((y - offsetY) % 2 + 2) % 2;
            for (var x = 0; x < width; x++)
            {
                var v = channel[y, x];
                if (float.IsNaN(v)) continue;
                var xp = ((x - offsetX) % 2 + 2) % 2;
                switch (yp * 2 + xp)
                {
                    case 0: sumR += v; countR++; break;
                    case 1: case 2: sumG += v; countG++; break;
                    case 3: sumB += v; countB++; break;
                }
            }
        }

        var meanR = countR > 0 ? sumR / countR : 0;
        var meanG = countG > 0 ? sumG / countG : 0;
        var meanB = countB > 0 ? sumB / countB : 0;
        var invR = meanR > 0 ? (float)(1.0 / meanR) : 0f;
        var invG = meanG > 0 ? (float)(1.0 / meanG) : 0f;
        var invB = meanB > 0 ? (float)(1.0 / meanB) : 0f;

        for (var y = 0; y < height; y++)
        {
            var yp = ((y - offsetY) % 2 + 2) % 2;
            for (var x = 0; x < width; x++)
            {
                var xp = ((x - offsetX) % 2 + 2) % 2;
                var inv = (yp * 2 + xp) switch
                {
                    0 => invR,
                    1 or 2 => invG,
                    _ => invB,
                };
                if (inv != 0f)
                {
                    channel[y, x] *= inv;
                }
            }
        }
    }

    private static float ComputeMean(ReadOnlySpan<float> span)
    {
        double sum = 0;
        long count = 0;
        for (var i = 0; i < span.Length; i++)
        {
            var v = span[i];
            if (!float.IsNaN(v))
            {
                sum += v;
                count++;
            }
        }
        return count > 0 ? (float)(sum / count) : 0f;
    }
}
