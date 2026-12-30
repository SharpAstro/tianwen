using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// The votes of one frame (<see cref="BadPixelAccumulator.VotesOf"/>), a band of its rows at a time: the residual of every photosite in its subplane's weak bar at that light
/// (<see cref="NeighbourResiduals.OfRow"/>), by how much the grain of each block of them goes over the frame's own (<see cref="BadPixelAccumulator.GrainBlock"/>), and then which of them stand out alone
/// (<see cref="NeighbourResiduals.VotesOfRow"/>).
/// </summary>
/// <remarks>
/// A row's votes ask the rows beside it, and a block's bar the eight blocks round it, so no more than three rows of blocks are needed at a time. That is a megabyte for a frame of 3,000 columns, and stays near the
/// processor; the residuals of the whole frame are 36, fresh from the system for each light, and went to memory and back three times. A band works out the row of blocks above it and the one below it for itself.
/// </remarks>
/// <param name="data">The frame, of one plane.</param>
/// <param name="step">How far apart photosites of one subplane lie: 2 on a mosaic, else 1.</param>
/// <param name="grains">The grain of each subplane, row by row of the pattern.</param>
/// <param name="deltas">What a strong outlier of each lies off at the least.</param>
/// <param name="strong">Takes the strong votes.</param>
/// <param name="weak">Takes the weak ones.</param>
internal sealed class VotingBands(float[,] data, int step, SubplaneGrain[] grains, float[] deltas, BitMatrix strong, BitMatrix weak)
{
    private const int Side = BadPixelAccumulator.GrainBlock, HeldRows = 3;

    // A band of so many rows of blocks spends a sixth of its work on those of its neighbours.
    private const int LeastInABand = 12;

    private readonly int _width = data.GetLength(1);
    private readonly int _height = data.GetLength(0);
    private readonly int _across = (data.GetLength(1) + Side - 1) / Side;
    private readonly int _down = (data.GetLength(0) + Side - 1) / Side;

    /// <summary>Casts the votes of the whole frame. Each row of them has words of its own, so the bands never write to the same.</summary>
    public void Cast()
    {
        var bands = Math.Clamp(_down / LeastInABand, 1, Environment.ProcessorCount);
        ParallelFor.Run(bands, band => Cast(band * _down / bands, (band + 1) * _down / bands));
    }

    private void Cast(int from, int to)
    {
        var words = ResidualRow.WordsOf(_width);
        using var rented = ScratchMemory.Rent<float>(HeldRows * Side * _width);
        using var marks = ScratchMemory.Rent<ulong>(HeldRows * Side * ResidualRow.Marks * words);
        using var peaks = ScratchMemory.Rent<float>(HeldRows * Side * words);
        var residuals = new HeldResiduals(rented.AsSpan(), marks.AsSpan(), peaks.AsSpan(), _width);
        var (grain, bars) = (new float[HeldRows * _across], new float[_across]);
        for (var row = Math.Max(0, from - 1); row <= Math.Min(_down - 1, to); row++)
        {
            Read(row, isOwn: row >= from && row < to, residuals, grain.AsSpan(row % HeldRows * _across, _across));
            if (row > from)
            {
                // All that lies round the one before it has been read.
                Vote(row - 1, residuals, grain, bars);
            }
        }
        if (to == _down)
        {
            Vote(_down - 1, residuals, grain, bars);
        }
    }

    // The residuals of the photosites in a row of blocks, and how many times the frame's own the grain of each block is, 0 for one that is as quiet.
    private void Read(int blocks, bool isOwn, HeldResiduals residuals, Span<float> grain)
    {
        var (numbers, quiet) = (new int[_across], new int[_across]);
        // Whether a row's values are all numbers, for the last eight of them that were asked.
        Span<bool> areNumbers = stackalloc bool[8];
        var asked = Math.Max(0, (blocks * Side) - step);
        for (var y = blocks * Side; y < Math.Min(_height, (blocks + 1) * Side); y++)
        {
            // The border of `step` px has no full neighbourhood and never votes (and so is never flagged).
            var held = residuals.Row(y);
            var own = held.Residuals;
            own.Fill(float.NaN);
            if (y < step || y >= _height - step)
            {
                held.Mark();
                continue;
            }
            for (; asked <= y + step; asked++)
            {
                areNumbers[asked % areNumbers.Length] = NeighbourResiduals.AreNumbers(Row(asked));
            }
            var subplane = (y % step) * step;
            var allAre = areNumbers[(y - step) % areNumbers.Length] && areNumbers[y % areNumbers.Length] && areNumbers[(y + step) % areNumbers.Length];
            if (NeighbourResiduals.OfRow(Row(y - step), Row(y), Row(y + step), step, grains[subplane], grains[subplane + step - 1], own, allAre) && isOwn)
            {
                // A non-finite pixel is unusable by definition and counts as an outlier.
                var row = Row(y);
                for (var x = step; x < _width - step; x++)
                {
                    if (!float.IsFinite(row[x]))
                    {
                        strong[y, x] = true;
                        weak[y, x] = true;
                    }
                }
            }
            held.Mark();
            Count(own, numbers, quiet);
        }
        for (var block = 0; block < _across; block++)
        {
            // Nearly every block is as quiet as the frame, and a count says so: where more than half of its residuals lie under a bar just below the one that
            // counts, their middle one does too, and how far below makes no difference.
            grain[block] = numbers[block] == 0 || quiet[block] > numbers[block] / 2 ? 0f : GrainOf(blocks, block, residuals);
        }
    }

    // The residuals are in weak bars, so dark sky's middle one stands at 1 / (1.4826 * WeakOutlierSigma), on every lattice of a mosaic alike.
    private float GrainOf(int blocks, int block, HeldResiduals residuals)
    {
        Span<float> some = stackalloc float[Side * Side];
        var count = 0;
        for (var y = blocks * Side; y < Math.Min(_height, (blocks + 1) * Side); y++)
        {
            foreach (var residual in residuals.Row(y).Residuals.Slice(block * Side, Math.Min(_width - (block * Side), Side)))
            {
                some[count] = MathF.Abs(residual);
                count += some[count] < float.PositiveInfinity ? 1 : 0;
            }
        }
        return StatisticsHelper.MedianFast(some[..count]) * BadPixelAccumulator.GaussianFactor * BadPixelAccumulator.WeakOutlierSigma;
    }

    // How many of a row's residuals each block has, and how many of them lie off by little.
    private static void Count(ReadOnlySpan<float> residuals, Span<int> numbers, Span<int> quiet)
    {
        for (var block = 0; block < numbers.Length; block++)
        {
            var some = residuals.Slice(block * Side, Math.Min(Side, residuals.Length - (block * Side)));
            var x = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                var (areNumbers, areQuiet) = (Vector256<int>.Zero, Vector256<int>.Zero);
                for (; x + Vector256<float>.Count <= some.Length; x += Vector256<float>.Count)
                {
                    var off = Vector256.Abs(Vector256.Create(some[x..]));
                    areNumbers -= Vector256.LessThan(off, Vector256.Create(float.PositiveInfinity)).AsInt32();
                    areQuiet -= Vector256.LessThanOrEqual(off, Vector256.Create(BadPixelAccumulator.QuietOff)).AsInt32();
                }
                numbers[block] += Vector256.Sum(areNumbers);
                quiet[block] += Vector256.Sum(areQuiet);
            }
            for (; x < some.Length; x++)
            {
                var off = MathF.Abs(some[x]);
                numbers[block] += off < float.PositiveInfinity ? 1 : 0;
                quiet[block] += off <= BadPixelAccumulator.QuietOff ? 1 : 0;
            }
        }
    }

    // The votes of a row of blocks, with each bar raised by the grain round the photosite, of the block and of those round it the greatest: an outlier votes where it stands ALONE in this frame
    // (BadPixelAccumulator.Beside), a strong one for both.
    private void Vote(int blocks, HeldResiduals residuals, ReadOnlySpan<float> grain, Span<float> bars)
    {
        for (var block = 0; block < _across; block++)
        {
            var most = 0f;
            for (var y = Math.Max(0, blocks - 1); y <= Math.Min(_down - 1, blocks + 1); y++)
            {
                for (var x = Math.Max(0, block - 1); x <= Math.Min(_across - 1, block + 1); x++)
                {
                    most = MathF.Max(most, grain[(y % HeldRows * _across) + x]);
                }
            }
            bars[block] = most > BadPixelAccumulator.GrainCounts ? most : 1f;
        }
        for (var y = Math.Max(step, blocks * Side); y < Math.Min(_height - step, (blocks + 1) * Side); y++)
        {
            var (even, odd) = ((y % step) * step, ((y % step) * step) + step - 1);
            NeighbourResiduals.VotesOfRow(residuals.Row(y - 1), residuals.Row(y), residuals.Row(y + 1), step, bars,
                (grains[even].Bar, deltas[even]), (grains[odd].Bar, deltas[odd]), strong.RowWords(y), weak.RowWords(y));
        }
    }

    private ReadOnlySpan<float> Row(int y) => MemoryMarshal.CreateReadOnlySpan(ref data[y, 0], _width);

    // The residuals of the last three rows of blocks, and their marks: a row's place is that of the row three blocks above it.
    private readonly ref struct HeldResiduals(Span<float> residuals, Span<ulong> marks, Span<float> peaks, int width)
    {
        private readonly Span<float> _residuals = residuals;
        private readonly Span<ulong> _marks = marks;
        private readonly Span<float> _peaks = peaks;
        private readonly int _width = width;
        private readonly int _words = ResidualRow.WordsOf(width);

        public ResidualRow Row(int y)
        {
            var at = y % (HeldRows * Side);
            return new ResidualRow(_residuals.Slice(at * _width, _width), _marks.Slice(at * ResidualRow.Marks * _words, ResidualRow.Marks * _words), _peaks.Slice(at * _words, _words));
        }
    }
}
