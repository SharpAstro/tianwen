using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A colour photo whose one giant is all that burns out on it, and two plates: with the giant taken out first, and of the photo as it
/// would be had there never been one.</summary>
public sealed class GiantFirstFixture : IAsyncLifetime
{
    internal const int Size = 440;

    /// <summary>An ordinary star, its top at three fifths of what the camera burns out at: without the giant the brightest there is.</summary>
    internal static readonly (double Dx, double Dy, double Share) Bright = (130, -90, .6);

    internal GiantStarScene Scene { get; } = GiantStarScene.Draw(Size, channels: 3, spikes: false, reflection: false, stars: 130, nebula: 9, seed: 11, bright: Bright);

    internal StarlessPlate Plate { get; private set; } = null!;

    internal StarlessPlate NeverThere { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        Plate = await ClassicalStarRemover.BuildAfterGiantsAsync(Scene.PhotoImage, scene: null, CatalogueOf(Scene), options: null, cancellationToken: ct);
        NeverThere = await ClassicalStarRemover.BuildAsync(Scene.TruthImage, cancellationToken: ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // Every star of the photo, the giant, and one that the giant hides in its burnt middle.
    private static List<FrameStar> CatalogueOf(GiantStarScene scene)
    {
        return [.. scene.Stars.Select(static s => Star(s.X, s.Y, s.Peak)),
            Star(scene.X + Bright.Dx, scene.Y + Bright.Dy, Bright.Share * (GiantStarScene.Ceiling - GiantStarScene.Sky) / GiantStarScene.Noise),
            Star(scene.X, scene.Y, 2e6), Star(scene.X + 5, scene.Y - 4, 900)];

        static FrameStar Star(double x, double y, double peak) => new((float)x, (float)y, (float)(20 - (2.5 * Math.Log10(peak))));
    }
}

/// <summary>
/// The truth builder on a photo whose giant stars <see cref="GiantStarRemoval"/> took out first (#2910,
/// <see cref="ClassicalStarRemover.BuildAfterGiantsAsync"/>): the plate is that of a photo that never had them, and its list and masks say where
/// they were, for whoever reads them later.
/// </summary>
public class ClassicalStarRemoverGiantsTests(GiantFirstFixture built, ITestOutputHelper output) : IClassFixture<GiantFirstFixture>
{
    private const int Size = GiantFirstFixture.Size;
    private const double BurntOut = GiantStarScene.Ceiling - GiantStarScene.Sky;

    private GiantStarScene Scene => built.Scene;

    private double FromTheGiant(double x, double y) => Math.Sqrt(Math.Pow(x - Scene.X, 2) + Math.Pow(y - Scene.Y, 2));

    [Theory(Timeout = 120_000)]
    [InlineData(0, 20, 2.5)] // its filled middle
    [InlineData(20, 80, 1.5)]
    [InlineData(80, 200, .6)]
    public void ThePlateIsAsIfTheGiantHadNeverBeenThere(double from, double to, double most)
    {
        for (var c = 0; c < 3; c++)
        {
            var plate = built.Plate.Plate.GetChannelSpan(c);
            var without = built.NeverThere.Plate.GetChannelSpan(c);
            var (sum, count) = (0.0, 0);
            for (var at = 0; at < plate.Length; at++)
            {
                if (FromTheGiant(at % Size, at / Size) is var r && r >= from && r < to)
                {
                    sum += Math.Pow((plate[at] - without[at]) / GiantStarScene.Noise, 2);
                    count++;
                }
            }
            var off = Math.Sqrt(sum / count);
            output.WriteLine($"colour {c}, {from} to {to} px from the giant: {off:F2} noises off the plate of a photo without it");
            off.ShouldBeLessThan(most);
        }
    }

    [Fact(Timeout = 120_000)]
    public void TheListAndTheMasksHoldTheGiant()
    {
        built.Plate.Giants.ShouldBe(1);
        // Nothing else was looked for in its middle: neither the giant again nor the star it hides, both of which the catalogue has there.
        var giant = built.Plate.Stars.Where(s => FromTheGiant(s.X, s.Y) < 10).ShouldHaveSingleItem();
        giant.ShouldBe(built.Plate.Stars[^1]);
        output.WriteLine($"{giant}");
        FromTheGiant(giant.X, giant.Y).ShouldBeLessThan(.5);
        (giant.Outcome, giant.Saturated, giant.Inpainted, giant.Model).ShouldBe((StarFitOutcome.Subtracted, true, true, StarFitModel.Profile));
        (giant.Catalogue, giant.CatalogueShare).ShouldBe((CatalogueWord.Star, 1f));
        ((double)giant.Amplitude).ShouldBe(BurntOut, .01 * BurntOut);
        giant.ChannelAmplitudes.Length.ShouldBe(3);
        giant.ChannelAmplitudes.ShouldAllBe(a => Math.Abs(a - BurntOut) < .01 * BurntOut);

        var (x, y) = ((int)Scene.X, (int)Scene.Y);
        built.Plate.Inpainted[y, x].ShouldBeTrue("its middle is filled");
        built.Plate.Inpainted[y, x + 60].ShouldBeFalse();
        built.Plate.Subtracted[y, x].ShouldBeFalse("a guess, which no training pair may count");
        built.Plate.Subtracted[y, x + 60].ShouldBeTrue("eleven noises of its light were there");
        built.NeverThere.Giants.ShouldBe(0);
    }

    // The brightest thing on a photo passes for burnt out where nothing shows what that looks like.
    [Fact(Timeout = 120_000)]
    public void TheBrightestStarLeftIsNotTakenForBurntOut()
    {
        BrightOn(built.Plate).ShouldBe((StarFitOutcome.Subtracted, false));
        BrightOn(built.NeverThere).ShouldBe((StarFitOutcome.Subtracted, true), "else this says nothing");

        (StarFitOutcome, bool) BrightOn(StarlessPlate plate)
        {
            var star = plate.Stars.MinBy(s => Math.Pow(s.X - Scene.X - GiantFirstFixture.Bright.Dx, 2) + Math.Pow(s.Y - Scene.Y - GiantFirstFixture.Bright.Dy, 2));
            return (star.Outcome, star.Saturated);
        }
    }

    // Five burnt-out stars say how high stars burn out, and the fifth is the giant.
    [Fact(Timeout = 120_000)]
    public async Task ANebulaWithAFlatTopStaysWhereTheGiantShowsHowHighStarsBurnOut()
    {
        const double height = .14;
        var scene = GiantStarScene.Draw(Size, channels: 1, spikes: false, reflection: false, stars: 100, nebula: 0, seed: 12);
        foreach (var (dx, dy) in (ReadOnlySpan<(int, int)>)[(-150, -140), (150, 150), (-160, 130), (160, -120)])
        {
            scene.Add(scene.X + dx, scene.Y + dy, reach: 40, static r => 3 * GiantStarScene.Ceiling * Math.Pow(1 + (r * r / 6.5), -3));
        }
        var (x, y) = ((int)scene.X - 10, (int)scene.Y + 120);
        scene.Add(x, y, reach: 14, static r => height / (1 + Math.Exp((r - 5) / .7)));

        var plate = await ClassicalStarRemover.BuildAfterGiantsAsync(scene.PhotoImage, scene: null, stars: null, options: null, cancellationToken: TestContext.Current.CancellationToken);

        plate.Giants.ShouldBe(1);
        plate.Stars.Count(static s => s.Saturated).ShouldBe(5);
        ((double)plate.Plate.GetChannelSpan(0)[(y * Size) + x] - GiantStarScene.Sky).ShouldBe(height, .02 * height);
    }

    [Fact(Timeout = 120_000)]
    public async Task WithoutAGiantThePlateIsTheBuildersOwn()
    {
        var plate = await ClassicalStarRemover.BuildAfterGiantsAsync(Scene.TruthImage, scene: null, stars: null, options: null, cancellationToken: TestContext.Current.CancellationToken);

        plate.Giants.ShouldBe(0);
        for (var c = 0; c < 3; c++)
        {
            plate.Plate.GetChannelSpan(c).SequenceEqual(built.NeverThere.Plate.GetChannelSpan(c)).ShouldBeTrue();
        }
    }
}
