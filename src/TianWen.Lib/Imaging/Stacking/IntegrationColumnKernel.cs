using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Where one column's samples come from: sample <paramref name="frame"/> at (<paramref name="row"/>, <paramref name="col"/>)
/// of the channel being combined, in the units the frame is stored in (not yet normalised). A struct, passed as a generic
/// argument, so the call in the inner loop is resolved at JIT time and inlined, as the array index it replaced was.
/// </summary>
internal interface IColumnSamples
{
    float Sample(int frame, int row, int col);

    /// <summary>All of <paramref name="frame"/>'s samples in <paramref name="row"/>, for many columns at once (<see cref="ColumnLanes"/>).</summary>
    ReadOnlySpan<float> Row(int frame, int row);
}

/// <summary>
/// The per-column integration, once (#2735): fill the column from its source and normalise it, count the finite samples,
/// take each frame's drift off where one was measured (<see cref="FrameDrift"/>) and leave the frames out that something stands
/// in front of there (<see cref="SkyClip"/>), reject, combine, give the level back, take the standard error and the rejection fraction.
/// <see cref="Integrator"/> and <see cref="StreamingIntegrator"/> differ only in where a column's samples come from
/// (<see cref="IColumnSamples"/>) and in how a strip is read and ticked; both then finish through <see cref="Finish"/>.
/// The order of every floating-point operation is the one both integrators had, so the planes are bit-identical.
/// </summary>
/// <remarks>Where the rejector is one that is known there, many columns go together (<see cref="ColumnLanes"/>), and each comes out as <see cref="Column"/> makes it.</remarks>
internal static class IntegrationColumnKernel
{
    /// <summary>Per-thread scratch for the row walk: rented from <see cref="ArrayPool{T}"/> and returned with the thread's tally.</summary>
    internal struct RowState
    {
        public float[] Column;
        public float[] KeepMask;
        public float[] DriftRow;
        public long Rejections;
    }

    /// <summary>The planes a strip is written to, one sink per plane, all of the master's width and height.</summary>
    internal readonly record struct Sinks(
        IIntegrationSink Master,
        IIntegrationSink Reject,
        IIntegrationSink Coverage,
        IIntegrationSink StandardError);

    /// <summary>What every column of one integration shares.</summary>
    internal readonly record struct Settings(
        int FrameCount,
        int Width,
        IPixelRejector? Rejector,
        IPixelCombiner Combiner,
        FrameDrift? Drift)
    {
        /// <summary>How the columns go many at a time; null where they go one by one.</summary>
        public ColumnLanes.Plan? Lanes { get; } = ColumnLanes.Plan.For(Rejector, Combiner, FrameCount);
    }

    /// <summary>
    /// One column: <paramref name="column"/> and <paramref name="keepMask"/> (length at least the frame count) are scratch,
    /// <paramref name="driftRow"/> is used only with drift (<see cref="FrameDrift.Row"/> filled for this row). Returns the
    /// combined value; the finite count, the kept count and the standard error come out.
    /// </summary>
    internal static float Column<TSource>(
        in TSource source, int channel, int row, int col, in Settings settings,
        ReadOnlySpan<float> min, ReadOnlySpan<float> scale,
        Span<float> column, Span<float> keepMask, ReadOnlySpan<float> driftRow,
        out int finite, out int kept, out float standardError)
        where TSource : struct, IColumnSamples
    {
        var n = settings.FrameCount;
        var normalise = !min.IsEmpty;

        // Fill the column with normalised values (or raw, if normalisation is off).
        finite = 0;
        for (var f = 0; f < n; f++)
        {
            var v = source.Sample(f, row, col);
            if (!float.IsNaN(v))
            {
                finite++;
                if (normalise)
                {
                    v = (v - min[f]) * scale[f];
                }
            }
            column[f] = v;
        }

        var columnSpan = column[..n];
        var maskSpan = keepMask[..n];
        float value;
        if (settings.Rejector is { } rejector)
        {
            // Levelled before it is judged, or the clip drops a frame whose sky stands off at one pixel and keeps it at the next.
            var level = settings.Drift?.TakeOff(columnSpan, driftRow, col) ?? 0f;
            var leftOut = settings.Drift?.LeaveOut(columnSpan, channel, col, row) ?? 0;
            kept = rejector.Reject(columnSpan, maskSpan) - leftOut;
            // No level where no frame has a sample: that column combines to 0, by which a master says it has no data there.
            value = settings.Combiner.Combine(columnSpan, maskSpan) + (finite > 0 ? level : 0f);
        }
        else
        {
            // Every pixel has every frame, so the drift does no harm in the value; only the scatter is read without it.
            maskSpan.Fill(1f);
            kept = n;
            value = settings.Combiner.Combine(columnSpan, maskSpan);
            settings.Drift?.TakeOff(columnSpan, driftRow, col);
        }
        standardError = StandardErrorPlane.Of(columnSpan, maskSpan);
        return value;
    }

    /// <summary>
    /// The rows [<paramref name="firstRow"/>, <paramref name="endRow"/>) of channel <paramref name="channel"/>, in
    /// parallel (rows are independent): every column through <see cref="Column"/>, written to the sinks. The rejection
    /// fraction and the coverage count accumulate over the channels; <see cref="Finish"/> averages them. Returns the
    /// rejections this strip made.
    /// </summary>
    internal static long Strip<TSource>(
        TSource source, int channel, int firstRow, int endRow, Settings settings,
        float[]? min, float[]? scale, in Sinks sinks)
        where TSource : struct, IColumnSamples
    {
        if (settings.Lanes is { } plan)
        {
            return StripOf(plan, source, channel, firstRow, endRow, settings.Drift, min, scale, sinks);
        }

        var n = settings.FrameCount;
        var width = settings.Width;
        var drift = settings.Drift;
        var rejector = settings.Rejector;
        var driftLength = drift?.RowLength ?? 0;
        var master = sinks.Master;
        var reject = sinks.Reject;
        var coverage = sinks.Coverage;
        var standardErrorSink = sinks.StandardError;
        long totalRejections = 0;

        Parallel.For(firstRow, endRow,
            localInit: () => new RowState
            {
                Column = ArrayPool<float>.Shared.Rent(n),
                KeepMask = ArrayPool<float>.Shared.Rent(n),
                DriftRow = drift is null ? [] : ArrayPool<float>.Shared.Rent(driftLength),
                Rejections = 0,
            },
            body: (row, _, state) =>
            {
                // Sink row spans fetched once per row (sink-internal pointer arithmetic, not a per-pixel cost). The
                // master span is written; the reject and coverage spans are read-modify-write to accumulate across
                // channels (the divide by the channel count is Finish's).
                var masterRow = master.GetRow(channel, row);
                var rejectRow = reject.GetRow(0, row);
                var coverageRow = coverage.GetRow(0, row);
                var standardErrorRow = standardErrorSink.GetRow(channel, row);
                var driftRow = state.DriftRow.AsSpan(0, driftLength);
                drift?.Row(channel, row, driftRow);
                var column = state.Column.AsSpan();
                var keepMask = state.KeepMask.AsSpan();
                var minSpan = min is null ? default : min.AsSpan();
                var scaleSpan = scale is null ? default : scale.AsSpan();

                for (var col = 0; col < width; col++)
                {
                    masterRow[col] = Column(source, channel, row, col, settings, minSpan, scaleSpan, column, keepMask, driftRow,
                        out var finite, out var kept, out var standardError);
                    coverageRow[col] += finite;
                    standardErrorRow[col] = standardError;
                    if (rejector is not null)
                    {
                        state.Rejections += n - kept;
                        rejectRow[col] += (n - kept) / (float)n;
                    }
                }
                return state;
            },
            localFinally: state =>
            {
                ArrayPool<float>.Shared.Return(state.Column);
                ArrayPool<float>.Shared.Return(state.KeepMask);
                if (drift is not null)
                {
                    ArrayPool<float>.Shared.Return(state.DriftRow);
                }
                Interlocked.Add(ref totalRejections, state.Rejections);
            });
        return Interlocked.Read(ref totalRejections);
    }

    /// <summary><see cref="Strip"/> where many columns go together.</summary>
    private static long StripOf<TSource>(
        ColumnLanes.Plan plan, TSource source, int channel, int firstRow, int endRow, FrameDrift? drift,
        float[]? min, float[]? scale, Sinks sinks)
        where TSource : struct, IColumnSamples
    {
        var driftLength = drift?.RowLength ?? 0;
        long totalRejections = 0;
        Parallel.For(firstRow, endRow,
            localInit: () => (Lanes: new ColumnLanes(plan, drift), DriftRow: ArrayPool<float>.Shared.Rent(driftLength), Rejections: 0L),
            body: (row, _, state) =>
            {
                var driftRow = state.DriftRow.AsSpan(0, driftLength);
                drift?.Row(channel, row, driftRow);
                state.Rejections += state.Lanes.Row(source, channel, row, min, scale, driftRow,
                    sinks.Master.GetRow(channel, row), sinks.Reject.GetRow(0, row), sinks.Coverage.GetRow(0, row), sinks.StandardError.GetRow(channel, row));
                return state;
            },
            localFinally: state =>
            {
                state.Lanes.Dispose();
                ArrayPool<float>.Shared.Return(state.DriftRow);
                Interlocked.Add(ref totalRejections, state.Rejections);
            });
        return Interlocked.Read(ref totalRejections);
    }

    internal static void ValidateSinkShape(IIntegrationSink? sink, int channels, int width, int height, string paramName)
    {
        if (sink is null) return;
        var s = sink.Shape;
        if (s.ChannelCount != channels || s.Width != width || s.Height != height)
        {
            throw new ArgumentException(
                $"Sink shape mismatch: expected {channels}x{height}x{width}, got {s.ChannelCount}x{s.Height}x{s.Width}.",
                paramName);
        }
    }

    /// <summary>
    /// After every strip of every channel: average the rejection fraction (only when a rejector ran) and the coverage count
    /// (always, every channel added its own tally) over the channels, then build the result.
    /// </summary>
    internal static IntegrationResult Finish(
        in Sinks sinks, int frameCount, int channelCount, int width, int height, bool rejectorRan, long totalRejections,
        ImageMeta meta, float maxValue, float pedestal, bool normalised)
    {
        if (channelCount > 1)
        {
            var inv = 1f / channelCount;
            for (var y = 0; y < height; y++)
            {
                var rejectRow = sinks.Reject.GetRow(0, y);
                var coverageRow = sinks.Coverage.GetRow(0, y);
                for (var x = 0; x < width; x++)
                {
                    if (rejectorRan)
                    {
                        rejectRow[x] *= inv;
                    }
                    coverageRow[x] *= inv;
                }
            }
        }

        var meanRate = frameCount > 0
            ? (double)totalRejections / ((double)frameCount * width * height * channelCount)
            : 0.0;

        var masterImage = IntegratedMaster.Labelled(sinks.Master.FinaliseAsImage(
            BitDepth.Float32,
            maxValue: maxValue,
            minValue: 0f,
            pedestal: pedestal,
            meta: meta), normalised: normalised);
        var rejectMapImage = sinks.Reject.FinaliseAsImage(
            BitDepth.Float32,
            maxValue: 1f,
            minValue: 0f,
            pedestal: 0f,
            meta: meta);
        var coverageImage = CoveragePlane.Finalise(sinks.Coverage, frameCount, meta);

        return new IntegrationResult(masterImage, rejectMapImage, frameCount, totalRejections, meanRate)
        {
            Coverage = coverageImage,
            StandardError = StandardErrorPlane.Finalise(sinks.StandardError, meta),
        };
    }
}
