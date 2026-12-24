using System;
using System.Collections.Generic;
using System.Globalization;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.StarRemoval.Giants;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A giant's reflection lies nearly about the giant, so the photo shows only the two together. Round Alcyone on a wide photo of the Pleiades the
/// reflection was read as less than no light, and the star's own light as much too high, up to a fifth of it. Alcyone's plate was right all the
/// same, but Merope and Maia borrow that light, and a tenth of their nebula went (#2913).
/// </summary>
public class GiantStarReflectionTests(ITestOutputHelper output)
{
    [Fact]
    public void AReflectionTakesNoLightAway()
    {
        // As it was round Alcyone: the star's own light is read too high, and what is left of the photo over it is a disc in a deep hollow.
        const int side = (2 * GiantStarMeasurement.InnerHalf) + 1;
        const double high = 14;
        var window = new GiantWindow(side, GiantStarMeasurement.InnerHalf + .2, GiantStarMeasurement.InnerHalf - .3);
        var reflection = new GiantReflection(RadiusPx: 65, X: -2, Y: 11);
        var rng = new Random(5);
        var (light, scatter) = (new float[side * side], new float[side * side]);
        var inside = new List<int>();
        for (var i = 0; i < light.Length; i++)
        {
            var (dx, dy) = ((i % side) - window.X - reflection.X, (i / side) - window.Y - reflection.Y);
            var fromItsMiddle = Math.Sqrt((dx * dx) + (dy * dy));
            var tooHigh = 68 * Math.Pow(40 / Math.Max(window.Distance[i], 12), 2.3);
            scatter[i] = (float)Math.Sqrt(1 + (.01 * tooHigh * tooHigh));
            light[i] = (float)((scatter[i] * StarInjection.Gaussian(rng)) + (high / (1 + Math.Exp((fromItsMiddle - reflection.RadiusPx) / 1.2))) - tooHigh);
            if (fromItsMiddle < reflection.RadiusPx - 10 && window.Distance[i] > 25)
            {
                inside.Add(i);
            }
        }

        var read = reflection.Light(light, scatter, window, new bool[light.Length]);

        var (least, middle) = (double.PositiveInfinity, GiantMath.Median(inside.ConvertAll(i => (double)read[i])));
        foreach (var value in read)
        {
            least = Math.Min(least, value);
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"a disc {high} noises high is read as {middle:0.0}, and nowhere as less than {least:0.0}"));
        least.ShouldBeGreaterThanOrEqualTo(0);
        middle.ShouldBe(high, 3);
    }

    [Fact]
    public void TheLightTheOtherStarsBorrowHoldsTheReflection()
    {
        // The drawn disc is 38 px wide and lies 7.6 px beside the star, so out to 30 px it is on every side of it.
        const double strength = 3;
        var scene = GiantStarScene.Draw(size: (2 * GiantStarMeasurement.WholeHalf) + 1, channels: 1, spikes: false, reflection: true, stars: 500, nebula: 0, seed: 61, strength: strength);
        var photo = new float[scene.Size * scene.Size];
        for (var i = 0; i < photo.Length; i++)
        {
            photo[i] = scene.Photo[0][i / scene.Size, i % scene.Size];
        }

        var giant = new GiantStarMeasurement([photo], others: null, shared: null, spider: [], TestContext.Current.CancellationToken);
        giant.Plate().ShouldNotBeNull();

        ((double)giant.Reflection.ShouldNotBeNull().RadiusPx).ShouldBe(38, 4);
        var glow = giant.Glow(0, 0);
        foreach (var r in (double[])[20, 24, 28])
        {
            var step = GiantRays.StepAt(r);
            var (lent, has) = (glow.Round[0][step] / GiantStarScene.Noise, LightAt(scene, GiantRays.DistanceOf(step)));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{GiantRays.DistanceOf(step):0.0} px out the star has {has:0} noises of light and lends {lent:0}"));
            lent.ShouldBe(has, .04 * has);
        }
    }

    // The giant's light so far out, all that is not there on the photo without it, in noises.
    private static double LightAt(GiantStarScene scene, double r)
    {
        var ring = new List<double>();
        for (var y = 0; y < scene.Size; y++)
        {
            for (var x = 0; x < scene.Size; x++)
            {
                if (Math.Abs(Math.Sqrt(Math.Pow(x - scene.X, 2) + Math.Pow(y - scene.Y, 2)) - r) < .5)
                {
                    ring.Add((scene.Photo[0][y, x] - scene.Truth[0][y, x]) / GiantStarScene.Noise);
                }
            }
        }
        return GiantMath.Median(ring);
    }
}
