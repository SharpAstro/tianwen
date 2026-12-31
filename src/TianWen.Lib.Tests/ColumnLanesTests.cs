using System;
using System.Collections.Generic;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A stack takes many of its columns at once (<see cref="ColumnLanes"/>), and each comes out as it does alone, to the bit: the same samples kept as its rejector keeps, the same counts and the same standard
/// error, and the mean of what is kept, summed in double, where their order does not matter.
/// </summary>
public class ColumnLanesTests
{
    // No multiple of any number of lanes, and with the frames below both under and over what is filled at once.
    private const int Width = 77, Height = 9;

    // The last two can leave out all of a column, which no threshold from two thirds of a sigma on can.
    private static readonly IPixelRejector[] Rejectors =
    [
        new LinearFitClipRejector(), new LinearFitClipRejector(2f, 1.5f, 3), new SigmaClipRejector(3f, 5f), new SigmaClipRejector(1f, 1f, 9), new WinsorizedSigmaClipRejector(3f, 5f),
        new WinsorizedSigmaClipRejector(1.35f, 1.35f), new LinearFitClipRejector(0.3f, 0.4f, 9), new SigmaClipRejector(0.5f, 0.4f, 9),
    ];

    public static TheoryData<int, bool, bool> Stacks()
    {
        var stacks = new TheoryData<int, bool, bool>();
        foreach (var frames in new[] { 2, 3, 4, 5, 6, 7, 8, 9, 11, 16, 24, 29, 30, 45, 60, 61, 100, 243 })
        {
            stacks.Add(frames, false, false);
            stacks.Add(frames, true, true);
        }
        stacks.Add(24, true, false);
        stacks.Add(24, false, true);
        return stacks;
    }

    [Theory]
    [MemberData(nameof(Stacks))]
    public void EachColumnComesOutAsItDoesAlone(int frames, bool normalised, bool drifts)
    {
        var random = new Random(frames);
        var samples = Samples(frames, Width, random);
        var (min, scale) = normalised ? (Numbers(frames, () => 0.02f * random.NextSingle()), Numbers(frames, () => 3f + random.NextSingle())) : (null, null);
        foreach (var rejector in Rejectors)
        {
            var drift = drifts ? Drift(frames, Width, rejector, random) : null;
            Same(samples, frames, Width, rejector, min, scale, drift);
        }
    }

    /// <summary>Over many blocks of the drift, and with more columns than are filled at once.</summary>
    [Theory]
    [InlineData(12)]
    [InlineData(243)]
    public void AWideRowTakesEachDriftWhereItIs(int frames)
    {
        const int width = 333;
        var random = new Random(frames);
        foreach (var rejector in new IPixelRejector[] { new LinearFitClipRejector(), new SigmaClipRejector() })
        {
            Same(Samples(frames, width, random), frames, width, rejector, null, null, Drift(frames, width, rejector, random));
        }
    }

    /// <summary>However few columns are left at the end of a row, and however many are filled at once.</summary>
    [Fact]
    public void ARowOfAnyLengthComesOutWhole()
    {
        foreach (var width in Enumerable.Range(1, 18).Append(700))
        {
            foreach (var rejector in new IPixelRejector[] { new LinearFitClipRejector(), new SigmaClipRejector() })
            {
                Same(Samples(12, width, new Random(width)), 12, width, rejector, null, null, null);
            }
        }
    }

    /// <summary>A rejector or a combiner that is not known there has its columns one by one, as before.</summary>
    [Fact]
    public void WhatIsNotKnownThereGoesOneByOne()
    {
        ColumnLanes.Plan.For(new LinearFitClipRejector(), new MeanCombiner(), 24).ShouldNotBeNull();
        ColumnLanes.Plan.For(null, new MeanCombiner(), 24).ShouldBeNull();
        ColumnLanes.Plan.For(new MinMaxClipRejector(), new MeanCombiner(), 24).ShouldBeNull();
        ColumnLanes.Plan.For(new LinearFitClipRejector(), new Highest(), 24).ShouldBeNull();
        ColumnLanes.Plan.For(new WinsorizedSigmaClipRejector(1.3f, 3f), new MeanCombiner(), 24).ShouldBeNull();
        ColumnLanes.Plan.For(new WinsorizedSigmaClipRejector(3f, 1.3f), new MeanCombiner(), 24).ShouldBeNull();
    }

    /// <summary>A fixed list of comparisons sorts any so many values, and the shorter one puts the places right that were asked for.</summary>
    [Fact]
    public void TheListsOfComparisonsSort()
    {
        var random = new Random(3);
        for (var count = 1; count <= 70; count++)
        {
            var (whole, places) = (SortingNetwork.Whole(count), new[] { random.Next(count), random.Next(count) });
            var some = SortingNetwork.For(count, places);
            some.Length.ShouldBeLessThanOrEqualTo(whole.Length);
            for (var round = 0; round < 20; round++)
            {
                var values = Enumerable.Range(0, count).Select(_ => random.Next(round < 10 ? 4 : 1000)).ToArray();
                var sorted = values.Order().ToArray();
                Exchange(values, whole).ShouldBe(sorted, $"{count} values");
                var partly = Exchange(values, some);
                foreach (var place in places)
                {
                    partly[place].ShouldBe(sorted[place], $"place {place} of {count}");
                }
            }
        }

        static int[] Exchange(int[] values, (int Low, int High)[] pairs)
        {
            var list = values.ToArray();
            foreach (var (low, high) in pairs)
            {
                (list[low], list[high]) = (Math.Min(list[low], list[high]), Math.Max(list[low], list[high]));
            }
            return list;
        }
    }

    private static void Same(float[][,] samples, int frames, int width, IPixelRejector rejector, float[]? min, float[]? scale, FrameDrift? drift)
    {
        var settings = new IntegrationColumnKernel.Settings(frames, width, rejector, new MeanCombiner(), drift);
        settings.Lanes.ShouldNotBeNull("many columns go together");
        var source = new Frames(samples);
        using var master = new ArraySink(1, width, Height);
        using var rejected = new ArraySink(1, width, Height);
        using var coverage = new ArraySink(1, width, Height);
        using var errors = new ArraySink(1, width, Height);

        var rejections = IntegrationColumnKernel.Strip(source, 0, 0, Height, settings, min, scale, new IntegrationColumnKernel.Sinks(master, rejected, coverage, errors));

        var (column, mask, driftRow) = (new float[frames], new float[frames], new float[drift?.RowLength ?? 0]);
        var expected = 0L;
        for (var y = 0; y < Height; y++)
        {
            drift?.Row(0, y, driftRow);
            for (var x = 0; x < width; x++)
            {
                IntegrationColumnKernel.Column(source, 0, y, x, settings, min, scale, column, mask, driftRow, out var finite, out var kept, out var error);
                var level = finite > 0 && drift is not null ? drift.TakeOff(new float[frames], driftRow, x) : 0f;
                var mean = column.Where((v, f) => !float.IsNaN(v) && mask[f] != 0f).Order().Aggregate((Sum: 0.0, Count: 0), static (a, v) => (a.Sum + v, a.Count + 1));
                var value = (mean.Count > 0 ? (float)(mean.Sum / mean.Count) : 0f) + level;
                AreTheSame(master.GetRow(0, y)[x], value, "the mean");
                AreTheSame(coverage.GetRow(0, y)[x], finite, "the number of samples");
                AreTheSame(rejected.GetRow(0, y)[x], (frames - kept) / (float)frames, "the part left out");
                AreTheSame(errors.GetRow(0, y)[x], error, "the standard error");
                expected += frames - kept;

                void AreTheSame(float together, float alone, string what)
                {
                    if (BitConverter.SingleToInt32Bits(together) != BitConverter.SingleToInt32Bits(alone))
                    {
                        throw new ShouldAssertException($"{what} is {together:R} and alone {alone:R}: {rejector}, {frames} frames, column {x} of {width}, row {y}: {string.Join(" ", column)}");
                    }
                }
            }
        }
        rejections.ShouldBe(expected);
    }

    /// <summary>Columns of every kind side by side: noise, with outliers, with values that are not there, few, one or none, with equal ones, all equal, in two heaps, about zero.</summary>
    private static float[][,] Samples(int frames, int width, Random random)
    {
        var samples = Enumerable.Range(0, frames).Select(_ => new float[Height, width]).ToArray();
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var kind = random.Next(12);
                var (level, missing) = (kind == 9 ? 0f : 0.1f, kind switch { 2 => 0.1f, 3 => 0.7f, 4 => 1f, 5 => 1f - (1.5f / frames), _ => 0f });
                for (var f = 0; f < frames; f++)
                {
                    var noise = random.NextSingle() + random.NextSingle() + random.NextSingle() - 1.5f;
                    var v = level + (0.004f * noise);
                    samples[f][y, x] = random.NextSingle() < missing ? float.NaN : kind switch
                    {
                        1 or 2 when random.Next(12) == 0 => v + (random.Next(2) == 0 ? 0.05f : -0.03f) * random.NextSingle(),
                        6 => MathF.Round(v * 1000f) / 1000f,
                        7 => level,
                        8 => random.Next(9) == 0 ? 0.3f : level,
                        10 => v + (random.Next(2) * 0.1f),
                        11 => random.Next(30) == 0 ? -0f : 0f,
                        _ => v,
                    };
                }
            }
        }
        return samples;
    }

    /// <summary>Frames whose skies differ from block to block. Three of them stand so far off, each in a block of its own, that they have no part there.</summary>
    private static FrameDrift Drift(int frames, int width, IPixelRejector rejector, Random random)
    {
        var grid = BlockGrid.For(width, Height, FrameDrift.BlockPx);
        var skies = Enumerable.Range(0, frames).Select(f => (SkyReading?)new SkyReading(
            [Numbers(grid.Blocks, i => (0.002f * random.NextSingle()) + (f is 1 or 2 or 3 && i == (f - 1) * 3 ? 1f : 0f))], [Numbers(grid.Blocks, _ => 0.004f)])).ToArray();
        var drift = FrameDrift.From(skies, width, Height, rejector).ShouldNotBeNull();
        drift.LeavesSomeOut.ShouldBe(frames >= SkyClip.LeastFrames, "those that stand off");
        return drift;
    }

    private static float[] Numbers(int count, Func<float> next) => Numbers(count, _ => next());

    private static float[] Numbers(int count, Func<int, float> next) => [.. Enumerable.Range(0, count).Select(next)];

    private sealed class Highest : IPixelCombiner
    {
        public float Combine(ReadOnlySpan<float> column, ReadOnlySpan<float> keepMask) => column[^1];
    }

    private readonly struct Frames(float[][,] samples) : IColumnSamples
    {
        public float Sample(int frame, int row, int col) => samples[frame][row, col];

        public ReadOnlySpan<float> Row(int frame, int row) => System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref samples[frame][row, 0], samples[frame].GetLength(1));
    }
}
