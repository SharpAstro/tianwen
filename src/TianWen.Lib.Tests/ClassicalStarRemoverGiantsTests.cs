using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A photo with five burnt-out giants, the first with spikes and a reflection, among small stars; and its plate, built three ways.</summary>
public sealed class GiantsFirstFixture : IAsyncLifetime
{
    /// <summary>A small nebula with a flat top, a sixth as high as the giants burn out at, as the Ghost Head beside the Tarantula has one.</summary>
    internal static readonly (int X, int Y, double Radius, float Height) Nebula = (250, 640, 5.0, 0.14f);

    /// <summary>An ordinary star, its top at three fifths of what the camera burns out at: with the giants gone the brightest there is.</summary>
    internal static readonly (double Dx, double Dy, double Share) Bright = (230, -60, .6);

    internal GiantStarScene Scene { get; } = GiantStarScene.Draw(size: 900, channels: 1, spikes: true, reflection: true, stars: 500, nebula: 9, seed: 11,
        bright: Bright, others: GiantStarScene.FourOthers);

    /// <summary>By the builder alone.</summary>
    internal StarlessPlate Alone { get; private set; } = null!;

    /// <summary>The giants first.</summary>
    internal StarlessPlate GiantsFirst { get; private set; } = null!;

    /// <summary>Of the photo as it would be had there never been a giant.</summary>
    internal StarlessPlate NeverThere { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var plane in new[] { Scene.Photo[0], Scene.Truth[0] })
        {
            for (var y = Nebula.Y - 12; y <= Nebula.Y + 12; y++)
            {
                for (var x = Nebula.X - 12; x <= Nebula.X + 12; x++)
                {
                    var r = Math.Sqrt((x - Nebula.X) * (x - Nebula.X) + (y - Nebula.Y) * (y - Nebula.Y));
                    plane[y, x] += (float)(Nebula.Height / (1 + Math.Exp((r - Nebula.Radius) / 0.7)));
                }
            }
        }
        GiantsFirst = await ClassicalStarRemover.BuildAfterGiantsAsync(Scene.PhotoImage, scene: null, stars: null, options: null, cancellationToken: ct);
        NeverThere = await ClassicalStarRemover.BuildAsync(Scene.TruthImage, cancellationToken: ct);
        Alone = await ClassicalStarRemover.BuildAsync(Scene.PhotoImage, cancellationToken: ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// The truth builder on a photo whose giant stars <see cref="GiantStarRemoval"/> took out first (#2899,
/// <see cref="ClassicalStarRemover.BuildAfterGiantsAsync"/>): the plate is the one of a photo that never had them, and its star list and masks say
/// where they were, for whoever reads them later.
/// </summary>
public class ClassicalStarRemoverGiantsTests(GiantsFirstFixture built, ITestOutputHelper output) : IClassFixture<GiantsFirstFixture>
{
    private const int Size = 900;

    private static float At(StarlessPlate plate, int x, int y) => plate.Plate.GetChannelSpan(0)[y * Size + x];

    // The pixels so far from the first giant.
    private IEnumerable<(int X, int Y)> Ring(double from, double to)
        => Enumerable.Range(0, Size * Size).Select(static i => (X: i % Size, Y: i / Size))
            .Where(p => Math.Sqrt(Math.Pow(p.X - built.Scene.X, 2) + Math.Pow(p.Y - built.Scene.Y, 2)) is var r && r >= from && r < to);

    private double OffTheOther(StarlessPlate plate, double from, double to)
        => Math.Sqrt(Ring(from, to).Average(p => Math.Pow((At(plate, p.X, p.Y) - At(built.NeverThere, p.X, p.Y)) / GiantStarScene.Noise, 2)));

    [Fact(Timeout = 300_000)]
    public void ThePlateIsAsIfTheGiantHadNeverBeenThere()
    {
        foreach (var (from, to) in new[] { (0, 20), (20, 40), (40, 80), (80, 160), (160, 300) })
        {
            var (first, alone) = (OffTheOther(built.GiantsFirst, from, to), OffTheOther(built.Alone, from, to));
            output.WriteLine($"{from} to {to} px from the giant the plate is {first:F1} noises off the one of a photo without it, the builder's alone {alone:F1}");
        }
    }

    [Fact(Timeout = 300_000)]
    public void TheListAndTheMasksHoldTheGiants()
    {
        var plate = built.GiantsFirst;
        plate.Giants.ShouldBe(5);
        foreach (var giant in plate.Stars[^5..])
        {
            output.WriteLine($"{giant}");
        }
    }

    [Fact(Timeout = 300_000)]
    public void TheBrightestStarLeftIsNotTakenForBurntOut()
    {
        var (x, y) = (built.Scene.X + GiantsFirstFixture.Bright.Dx, built.Scene.Y + GiantsFirstFixture.Bright.Dy);
        foreach (var plate in new[] { built.GiantsFirst, built.Alone, built.NeverThere })
        {
            output.WriteLine($"{plate.Stars.MinBy(s => Math.Pow(s.X - x, 2) + Math.Pow(s.Y - y, 2))}");
        }
    }

    [Fact(Timeout = 300_000)]
    public void ANebulaWithAFlatTopStaysWhereTheGiantsShowHowHighStarsBurnOut()
    {
        var (x, y) = (GiantsFirstFixture.Nebula.X, GiantsFirstFixture.Nebula.Y);
        foreach (var plate in new[] { built.GiantsFirst, built.Alone, built.NeverThere })
        {
            output.WriteLine($"the nebula's middle stands {At(plate, x, y) - GiantStarScene.Sky:F3} over the sky; {plate.Stars.MinBy(s => Math.Pow(s.X - x, 2) + Math.Pow(s.Y - y, 2))}");
        }
    }
}
