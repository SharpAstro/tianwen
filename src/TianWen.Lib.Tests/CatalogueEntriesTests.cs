using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// R16 (#2713): a master's zero point against its catalogued stars (<see cref="CatalogueZeroPoint"/>) and a training draw's
/// scene as a catalogue would list it (<see cref="CatalogueEntries"/>).
/// </summary>
public sealed class CatalogueEntriesTests
{
    // On the unit scale: a magnitude 6.5 star peaks near 0.3, a magnitude 10 one near 0.012, over a sky of 0.05.
    private const double TrueZeroPoint = 8.0;
    private static readonly StarProfile Moffat = StarProfile.Round(StarProfileFamily.Moffat, 3.0, 2.7);

    private static InjectedStar Star(double x, double y, double amplitude, bool lobe = false, StarProfile? profile = null)
    {
        var p = profile ?? Moffat;
        return new(x, y, [amplitude, amplitude, amplitude], [p, p, p], false, [1.0, 1.0, 1.0], Lobe: lobe);
    }

    /// <summary>The amplitude whose aperture flux is that of a star of <paramref name="v"/> at <see cref="TrueZeroPoint"/>.</summary>
    private static double AmplitudeFor(double v, double aperture)
        => Math.Pow(10.0, (TrueZeroPoint - v) / 2.5) / CatalogueZeroPoint.ApertureFlux(Star(0, 0, 1.0), aperture);

    /// <summary>A sky of 0.05 with <paramref name="stars"/> drawn at their point values (a 3 px FWHM is sampled finely enough),
    /// and the clip's level (1) in its corner pixel, as a frame whose brightest stars saturate shows it.</summary>
    private static Image Frame(int size, IEnumerable<InjectedStar> stars, float sky = 0.05f, float? clip = null, double noise = 0.0)
    {
        var planes = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            planes[c] = new float[size, size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    planes[c][y, x] = sky;
                }
            }
            planes[c][0, 0] = 1f;
        }
        foreach (var star in stars)
        {
            for (var y = Math.Max(0, (int)star.Y - 40); y < Math.Min(size, (int)star.Y + 40); y++)
            {
                for (var x = Math.Max(0, (int)star.X - 40); x < Math.Min(size, (int)star.X + 40); x++)
                {
                    for (var c = 0; c < 3; c++)
                    {
                        planes[c][y, x] += (float)(star.Amplitudes[c] * star.Profiles[c].At(x - star.X, y - star.Y));
                    }
                }
            }
        }
        if (noise > 0)
        {
            // Uniform noise of the given standard deviation, from a fixed seed so the frame is the same every run.
            var random = new Random(2740);
            var half = noise * Math.Sqrt(3.0);
            foreach (var plane in planes)
            {
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        plane[y, x] += (float)(((2.0 * random.NextDouble()) - 1.0) * half);
                    }
                }
            }
        }
        if (clip is { } level)
        {
            foreach (var plane in planes)
            {
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        plane[y, x] = Math.Min(plane[y, x], level);
                    }
                }
            }
        }
        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
    }

    private static (Image Frame, List<FrameStar> Catalogue, List<InjectedStar> Drawn) Field(int count, double minV = 6.5, double maxV = 10.0)
    {
        var aperture = CatalogueZeroPoint.ApertureFwhm * 3.0;
        var drawn = new List<InjectedStar>();
        var catalogue = new List<FrameStar>();
        for (var k = 0; k < count; k++)
        {
            var v = minV + ((maxV - minV) * k / Math.Max(1, count - 1));
            var (x, y) = (60.3 + (80 * (k % 8)), 60.7 + (80 * (k / 8)));
            drawn.Add(Star(x, y, AmplitudeFor(v, aperture)));
            catalogue.Add(new FrameStar((float)x, (float)y, (float)v));
        }
        return (Frame(700, drawn), catalogue, drawn);
    }

    /// <summary>Stars drawn at known fluxes give the zero point back, and a drawn star's magnitude from it is its own V.</summary>
    [Fact]
    public void ADrawnFieldGivesItsZeroPointBackAndEachStarItsMagnitude()
    {
        var (frame, catalogue, drawn) = Field(40);
        var zp = CatalogueZeroPoint.Measure(frame, 1.0, catalogue, 3.0).ShouldNotBeNull();
        zp.Stars.ShouldBe(40);
        zp.ZeroPoint.ShouldBe(TrueZeroPoint, 0.05);
        var aperture = CatalogueZeroPoint.ApertureFwhm * 3.0;
        for (var k = 0; k < drawn.Count; k++)
        {
            (zp.ZeroPoint - (2.5 * Math.Log10(CatalogueZeroPoint.ApertureFlux(drawn[k], aperture)))).ShouldBe(catalogue[k].Magnitude, 0.05);
        }
        // On a scale ten times the frame's, every star's flux is ten times larger for the same V: the zero point rises by 2.5.
        CatalogueZeroPoint.Measure(frame, 10.0, catalogue, 3.0).ShouldNotBeNull().ZeroPoint.ShouldBe(TrueZeroPoint + 2.5, 0.05);
    }

    /// <summary>
    /// The ZS61 / ASI585 masters' case (#2740): every star of the window clips, over a sky near 0.3 of the clip (the Tarantula
    /// master's), so the unclipped rule reads none. The clipped stars' wings carry their flux, and the zero point comes back.
    /// </summary>
    [Fact]
    public void AFieldWhoseWholeWindowClipsReadsItsZeroPointFromTheWings()
    {
        const double zeroPoint = 12.5;
        const double sky = 0.3;
        var aperture = CatalogueZeroPoint.ApertureFwhm * 3.0;
        var unit = CatalogueZeroPoint.ApertureFlux(Star(0, 0, 1.0), aperture);
        var drawn = new List<InjectedStar>();
        var catalogue = new List<FrameStar>();
        for (var k = 0; k < 40; k++)
        {
            var v = 6.5 + (3.5 * k / 39);
            var (x, y) = (60.3 + (80 * (k % 8)), 60.7 + (80 * (k / 8)));
            drawn.Add(Star(x, y, Math.Pow(10.0, (zeroPoint - v) / 2.5) / unit));
            catalogue.Add(new FrameStar((float)x, (float)y, (float)v));
        }
        var frame = Frame(700, drawn, (float)sky, clip: 1f);
        var (result, tally) = CatalogueZeroPoint.MeasureWithTally(frame, 1.0, catalogue, 3.0);
        tally.Read.ShouldBe(40);
        tally.FromWings.ShouldBe(40, "every star of the window clips");
        result.ShouldNotBeNull().ZeroPoint.ShouldBe(zeroPoint, 0.05);
        result.Stars.ShouldBe(40);
        result.Scatter.ShouldBeLessThan(0.05);
    }

    /// <summary>The ZS61 case's field: 40 stars of V 6.5 to 10 at <paramref name="zeroPoint"/>, drawn with
    /// <paramref name="drawnProfile"/> over a sky of 0.3 and clipped at 1, plus <paramref name="extra"/> stars the catalogue
    /// does not list. The catalogue lists the 40.</summary>
    private static (Image Frame, List<FrameStar> Catalogue) ClippedField(double zeroPoint, StarProfile? drawnProfile = null,
        IEnumerable<InjectedStar>? extra = null, double noise = 0.0, float clip = 1f)
    {
        var aperture = CatalogueZeroPoint.ApertureFwhm * 3.0;
        var unit = CatalogueZeroPoint.ApertureFlux(Star(0, 0, 1.0, profile: drawnProfile), aperture);
        var drawn = new List<InjectedStar>();
        var catalogue = new List<FrameStar>();
        for (var k = 0; k < 40; k++)
        {
            var v = 6.5 + (3.5 * k / 39);
            var (x, y) = (60.3 + (80 * (k % 8)), 60.7 + (80 * (k / 8)));
            drawn.Add(Star(x, y, Math.Pow(10.0, (zeroPoint - v) / 2.5) / unit, profile: drawnProfile));
            catalogue.Add(new FrameStar((float)x, (float)y, (float)v));
        }
        return (Frame(700, extra is null ? drawn : drawn.Concat(extra), 0.3f, clip, noise), catalogue);
    }

    /// <summary>The misfit gate: a bright star the catalogue does not list, just over two FWHM from a clipped one, breaks the round
    /// profile its wings are fitted with, so that one star is refused (counted as saturated) and the other 39 still read.</summary>
    [Fact]
    public void AWingFitBrokenByAnUnlistedNeighbourIsRefused()
    {
        var neighbour = Star(60.3 + 7, 60.7, 5000.0);
        var (frame, catalogue) = ClippedField(12.5, extra: [neighbour]);
        var (result, tally) = CatalogueZeroPoint.MeasureWithTally(frame, 1.0, catalogue, 3.0);
        tally.FromWings.ShouldBe(39);
        tally.Saturated.ShouldBe(1);
        tally.Read.ShouldBe(39);
        result.ShouldNotBeNull().ZeroPoint.ShouldBe(12.5, 0.05);
    }

    /// <summary>A star whose every wing pixel is at the clip has fewer than <see cref="CatalogueZeroPoint.MinWingPixels"/>
    /// to fit: no star is read, and there is no zero point.</summary>
    [Fact]
    public void AWingWhollyAtTheClipHasNothingToFitAndReadsNoZeroPoint()
    {
        var (frame, catalogue) = ClippedField(12.5, clip: 0.3f);
        var (result, tally) = CatalogueZeroPoint.MeasureWithTally(frame, 1.0, catalogue, 3.0);
        result.ShouldBeNull();
        tally.FromWings.ShouldBe(0);
        tally.Saturated.ShouldBe(40);
    }

    /// <summary>Noise on the frame leaves the wing read where it was, inside a tenth of a magnitude, and most stars pass the gate.</summary>
    [Fact]
    public void ANoisyClippedFieldStillReadsItsZeroPointFromTheWings()
    {
        var (frame, catalogue) = ClippedField(12.5, noise: 0.01);
        var (result, tally) = CatalogueZeroPoint.MeasureWithTally(frame, 1.0, catalogue, 3.0);
        tally.FromWings.ShouldBeGreaterThanOrEqualTo(35);
        result.ShouldNotBeNull().ZeroPoint.ShouldBe(12.5, 0.1);
        result.Scatter.ShouldBeLessThan(0.15);
    }

    /// <summary>
    /// What the scatter does not show (the review of #2740): the wing fit assumes a Moffat profile of beta
    /// <see cref="CatalogueZeroPoint.WingBeta"/>. Stars drawn with heavier wings (beta 2.0) at the same FWHM and flux are all read
    /// the same amount off, so the scatter stays small while the zero point is wrong. The test pins the size of that bias.
    /// </summary>
    [Fact]
    public void AWingReadIsAsRightAsItsAssumedProfileAndItsScatterDoesNotShowIt()
    {
        var (frame, catalogue) = ClippedField(12.5, StarProfile.Round(StarProfileFamily.Moffat, 3.0, 2.0));
        var (result, tally) = CatalogueZeroPoint.MeasureWithTally(frame, 1.0, catalogue, 3.0);
        tally.FromWings.ShouldBeGreaterThan(0);
        var zp = result.ShouldNotBeNull();
        zp.Scatter.ShouldBeLessThan(0.05, "every star is off by the same amount");
        Math.Abs(zp.ZeroPoint - 12.5).ShouldBeInRange(0.05, 0.5, "the bias is real, and bounded");
    }

    /// <summary>A field with stars that stay under the clip reads them as before: the wing fit is a fallback, never a second opinion.</summary>
    [Fact]
    public void AFieldWithEnoughUnclippedStarsNeverReadsTheWings()
    {
        var (frame, catalogue, _) = Field(30);
        CatalogueZeroPoint.MeasureWithTally(frame, 1.0, catalogue, 3.0).Tally.FromWings.ShouldBe(0);
    }

    [Fact]
    public void UnderTwentyCalibrationStarsThereIsNoZeroPoint()
    {
        var (frame, catalogue, _) = Field(19);
        CatalogueZeroPoint.Measure(frame, 1.0, catalogue, 3.0).ShouldBeNull();
    }

    /// <summary>A saturated star (at the frame's clip) and a star with a neighbour within four FWHM are no calibration stars.</summary>
    [Fact]
    public void ASaturatedOrCrowdedStarIsNoCalibrationStar()
    {
        var (_, catalogue, drawn) = Field(24);
        var saturated = Star(60.3 + (80 * 0), 60.7 + (80 * 3), 3.0);
        var stars = drawn.Take(24).ToList();
        stars.Add(saturated);
        // Its peak is the frame's brightest pixel in every channel, where a sensor's clip would stand.
        var frame = Frame(700, stars);
        var list = catalogue.Take(24).Append(new FrameStar((float)saturated.X, (float)saturated.Y, 6.6f)).ToList();
        var zp = CatalogueZeroPoint.Measure(frame, 1.0, list, 3.0).ShouldNotBeNull();
        zp.Stars.ShouldBe(24, "the saturated star stands at the frame's brightest pixel and is left out");

        // A neighbour 6 px from every star (within 4 FWHM = 12 px) leaves none isolated.
        var crowded = catalogue.Concat(catalogue.Select(s => s with { X = s.X + 6, Magnitude = 11f })).ToList();
        CatalogueZeroPoint.Measure(Frame(700, drawn), 1.0, crowded, 3.0).ShouldBeNull();
    }

    /// <summary>The tally counts each listed star once, where the first test removes it, and a field under 20 stars still reports it (#2740).</summary>
    [Fact]
    public void TheTallyCountsEachStarWhereItIsRemoved()
    {
        var (_, catalogue, drawn) = Field(24);
        var saturated = Star(60.3, 60.7 + (80 * 3), 3.0);
        var frame = Frame(700, drawn.Append(saturated));
        var list = catalogue.Append(new FrameStar((float)saturated.X, (float)saturated.Y, 6.6f))
            .Append(new FrameStar(300f, 300f, 12.0f))
            .Append(new FrameStar(5f, 5f, 8.0f))
            .ToList();
        var (result, tally) = CatalogueZeroPoint.MeasureWithTally(frame, 1.0, list, 3.0);
        result.ShouldNotBeNull().Stars.ShouldBe(24);
        tally.Listed.ShouldBe(27);
        tally.OutsideMagnitude.ShouldBe(1);
        tally.NearEdge.ShouldBe(1);
        tally.Saturated.ShouldBe(1);
        tally.Crowded.ShouldBe(0);
        tally.Read.ShouldBe(24);
        CatalogueZeroPoint.Measure(frame, 1.0, list, 3.0).ShouldBe(result);

        var crowded = catalogue.Concat(catalogue.Select(s => s with { X = s.X + 6, Magnitude = 11f })).ToList();
        var (none, crowdedTally) = CatalogueZeroPoint.MeasureWithTally(Frame(700, drawn), 1.0, crowded, 3.0);
        none.ShouldBeNull();
        crowdedTally.Crowded.ShouldBe(24);
        crowdedTally.OutsideMagnitude.ShouldBe(24);
        crowdedTally.Read.ShouldBe(0);

        var (few, fewTally) = CatalogueZeroPoint.MeasureWithTally(Frame(700, drawn.Take(10)), 1.0, catalogue.Take(10).ToList(), 3.0);
        few.ShouldBeNull();
        fewTally.Read.ShouldBe(10);
        fewTally.Listed.ShouldBe(10);
        fewTally.ToString().ShouldContain("read 10");
    }

    [Fact]
    public void CompletenessIsNinetyEightPercentToTenThenFallsToHalfAtEleven()
    {
        CatalogueEntries.CompletenessAt(3.0).ShouldBe(0.98);
        CatalogueEntries.CompletenessAt(10.0).ShouldBe(0.98);
        CatalogueEntries.CompletenessAt(10.5).ShouldBe(0.74, 1e-12);
        CatalogueEntries.CompletenessAt(11.0).ShouldBe(0.5, 1e-12);
        CatalogueEntries.CompletenessAt(11.01).ShouldBe(0.0);
    }

    private static readonly CatalogueScene Master = new(true, 2.0, [new FrameStar(5, 5, 7f)],
        [new GalaxyNuclei.Ellipse("NGC 1", 100, 100, 30, 10, 0.3, true)],
        [new NebulaEllipse(new GalaxyNuclei.Ellipse("NGC 2", 50, 50, 40, 40, 0, true), ObjectType.HIIReg)]);

    private static readonly CatalogueZeroPoint.Result Zp = new(TrueZeroPoint, 40, 0.05);

    /// <summary>
    /// #2739: a giant (a star with a designed top) is listed at the relation's V for its top, jittered, never at its unclipped
    /// light's (here far brighter); every other entry is what it was without the relation, to the bit, since the giant takes the
    /// same five numbers whether it enters or not.
    /// </summary>
    [Fact]
    public void AGiantIsListedAtTheRelationsVForItsTopAndEveryOtherEntryIsUnchanged()
    {
        var aperture = CatalogueZeroPoint.ApertureFwhm * 3.0;
        var relation = new ClippedTopMagnitude.Relation(10.0, -8.0, 30, 0.2, false, "");
        var giant = Star(10, 20, AmplitudeFor(-2.0, aperture)) with { TopPx = 12.0 };
        InjectedStar[] stars = [giant, Star(30, 40, AmplitudeFor(6.0, aperture)), Star(50, 60, AmplitudeFor(8.0, aperture)), Star(70, 80, AmplitudeFor(9.0, aperture))];
        var expected = relation.VAt(12.0);
        expected.ShouldBeInRange(0.5, 2.5, "a real star of a 12 px top is V 1 to 2, not the giant's own light's -2");
        var listed = 0;
        for (var seed = 0; seed < 300; seed++)
        {
            var plain = CatalogueEntries.ForSyntheticDraw(Master, Zp, aperture, stars, 0, 0, null, null, 0, 0, new Random(seed));
            var sized = CatalogueEntries.ForSyntheticDraw(Master, Zp, aperture, stars, 0, 0, null, null, 0, 0, new Random(seed), relation);
            sized.Stars.Where(static s => s.X > 20f).ShouldBe(plain.Stars.Where(static s => s.X > 20f), "every other entry is unchanged to the bit");
            sized.Galaxies.ShouldBe(plain.Galaxies);
            foreach (var entry in sized.Stars.Where(static s => s.X < 20f))
            {
                entry.Magnitude.ShouldBe((float)expected, (float)(5 * CatalogueEntries.MagnitudeJitter));
                listed++;
            }
            plain.Stars.Where(static s => s.X < 20f).ShouldAllBe(static s => s.Magnitude < -1.0f, "without the relation it is listed at its unclipped light's V");
        }
        listed.ShouldBeGreaterThan(250);
    }

    [Fact]
    public void AGiantsListedVIsReportedByItsIndexAndOtherStarsKeepTheirFluxV()
    {
        var aperture = CatalogueZeroPoint.ApertureFwhm * 3.0;
        var relation = new ClippedTopMagnitude.Relation(10.0, -8.0, 30, 0.2, false, "");
        InjectedStar[] stars = [Star(30, 40, AmplitudeFor(6.0, aperture)), Star(10, 20, AmplitudeFor(-2.0, aperture)) with { TopPx = 20.0 }];
        var any = false;
        for (var seed = 0; seed < 50; seed++)
        {
            var listedV = new Dictionary<int, double>();
            var scene = CatalogueEntries.ForSyntheticDraw(Master, Zp, aperture, stars, 0, 0, null, null, 0, 0, new Random(seed), relation, listedV);
            listedV.Count.ShouldBe(scene.Stars.Length);
            foreach (var (index, v) in listedV)
            {
                any = true;
                (index == 1 ? relation.VAt(20.0) : 6.0).ShouldBe(v, 5 * CatalogueEntries.MagnitudeJitter);
            }
        }
        any.ShouldBeTrue();
    }

    /// <summary>A giant (magnitude 3) nearly always enters, as lambda Cen, Alcyone and Antares are in Tycho-2; a star past the
    /// catalogue's depth never does; a lobe never does; the master's own stars are not the draw's.</summary>
    [Fact]
    public void AGiantEntersAndAStarPastTheDepthOrALobeNeverDoes()
    {
        var aperture = CatalogueZeroPoint.ApertureFwhm * 3.0;
        var giant = Star(10, 20, AmplitudeFor(3.0, aperture));
        var faint = Star(30, 40, AmplitudeFor(12.5, aperture));
        var lobe = Star(11, 20, AmplitudeFor(3.0, aperture), lobe: true);
        var giants = 0;
        for (var seed = 0; seed < 400; seed++)
        {
            var scene = CatalogueEntries.ForSyntheticDraw(Master, Zp, aperture, [giant, faint, lobe], 1000, 2000, null, null, 1000, 2000, new Random(seed));
            scene.Solved.ShouldBeTrue();
            scene.Stars.ShouldAllBe(s => s.Magnitude < 4f, "the faint star and the lobe never enter, nor the master's own star");
            foreach (var star in scene.Stars)
            {
                star.X.ShouldBe(1010f, 1.5f);
                star.Y.ShouldBe(2020f, 1.5f);
                giants++;
            }
        }
        (giants / 400.0).ShouldBe(0.98 * 0.95, 0.04);
    }

    [Fact]
    public void ADrawnStarsMagnitudeIsTheZeroPointLessItsFluxOnTheMean()
    {
        var aperture = CatalogueZeroPoint.ApertureFwhm * 3.0;
        var star = Star(10, 20, AmplitudeFor(8.0, aperture));
        var magnitudes = Enumerable.Range(0, 600)
            .SelectMany(seed => CatalogueEntries.ForSyntheticDraw(Master, Zp, aperture, [star], 0, 0, null, null, 0, 0, new Random(seed)).Stars)
            .Select(s => (double)s.Magnitude).ToList();
        magnitudes.Average().ShouldBe(8.0, 0.03);
        Math.Sqrt(magnitudes.Select(m => (m - 8.0) * (m - 8.0)).Average()).ShouldBe(CatalogueEntries.MagnitudeJitter, 0.03);
    }

    [Fact]
    public void AMasterWithNoZeroPointOrNoSolutionGivesTheBlankScene()
    {
        var star = Star(10, 20, 1.0);
        CatalogueEntries.ForSyntheticDraw(Master, null, 7.5, [star], 0, 0, null, null, 0, 0, new Random(1)).ShouldBeSameAs(CatalogueScene.Unsolved);
        CatalogueEntries.ForSyntheticDraw(CatalogueScene.Unsolved, Zp, 7.5, [star], 0, 0, null, null, 0, 0, new Random(1)).ShouldBeSameAs(CatalogueScene.Unsolved);
        CatalogueEntries.ForRealPair(CatalogueScene.Unsolved, new Random(1)).ShouldBeSameAs(CatalogueScene.Unsolved);
    }

    /// <summary>A real pair keeps its master's entries but for about one in twenty, each moved a fraction of a pixel.</summary>
    [Fact]
    public void ARealPairsSceneIsItsMastersDroppedAndJittered()
    {
        var stars = Enumerable.Range(0, 2000).Select(k => new FrameStar(k, k, 9f)).ToImmutableArray();
        var master = Master with { Stars = stars };
        var scene = CatalogueEntries.ForRealPair(master, new Random(7));
        ((double)scene.Stars.Length / stars.Length).ShouldBe(1 - CatalogueEntries.DropShare, 0.015);
        scene.Stars.ShouldAllBe(s => Math.Abs(s.X - s.Y) < 3f && s.Magnitude == 9f);
        // Each star stood at x = y, so x - y is the two axes' jitter together: sqrt(2) times one axis's.
        Math.Sqrt(scene.Stars.Select(s => Math.Pow(s.X - s.Y, 2)).Average() / 2).ShouldBe(CatalogueEntries.PositionJitterPx, 0.03);
    }

    /// <summary>A synthetic galaxy enters the galaxy channel with its share, in frame pixels, jittered; a reflection nebula
    /// enters the nebula channel as a reflection nebula three scales round its light.</summary>
    [Fact]
    public void ASyntheticGalaxyAndAReflectionNebulaEnterWithTheirShares()
    {
        var galaxy = new SyntheticGalaxy(40, 50, 120, 0.5, 0.7, 3, 0.2, 5, 2, 0.3, 13, 0.5, 0, 0.3, 0, 0, 2, 0.3, 0, 10, 0.3, 2, 0.2, 0.2, [],
            10, [1.0, 1.0, 1.0], [1.0, 1.0, 1.0], [0.5, 0.5, 0.5], false);
        var reflection = new ReflectionNebula(80, 90, 60, 20, 0.5, 0, 1, [1.0, 1.0, 1.0]);
        int galaxies = 0, nebulae = 0;
        for (var seed = 0; seed < 400; seed++)
        {
            var scene = CatalogueEntries.ForSyntheticDraw(Master with { Galaxies = [], Nebulae = [] }, Zp, 7.5, [], 0, 0, galaxy, reflection, 1000, 2000, new Random(seed));
            foreach (var g in scene.Galaxies)
            {
                g.X.ShouldBe(1040, 5);
                g.Y.ShouldBe(2050, 5);
                g.SemiMajorPx.ShouldBe(60, 60 * 0.16);
                (g.SemiMinorPx / g.SemiMajorPx).ShouldBe(0.5, 1e-9);
                galaxies++;
            }
            foreach (var n in scene.Nebulae)
            {
                n.Type.ShouldBe(ObjectType.RefNeb);
                n.Ellipse.SemiMajorPx.ShouldBe(180, 180 * 0.16);
                nebulae++;
            }
        }
        (galaxies / 400.0).ShouldBe(0.9 * 0.95, 0.05);
        (nebulae / 400.0).ShouldBe(0.8 * 0.95, 0.05);
    }
}
