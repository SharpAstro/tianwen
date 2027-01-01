using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The ways <see cref="StatisticsHelper"/> has of finding a median, a percentile or a deviation without moving every value: looked for where somebody expects it, between two values of a sample, or among
/// the few that a clip's next round can ask for. Each gives, to the bit, what sorting the values gives, whatever the expectation, the sample or the values are.
/// </summary>
public class OrderStatisticShortcutTests(ITestOutputHelper output)
{
    private static float[] Values(string kind, int count, int seed = 11)
    {
        var random = new Random(seed);
        var values = new float[count];
        for (var i = 0; i < count; i++)
        {
            var noise = 60f * (random.NextSingle() + random.NextSingle() + random.NextSingle() - 1.5f);
            values[i] = kind switch
            {
                "sky" => 1000f + noise,
                "stars" => 1000f + noise + (random.Next(12) == 0 ? random.Next(30_000) : 0),
                "stars and gaps" => 1000f + noise + (random.Next(12) switch { 0 => random.Next(30_000), 1 => -random.Next(1000), _ => 0 }),
                "counts" => MathF.Round(1000f + noise),
                "three counts" => MathF.Round(1000f + (noise / 90f)),
                "one value" => 512f,
                "two skies" => (random.Next(2) == 0 ? 1000f : 1400f) + noise,
                "about nought" => noise * MathF.Pow(10f, -random.Next(30)),
                "in order" => i * 0.37f,
                "backwards" => (count - i) * 0.37f,
                // Every value that a sample taken evenly asks for lies elsewhere than all the others.
                "misleading" => i % 32 == 0 ? -5000f + noise : 1000f + noise,
                "infinities" => random.Next(3) switch { 0 => float.PositiveInfinity, 1 => float.NegativeInfinity, _ => noise },
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
            };
        }
        return values;
    }

    [Theory]
    [InlineData("sky", true)]
    [InlineData("stars", true)]
    [InlineData("counts", true)]
    [InlineData("two skies", true)]
    [InlineData("about nought", true)]
    [InlineData("in order", true)]
    [InlineData("backwards", true)]
    [InlineData("one value", false)] // all of them lie between the two values of the sample, and there is no room for all
    [InlineData("three counts", false)] // so does a third
    [InlineData("misleading", false)]
    [InlineData("infinities", false)]
    public void OfManyValuesEachRankIsTheSortedOne(string kind, bool isFoundBySampling)
    {
        foreach (var count in new[] { 1023, 1024, 1025, 4096, 4099, 20_001, 40_000 })
        {
            var values = Values(kind, count);
            float[] sorted = [.. values.Order()];
            var bySampling = 0;
            int[] ranks = [0, 1, count / 100, count / 10, count / 4, (count / 2) - 1, count / 2, (count / 2) + 1, count * 9 / 10, count - 2, count - 1];
            foreach (var k in ranks)
            {
                float[] some = [.. values];
                StatisticsHelper.NthSmallest(some, k).ShouldBe(sorted[k], $"rank {k} of {count} of {kind}");
                some.Order().SequenceEqual(sorted).ShouldBeTrue("the values are all still there");

                if (StatisticsHelper.TryOfMany(values, k, out var before, out var at))
                {
                    (before, at).ShouldBe((sorted[k - 1], sorted[k]), $"rank {k} of {count} of {kind} and the one before it");
                    bySampling++;
                }
            }
            StatisticsHelper.MedianFast([.. values]).ShouldBe(MiddleOf(sorted), $"the median of {count} of {kind}");
            StatisticsHelper.PercentileFast([.. values], 0.1).ShouldBe(sorted[(int)(0.1 * (count - 1))], $"the tenth of {count} of {kind}");
            if (count < StatisticsHelper.FewestToSample)
            {
                bySampling.ShouldBe(0, "too few to ask a sample of them");
            }
            output.WriteLine($"{count} of {kind}: {bySampling} of {ranks.Length} ranks by a sample");
            if (count >= StatisticsHelper.FewestToSample && isFoundBySampling)
            {
                bySampling.ShouldBeGreaterThanOrEqualTo(7, $"{count} of {kind}: all but the smallest, which has none before it, and a few that the sample misses or leaves no room for");
            }
        }
    }

    [Fact]
    public void AMissingNumberAmongManyIsNeverSampledAway()
    {
        foreach (var place in new[] { 0, 1, 2047, 4095, 4098 })
        {
            var values = Values("sky", 4099);
            values[place] = float.NaN;
            foreach (var k in new[] { 1, 2049, 4097 })
            {
                StatisticsHelper.TryOfMany(values, k, out _, out _).ShouldBeFalse($"a NaN at {place}, rank {k}");
            }
        }
    }

    [Theory]
    [InlineData("sky")]
    [InlineData("stars")]
    [InlineData("counts")]
    [InlineData("three counts")]
    [InlineData("one value")]
    [InlineData("two skies")]
    [InlineData("about nought")]
    public void WhereverItIsLookedForItIsTheSortedOne(string kind)
    {
        foreach (var count in new[] { 1, 2, 3, 8, 90, 91, 256, 1024, 4096 })
        {
            var values = Values(kind, count);
            float[] sorted = [.. values.Order()];
            var median = MiddleOf(sorted);
            var mad = MiddleOf([.. values.Select(value => MathF.Abs(value - median)).Order()]);
            var reach = MathF.Max(0.2f * mad, 1e-3f);
            foreach (var off in new[] { 0f, 0.5f, -0.9f, 1.1f, -2f, 5f, -20f, 1e6f, float.NaN })
            {
                var near = median + (off * reach);
                var said = $"{count} of {kind}, looked for {off} reaches off";
                StatisticsHelper.MedianNear([.. values], near, reach, new float[count]).ShouldBe(median, said);
                StatisticsHelper.MedianAndMadNear([.. values], near, mad * (1f + (off / 7f)), 0.14f, new float[2 * count]).ShouldBe((median, mad), said);
                foreach (var k in new[] { 0, count / 10, count / 2, count - 1 })
                {
                    StatisticsHelper.NthNear([.. values], k, sorted[k] + (off * reach), reach, new float[count]).ShouldBe(sorted[k], $"rank {k} of {said}");
                }
            }
        }
    }

    /// <summary>
    /// A guess that is off costs one more way through the values and not a selection: how many of them lie between it and where the value must be says how far that is.
    /// </summary>
    [Theory]
    [InlineData(1.5f, 110)]
    [InlineData(2.5f, 100)]
    [InlineData(4f, 80)]
    public void AGuessThatIsOffSaysWhereToLookNext(float reachesOff, int least)
    {
        var (found, asked) = (0, 0);
        for (var seed = 0; seed < 20; seed++)
        {
            var values = Values("sky", 1024, seed);
            float[] sorted = [.. values.Order()];
            foreach (var side in new[] { -1f, 1f })
            {
                foreach (var k in new[] { 102, 512, 900 })
                {
                    asked++;
                    if (StatisticsHelper.TryNear(values, k, sorted[k] + (side * reachesOff * 4f), 4f, new float[values.Length], out var before, out var at))
                    {
                        found++;
                        (before, at).ShouldBe((sorted[k - 1], sorted[k]));
                    }
                }
            }
        }
        output.WriteLine($"{reachesOff} reaches off: {found} of {asked} found at the second look");
        found.ShouldBeGreaterThan(least, $"found at the second look, of {asked}");
    }

    [Theory]
    [InlineData("sky", true)]
    [InlineData("stars", true)]
    [InlineData("stars and gaps", true)]
    [InlineData("counts", true)]
    [InlineData("three counts", false)]
    [InlineData("one value", false)]
    [InlineData("two skies", false)]
    [InlineData("about nought", false)]
    public void AClipsRoundsOnTheFewAreThoseOnAllOfThem(string kind, bool areEnough)
    {
        foreach (var count in new[] { 9, 64, 65, 1000, 1001, 4096 })
        {
            var values = Values(kind, count);
            float[] kept = [.. values.Order()];
            var median = MiddleOf(kept);
            var sigma = StatisticsHelper.MAD_TO_SD * MadOf(kept, median);
            var few = new ClipRounds(values, median, sigma, new float[ClipRounds.Scratch * count]);
            few.AreThere.ShouldBe(sigma > 0f);
            var (lowest, highest, known) = (float.NegativeInfinity, float.PositiveInfinity, 0);
            for (var round = 0; round < 5 && sigma > 0f; round++)
            {
                (lowest, highest) = (MathF.Max(lowest, median - (3f * sigma)), MathF.Min(highest, median + (3f * sigma)));
                float[] next = [.. kept.Where(value => value >= lowest && value <= highest)];
                if (few.TryRound(lowest, highest, kept.Length, out var left, out var itsMedian, out var itsMad))
                {
                    left.ShouldBe(next.Length, $"round {round} of {count} of {kind}");
                    known++;
                    if (left != kept.Length && left >= 3)
                    {
                        (itsMedian, itsMad).ShouldBe((MiddleOf(next), MadOf(next, MiddleOf(next))), $"round {round} of {count} of {kind}");
                    }
                }
                else if (areEnough && count >= 1000)
                {
                    known = -100;
                }
                if (next.Length == kept.Length || next.Length < 3)
                {
                    break;
                }
                (kept, median) = (next, MiddleOf(next));
                sigma = StatisticsHelper.MAD_TO_SD * MadOf(kept, median);
            }
            if (areEnough && count >= 1000)
            {
                known.ShouldBeGreaterThan(0, $"{count} of {kind}: every round is done on the few");
            }
        }

        static float MadOf(float[] sorted, float median) => MiddleOf([.. sorted.Select(value => MathF.Abs(value - median)).Order()]);
    }

    [Fact]
    public void PairsComeInTheOrderOfTheirKeysAndEqualOnesStayAsTheyCame()
    {
        var random = new Random(3);
        foreach (var count in new[] { 0, 1, 2, 3, 1000, 40_000 })
        {
            var keys = new float[count];
            var values = new float[count];
            for (var i = 0; i < count; i++)
            {
                keys[i] = random.Next(9) switch
                {
                    0 => 0f,
                    1 => -0f,
                    2 => random.Next(5),
                    3 => -random.Next(5) - (0.5f * random.Next(2)),
                    4 => float.Epsilon * random.Next(-9, 9),
                    5 => random.Next(2) == 0 ? float.PositiveInfinity : float.NegativeInfinity,
                    _ => (random.NextSingle() - 0.4f) * MathF.Pow(10f, random.Next(-30, 30)),
                };
                values[i] = random.Next(20) == 0 ? float.NaN : i;
            }
            var (sortedKeys, sortedValues) = (new float[count], new float[count]);

            StatisticsHelper.InOrder(keys, values, sortedKeys, sortedValues);

            // LINQ's order keeps equal keys as they came, and holds -0 and 0 for equal.
            var expected = keys.Zip(values).OrderBy(static pair => pair.First).ToArray();
            sortedKeys.SequenceEqual(expected.Select(static pair => pair.First)).ShouldBeTrue($"the keys of {count} pairs");
            sortedValues.SequenceEqual(expected.Select(static pair => pair.Second)).ShouldBeTrue($"the values of {count} pairs");
        }
    }

    private static float MiddleOf(float[] sorted)
        => sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) * 0.5f;
}
