using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// Pins the separation mechanism of <see cref="BadPixelAccumulator"/> (task #22): a defect is
    /// fixed in SENSOR space and so persists as an outlier at the same pixel across frames, while a
    /// star is fixed in SKY space and, under dither, contaminates any one sensor pixel in only a
    /// minority of frames. The "star" in these tests is a single bright pixel that moves with the
    /// dither -- the sharpest possible stand-in, since a broad PSF only makes the star EASIER to
    /// tell apart (it is an outlier at each position for the same minority of frames).
    /// </summary>
    public class BadPixelAccumulatorTests
    {
        private const int Size = 128;
        private const int FrameCount = 12;

        /// <summary>Integer dither offsets, no more than two of them within
        /// <see cref="BadPixelAccumulator.OnePlacePx"/> of one another, asserted below rather than
        /// assumed.</summary>
        private static readonly (int DX, int DY)[] Dither =
        [
            (0, 0), (4, 2), (-3, 5), (5, -4), (-5, -2), (2, 5),
            (-4, 3), (3, -5), (-2, -4), (5, 3), (-5, 4), (4, -2),
        ];

        private static Image MonoFrame(int seed, Action<float[,]>? mutate = null, int size = Size)
        {
            var arr = new float[size, size];
            var rng = new Random(seed);
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    arr[y, x] = 100f + (float)(rng.NextDouble() * 10.0 - 5.0);
                }
            }
            mutate?.Invoke(arr);
            var meta = new ImageMeta
            {
                Instrument = "synth",
                ExposureStartTime = new DateTimeOffset(2026, 5, 18, 0, 0, seed % 60, TimeSpan.Zero),
                ExposureDuration = TimeSpan.FromSeconds(60),
                FrameType = FrameType.Light,
                SensorType = SensorType.Monochrome,
            };
            return new Image([arr], BitDepth.Float32, maxValue: 8192f, minValue: 0f, pedestal: 0f, imageMeta: meta);
        }

        /// <summary>RGGB mosaic with strongly separated per-subplane levels (R 1000 / G 500 / B
        /// 100), so a cross-subplane neighbourhood would make EVERY pixel an outlier. This is the
        /// input that tells step-2 (same-colour) neighbours apart from step-1.</summary>
        private static Image RggbFrame(int seed, Action<float[,]>? mutate = null, int size = Size)
        {
            var arr = new float[size, size];
            var rng = new Random(seed);
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var level = (y % 2, x % 2) switch
                    {
                        (0, 0) => 1000f,
                        (1, 1) => 100f,
                        _ => 500f,
                    };
                    arr[y, x] = level + (float)(rng.NextDouble() * 10.0 - 5.0);
                }
            }
            mutate?.Invoke(arr);
            var meta = new ImageMeta
            {
                Instrument = "synth",
                ExposureStartTime = new DateTimeOffset(2026, 5, 18, 0, 0, seed % 60, TimeSpan.Zero),
                ExposureDuration = TimeSpan.FromSeconds(60),
                FrameType = FrameType.Light,
                SensorType = SensorType.RGGB,
            };
            return new Image([arr], BitDepth.Float32, maxValue: 8192f, minValue: 0f, pedestal: 0f, imageMeta: meta);
        }

        private static List<Matrix3x2> DitherTransforms()
        {
            var transforms = new List<Matrix3x2>(Dither.Length);
            foreach (var (dx, dy) in Dither)
            {
                transforms.Add(Matrix3x2.CreateTranslation(dx, dy));
            }
            return transforms;
        }

        private static long CountFlagged(BitMatrix mask, int size = Size)
        {
            var flagged = 0L;
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    if (mask[y, x])
                    {
                        flagged++;
                    }
                }
            }
            return flagged;
        }

        [Fact]
        public void AFixedDefectIsFlagged_AndADitheredStarIsNot()
        {
            var acc = new BadPixelAccumulator();
            for (var i = 0; i < FrameCount; i++)
            {
                var (dx, dy) = Dither[i];
                acc.Accumulate(MonoFrame(100 + i, arr =>
                {
                    arr[40, 40] += 5000f;             // defect: fixed in sensor space
                    arr[80 + dy, 80 + dx] += 3000f;   // star: moves with the dither
                }));
            }
            acc.FramesAccumulated.ShouldBe(FrameCount);

            var transforms = DitherTransforms();
            BadPixelAccumulator.InOnePlace(transforms, Size, Size)
                .ShouldBeLessThanOrEqualTo(BadPixelAccumulator.MostInOnePlace,
                    "the fixture's dither must clear the gate, or every assertion below is vacuous");

            var mask = acc.BuildMask(transforms);
            mask.ShouldNotBeNull();
            mask[0][40, 40].ShouldBeTrue("the pixel that is an outlier in every frame is a defect");
            foreach (var (dx, dy) in Dither)
            {
                mask[0][80 + dy, 80 + dx].ShouldBeFalse(
                    $"star position ({80 + dx},{80 + dy}) is an outlier in only 1 of {FrameCount} frames");
            }
            CountFlagged(mask[0]).ShouldBe(1, "noise cannot persist at one pixel across 80% of frames");
        }

        /// <summary>A frame's votes are its own, so they are read for several frames at once, and the counts are sums: the map is the one of a run that takes its frames one after another.</summary>
        [Fact]
        public void VotesReadAtTheSameTimeAndCountedInAnotherOrderMakeTheSameMap()
        {
            Image Frame(int i) => RggbFrame(900 + i, arr =>
            {
                arr[40, 41] += 5000f;             // a defect that every frame shows
                arr[60, 60] += 14f;               // one that none shows by itself
                arr[90, 20] = float.NaN;
                arr[80 + Dither[i].DY, 80 + Dither[i].DX] += 3000f;
            });
            var oneByOne = new BadPixelAccumulator();
            for (var i = 0; i < FrameCount; i++)
            {
                oneByOne.Accumulate(Frame(i));
            }

            var votes = new BadPixelVotes?[FrameCount];
            Parallel.For(0, FrameCount, i => votes[i] = BadPixelAccumulator.VotesOf(Frame(i), BadPixelAccumulator.DefaultOutlierSigma));
            var together = new BadPixelAccumulator();
            foreach (var vote in Enumerable.Reverse(votes))
            {
                together.Add(vote);
            }

            together.FramesAccumulated.ShouldBe(oneByOne.FramesAccumulated);
            var (expected, map) = (oneByOne.BuildMask(DitherTransforms()).ShouldNotBeNull(), together.BuildMask(DitherTransforms()).ShouldNotBeNull());
            expected[0][40, 41].ShouldBeTrue();
            map[0].AllWords.SequenceEqual(expected[0].AllWords).ShouldBeTrue();
        }

        /// <summary>
        /// The weak vote: a photosite only a few sigma warm in every frame is never an outlier at the caller's sigma in
        /// any one of them, so the strong vote never counts it (here +12 ADU against a strong delta of about 8 * 1.48 *
        /// 2.5 = 30 ADU), yet it is the same pixel in every frame. A star as faint, moving with the dither, is not.
        /// Found on the SV605CC nights of 2026-09-12 and 2026-10-17, whose masters kept dither-shaped blotches.
        /// </summary>
        [Fact]
        public void AFaintlyWarmPixelInEveryFrameIsFlagged_AndAFaintDitheredStarIsNot()
        {
            // A session's length, the dither cycled: each star position holds 2 or 3 of the 30 frames.
            const int Frames = 30;
            var acc = new BadPixelAccumulator();
            for (var i = 0; i < Frames; i++)
            {
                var (dx, dy) = Dither[i % Dither.Length];
                acc.Accumulate(MonoFrame(300 + i, arr =>
                {
                    arr[40, 40] += 12f;               // warm: a few sigma, fixed in sensor space
                    arr[80 + dy, 80 + dx] += 12f;     // as faint a star, moving with the dither
                }));
            }

            var mask = acc.BuildMask(DitherTransforms()).ShouldNotBeNull();
            mask[0][40, 40].ShouldBeTrue("a pixel warm in every frame is a defect however faint");
            foreach (var (dx, dy) in Dither)
            {
                mask[0][80 + dy, 80 + dx].ShouldBeFalse($"the star at ({80 + dx}, {80 + dy}) sits there in 3 frames of {Frames} at most");
            }
            CountFlagged(mask[0]).ShouldBe(1, "noise alone never reaches the weak vote's count");
        }

        /// <summary>
        /// A faint STAR that barely moves sits on the same photosite in most frames, as on the SV605CC Tarantula of
        /// 2026-10-17 (3 px dithers, 5,000 stars), where the weak vote took such stars for defects. On a mosaic its
        /// same-colour neighbours, 2 px away, see little of a 2.4 px star; the photosites BESIDE its core, the other
        /// colours, see half of it, and that is what tells it from a lone warm photosite.
        /// </summary>
        [Fact]
        public void AFaintStarThatBarelyMovesIsNotADefect_ButALonePixelBesideItIs()
        {
            const int Frames = 30;
            var transforms = new List<Matrix3x2>(Frames);
            var acc = new BadPixelAccumulator();
            for (var i = 0; i < Frames; i++)
            {
                // Two frames in three at the same place, the rest dithered far: the session moved, the star mostly did not.
                var (dx, dy) = i % 3 == 2 ? Dither[1 + ((i / 3) % (Dither.Length - 1))] : (0, 0);
                transforms.Add(Matrix3x2.CreateTranslation(dx * 2.5f, dy * 2.5f));
                acc.Accumulate(RggbFrame(500 + i, arr =>
                {
                    var cx = 80.3f + (dx * 2.5f);
                    var cy = 60.4f + (dy * 2.5f);
                    for (var y = (int)cy - 4; y <= (int)cy + 4; y++)
                    {
                        for (var x = (int)cx - 4; x <= (int)cx + 4; x++)
                        {
                            var r2 = ((x - cx) * (x - cx)) + ((y - cy) * (y - cy));
                            arr[y, x] += 14f * MathF.Exp(-r2 / (2f * 1.02f * 1.02f));   // FWHM 2.4 px, as the Tarantula's
                        }
                    }
                    arr[40, 40] += 12f;   // a lone warm photosite, a few sigma
                }));
            }

            var mask = acc.BuildMask(transforms).ShouldNotBeNull();
            mask[0][40, 40].ShouldBeTrue("a lone photosite warm in every frame is a defect");
            for (var y = 56; y <= 65; y++)
            {
                for (var x = 76; x <= 85; x++)
                {
                    mask[0][y, x].ShouldBeFalse($"({x}, {y}) is the star's, which sits there in two frames of three");
                }
            }
        }

        /// <summary>Nights are runs of subs no gap over six hours separates: a pause for focus or cloud stays in its night,
        /// the next session is another (the SV605CC Sculptor of 2026-09-12 and 2026-10-17, stacked together).</summary>
        /// <summary>
        /// A bright nebula's own grain is many times the dark sky's, by which both votes measure. On Orion's core the maps of three nights held 64 to 130 of a thousand
        /// photosites, on dark sky 0 to 3, and nothing was wrong with them (2026-12-27).
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ABrightNebulaIsNoDefectByItsOwnGrain_AndADefectOnItIsStillFound(bool mosaic)
        {
            const int Frames = 30, Wide = 512;
            var (onDarkSky, warmOnDarkSky, onTheNebula) = ((X: 420, Y: 90), (X: 300, Y: 403), (X: 65, Y: 60));
            var accumulator = new BadPixelAccumulator();
            var transforms = new List<Matrix3x2>(Frames);
            for (var i = 0; i < Frames; i++)
            {
                var (dx, dy) = Dither[i % Dither.Length];
                transforms.Add(Matrix3x2.CreateTranslation(dx, dy));
                var random = new Random(1000 + i);
                void Sky(float[,] arr)
                {
                    for (var y = 0; y < Wide; y++)
                    {
                        for (var x = 0; x < Wide; x++)
                        {
                            // Bright in one corner, a twentieth of the frame, and moving with the dither; the grain grows with its light, to ten times the sky's.
                            var nebula = 1f / (1f + MathF.Exp((x + y - dx - dy - 160f) / 12f));
                            arr[y, x] += (nebula * 4000f) + (MathF.Sqrt(nebula) * 100f * (float)(random.NextDouble() - 0.5));
                        }
                    }
                    arr[onDarkSky.Y, onDarkSky.X] += 200f;
                    arr[warmOnDarkSky.Y, warmOnDarkSky.X] += 9f;
                    arr[onTheNebula.Y, onTheNebula.X] += 600f;
                }
                accumulator.Accumulate(mosaic ? RggbFrame(3000 + i, Sky, Wide) : MonoFrame(3000 + i, Sky, Wide));
            }

            var mask = accumulator.BuildMask(transforms).ShouldNotBeNull().ShouldHaveSingleItem();

            mask[onDarkSky.Y, onDarkSky.X].ShouldBeTrue();
            mask[warmOnDarkSky.Y, warmOnDarkSky.X].ShouldBeTrue("a photosite three noises warm in every frame, on dark sky, is found as before");
            mask[onTheNebula.Y, onTheNebula.X].ShouldBeTrue("one that stands out from the nebula's own grain is one");
            CountFlagged(mask, Wide).ShouldBe(3);
        }

        /// <summary>
        /// A burnt-out star is wider than a night that moves little: its edge lies on the same photosites in most frames, between lit ones and dark ones. On the Large Magellanic Cloud of
        /// 2021-12-29 the strong vote took 1,027 such for defects (2026-12-27).
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TheEdgeOfABurntOutStarIsNotADefect_AndAHotPhotositeThatSpillsIs(bool mosaic)
        {
            const int Frames = 30;
            var accumulator = new BadPixelAccumulator();
            var transforms = new List<Matrix3x2>(Frames);
            for (var i = 0; i < Frames; i++)
            {
                var (dx, dy) = ((i % 6) - 2.5f, (i / 6) - 2f);
                transforms.Add(Matrix3x2.CreateTranslation(dx, dy));
                void Sky(float[,] arr)
                {
                    for (var y = 0; y < Size; y++)
                    {
                        for (var x = 0; x < Size; x++)
                        {
                            var out2 = MathF.Max(0f, MathF.Sqrt(((x - 80 - dx) * (x - 80 - dx)) + ((y - 60 - dy) * (y - 60 - dy))) - 7f);
                            arr[y, x] += 6000f * MathF.Exp(-out2 * out2 / 2f);
                        }
                    }
                    arr[30, 30] += 6000f;
                    foreach (var (x, y) in ((int, int)[])[(29, 30), (31, 30), (30, 29), (30, 31)])
                    {
                        arr[y, x] += 6000f * 0.03f;
                    }
                }
                accumulator.Accumulate(mosaic ? RggbFrame(7000 + i, Sky) : MonoFrame(7000 + i, Sky));
            }

            var mask = accumulator.BuildMask(transforms).ShouldNotBeNull().ShouldHaveSingleItem();
            mask[30, 30].ShouldBeTrue();
            for (var y = 45; y < 76; y++)
            {
                for (var x = 65; x < 96; x++)
                {
                    mask[y, x].ShouldBeFalse($"({x}, {y}) is the star's");
                }
            }
        }

        /// <summary>
        /// Two clumps 41 px apart: Orion of 2022-12-03. Every star is on the same photosites in half of the frames, and noise votes for it in the others.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AStarThatStandsStillInHalfOfTheFramesIsNotADefect(bool mosaic)
        {
            const int Frames = 33;
            var accumulator = new BadPixelAccumulator();
            var transforms = new List<Matrix3x2>(Frames);
            for (var i = 0; i < Frames; i++)
            {
                var shift = i < 17 ? 0 : 41;
                transforms.Add(Matrix3x2.CreateTranslation(0, shift));
                void Sky(float[,] arr)
                {
                    // Stars of 2.4 px, from what the weak vote sees to what burns out, no two on the same part of a photosite.
                    for (var star = 0; star < 30; star++)
                    {
                        var (cx, cy, top) = (12 + (star % 10 * 11.3), 12 + shift + (star / 10 * 17.7), Math.Min(6000.0, 10.0 * Math.Pow(1.35, star)));
                        for (var y = (int)cy - 7; y <= (int)cy + 7; y++)
                        {
                            for (var x = Math.Max(0, (int)cx - 7); x <= Math.Min(Size - 1, (int)cx + 7); x++)
                            {
                                var r2 = ((x - cx) * (x - cx)) + ((y - cy) * (y - cy));
                                arr[y, x] += (float)(top * Math.Exp(-r2 / (2 * 1.02 * 1.02)));
                            }
                        }
                    }
                    arr[121, 100] += 3000f;
                    arr[121, 41] += 12f;
                }
                accumulator.Accumulate(mosaic ? RggbFrame(5000 + i, Sky) : MonoFrame(5000 + i, Sky));
            }

            BadPixelAccumulator.InOnePlace(transforms, Size, Size).ShouldBe(17f / Frames);
            var mask = accumulator.BuildMask(transforms).ShouldNotBeNull().ShouldHaveSingleItem();
            mask[121, 100].ShouldBeTrue();
            mask[121, 41].ShouldBeTrue("four noises warm in every frame");
            CountFlagged(mask).ShouldBe(2);
        }

        /// <summary>How many frames show the sky in one place, asked all over the frame: a field that turns about a corner stands still there and nowhere else.</summary>
        [Fact]
        public void TheFramesInOnePlaceAreCountedWhereTheFieldStandsStill()
        {
            BadPixelAccumulator.InOnePlace([], Size, Size).ShouldBe(1f, "no frame says that the night moved");
            BadPixelAccumulator.InOnePlace([Matrix3x2.Identity, Matrix3x2.CreateTranslation(1f, 1f), Matrix3x2.CreateTranslation(3f, 0f)], Size, Size).ShouldBe(2f / 3f);

            List<Matrix3x2> Turning(Vector2 about) => [.. Enumerable.Range(0, 20).Select(i => Matrix3x2.CreateRotation(i * 0.01f, about))];
            BadPixelAccumulator.InOnePlace(Turning(Vector2.Zero), 4000, 3000).ShouldBe(1f);
            BadPixelAccumulator.InOnePlace(Turning(new Vector2(2000, 1500)), 4000, 3000).ShouldBe(1f);
            BadPixelAccumulator.InOnePlace(Turning(new Vector2(-4000, 1500)), 4000, 3000).ShouldBe(1f / 20f);
        }

        [Fact]
        public void NightsSplitOnlyAtALongGap()
        {
            var t0 = new DateTimeOffset(2026, 9, 12, 11, 19, 0, TimeSpan.Zero);
            DateTimeOffset[] starts =
            [
                t0, t0.AddMinutes(2), t0.AddHours(2), t0.AddHours(7),                 // one night, a two-hour pause in it
                t0.AddDays(35), t0.AddDays(35).AddMinutes(2),                           // the next session
            ];
            var nights = BadPixelAccumulator.Nights(starts, static s => s);
            starts.Select(s => nights[s]).ShouldBe([0, 0, 0, 0, 1, 1]);
        }

        [Theory]
        [InlineData(10, 10)]
        [InlineData(12, 11)]
        [InlineData(30, 18)]
        [InlineData(90, 54)]
        [InlineData(166, 100)]
        public void TheWeakVoteNeedsSixtyPercentOrMoreWhereNoiseCouldReachThat(int frames, int required)
            => BadPixelAccumulator.WeakRequiredCount(frames).ShouldBe(required);

        [Fact]
        public void AnUnmovedSessionRefusesTheMask()
        {
            // The same star, but the session never moved -- the star is now indistinguishable from
            // a defect by persistence, which is exactly why BuildMask must refuse rather than guess.
            var acc = new BadPixelAccumulator();
            var transforms = new List<Matrix3x2>();
            for (var i = 0; i < FrameCount; i++)
            {
                acc.Accumulate(MonoFrame(200 + i, arr => arr[80, 80] += 3000f));
                transforms.Add(Matrix3x2.Identity);
            }
            acc.BuildMask(transforms).ShouldBeNull();
        }

        [Fact]
        public void TooFewFramesRefuseTheMask()
        {
            var acc = new BadPixelAccumulator();
            var transforms = new List<Matrix3x2>();
            for (var i = 0; i < BadPixelAccumulator.MinFramesForMask - 1; i++)
            {
                var (dx, dy) = Dither[i];
                acc.Accumulate(MonoFrame(300 + i, arr => arr[40, 40] += 5000f));
                transforms.Add(Matrix3x2.CreateTranslation(dx, dy));
            }
            acc.BuildMask(transforms).ShouldBeNull();
        }

        [Fact]
        public void ARunawayFlaggedFractionRefusesTheMask()
        {
            // ~2% of pixels persistently hot is past any plausible defect population
            // (BadPixelDetection.DefaultMaxMaskedFraction = 1%); the accumulator must refuse
            // rather than hand drizzle a mask that eats real signal.
            var acc = new BadPixelAccumulator();
            for (var i = 0; i < FrameCount; i++)
            {
                acc.Accumulate(MonoFrame(400 + i, arr =>
                {
                    for (var y = 0; y < Size; y++)
                    {
                        for (var x = 0; x < Size; x++)
                        {
                            if ((y * Size + x) % 47 == 0)
                            {
                                arr[y, x] += 5000f;
                            }
                        }
                    }
                }));
            }
            acc.BuildMask(DitherTransforms()).ShouldBeNull();
        }

        [Fact]
        public void UnionIntoOrsTheOtherMaskInPlace()
        {
            var target = new BitMatrix(4, 4);
            var other = new BitMatrix(4, 4);
            target[0, 0] = true;
            target[2, 3] = true;
            other[2, 3] = true;
            other[3, 1] = true;

            BadPixelAccumulator.UnionInto(target, other, width: 4, height: 4);

            target[0, 0].ShouldBeTrue("target-only bits survive");
            target[2, 3].ShouldBeTrue("shared bits survive");
            target[3, 1].ShouldBeTrue("other-only bits are adopted");
            target[1, 2].ShouldBeFalse("bits in neither stay clear");
        }

        [Fact]
        public void CfaNeighboursComeFromTheSameSubplane()
        {
            // The RGGB fixture's subplane levels differ by hundreds of ADU while the noise MAD is
            // ~2.5, so a step-1 (cross-colour) neighbourhood would flag essentially every pixel and
            // trip the runaway guard into refusing. A non-null mask with exactly the injected
            // defect flagged is therefore proof the neighbourhood is same-subplane (step 2).
            var acc = new BadPixelAccumulator();
            for (var i = 0; i < FrameCount; i++)
            {
                acc.Accumulate(RggbFrame(500 + i, arr => arr[40, 41] += 5000f)); // a G-site defect
            }
            var mask = acc.BuildMask(DitherTransforms());
            mask.ShouldNotBeNull("a cross-subplane neighbourhood would have refused via the runaway guard");
            mask[0][40, 41].ShouldBeTrue();
            CountFlagged(mask[0]).ShouldBe(1);
        }
    }
}
