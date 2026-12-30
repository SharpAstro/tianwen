using System;
using System.Collections.Generic;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using Xunit;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests;

public class MasterFrameBuilderTests
{
    // Deterministic synthetic frame factory. Each frame is a 4x4 mono image
    // filled with `baseline + i * step` per pixel: gives us per-frame
    // distinguishable values we can assert the median against without
    // depending on a seeded RNG. The Bayer-flat tests build similar
    // synthetic patterns where each Bayer quadrant has a known mean.

    private static Image MonoFrame(
        float[] flat, FrameType type = FrameType.Bias, SensorType sensor = SensorType.Monochrome, int side = 4)
    {
        var channel = new float[side, side];
        for (var i = 0; i < flat.Length; i++)
        {
            channel[i / side, i % side] = flat[i];
        }
        var meta = new ImageMeta(
            Instrument: "synthetic",
            ExposureStartTime: DateTimeOffset.UnixEpoch,
            ExposureDuration: TimeSpan.FromSeconds(1),
            FrameType: type,
            Telescope: "TestScope",
            PixelSizeX: 3.76f,
            PixelSizeY: 3.76f,
            FocalLength: 400,
            FocusPos: FocuserPositions.None,
            Filter: Filter.Luminance,
            BinX: 1,
            BinY: 1,
            CCDTemperature: -10f,
            SensorType: sensor,
            BayerOffsetX: 0,
            BayerOffsetY: 0,
            RowOrder: RowOrder.TopDown,
            Latitude: float.NaN,
            Longitude: float.NaN);
        return new Image([channel], BitDepth.Float32, maxValue: 1f, minValue: 0f, pedestal: 0f, imageMeta: meta);
    }

    private static IReadOnlyList<Image> StackOf(params float[][] flats) =>
        Array.ConvertAll(flats, f => MonoFrame(f));

    [Fact]
    public void TheMedianCombineTicksAStripAtATimeInOrderOnItsOwnThreadAndEveryRowIsCombined()
    {
        // 150 rows are three strips of 64 rows (64, 64 and 22): the combine of 200 bias frames of 2048 px stood 5.2 s with no
        // tick on DE1 (StackPhaseTimingProbe). Every pixel differs per frame, so a row left out or combined twice would show.
        const int side = 150;
        var frames = new List<Image>();
        for (var f = 0; f < 5; f++)
        {
            var pixels = new float[side * side];
            for (var i = 0; i < pixels.Length; i++)
            {
                pixels[i] = 0.001f * ((i + (f * 37)) % 997);
            }
            frames.Add(MonoFrame(pixels, side: side));
        }

        var me = Environment.CurrentManagedThreadId;
        var heard = new List<(int Done, int Total)>();
        var threads = new List<int>();
        var master = MasterFrameBuilder.BuildBiasMaster(frames, (done, total) =>
        {
            heard.Add((done, total));
            threads.Add(Environment.CurrentManagedThreadId);
        });

        heard.ShouldBe([(1, 3), (2, 3), (3, 3)], "a tick a strip combined, counting up");
        threads.ShouldAllBe(t => t == me, "told on the combine's own thread, so the ticks come in order");
        var untold = MasterFrameBuilder.BuildBiasMaster(frames);
        var expected = new float[side * side];
        var told = new float[side * side];
        var withoutTicks = new float[side * side];
        var values = new float[frames.Count];
        for (var y = 0; y < side; y++)
        {
            for (var x = 0; x < side; x++)
            {
                for (var f = 0; f < frames.Count; f++)
                {
                    values[f] = frames[f][0, y, x];
                }
                Array.Sort(values);
                expected[(y * side) + x] = values[values.Length / 2];
                told[(y * side) + x] = master[0, y, x];
                withoutTicks[(y * side) + x] = untold[0, y, x];
            }
        }

        told.ShouldBe(expected, "every pixel is the median of its column");
        withoutTicks.ShouldBe(told, "the ticks change no pixel");
    }

    /// <summary>
    /// Pixels are combined eight at a time, and each gets the middle one of its sorted column: whatever the number of frames, at the end of a row that is no multiple of eight, and where a frame has
    /// no value, which sorting puts first.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(30)]
    [InlineData(51)]
    public void EveryPixelIsTheMiddleOfItsSortedColumn(int count)
    {
        const int side = 83;
        var random = new Random(count);
        var frames = new List<Image>();
        for (var f = 0; f < count; f++)
        {
            var pixels = new float[side * side];
            foreach (ref var pixel in pixels.AsSpan())
            {
                pixel = random.Next(400) == 0 ? float.NaN : random.Next(30) + 700f;
            }
            frames.Add(MonoFrame(pixels, side: side));
        }

        var master = MasterFrameBuilder.BuildDarkMaster(frames);

        var values = new float[count];
        for (var y = 0; y < side; y++)
        {
            for (var x = 0; x < side; x++)
            {
                for (var f = 0; f < count; f++)
                {
                    values[f] = frames[f][0, y, x];
                }
                Array.Sort(values);
                var expected = count % 2 == 1 ? values[count / 2] : 0.5f * (values[(count / 2) - 1] + values[count / 2]);
                master[0, y, x].ShouldBe(expected, $"({x}, {y}) of {count} frames");
            }
        }
    }

    [Fact]
    public void BuildBiasMaster_MedianAcrossOddNumberOfFrames_PicksMiddleValue()
    {
        // Five 4x4 frames where pixel (0,0) cycles 0.1, 0.2, 0.3, 0.4, 0.5.
        // Median = 0.3.
        var frames = new List<Image>();
        for (var i = 0; i < 5; i++)
        {
            var pixels = new float[16];
            Array.Fill(pixels, 0f);
            pixels[0] = 0.1f * (i + 1);
            frames.Add(MonoFrame(pixels));
        }

        var master = MasterFrameBuilder.BuildBiasMaster(frames);

        master[0, 0, 0].ShouldBe(0.3f, tolerance: 1e-6f);
        master.ImageMeta.FrameType.ShouldBe(FrameType.Bias);
    }

    [Fact]
    public void BuildBiasMaster_MedianAcrossEvenNumberOfFrames_AveragesMiddleTwo()
    {
        // Four 4x4 frames where pixel (0,0) is 0.1, 0.2, 0.3, 0.4.
        // Sorted middle two = 0.2, 0.3; average = 0.25.
        var frames = new List<Image>();
        for (var i = 0; i < 4; i++)
        {
            var pixels = new float[16];
            pixels[0] = 0.1f * (i + 1);
            frames.Add(MonoFrame(pixels));
        }

        var master = MasterFrameBuilder.BuildBiasMaster(frames);

        master[0, 0, 0].ShouldBe(0.25f, tolerance: 1e-6f);
    }

    [Fact]
    public void BuildBiasMaster_RejectsOutlier_ViaMedian()
    {
        // Five frames where pixel (0,0) is 0.5 in four of them and 99.0
        // in the fifth (cosmic ray hit). Median = 0.5, mean would be ~20.2.
        // This is the whole point of median combine vs mean.
        var frames = new List<Image>();
        for (var i = 0; i < 4; i++)
        {
            var pixels = new float[16];
            pixels[0] = 0.5f;
            frames.Add(MonoFrame(pixels));
        }
        var outlier = new float[16];
        outlier[0] = 99.0f;
        frames.Add(MonoFrame(outlier));

        var master = MasterFrameBuilder.BuildBiasMaster(frames);

        master[0, 0, 0].ShouldBe(0.5f, tolerance: 1e-6f);
    }

    [Fact]
    public void BuildDarkMaster_SameAsBias_StampsFrameTypeDark()
    {
        var frames = StackOf(
            new float[] { 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f },
            new float[] { 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f },
            new float[] { 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f, 0.3f });

        var master = MasterFrameBuilder.BuildDarkMaster(frames);

        for (var i = 0; i < 16; i++)
        {
            master[0, i / 4, i % 4].ShouldBe(0.2f, tolerance: 1e-6f);
        }
        master.ImageMeta.FrameType.ShouldBe(FrameType.Dark);
    }

    [Fact]
    public void BuildFlatMaster_NormalizesEachFrameToMean1_BeforeCombine()
    {
        // Two frames with different overall light levels but identical
        // spatial profile (all pixels uniform). After per-frame mean=1
        // normalization, both should match → master is uniform at 1.0.
        var dim = new float[16];
        Array.Fill(dim, 0.2f); // mean = 0.2
        var bright = new float[16];
        Array.Fill(bright, 0.8f); // mean = 0.8

        var frames = new List<Image>
        {
            MonoFrame(dim, type: FrameType.Flat),
            MonoFrame(bright, type: FrameType.Flat),
        };

        var master = MasterFrameBuilder.BuildFlatMaster(frames);

        // Each frame normalized to mean=1.0 individually → both contribute 1.0 per pixel
        for (var i = 0; i < 16; i++)
        {
            master[0, i / 4, i % 4].ShouldBe(1.0f, tolerance: 1e-5f);
        }
        master.ImageMeta.FrameType.ShouldBe(FrameType.Flat);
    }

    [Fact]
    public void BuildFlatMaster_WithoutAPedestal_UnderCorrectsByTheOffsetFraction()
    {
        // The defect this documents, in the numbers measured off a real ASI533MC Pro frame: bias
        // 788 ADU under a flat that peaks at 38912. A true 20% corner falloff, recorded on top of
        // that offset, comes out of an uncalibrated master as LESS than 20%, so the correction
        // applied to the lights is short by the same fraction.
        const float bias = 788f, peak = 38912f, trueFalloff = 0.80f;  // corner at 80% of centre
        var recorded = new float[16];
        Array.Fill(recorded, bias + peak);
        recorded[0] = bias + peak * trueFalloff;

        var raw = MasterFrameBuilder.BuildFlatMaster([MonoFrame(recorded, FrameType.Flat)]);

        // Measured falloff in the master, corner relative to centre.
        var observed = raw[0, 0, 0] / raw[0, 1, 1];
        observed.ShouldBeGreaterThan(trueFalloff);
        // Algebraically the shortfall is exactly offset/(offset + signal) of the correction, so
        // this pins the 2% rather than merely asserting "some error".
        var shortfall = (observed - trueFalloff) / (1f - trueFalloff);
        shortfall.ShouldBe(bias / (bias + peak), tolerance: 1e-5f);
    }

    [Fact]
    public void BuildFlatMaster_WithAPedestal_RecoversTheTrueIlluminationProfile()
    {
        const float bias = 788f, peak = 38912f, trueFalloff = 0.80f;
        var recorded = new float[16];
        Array.Fill(recorded, bias + peak);
        recorded[0] = bias + peak * trueFalloff;
        var pedestal = new float[16];
        Array.Fill(pedestal, bias);

        var master = MasterFrameBuilder.BuildFlatMaster(
            [MonoFrame(recorded, FrameType.Flat)], MonoFrame(pedestal, FrameType.Bias));

        (master[0, 0, 0] / master[0, 1, 1]).ShouldBe(trueFalloff, tolerance: 1e-5f);
    }

    [Fact]
    public void BuildFlatMaster_WithAMismatchedPedestal_FallsBackToTheUncalibratedBuild()
    {
        // The pedestal is resolved by header matching, so a wrongly-shaped one must degrade to the
        // previous behaviour rather than fail a stack that would otherwise have run.
        var flat = new float[16];
        Array.Fill(flat, 2f);
        flat[0] = 1f;
        var wrongShape = new float[9];
        Array.Fill(wrongShape, 0.5f);

        var master = MasterFrameBuilder.BuildFlatMaster(
            [MonoFrame(flat, FrameType.Flat)], MonoFrame(wrongShape, FrameType.Bias, side: 3));
        var unpedestalled = MasterFrameBuilder.BuildFlatMaster([MonoFrame(flat, FrameType.Flat)]);

        for (var i = 0; i < 16; i++)
        {
            master[0, i / 4, i % 4].ShouldBe(unpedestalled[0, i / 4, i % 4], tolerance: 1e-6f);
        }
    }

    [Fact]
    public void BuildFlatMaster_PreservesSpatialVariation_AfterNormalize()
    {
        // Two frames with identical SPATIAL profile (corner brighter than
        // center) but different brightness scale. Normalization should make
        // them identical; median preserves the spatial profile.
        var brighter = new float[]
        {
            2f, 2f, 2f, 2f,
            2f, 1f, 1f, 2f,
            2f, 1f, 1f, 2f,
            2f, 2f, 2f, 2f,
        }; // mean = (12*2 + 4*1)/16 = 28/16 = 1.75
        var dimmer = new float[16];
        for (var i = 0; i < 16; i++) dimmer[i] = brighter[i] * 0.3f;

        var frames = new List<Image>
        {
            MonoFrame(brighter, type: FrameType.Flat),
            MonoFrame(dimmer, type: FrameType.Flat),
        };

        var master = MasterFrameBuilder.BuildFlatMaster(frames);

        // After normalization both inputs have identical values; median = that value.
        // Corner (high) should still be ~2x center (low) after normalize:
        //   brighter normalized: 2/1.75 = 1.143 (corners), 1/1.75 = 0.571 (center)
        master[0, 0, 0].ShouldBe(2f / 1.75f, tolerance: 1e-5f); // corner
        master[0, 1, 1].ShouldBe(1f / 1.75f, tolerance: 1e-5f); // center
    }

    [Fact]
    public void BuildFlatMaster_BayerRGGB_NormalizesPerQuadrantIndependently()
    {
        // 4x4 RGGB Bayer: pixel positions
        //   (0,0)=R (0,1)=G (0,2)=R (0,3)=G
        //   (1,0)=G (1,1)=B (1,2)=G (1,3)=B
        //   (2,0)=R (2,1)=G (2,2)=R (2,3)=G
        //   (3,0)=G (3,1)=B (3,2)=G (3,3)=B
        // Set R-positions to 0.4, G to 0.8, B to 0.2 (typical OSC pattern
        // under white light: green twice as sensitive, blue less so).
        // After Bayer-aware normalization, each Bayer position should be
        // scaled so its position-class mean is 1.0.
        var pixels = new float[16];
        for (var i = 0; i < 16; i++)
        {
            var y = i / 4;
            var x = i % 4;
            var pos = (y % 2) * 2 + (x % 2);
            pixels[i] = pos switch
            {
                0 => 0.4f, // R
                1 or 2 => 0.8f, // G
                _ => 0.2f, // B
            };
        }
        var frame = MonoFrame(pixels, type: FrameType.Flat, sensor: SensorType.RGGB);

        var master = MasterFrameBuilder.BuildFlatMaster(new List<Image> { frame });

        // After per-Bayer-quadrant normalization, every pixel of every
        // position-class is divided by its class mean -> 1.0 everywhere.
        for (var i = 0; i < 16; i++)
        {
            master[0, i / 4, i % 4].ShouldBe(1.0f, tolerance: 1e-5f);
        }
    }

    [Fact]
    public void BuildFlatMaster_BayerRGGB_PreservesIntraQuadrantVariation()
    {
        // Synthetic dust spot: R-positions vary 0.4 (clean) vs 0.2 (dust),
        // G-positions all 0.8, B-positions all 0.2. The Bayer normalization
        // should scale R to its position-class mean (0.3 = mean of 0.4 + 0.2),
        // preserving the relative 2x dust signal at the affected R pixels.
        var pixels = new float[16];
        for (var i = 0; i < 16; i++)
        {
            var y = i / 4;
            var x = i % 4;
            var pos = (y % 2) * 2 + (x % 2);
            pixels[i] = pos switch
            {
                0 => (i == 0 ? 0.2f : 0.4f), // R: one dust pixel, rest clean
                1 or 2 => 0.8f, // G
                _ => 0.2f, // B
            };
        }
        var frame = MonoFrame(pixels, type: FrameType.Flat, sensor: SensorType.RGGB);

        var master = MasterFrameBuilder.BuildFlatMaster(new List<Image> { frame });

        // R-quadrant mean = (0.2 + 0.4 + 0.4 + 0.4) / 4 = 0.35
        // Dust pixel at (0,0): 0.2 / 0.35 ≈ 0.5714
        // Clean R pixel at (0,2): 0.4 / 0.35 ≈ 1.1428
        master[0, 0, 0].ShouldBe(0.2f / 0.35f, tolerance: 1e-4f);
        master[0, 0, 2].ShouldBe(0.4f / 0.35f, tolerance: 1e-4f);
        // G and B positions normalized to 1.0 within their classes.
        master[0, 0, 1].ShouldBe(1.0f, tolerance: 1e-5f); // G
        master[0, 1, 1].ShouldBe(1.0f, tolerance: 1e-5f); // B
    }

    [Fact]
    public void BuildMaster_ShapeMismatch_Throws()
    {
        var ok = MonoFrame(new float[16]);
        var wrongChannel = new float[4, 4];
        var wrongShape = new Image([wrongChannel, wrongChannel], BitDepth.Float32, 1f, 0f, 0f, default);

        Should.Throw<ArgumentException>(() =>
            MasterFrameBuilder.BuildBiasMaster(new List<Image> { ok, wrongShape }));
    }

    [Fact]
    public void BuildMaster_EmptyList_Throws()
    {
        Should.Throw<ArgumentException>(() =>
            MasterFrameBuilder.BuildBiasMaster(Array.Empty<Image>()));
    }

    // ---------- MasterGroupKey ----------

    private static MasterGroupKey FlatKeyWithFilter(string writtenFilterCard)
    {
        var meta = new ImageMeta(
            Instrument: "test",
            ExposureStartTime: DateTimeOffset.UnixEpoch,
            ExposureDuration: TimeSpan.FromSeconds(10),
            FrameType: FrameType.Flat,
            Telescope: "scope",
            PixelSizeX: 3.76f, PixelSizeY: 3.76f, FocalLength: 400, FocusPos: FocuserPositions.None,
            Filter: Filter.FromName(writtenFilterCard) with { RawName = writtenFilterCard },
            BinX: 1, BinY: 1,
            CCDTemperature: -10f,
            SensorType: SensorType.RGGB, BayerOffsetX: 0, BayerOffsetY: 0,
            RowOrder: RowOrder.TopDown,
            Latitude: float.NaN, Longitude: float.NaN,
            Gain: 100, Offset: 50);
        return MasterGroupKey.FromFrame(new FrameInfo("flat.fits", 100, 100, 1, BitDepth.Float32, meta));
    }

    /// <summary>
    /// Two filters that <see cref="Filter.FromName"/> does not recognise must still be two filters.
    /// The key was <c>Filter.Name</c>, which is the literal string "Unknown" for BOTH of these, so a
    /// single flat master served both and a light shot through either scored the other as a filter
    /// MATCH. Every light-pollution and most narrowband product names land outside the anchored set,
    /// so this was the common case rather than the exotic one.
    /// </summary>
    [Fact]
    public void TwoUnrecognisedFiltersAreNotTheSameFlat()
    {
        var d3 = FlatKeyWithFilter("IDAS LPS-D3");
        var lPro = FlatKeyWithFilter("Optolong L-Pro");

        // Precondition: the bug is only interesting because neither name is recognised.
        Filter.FromName("IDAS LPS-D3").IsUnknown.ShouldBeTrue();
        Filter.FromName("Optolong L-Pro").IsUnknown.ShouldBeTrue();

        d3.SameFilterAs(lPro).ShouldBeFalse();
        d3.ShouldNotBe(lPro);
        d3.Slug().ShouldNotBe(lPro.Slug());
    }

    /// <summary>
    /// The other half: a name the anchored set DOES recognise must still canonicalise, so the same
    /// filter written two ways shares one master. This is the "RawName drifts" concern the old
    /// canonical-name key existed to serve, and it is preserved.
    /// </summary>
    [Fact]
    public void OneFilterWrittenTwoWaysIsStillOneFlat()
    {
        FlatKeyWithFilter("Ha").SameFilterAs(FlatKeyWithFilter("H-Alpha")).ShouldBeTrue();
    }

    /// <summary>
    /// And an UNRECOGNISED filter spelled two ways is one filter too: the QHY294C 2026-08-16 flats state
    /// <c>IDAS LPS-D3</c>, their lights <c>IDAS LPS D3</c>, and compared as text the resolver refused the
    /// session its own flat. Punctuation, spacing and case carry no identity; letters and digits do.
    /// </summary>
    [Theory]
    [InlineData("IDAS LPS-D3", "IDAS LPS D3", true)]
    [InlineData("idas lps d3", "IDAS-LPS-D3", true)]
    [InlineData("Optolong L-Pro", "Optolong LPro", true)]
    [InlineData("UV/IR Cut", "UV-IR-Cut", true)]
    [InlineData("Optolong L-Pro", "Optolong L-Ultimate 3nm", false)]
    [InlineData("IDAS LPS-D3", "IDAS LPS-D2", false)]
    [InlineData("IDAS LPS D3", "IDAS LPS D3 2", false)]
    public void AnUnrecognisedFilterSpelledTwoWaysIsOneFilter(string a, string b, bool same)
    {
        Filter.FromName(a).IsUnknown.ShouldBeTrue("the rule is only interesting where the name is not recognised");
        FlatKeyWithFilter(a).SameFilterAs(FlatKeyWithFilter(b)).ShouldBe(same);
        FlatKeyWithFilter(b).SameFilterAs(FlatKeyWithFilter(a)).ShouldBe(same);
    }

    /// <summary>No filter is not a spelling of any filter: punctuation alone is not a name.</summary>
    [Theory]
    [InlineData("", "", true)]
    [InlineData("", "IDAS LPS D3", false)]
    [InlineData("-", "", true)]
    public void SameIdentityTreatsNoLettersAsNoFilter(string a, string b, bool same)
    {
        Filter.SameIdentity(a, b).ShouldBe(same);
        Filter.SameIdentity(b, a).ShouldBe(same);
    }

    /// <summary>An unfiltered flat spells its slug "nofilter"; <c>Filter.None.Name</c> is the literal
    /// string "None", so under the canonical-name key that fallback was unreachable.</summary>
    [Fact]
    public void AnUnfilteredFlatSaysNofilter()
    {
        MasterGroupKey.FromFrame(new FrameInfo("flat.fits", 100, 100, 1, BitDepth.Float32,
            new ImageMeta(
                Instrument: "test",
                ExposureStartTime: DateTimeOffset.UnixEpoch,
                ExposureDuration: TimeSpan.FromSeconds(10),
                FrameType: FrameType.Flat,
                Telescope: "scope",
                PixelSizeX: 3.76f, PixelSizeY: 3.76f, FocalLength: 400, FocusPos: FocuserPositions.None,
                Filter: Filter.None,
                BinX: 1, BinY: 1,
                CCDTemperature: -10f,
                SensorType: SensorType.RGGB, BayerOffsetX: 0, BayerOffsetY: 0,
                RowOrder: RowOrder.TopDown,
                Latitude: float.NaN, Longitude: float.NaN,
                Gain: 100, Offset: 50)))
            .Slug().ShouldContain("nofilter");
    }

    [Fact]
    public void MasterGroupKey_FromFrame_PopulatesAllFields()
    {
        var meta = new ImageMeta(
            Instrument: "test",
            ExposureStartTime: DateTimeOffset.UnixEpoch,
            ExposureDuration: TimeSpan.FromSeconds(300),
            FrameType: FrameType.Dark,
            Telescope: "scope",
            PixelSizeX: 3.76f, PixelSizeY: 3.76f, FocalLength: 400, FocusPos: FocuserPositions.None,
            Filter: Filter.HydrogenAlpha,
            BinX: 1, BinY: 1,
            CCDTemperature: -10.3f,
            SensorType: SensorType.RGGB, BayerOffsetX: 0, BayerOffsetY: 0,
            RowOrder: RowOrder.TopDown,
            Latitude: float.NaN, Longitude: float.NaN,
            Gain: 100, Offset: 50);
        var frame = new FrameInfo("test.fits", 3008, 3008, 1, BitDepth.Float32, meta);

        var key = MasterGroupKey.FromFrame(frame);

        key.Type.ShouldBe(FrameType.Dark);
        key.Exposure.ShouldBe(TimeSpan.FromSeconds(300));
        key.TemperatureC.ShouldBe(-10); // Math.Round(-10.3)
        key.FilterIdentity.ShouldBe(Filter.HydrogenAlpha.IdentityKey);
        key.Width.ShouldBe(3008);
        key.Height.ShouldBe(3008);
        key.ChannelCount.ShouldBe(1);
        key.SensorType.ShouldBe(SensorType.RGGB);
        key.Gain.ShouldBe<short>(100);
        key.Offset.ShouldBe(50);
    }

    [Fact]
    public void MasterGroupKey_NaNTemperature_BecomesNull()
    {
        var meta = new ImageMeta(
            "test", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(60), FrameType.Bias,
            "scope", 3.76f, 3.76f, 400, FocuserPositions.None, Filter.Luminance, 1, 1,
            float.NaN, SensorType.Monochrome, 0, 0, RowOrder.TopDown,
            float.NaN, float.NaN);
        var frame = new FrameInfo("test.fits", 100, 100, 1, BitDepth.Float32, meta);

        var key = MasterGroupKey.FromFrame(frame);

        key.TemperatureC.ShouldBeNull();
    }

    /// <summary>A calibration master names the version and commit that built it (#3017), a scan still knows it for ours, and the text has room on one FITS card.</summary>
    [Fact]
    public void ACalibrationMasterSaysWhichProgramBuiltIt()
    {
        var said = MasterFrameBuilder.ProvenanceHeaders([])["SWCREATE"].Value.ShouldBeOfType<string>();

        said.ShouldBe($"TianWen.Imaging.Calibration.MasterFrameBuilder {BuildInfo.Program}");
        said.Length.ShouldBeLessThanOrEqualTo(68);
        IntegrationFitsWriter.IsTianWenProduct(said).ShouldBeTrue();
    }

    [Fact]
    public void MasterGroupKey_EquatesByValue_NotReference()
    {
        var meta = new ImageMeta(
            "test", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(60), FrameType.Dark,
            "scope", 3.76f, 3.76f, 400, FocuserPositions.None, Filter.Luminance, 1, 1,
            -10f, SensorType.Monochrome, 0, 0, RowOrder.TopDown,
            float.NaN, float.NaN);
        var frameA = new FrameInfo("a.fits", 100, 100, 1, BitDepth.Float32, meta);
        var frameB = new FrameInfo("b.fits", 100, 100, 1, BitDepth.Float32, meta);

        var keyA = MasterGroupKey.FromFrame(frameA);
        var keyB = MasterGroupKey.FromFrame(frameB);

        // Same metadata, different paths -> same key.
        keyA.ShouldBe(keyB);
        keyA.GetHashCode().ShouldBe(keyB.GetHashCode());
    }

    [Fact]
    public void MasterGroupKey_Slug_BiasSkipsExposure_FlatIncludesFilter()
    {
        var biasKey = new MasterGroupKey(FrameType.Bias, TimeSpan.FromMilliseconds(1), -10, "Luminance", 100, 100, 1, SensorType.Monochrome, -1, -1);
        var darkKey = new MasterGroupKey(FrameType.Dark, TimeSpan.FromSeconds(300), -10, "Luminance", 100, 100, 1, SensorType.Monochrome, -1, -1);
        var flatKey = new MasterGroupKey(FrameType.Flat, TimeSpan.FromMilliseconds(500), -10, "HydrogenAlpha", 100, 100, 1, SensorType.RGGB, -1, -1);

        biasKey.Slug().ShouldBe("bias_-10C");
        darkKey.Slug().ShouldBe("dark_300s_-10C");
        flatKey.Slug().ShouldBe("flat_0.5s_-10C_HydrogenAlpha");
    }
}
