using System;
using System.Linq;
using System.Runtime.Intrinsics;
using Shouldly;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A fixed list of comparisons gives eight places at once the middle value that sorting gives each of them (<see cref="MedianNetwork"/>).</summary>
public class MedianNetworkTests
{
    [Fact]
    public void ItIsTheMiddleOfTheSortedValuesToTheBit()
    {
        var random = new Random(41);
        foreach (var count in Enumerable.Range(1, 70).Concat([100, 127, 128, 129, 200]))
        {
            var network = new MedianNetwork(count);
            for (var round = 0; round < 6; round++)
            {
                var places = new float[8][];
                for (var place = 0; place < places.Length; place++)
                {
                    // Whole counts among few, so many are alike; or any numbers, on both sides of 0; or all but one alike.
                    places[place] = [.. Enumerable.Range(0, count).Select(i => ((round + place) % 3) switch
                    {
                        0 => 500f + random.Next(6),
                        1 => (random.NextSingle() - 0.5f) * MathF.Exp(random.NextSingle() * 12f),
                        _ => i == count / 3 ? 65535f : 12f,
                    })];
                }
                var values = new Vector256<float>[count];
                for (var i = 0; i < count; i++)
                {
                    values[i] = Vector256.Create(places[0][i], places[1][i], places[2][i], places[3][i], places[4][i], places[5][i], places[6][i], places[7][i]);
                }

                var middle = network.Of(values);

                for (var place = 0; place < places.Length; place++)
                {
                    var sorted = places[place].Order().ToArray();
                    var expected = count % 2 == 1 ? sorted[count / 2] : 0.5f * (sorted[(count / 2) - 1] + sorted[count / 2]);
                    BitConverter.SingleToInt32Bits(middle[place]).ShouldBe(BitConverter.SingleToInt32Bits(expected), $"{count} values, round {round}, place {place}: {middle[place]} for {expected}");
                }
            }
        }
    }
}
