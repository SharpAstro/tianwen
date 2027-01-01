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
/// (<see cref="IColumnSamples"/>); both go through <see cref="Stack"/> and then finish through <see cref="Finish"/>.
/// The order of every floating-point operation is the one both integrators had, so the planes are bit-identical.
/// </summary>
/// <remarks>Where the rejector is one that is known there, many columns go together (<see cref="ColumnLanes"/>), and each comes out as <see cref="Column"/> makes it.</remarks>
internal static class IntegrationColumnKernel
{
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
        where TSource : struct, IColumnSamples, allows ref struct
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
    /// How many strips the threads are woken for at once, at most. A strip of 64 rows is little work where the frames are few, and to wake a dozen threads for it and wait for them all took several times as long:
    /// 24 frames of 6 megapixels were combined in 2 s, of which the work was a tenth (2026-12-31).
    /// </summary>
    internal const int MostStripsAtOnce = 8;

    /// <summary>
    /// A whole stack, channel by channel and some strips at a time, in each of which every thread takes row after row for itself: it asks <paramref name="rowOf"/> for the row's samples and combines them. Rows
    /// are independent, so which of them is done first changes no pixel. Returns how many samples were rejected.
    /// </summary>
    /// <param name="shape">The master's channels and rows.</param>
    /// <param name="stripRows">The rows of a channel that make a strip, as <paramref name="tick"/> counts them.</param>
    /// <param name="stripsAtOnce">How many strips there are at a time.</param>
    /// <param name="rowOf">The samples of a row, its second argument, of the channel that is its first. Its last is memory for one row of every frame, the asking thread's own until it asks again.</param>
    /// <param name="holdsRows">Whether <paramref name="rowOf"/> needs that memory; without, it is empty.</param>
    /// <param name="ready">Called before the threads take the rows from its second argument to before its third, of the channel that is its first; null for nothing.</param>
    /// <param name="tick">Ticks (phase, done, of total), one a strip that is combined, on the calling thread and in order.</param>
    internal static long Stack<TSource>(
        (int Channels, int Height) shape, int stripRows, int stripsAtOnce, Settings settings, float[][]? min, float[][]? scale, in Sinks sinks,
        Func<int, int, Memory<float>, TSource> rowOf, bool holdsRows, Action<int, int, int>? ready, Action<IntegrationPhase, int, int>? tick)
        where TSource : struct, IColumnSamples, allows ref struct
    {
        var strips = shape.Channels * ((shape.Height + stripRows - 1) / stripRows);
        var (done, rejections) = (0, 0L);
        for (var channel = 0; channel < shape.Channels; channel++)
        {
            for (var first = 0; first < shape.Height; first += stripRows * stripsAtOnce)
            {
                var end = Math.Min(shape.Height, first + (stripRows * stripsAtOnce));
                ready?.Invoke(channel, first, end);
                rejections += Rows(channel, first, end, settings, min?[channel], scale?[channel], sinks, rowOf, holdsRows);
                for (var row = first; row < end; row += stripRows)
                {
                    tick?.Invoke(IntegrationPhase.Integrating, ++done, strips);
                }
            }
        }
        return rejections;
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
        => Rows(channel, firstRow, endRow, settings, min, scale, sinks, (_, _, _) => source, holdsRows: false);

    private static long Rows<TSource>(
        int channel, int firstRow, int endRow, Settings settings, float[]? min, float[]? scale, Sinks sinks, Func<int, int, Memory<float>, TSource> rowOf, bool holdsRows)
        where TSource : struct, IColumnSamples, allows ref struct
    {
        var rejections = 0L;
        Parallel.For(firstRow, endRow,
            localInit: () => new Worker(settings, holdsRows),
            body: (row, _, worker) =>
            {
                worker.Combine(rowOf(channel, row, worker.Samples), channel, row, min, scale, sinks);
                return worker;
            },
            localFinally: worker =>
            {
                Interlocked.Add(ref rejections, worker.Rejections);
                worker.Dispose();
            });
        return Interlocked.Read(ref rejections);
    }

    /// <summary>What one thread combines row after row with: scratch, rented from <see cref="ArrayPool{T}"/>, and its tally.</summary>
    private sealed class Worker : IDisposable
    {
        private readonly Settings _settings;
        private readonly ScratchMemory<float>? _samples;
        // Where many columns go together; else the two after it.
        private readonly ColumnLanes? _lanes;
        private readonly float[] _column = [], _keepMask = [];
        private readonly float[] _driftRow;

        public Worker(in Settings settings, bool holdsRows)
        {
            _settings = settings;
            _samples = holdsRows ? ScratchMemory.Rent<float>(checked(settings.Width * settings.FrameCount)) : null;
            _driftRow = ArrayPool<float>.Shared.Rent(settings.Drift?.RowLength ?? 0);
            if (settings.Lanes is { } plan)
            {
                _lanes = new ColumnLanes(plan, settings.Drift);
            }
            else
            {
                (_column, _keepMask) = (ArrayPool<float>.Shared.Rent(settings.FrameCount), ArrayPool<float>.Shared.Rent(settings.FrameCount));
            }
        }

        /// <summary>The thread's own memory for a row of every frame; empty where it needs none.</summary>
        public Memory<float> Samples => _samples?.AsMemory() ?? default;

        /// <summary>How many samples it has rejected.</summary>
        public long Rejections { get; private set; }

        public void Combine<TSource>(in TSource source, int channel, int row, float[]? min, float[]? scale, in Sinks sinks)
            where TSource : struct, IColumnSamples, allows ref struct
        {
            // Sink row spans fetched once per row (sink-internal pointer arithmetic, not a per-pixel cost). The
            // master span is written; the reject and coverage spans are read-modify-write to accumulate across
            // channels (the divide by the channel count is Finish's).
            var masterRow = sinks.Master.GetRow(channel, row);
            var rejectRow = sinks.Reject.GetRow(0, row);
            var coverageRow = sinks.Coverage.GetRow(0, row);
            var standardErrorRow = sinks.StandardError.GetRow(channel, row);
            var driftRow = _driftRow.AsSpan(0, _settings.Drift?.RowLength ?? 0);
            _settings.Drift?.Row(channel, row, driftRow);
            if (_lanes is not null)
            {
                Rejections += _lanes.Row(source, channel, row, min, scale, driftRow, masterRow, rejectRow, coverageRow, standardErrorRow);
                return;
            }

            var n = _settings.FrameCount;
            for (var col = 0; col < _settings.Width; col++)
            {
                masterRow[col] = Column(source, channel, row, col, _settings, min, scale, _column, _keepMask, driftRow,
                    out var finite, out var kept, out var standardError);
                coverageRow[col] += finite;
                standardErrorRow[col] = standardError;
                if (_settings.Rejector is not null)
                {
                    Rejections += n - kept;
                    rejectRow[col] += (n - kept) / (float)n;
                }
            }
        }

        public void Dispose()
        {
            _lanes?.Dispose();
            ArrayPool<float>.Shared.Return(_column);
            ArrayPool<float>.Shared.Return(_keepMask);
            ArrayPool<float>.Shared.Return(_driftRow);
            ((IDisposable?)_samples)?.Dispose();
        }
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
