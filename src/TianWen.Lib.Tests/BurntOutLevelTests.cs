using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Which flagged stars are burnt out (<see cref="BurntOutLevel"/>, --saturated-by-level, #1241): the photo's own level is read off
/// its flagged stars, the ones that never come near it are ordinary bright stars, and nothing else of the catalogue moves.
/// </summary>
[Collection("Imaging")]
public class BurntOutLevelTests
{
    private const float Sky = 0.01f, Clip = 0.9f;
    private const int Width = 480, Height = 400;
    private static readonly StarProfile Truth = StarProfile.Round(StarProfileFamily.Moffat, 2.5, 3.0);

    // A star the photo holds at Peak in each channel (cut at Clip) and the catalogue lists at Listed, flagged or not.
    private sealed record Spec(double[] Peak, double Listed, bool Flagged = true);

    private static Spec Mono(double peak, double listed, bool flagged = true) => new Spec([peak], listed, flagged);

    private static (double X, double Y) PlaceOf(int i) => (40.3 + (40 * (i % 10)), 40.6 + (40 * (i / 10)));

    private static (ImmutableArray<FittedStar> Before, BurntOutReading Reading) Read(IReadOnlyList<Spec> specs, float sky = Sky, int absentFromX = Width,
        StarFitModel model = StarFitModel.Moffat)
    {
        var channels = specs[0].Peak.Length;
        var master = Enumerable.Range(0, channels).Select(static _ => new float[Height, Width]).ToArray();
        var plate = Enumerable.Range(0, channels).Select(static _ => new float[Height, Width]).ToArray();
        for (var c = 0; c < channels; c++)
        {
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    master[c][y, x] = plate[c][y, x] = x < absentFromX ? sky : 0f;
                }
            }
            for (var i = 0; i < specs.Count; i++)
            {
                var (sx, sy) = PlaceOf(i);
                for (var y = (int)sy - 18; y <= (int)sy + 18; y++)
                {
                    for (var x = (int)sx - 18; x <= (int)sx + 18; x++)
                    {
                        master[c][y, x] = Math.Min(Clip, master[c][y, x] + (float)(specs[i].Peak[c] * Truth.PixelMean(x, y, sx, sy)));
                    }
                }
            }
        }
        ImmutableArray<FittedStar> catalogue = [.. specs.Select((s, i) => new FittedStar((float)PlaceOf(i).X, (float)PlaceOf(i).Y, 200f, (float)s.Listed, 1f, sky, 0.001f,
            StarFitOutcome.Subtracted, s.Flagged, false, float.NaN, float.NaN, false, float.NaN, model, [.. Enumerable.Repeat((float)s.Listed, channels)]))];
        var plateImage = new Image(plate, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        return (catalogue, BurntOutLevel.Clear(catalogue, new Image(master, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta()), plateImage,
            [.. Enumerable.Repeat(Truth, channels)], absentFromX < Width ? plateImage.AbsentPixels() : null));
    }

    /// <summary>A cleared star the builder fitted with a profile of its own joins the stars the pools draw; flagged it was in one of
    /// them, and left out of both it would be gone from the field's bright stars.</summary>
    [Fact]
    public void AClearedStarWithAProfileOfItsOwnIsStillDrawn()
    {
        var (_, reading) = Read([.. Enumerable.Repeat(Mono(3.0, 3.0), 8), .. Enumerable.Repeat(Mono(0.2, 0.28), 4)], model: StarFitModel.Profile);
        reading.Cleared.ShouldBe(4);
        reading.Catalogue.Take(8).ShouldAllBe(static s => s.Saturated && s.Model == StarFitModel.Profile);
        reading.Catalogue.Skip(8).ShouldAllBe(static s => !s.Saturated && s.Model == StarFitModel.Moffat);
    }

    [Fact]
    public void AFlaggedStarFarUnderTheLevelIsAPlainStarAtTheAmplitudeItsCoreShows()
    {
        Spec[] specs = [.. Enumerable.Repeat(Mono(3.0, 3.0), 8), .. Enumerable.Repeat(Mono(0.2, 0.28), 12), Mono(0.3, 0.33, flagged: false)];
        var (before, reading) = Read(specs);
        reading.Flagged.ShouldBe(20);
        reading.Cleared.ShouldBe(12);
        reading.Levels.ShouldHaveSingleItem().ShouldBe(Clip - Sky, 1e-6);
        for (var i = 0; i < specs.Length; i++)
        {
            var star = reading.Catalogue[i];
            if (i is >= 8 and < 20)
            {
                star.Saturated.ShouldBeFalse();
                star.ChannelAmplitudes[0].ShouldBe(0.2f, 0.002f, "the photo's peak, not the wing fit's 0.28");
                star.Amplitude.ShouldBe(0.2f, 0.002f);
                (star with { Saturated = true, ChannelAmplitudes = before[i].ChannelAmplitudes, Amplitude = before[i].Amplitude }).ShouldBe(before[i], "nothing else moves");
            }
            else
            {
                star.ShouldBe(before[i], "a burnt-out star and an unflagged one are as catalogued");
            }
        }
    }

    [Fact]
    public void AnAmplitudeIsHeldToTheCoreAndNeverRaisedToIt()
    {
        var (_, reading) = Read([.. Enumerable.Repeat(Mono(3.0, 3.0), 5), Mono(0.2, 0.1)]);
        reading.Cleared.ShouldBe(1);
        reading.Catalogue[5].ChannelAmplitudes[0].ShouldBe(0.1f);
    }

    /// <summary>A star clipped in some subs only averages to a core under the level; half of it is where a flagged star stops being one.</summary>
    [Theory]
    [InlineData(0.6, true)]
    [InlineData(0.4, false)]
    public void HalfTheLevelIsStillBurntOut(double ofTheLevel, bool burntOut)
    {
        var (x, y) = PlaceOf(5);
        var peak = ofTheLevel * (Clip - Sky) / Truth.PixelMean((int)Math.Round(x), (int)Math.Round(y), x, y);
        Read([.. Enumerable.Repeat(Mono(3.0, 3.0), 5), Mono(peak, 1.0)]).Reading.Catalogue[5].Saturated.ShouldBe(burntOut);
    }

    [Fact]
    public void AStarBurntOutInOneChannelIsBurntOut()
    {
        Spec[] specs = [.. Enumerable.Repeat(new Spec([3.0, 3.0, 3.0], 3.0), 5), new Spec([3.0, 0.1, 0.1], 3.0), new Spec([0.1, 0.1, 0.1], 0.15)];
        var reading = Read(specs).Reading;
        reading.Levels.Length.ShouldBe(3);
        reading.Catalogue[5].Saturated.ShouldBeTrue();
        reading.Catalogue[6].Saturated.ShouldBeFalse();
    }

    [Fact]
    public void TooFewFlaggedStarsGiveNoLevelAndChangeNothing()
    {
        var (before, reading) = Read([.. Enumerable.Repeat(Mono(3.0, 3.0), BurntOutLevel.LevelRank - 2), Mono(0.2, 0.28)]);
        reading.Levels.IsEmpty.ShouldBeTrue();
        reading.Cleared.ShouldBe(0);
        reading.Catalogue.ShouldBe(before);
    }

    /// <summary>On a bright sky half the level is read from the sky up, and a canvas more than half absent (zeros) is not that sky.</summary>
    [Fact]
    public void TheSkyIsThePresentFramesOwn()
    {
        // Sky 0.3: the level stands 0.6 above it, so half is 0.6 in the photo's own numbers. A core at 0.5 is under it, and would be
        // over the 0.45 that zeros for a sky would make.
        var (x, y) = PlaceOf(4);
        var peak = 0.2 / Truth.PixelMean((int)Math.Round(x), (int)Math.Round(y), x, y);
        Spec[] specs = [.. Enumerable.Repeat(Mono(3.0, 3.0), 4), Mono(peak, 1.0), .. Enumerable.Repeat(Mono(0.0, 0.1, flagged: false), 5), Mono(3.0, 3.0)];
        var reading = Read(specs, sky: 0.3f, absentFromX: 222).Reading;
        reading.Levels.ShouldHaveSingleItem().ShouldBe(0.6, 1e-5);
        reading.Catalogue[4].Saturated.ShouldBeFalse();
    }
}
