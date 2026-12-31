using System;
using System.Collections.Generic;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// A staged aligned frame for the <see cref="StreamingIntegrator"/>. Owns a
/// <see cref="StreamingFrameReader"/> handle plus pre-computed per-channel
/// normalisation stats (median / floor) so the integrator never has to load a full
/// frame into RAM to derive them.
/// </summary>
/// <remarks>
/// Construct these at warp time, while the warped <see cref="Image"/> is still
/// in RAM, then drop the Image. The reader holds only an open
/// <see cref="System.IO.FileStream"/>; the stats are a handful of floats.
/// Caller is responsible for disposing (closes the file handle and -- if the
/// staging file is in a temp dir owned by the caller -- the file is unlinked
/// when the caller cleans up the dir).
/// </remarks>
public sealed class StagedAlignedFrame : IDisposable
{
    /// <summary>The reader handle for the staging file.</summary>
    public StreamingFrameReader Reader { get; }
    /// <summary>Per-channel normalisation floor (the frame's pedestal, see
    /// <see cref="NormalizationStats.PerChannelFloor"/>), length = channel count. <c>null</c> = no normalisation.</summary>
    public float[]? PerChannelFloor { get; }
    /// <summary>Per-channel median, length = channel count. <c>null</c> = no normalisation.</summary>
    public float[]? PerChannelMedian { get; }
    /// <summary>The image's <see cref="ImageMeta"/> at warp time. Carried so the
    /// integrator can stamp the output master with metadata without re-reading
    /// any frame.</summary>
    public ImageMeta Meta { get; }
    /// <summary>The image's <see cref="Image.MaxValue"/> at warp time -- carried
    /// for the same reason as <see cref="Meta"/>.</summary>
    public float MaxValue { get; }
    /// <summary>The image's <see cref="Image.Pedestal"/> at warp time.</summary>
    public float Pedestal { get; }
    /// <summary>How far the warped frame stands off the first one, block by block and in the units the columns are combined in
    /// (<see cref="FrameDrift.Reader"/>), read while it was in memory, so its drift comes off before the clip and out of the standard error;
    /// null on a frame leaves every column as it is.</summary>
    internal SkyReading? Sky { get; init; }

    public StagedAlignedFrame(
        StreamingFrameReader reader,
        ImageMeta meta,
        float maxValue,
        float pedestal,
        float[]? perChannelFloor = null,
        float[]? perChannelMedian = null)
    {
        Reader = reader;
        Meta = meta;
        MaxValue = maxValue;
        Pedestal = pedestal;
        PerChannelFloor = perChannelFloor;
        PerChannelMedian = perChannelMedian;
    }

    public void Dispose() => Reader.Dispose();
}

/// <summary>
/// Streaming counterpart to <see cref="Integrator"/>. Reads each frame from a
/// <see cref="StreamingFrameStaging"/> file row-stripe by row-stripe so peak RAM
/// is bounded by the stripe buffer, not the total frame count. Same per-column
/// algorithm: optional rejector (<see cref="IPixelRejector"/>), combiner
/// (<see cref="IPixelCombiner"/>), and per-frame normalisation. Output master is
/// assembled in memory (a single full-res image, ~108 MB for 3008^2 RGB) and
/// returned alongside a single-channel rejection map.
/// </summary>
public static class StreamingIntegrator
{
    /// <summary>Default stripe height in rows. 64 keeps the per-stripe buffer
    /// at ~568 MB for 244 frames of 3008-wide RGB, which is comfortable on
    /// 8+ GB machines. Increase for fewer seeks at higher RAM cost.</summary>
    public const int DefaultStripeHeight = 64;

    /// <summary>Integrates <paramref name="alignedFrames"/> into a master image
    /// without ever holding more than <paramref name="stripeHeight"/> rows of
    /// pixel data from all frames in memory simultaneously.</summary>
    /// <param name="alignedFrames">Staged frames sharing shape + reference grid.</param>
    /// <param name="options">Rejector / combiner / normalisation knobs.</param>
    /// <param name="stripeHeight">Stripe height in rows -- see
    /// <see cref="DefaultStripeHeight"/>.</param>
    /// <param name="masterSink">Optional canvas backing for the master. Null
    /// (default) allocates an <see cref="ArraySink"/> -- today's behaviour.
    /// Caller-supplied sinks (e.g. <see cref="MemoryMappedFitsSink"/>) must
    /// match the staged frame shape; ownership transfers, disposed on exit.</param>
    /// <param name="rejectSink">Optional canvas backing for the rejection-
    /// fraction map. Null (default) allocates an <see cref="ArraySink"/>.</param>
    /// <param name="tick">Optional ticks (phase, done, of total), on the calling thread and in order:
    /// <see cref="IntegrationPhase.Integrating"/> once a stripe of a channel is combined. Without them the
    /// staged strategies told one tick before the combine and one after it, and the strip stood still between.
    /// Null counts nothing.</param>
    public static IntegrationResult Integrate(
        IReadOnlyList<StagedAlignedFrame> alignedFrames,
        IntegrationOptions? options = null,
        int stripeHeight = DefaultStripeHeight,
        IIntegrationSink? masterSink = null,
        IIntegrationSink? rejectSink = null,
        Action<IntegrationPhase, int, int>? tick = null)
    {
        options ??= new IntegrationOptions();
        var combiner = options.Combiner ?? new MeanCombiner();
        var rejector = options.Rejector;

        ValidateInput(alignedFrames);

        var n = alignedFrames.Count;
        var first = alignedFrames[0].Reader;
        var channelCount = first.Channels;
        var width = first.Width;
        var height = first.Height;

        // Pre-compute per-frame normalisation scalars from the stats carried on
        // the staged frames. Shape [channel][frame] -> scalar, same as the
        // in-memory Integrator.
        float[][]? frameMin = null;
        float[][]? frameScale = null;
        if (options.ApplyNormalization && alignedFrames[0].PerChannelMedian is not null)
        {
            frameMin = new float[channelCount][];
            frameScale = new float[channelCount][];
            for (var ch = 0; ch < channelCount; ch++)
            {
                frameMin[ch] = new float[n];
                frameScale[ch] = new float[n];
            }
            for (var f = 0; f < n; f++)
            {
                var staged = alignedFrames[f];
                var floors = staged.PerChannelFloor
                    ?? throw new ArgumentException($"Frame {f} has Median stats but no Floor stats.");
                var meds = staged.PerChannelMedian
                    ?? throw new ArgumentException($"Frame {f} has Floor stats but no Median stats.");
                for (var ch = 0; ch < channelCount; ch++)
                {
                    var floor = floors[ch];
                    frameMin[ch][f] = floor;
                    frameScale[ch][f] = Normalizer.ComputeScale(meds[ch], floor, options.NormalizationTarget);
                }
            }
        }

        // Master canvas + reject map both flow through IIntegrationSink so
        // Phase 10's MemoryMappedFitsSink can substitute without touching the
        // stripe / row inner loops. Caller-supplied sinks (e.g. MMF via the
        // strategy's job.MasterSinkFactory) override the ArraySink default.
        IntegrationColumnKernel.ValidateSinkShape(masterSink, channelCount, width, height, nameof(masterSink));
        IntegrationColumnKernel.ValidateSinkShape(rejectSink, 1, width, height, nameof(rejectSink));
        using IIntegrationSink masterSinkInUse = masterSink ?? new ArraySink(channelCount, width, height);
        using IIntegrationSink rejectSinkInUse = rejectSink ?? new ArraySink(1, width, height);
        // Coverage: how many frames put a finite sample on each pixel. Counted here, in the one loop
        // that already reads every sample, because the rejection fraction beside it is what every
        // non-drizzle master carried as its only sidecar and the exact crop tier cannot use it.
        using IIntegrationSink coverageSink = new ArraySink(1, width, height);
        // The standard error of each combined value, from the same column and mask, per channel, and the frames' drift the
        // column is levelled by where the staging measured one (FrameDrift).
        using IIntegrationSink standardErrorSink = new ArraySink(channelCount, width, height);
        var skies = new List<SkyReading?>(n);
        for (var f = 0; f < n; f++)
        {
            skies.Add(alignedFrames[f].Sky);
        }
        var drift = FrameDrift.From(skies, width, height, rejector);

        long totalRejections = 0;

        // Stripe buffer reused across stripes. Shape: stripe row-major within
        // each (channel, frame): stripeRows * width floats per (channel, frame).
        // Stored as flat float[n] per (channel, stripeRowGlobal) -- we walk one
        // channel at a time so the same buffer slot serves every channel.
        // Total allocation: stripeHeight * width * n floats * sizeof(float).
        var stripeBufferSize = (long)stripeHeight * width * n;
        if (stripeBufferSize > int.MaxValue)
        {
            throw new ArgumentException(
                $"Stripe buffer would exceed int.MaxValue floats (stripeHeight={stripeHeight}, width={width}, n={n}). " +
                "Lower stripeHeight or split the run.");
        }
        var stripeBuffer = new float[stripeBufferSize];
        var stripes = channelCount * ((height + stripeHeight - 1) / stripeHeight);
        var stripesDone = 0;
        var sinks = new IntegrationColumnKernel.Sinks(masterSinkInUse, rejectSinkInUse, coverageSink, standardErrorSink);
        var settings = new IntegrationColumnKernel.Settings(n, width, rejector, combiner, drift);

        for (var channelIdx = 0; channelIdx < channelCount; channelIdx++)
        {
            for (var stripeStart = 0; stripeStart < height; stripeStart += stripeHeight)
            {
                var stripeRows = Math.Min(stripeHeight, height - stripeStart);

                // Read [stripeRows x width] from each frame for this channel.
                // Each frame's stripe goes to buffer[f * stripeRows * width .. (f+1) * stripeRows * width].
                // Disk-bound; could parallelise across frames, but per-frame
                // mutex inside StreamingFrameReader would serialise anyway.
                var rowFloats = stripeRows * width;
                for (var f = 0; f < n; f++)
                {
                    var offset = f * rowFloats;
                    alignedFrames[f].Reader.ReadStripe(channelIdx, stripeStart, stripeRows, stripeBuffer.AsSpan(offset, rowFloats));
                }

                totalRejections += IntegrationColumnKernel.Strip(
                    new StripeBuffer(stripeBuffer, stripeStart, rowFloats, width), channelIdx, stripeStart, stripeStart + stripeRows, settings,
                    frameMin?[channelIdx], frameScale?[channelIdx], sinks);
                tick?.Invoke(IntegrationPhase.Integrating, ++stripesDone, stripes);
            }
        }

        var firstFrame = alignedFrames[0];
        return IntegrationColumnKernel.Finish(sinks, n, channelCount, width, height, rejector is not null, totalRejections,
            firstFrame.Meta, firstFrame.MaxValue, firstFrame.Pedestal, normalised: frameMin is not null);
    }

    /// <summary>A column's samples from the stripe buffer: frame f's rows of the stripe, row-major, from global row
    /// <c>stripeStart</c> on.</summary>
    private readonly struct StripeBuffer(float[] buffer, int stripeStart, int rowFloats, int width) : IColumnSamples
    {
        public float Sample(int frame, int row, int col) => buffer[(frame * rowFloats) + ((row - stripeStart) * width) + col];

        public ReadOnlySpan<float> Row(int frame, int row) => buffer.AsSpan((frame * rowFloats) + ((row - stripeStart) * width), width);
    }

    private static void ValidateInput(IReadOnlyList<StagedAlignedFrame> frames)
    {
        if (frames is null || frames.Count == 0)
        {
            throw new ArgumentException("StreamingIntegrator needs at least one frame.", nameof(frames));
        }
        var first = frames[0].Reader;
        for (var i = 1; i < frames.Count; i++)
        {
            var r = frames[i].Reader;
            if (r.Channels != first.Channels || r.Width != first.Width || r.Height != first.Height)
            {
                throw new ArgumentException(
                    $"Frame {i} shape mismatch: expected {first.Channels}x{first.Height}x{first.Width}, " +
                    $"got {r.Channels}x{r.Height}x{r.Width}.",
                    nameof(frames));
            }
        }
    }
}
