using System;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.StarRemoval.Giants;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A telescope's spider draws the same lines through every star of a photo. Through a weak giant they are too faint to be found by
/// themselves, and near it they passed for small stars in a row and stayed (#2910: at the three weaker giants on the photo of the
/// Running Chicken Nebula of 2026-02-20). So <see cref="GiantStarRemoval"/> takes them along the lines of the photo's strongest cross.
/// </summary>
public class GiantStarSpiderTests(ITestOutputHelper output)
{
    // GiantStarScene draws its spikes along this direction and square to it.
    private const double FirstArm = .31;

    // The weak giant: its place from the strong one, and its share of that one's light.
    private const double Dx = 150, Dy = 150, Share = .07;

    [Fact]
    public void TheSpikesOfAWeakGiantGoAlongTheStrongOnes()
    {
        var scene = GiantStarScene.Draw(size: 560, channels: 1, spikes: true, reflection: false, stars: 200, nebula: 0, seed: 24, others: [(Dx, Dy, Share)]);

        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);

        giants.Length.ShouldBe(2);
        giants[1].X.ShouldBe(scene.X + Dx, .5);
        Array.ForEach([.. giants], giant => output.WriteLine(giant.Describe()));
        giants[0].Spikes.Length.ShouldBe(4);
        giants[1].Spikes.ShouldBe(giants[0].Spikes, "one spider, one cross");
        // Without them its arms stood on the plate, 5 noises high 40 to 70 px out.
        foreach (var (from, to) in ((int, int)[])[(12, 40), (40, 70), (70, 120)])
        {
            var left = OnItsArms(scene, plate, from, to);
            output.WriteLine($"{from} to {to} px out: {left:F2} noises");
            Math.Abs(left).ShouldBeLessThan(1, $"{from} to {to} px out");
        }
    }

    [Fact]
    public void AStarsOwnLinesComeFirstAndTheSpidersAddWhatItDoesNotShow()
    {
        (double One, double Other) down = (1.60, 4.74), across = (.02, 3.17), downAgain = (1.615, 4.755), slanted = (.9, 4.04);

        SpiderSpikes.With([], []).ShouldBeEmpty();
        SpiderSpikes.With([], [down, across]).ShouldBe([down, across]);
        SpiderSpikes.With([down], []).ShouldBe([down]);
        // Under a degree off is the same vane, read off another star.
        SpiderSpikes.With([downAgain], [down, across]).ShouldBe([downAgain, across]);
        SpiderSpikes.With([slanted], [down, across]).ShouldBe([slanted, down, across]);
        // A line has no head and no tail.
        SpiderSpikes.Same(down, (4.74, 1.60)).ShouldBeTrue();
        SpiderSpikes.Same(down, across).ShouldBeFalse();
        // One line through one star may be a wisp of a nebula.
        SpiderSpikes.IsCross([down]).ShouldBeFalse();
        SpiderSpikes.IsCross([down, across]).ShouldBeTrue();
    }

    // What the plate has over the photo without the giants along the weak one's four arms, on the whole, in noises.
    private static double OnItsArms(GiantStarScene scene, Image plate, int from, int to)
    {
        var (sum, count) = (0.0, 0);
        for (var arm = 0; arm < 4; arm++)
        {
            var (sin, cos) = Math.SinCos(FirstArm + (arm * Math.PI / 2));
            for (var r = from; r < to; r++)
            {
                var (x, y) = ((int)Math.Round(scene.X + Dx + (r * cos)), (int)Math.Round(scene.Y + Dy + (r * sin)));
                if (x >= 0 && y >= 0 && x < scene.Size && y < scene.Size)
                {
                    sum += (plate[0, y, x] - scene.Truth[0][y, x]) / GiantStarScene.Noise;
                    count++;
                }
            }
        }
        return sum / count;
    }
}
