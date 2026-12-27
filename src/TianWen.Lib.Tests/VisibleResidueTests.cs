using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.StarRemoval.Scoring;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Both sides of a starless picture (<see cref="VisibleResidue"/>, #2245): the stars it still shows, by brightness and by colour, and what
/// it took that is no star.
/// </summary>
public class VisibleResidueTests(ITestOutputHelper output)
{
    private const int Size = 720;
    private const double Fwhm = 2.6;
    private const float Noise = 0.0004f;

    // A light of 1 (its peak, in the photo's units) has this magnitude.
    private const double Scale = 6.0;

    // Two stars alone on the bright nebula, a third that the list has two magnitudes too faint, and a small galaxy on the dark sky that it has no star for.
    private static readonly (double X, double Y) First = (560, 200), Second = (600, 420), Doubtful = (640, 560);
    private static readonly (double X, double Y) Galaxy = (120, 360);

    // The light of a star's form at a distance, peak 1.
    private static double Form(double dx, double dy, double fwhm = Fwhm)
        => Math.Pow(1.0 + (((dx * dx) + (dy * dy)) / (fwhm * fwhm) * 4.0 * (Math.Pow(2.0, 1.0 / 2.5) - 1.0)), -2.5);

    // Dark sky on the left, a nebula with soft structure on the right.
    private static double Ground(int channel, double x, double y)
    {
        var nebula = 1.0 / (1.0 + Math.Exp(-(x - 400.0) / 30.0));
        var wave = 1.0 + (0.05 * Math.Sin(x / 37.0) * Math.Cos(y / 41.0));
        return 0.01 + (nebula * wave * (channel switch { 0 => 0.030, 1 => 0.022, _ => 0.018 }));
    }

    // The three on the nebula and lone stars 52 px apart round them; and the fainter ones of the list, which the photo does not show.
    private static List<(double X, double Y, double Peak)> StarsOfThePhoto()
    {
        var random = new Random(11);
        var stars = new List<(double X, double Y, double Peak)> { (First.X, First.Y, 0.25), (Second.X, Second.Y, 0.18), (Doubtful.X, Doubtful.Y, 0.2) };
        for (var row = 0; row < 13; row++)
        {
            for (var column = 0; column < 13; column++)
            {
                var (x, y) = (40.0 + (52 * column) + (4.0 * random.NextDouble()), 40.0 + (52 * row) + (4.0 * random.NextDouble()));
                if (new[] { First, Second, Doubtful, Galaxy }.All(p => Math.Pow(p.X - x, 2) + Math.Pow(p.Y - y, 2) > 30 * 30))
                {
                    stars.Add((x, y, 0.012 * Math.Pow(20.0, random.NextDouble())));
                }
            }
        }
        return stars;
    }

    private static FrameStar[] Listed(List<(double X, double Y, double Peak)> stars)
    {
        var random = new Random(5);
        return
        [
            .. stars.Select(static s => new FrameStar((float)s.X, (float)s.Y, (float)(Scale - (2.5 * Math.Log10(s.Peak)) + ((s.X, s.Y) == Doubtful ? 2.0 : 0.0)))),
            .. Enumerable.Range(0, 200).Select(_ => new FrameStar((float)(Size * random.NextDouble()), (float)(Size * random.NextDouble()), (float)(Scale + 10.5 + (1.5 * random.NextDouble())))),
        ];
    }

    // The ground with noise, and on it whatever light is asked for.
    private static float[][,] Picture(int channels, int seed, Func<int, int, int, double>? light = null)
    {
        var random = new Random(seed);
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = new float[Size, Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    planes[c][y, x] = (float)(Ground(c, x, y) + (Noise * StarInjection.Gaussian(random)) + (light?.Invoke(c, x, y) ?? 0.0));
                }
            }
        }
        return planes;
    }

    private static Image ImageOf(float[][,] planes) => new(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());

    private static double GalaxyLight(int x, int y) => 0.08 * Form(x - Galaxy.X, y - Galaxy.Y, 2.0 * Fwhm);

    private static void Add(float[][,] planes, (double X, double Y) at, params double[] peaks) => Add(planes, at, Fwhm, peaks);

    private static void Add(float[][,] planes, (double X, double Y) at, double fwhm, double[] peaks)
    {
        for (var c = 0; c < planes.Length; c++)
        {
            for (var y = (int)at.Y - 14; y <= (int)at.Y + 14; y++)
            {
                for (var x = (int)at.X - 14; x <= (int)at.X + 14; x++)
                {
                    planes[c][y, x] += (float)(peaks[c] * Form(x - at.X, y - at.Y, fwhm));
                }
            }
        }
    }

    // The photo with its stars and the galaxy on it, and the list's stars.
    private static (float[][,] Photo, FrameStar[] Listed) PhotoWithStars(int channels, double fwhm = Fwhm)
    {
        var stars = StarsOfThePhoto();
        var photo = Picture(channels, seed: 1, static (_, x, y) => GalaxyLight(x, y));
        foreach (var star in stars)
        {
            Add(photo, (star.X, star.Y), fwhm, [.. Enumerable.Repeat(star.Peak, channels)]);
        }
        return (photo, Listed(stars));
    }

    private static async Task<VisibleResidue> OpenAsync(int channels = 3)
    {
        var (photo, stars) = PhotoWithStars(channels);
        var (residue, why) = await VisibleResidue.OpenAsync(ImageOf(photo), stars, cancellationToken: TestContext.Current.CancellationToken);
        return residue.ShouldNotBeNull(why);
    }

    // A starless picture: the photo's own ground and noise, the galaxy kept, and what a remover left at some places.
    private static float[][,] Starless(int channels = 3, bool withGalaxy = true, params ((double X, double Y) At, double[] Peaks)[] left)
    {
        var planes = Picture(channels, seed: 1, withGalaxy ? static (_, x, y) => GalaxyLight(x, y) : null);
        foreach (var (at, peaks) in left)
        {
            Add(planes, at, peaks);
        }
        return planes;
    }

    private static ResidueReading Read(VisibleResidue residue, float[][,] starless) => residue.Read(ImageOf(starless), TestContext.Current.CancellationToken);

    private static int IndexAt(VisibleResidue residue, (double X, double Y) place)
    {
        var i = Enumerable.Range(0, residue.Sources.Length).MinBy(i => Math.Pow(residue.Sources[i].X - place.X, 2) + Math.Pow(residue.Sources[i].Y - place.Y, 2));
        Math.Abs(residue.Sources[i].X - place.X).ShouldBeLessThan(1.5, "it is one of the photo's sources");
        Math.Abs(residue.Sources[i].Y - place.Y).ShouldBeLessThan(1.5, "it is one of the photo's sources");
        return i;
    }

    private static SeenSpot? At(VisibleResidue residue, ResidueReading reading, (double X, double Y) place) => reading.Seen[IndexAt(residue, place)];

    [Fact]
    public async Task AStarWhoseGreenAloneIsGoneIsSeenAsPurple()
    {
        var residue = await OpenAsync();

        // What the 21 December model left of a star of 30 Doradus: 45 percent in red, 28 in blue, nothing in green.
        var spot = At(residue, Read(residue, Starless(left: (First, [0.45 * 0.25, -0.01 * 0.25, 0.28 * 0.25]))), First).ShouldNotBeNull();

        spot.Hue.ShouldBe(ResidueHue.Purple);
        spot.Brightness.ShouldBeGreaterThan(0.0);
    }

    [Fact]
    public async Task ASpotAsBrightAsItsSurroundingsIsSeenByItsColourAlone()
    {
        var residue = await OpenAsync();

        // On the scale of the eye the three colours add up to about nothing there.
        var spot = At(residue, Read(residue, Starless(left: (First, [0.012, -0.012, 0.009]))), First).ShouldNotBeNull();

        spot.Hue.ShouldBe(ResidueHue.Purple);
        spot.IsSeenByBrightness.ShouldBeFalse();
    }

    [Fact]
    public async Task AStarLeftStandingIsBrightAndADugOneDark()
    {
        var residue = await OpenAsync();

        var reading = Read(residue, Starless(left: [(First, [0.08, 0.08, 0.08]), (Second, [-0.016, -0.012, -0.010])]));

        At(residue, reading, First).ShouldNotBeNull().Brightness.ShouldBeGreaterThan(VisibleResidue.LeastContrast);
        At(residue, reading, Second).ShouldNotBeNull().Brightness.ShouldBeLessThan(-VisibleResidue.LeastContrast);
    }

    /// <summary>
    /// Sharpless 2-297 on a photo of the Seagull Nebula (2026-12-26): a bright cloud 30 pixels wide round its star. The curve through a ring on its flanks runs on upward, so
    /// its flat top read as a hole of 33 percent, and a fill from its flanks cut the cloud down to half its light. A hole that is one lies under the ring itself.
    /// </summary>
    [Theory]
    [InlineData(0.0, false)]
    [InlineData(0.6, true)]
    public async Task ASmallBrightCloudWithAFlatTopHasNoHoleAndADugOneHas(double dug, bool isSeen)
    {
        var ct = TestContext.Current.CancellationToken;
        var star = StarsOfThePhoto().Where(static s => s.X is > 100 and < 300 && s.Y is > 100 and < 300).MaxBy(static s => s.Peak);
        double Cloud(int x, int y) => 0.016 * Math.Exp(-Math.Pow(Math.Max(0.0, Distance(x, y) - 6.0) / 7.0, 2));
        double Distance(int x, int y) => Math.Sqrt(Math.Pow(x - star.X, 2) + Math.Pow(y - star.Y, 2));
        float[][,] With(float[][,] planes, Func<int, int, double> light)
        {
            foreach (var plane in planes)
            {
                for (var y = (int)star.Y - 50; y <= star.Y + 50; y++)
                {
                    for (var x = (int)star.X - 50; x <= star.X + 50; x++)
                    {
                        plane[y, x] += (float)light(x, y);
                    }
                }
            }
            return planes;
        }
        var (photo, stars) = PhotoWithStars(3, fwhm: 1.7);
        var (residue, why) = await VisibleResidue.OpenAsync(ImageOf(With(photo, Cloud)), stars, cancellationToken: ct);

        var starless = With(Starless(), (x, y) => Cloud(x, y) * (1.0 - (dug * Math.Exp(-Math.Pow(Distance(x, y) / 4.0, 4)))));
        var spot = At(residue.ShouldNotBeNull(why), Read(residue, starless), (star.X, star.Y));

        (spot is not null).ShouldBe(isSeen);
        if (spot is { } hole)
        {
            hole.Brightness.ShouldBeLessThan(-VisibleResidue.LeastContrast);
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(1)]
    public async Task ACleanPictureShowsNoStarAndEmptyPlacesReadTheSame(int channels)
    {
        var residue = await OpenAsync(channels);

        var reading = Read(residue, Starless(channels));

        var byChance = reading.Chance.Sum();
        output.WriteLine($"{residue.Sources.Length} sources, seen {reading.Seen.Count(static s => s is not null)}, by chance {byChance:F2}");
        residue.Sources.Count(static s => s.Kind is SourceKind.Star).ShouldBeGreaterThan(130);
        reading.Seen.Count(static s => s is not null).ShouldBeLessThanOrEqualTo(2);
        byChance.ShouldBeLessThan(0.01 * reading.Asked.Count(static a => a));
    }

    // The share of the places without a source that pass is counted from the picture itself, so a picture with something at such places raises it.
    [Fact]
    public async Task BumpsWhereThePhotoHasNoSourceRaiseWhatIsSeenByChance()
    {
        var residue = await OpenAsync();
        var stars = StarsOfThePhoto();
        var random = new Random(3);
        var starless = Starless();
        var bumps = 0;
        for (var y = 30; y < Size - 30; y += 36)
        {
            for (var x = 30; x < Size - 30; x += 36)
            {
                var (atX, atY) = (x + (12.0 * random.NextDouble()), y + (12.0 * random.NextDouble()));
                if (stars.All(s => Math.Pow(s.X - atX, 2) + Math.Pow(s.Y - atY, 2) > 14 * 14)
                    && Math.Pow(Galaxy.X - atX, 2) + Math.Pow(Galaxy.Y - atY, 2) > 30 * 30)
                {
                    Add(starless, (atX, atY), 2.0 * Fwhm, [0.008, 0.008, 0.008]);
                    bumps++;
                }
            }
        }

        var clean = Read(residue, Starless()).Chance.Sum();
        var bumped = Read(residue, starless).Chance.Sum();

        output.WriteLine($"{bumps} bumps, by chance {bumped:F2} with them and {clean:F2} without");
        bumped.ShouldBeGreaterThan(0.0);
        bumped.ShouldBeGreaterThan(2.0 * clean);
    }

    [Fact]
    public void APlaceThatPassesAtSeveralSizesIsCountedOnceAndOnlyOverTheSizesTried()
    {
        // A place passes at the sizes of its bits: the smallest, the middle one, both, none.
        var places = new VisibleResidue.CleanPlaces([new(0b001, false, 0.0), new(0b010, false, 0.0), new(0b011, false, 0.0), new(0, false, 0.0)]);

        places.Chance(0b001, null).ShouldBe(0.5);
        places.Chance(0b010, null).ShouldBe(0.5);
        places.Chance(0b011, null).ShouldBe(0.75, "the place passing at both counts once");
        places.Chance(0b111, null).ShouldBe(0.75);
        places.Chance(0, null).ShouldBe(0.0);
    }

    [Fact]
    public void APlaceAlsoPassesByTheLowerLimitWhereItReadsOverHalfTheStarsLightAtTheSmallestSize()
    {
        var places = new VisibleResidue.CleanPlaces([new(0, true, 0.2), new(0, true, 0.6), new(0, false, 0.9), new(0b001, true, 0.9)]);

        places.Chance(0b001, null).ShouldBe(0.25);
        places.Chance(0b001, 1.0).ShouldBe(0.5, "0.6 is over half of 1, 0.2 is not, and a place that already passes counts once");
        places.Chance(0b001, 0.3).ShouldBe(0.75);
        places.Chance(0b010, 0.3).ShouldBe(0.0, "the lower limit is the smallest size's");
    }

    [Fact]
    public async Task WhatTheListHasNoStarForMustStayAndItsLossIsSaid()
    {
        var residue = await OpenAsync();

        var galaxy = IndexAt(residue, Galaxy);
        residue.Sources.Count(static s => s.Kind is SourceKind.NoStar).ShouldBe(1, "no star is taken for a galaxy");
        residue.Sources[galaxy].Kind.ShouldBe(SourceKind.NoStar);
        Read(residue, Starless()).Left[galaxy].ShouldBe(1.0, 0.1);
        var lost = Read(residue, Starless(withGalaxy: false));
        lost.Left[galaxy].ShouldBeLessThan(ResidueReading.LostShare);
        lost.Asked[galaxy].ShouldBeFalse("a galaxy that is gone is lost, not left over");
    }

    [Fact]
    public async Task WhatTheListDoesNotSettleIsAskedAboutWhereItWasTakenOutAndNotWhereItStayed()
    {
        var residue = await OpenAsync();
        var doubtful = IndexAt(residue, Doubtful);
        residue.Sources[doubtful].Kind.ShouldBe(SourceKind.Unsettled);

        var takenOut = Read(residue, Starless(left: (Doubtful, [0.09, 0.0, 0.056])));
        takenOut.Asked[doubtful].ShouldBeTrue();
        takenOut.Seen[doubtful].ShouldNotBeNull().Hue.ShouldBe(ResidueHue.Purple);

        var stayed = Read(residue, Starless(left: (Doubtful, [0.2, 0.2, 0.2])));
        stayed.Asked[doubtful].ShouldBeFalse("it may be a knot of the nebula");
        stayed.Seen[doubtful].ShouldBeNull();
    }

    [Fact]
    public async Task BesidePixelsWithoutDataAPlaceIsReadOnlyWhereItsRingHasDataAllRound()
    {
        // The star is bright enough to be looked for at all three sizes. The rings of the two larger ones reach from it into the 60 rows without data,
        // the largest by 21 px, while the smallest stays clear. It lies well inside the frame, so only the data missing there takes those sizes away.
        // The starless pictures hold values in those rows, dark and bright, as a ring that read them would find a ground that is not the sky's.
        (double X, double Y) atTheEdge = (586, 69);
        var stars = StarsOfThePhoto();
        stars.Add((atTheEdge.X, atTheEdge.Y, 0.25));
        var photo = Picture(3, seed: 1);
        foreach (var star in stars)
        {
            Add(photo, (star.X, star.Y), star.Peak, star.Peak, star.Peak);
        }
        var (residue, why) = await VisibleResidue.OpenAsync(ImageOf(WithoutItsFirstRows(photo)), Listed(stars), cancellationToken: TestContext.Current.CancellationToken);
        residue.ShouldNotBeNull(why);

        foreach (var there in (float[])[0f, 1f])
        {
            var clean = Read(residue, WithItsFirstRowsAt(Starless(withGalaxy: false), there));
            var purple = Read(residue, WithItsFirstRowsAt(Starless(withGalaxy: false, left: (atTheEdge, [0.45 * 0.25, 0.0, 0.28 * 0.25])), there));

            clean.Asked[IndexAt(residue, atTheEdge)].ShouldBeTrue();
            At(residue, clean, atTheEdge).ShouldBeNull($"with {there} where the photo has no data");
            var spot = At(residue, purple, atTheEdge).ShouldNotBeNull();
            spot.Hue.ShouldBe(ResidueHue.Purple);
            // The smallest size is one star's width, and the larger ones are not read however bright the spot looks on them.
            spot.SizePx.ShouldBe(residue.Fwhm, 0.01, $"with {there} where the photo has no data");
        }
    }

    // Fewer of a photo's frames reach its last rows, and their noise is as much higher. Read by the noise further in, one star in three that went cleanly there was seen.
    [Fact]
    public async Task InThePhotosNoisyLastRowsAStarThatWentCleanlyIsNotSeenAndOneLeftStandingIs()
    {
        var there = Enumerable.Range(0, 17).Select(static i => (X: 40.0 + (40 * i), Y: 702.0)).ToArray();
        var stars = StarsOfThePhoto();
        stars.RemoveAll(static s => s.Y > 670);
        stars.AddRange(there.Select(static at => (at.X, at.Y, 0.06)));
        var photo = WithNoisyLastRows(Picture(3, seed: 1));
        foreach (var star in stars)
        {
            Add(photo, (star.X, star.Y), star.Peak, star.Peak, star.Peak);
        }
        var (residue, why) = await VisibleResidue.OpenAsync(ImageOf(photo), Listed(stars), cancellationToken: TestContext.Current.CancellationToken);
        residue.ShouldNotBeNull(why);

        var clean = Read(residue, WithNoisyLastRows(Starless(withGalaxy: false)));
        var standing = Read(residue, WithNoisyLastRows(Starless(withGalaxy: false, left: (there[8], [0.03, 0.03, 0.03]))));

        output.WriteLine($"{there.Count(at => At(residue, clean, at) is not null)} of {there.Length} seen in the last rows");
        there.Count(at => clean.Asked[IndexAt(residue, at)]).ShouldBe(there.Length);
        there.Count(at => At(residue, clean, at) is not null).ShouldBe(0);
        At(residue, standing, there[8]).ShouldNotBeNull().Brightness.ShouldBePositive();
    }

    private static float[][,] WithNoisyLastRows(float[][,] planes)
    {
        var random = new Random(9);
        foreach (var plane in planes)
        {
            for (var i = 694 * Size; i < Size * Size; i++)
            {
                plane[i / Size, i % Size] += 7f * Noise * (float)StarInjection.Gaussian(random);
            }
        }
        return planes;
    }

    private const int RowsWithoutData = 60;

    private static float[][,] WithoutItsFirstRows(float[][,] planes) => WithItsFirstRowsAt(planes, float.NaN);

    private static float[][,] WithItsFirstRowsAt(float[][,] planes, float value)
    {
        foreach (var plane in planes)
        {
            for (var i = 0; i < RowsWithoutData * Size; i++)
            {
                plane[i / Size, i % Size] = value;
            }
        }
        return planes;
    }

    [Fact]
    public async Task AMonoPhotoHasNoColours()
    {
        var residue = await OpenAsync(channels: 1);

        var spot = At(residue, Read(residue, Starless(1, left: (First, [0.08]))), First).ShouldNotBeNull();

        spot.IsSeenByBrightness.ShouldBeTrue();
        spot.Hue.ShouldBe(ResidueHue.None);
    }

    /// <summary>A galaxy's clouds of gas are as narrow as a star, and the list need not go deeper than they are bright to say that they are none.</summary>
    [Theory]
    [InlineData(true, SourceKind.NoStar)]
    [InlineData(false, SourceKind.Unsettled)]
    public async Task WhatTheListHasNoStarForOnAGalaxyHasToStay(bool isOnAGalaxy, SourceKind expected)
    {
        var stars = StarsOfThePhoto();
        var photo = Picture(3, seed: 1);
        foreach (var star in stars)
        {
            Add(photo, (star.X, star.Y), [star.Peak, star.Peak, star.Peak]);
        }
        // One of middling height, on the dark sky, that the list lacks; and nothing is in the list but what the photo shows.
        var cloud = stars.Where(static s => s.X < 300).MinBy(static s => Math.Abs(s.Peak - 0.06));
        var others = stars.Where(s => s != cloud).ToList();
        var scene = CatalogueScene.Unsolved with
        {
            Solved = true, PixelScaleArcsec = 2.0, Galaxies = [new GalaxyNuclei.Ellipse("a galaxy", cloud.X + (isOnAGalaxy ? 0 : 200), cloud.Y, 40, 30, 0.0, true)],
        };

        var (residue, why) = await VisibleResidue.OpenAsync(ImageOf(photo), Listed(others)[..others.Count], scene, cancellationToken: TestContext.Current.CancellationToken);

        residue.ShouldNotBeNull(why).Sources[IndexAt(residue, (cloud.X, cloud.Y))].Kind.ShouldBe(expected);
    }

    [Fact]
    public async Task APictureOfAnotherSizeOrWithoutThePhotosColoursIsRefused()
    {
        var residue = await OpenAsync();

        Should.Throw<InvalidDataException>(() => Read(residue, [new float[Size, Size - 8], new float[Size, Size - 8], new float[Size, Size - 8]]));
        Should.Throw<InvalidDataException>(() => Read(residue, [new float[Size, Size]]));
    }

    [Fact]
    public async Task APhotoTheListCannotScaleSaysSo()
    {
        var (residue, why) = await VisibleResidue.OpenAsync(ImageOf(Picture(3, seed: 1)), [], cancellationToken: TestContext.Current.CancellationToken);

        residue.ShouldBeNull();
        why.ShouldNotBeNullOrEmpty();
    }
}
