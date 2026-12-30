using System;
using System.Collections.Generic;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using Xunit;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// A night whose cooler drifts across a degree boundary must be able to stack as ONE master.
    /// <see cref="LightGroupKey.FromFrame"/> rounds the temperature to the degree, which split a real
    /// 13.7 to 12.1 C session into three masters; <see cref="LightGroupKey.Assign"/> with a tolerance
    /// cuts only at gaps wider than the tolerance and keeps the default path byte-identical at zero.
    /// </summary>
    public class LightGroupKeyTests
    {
        private static FrameInfo Light(float temperatureC, string objectName = "Great Orion Nebula", string path = "x.fits")
        {
            var meta = new ImageMeta(
                Instrument: "SVBONY SV605CC",
                ExposureStartTime: default,
                ExposureDuration: TimeSpan.FromSeconds(120),
                FrameType: FrameType.Light,
                Telescope: "SH61 EDPH",
                PixelSizeX: 3.76f,
                PixelSizeY: 3.76f,
                FocalLength: 270,
                FocusPos: FocuserPositions.None,
                Filter: Filter.None,
                BinX: 1,
                BinY: 1,
                CCDTemperature: temperatureC,
                SensorType: SensorType.RGGB,
                BayerOffsetX: 0,
                BayerOffsetY: 0,
                RowOrder: RowOrder.TopDown,
                Latitude: float.NaN,
                Longitude: float.NaN,
                Gain: 120,
                Offset: 20)
            {
                ObjectName = objectName,
            };
            return new FrameInfo(path, 100, 100, 1, BitDepth.Int16, meta);
        }

        private static readonly float[] DriftingNight = [13.7f, 13.5f, 13.2f, 12.9f, 12.6f, 12.4f, 12.1f];

        private static List<FrameInfo> Frames(IEnumerable<float> temperatures, string objectName = "Great Orion Nebula")
            => temperatures.Select((t, i) => Light(t, objectName, $"frame_{i:000}.fits")).ToList();

        [Fact]
        public void AtZeroToleranceTheAssignmentIsFromFramePerFrame()
        {
            var frames = Frames(DriftingNight);
            var keys = LightGroupKey.Assign(frames, 0);
            foreach (var f in frames)
            {
                keys[f].ShouldBe(LightGroupKey.FromFrame(f));
            }

            // Which is the three-master split the tolerance exists to avoid.
            keys.Values.Distinct().Count().ShouldBe(3);
        }

        [Fact]
        public void ADriftAcrossDegreeBoundariesIsOneGroupUnderATolerance()
        {
            var frames = Frames(DriftingNight);
            var keys = LightGroupKey.Assign(frames, 1.0);
            var groups = keys.Values.Distinct().ToList();
            groups.Count.ShouldBe(1);
            // The cluster carries the rounded MEDIAN (12.9 of seven sorted readings), so the dark match
            // and the slug see the night's typical temperature rather than its first frame's.
            groups[0].CalibrationKey.TemperatureC.ShouldBe(13);
            groups[0].Slug().ShouldContain("_13C_");
        }

        [Fact]
        public void AGapWiderThanTheToleranceStillSeparatesNights()
        {
            var frames = Frames(DriftingNight.Concat([8.1f, 7.9f, 8.3f]));
            var keys = LightGroupKey.Assign(frames, 2.0);
            var groups = keys.Values.Distinct().OrderBy(k => k.CalibrationKey.TemperatureC).ToList();
            groups.Count.ShouldBe(2);
            groups[0].CalibrationKey.TemperatureC.ShouldBe(8);
            groups[1].CalibrationKey.TemperatureC.ShouldBe(13);
            frames.Where(f => f.Meta.CCDTemperature < 9f).Select(f => keys[f]).Distinct().Count().ShouldBe(1);
        }

        [Fact]
        public void DifferentTargetsNeverMergeWhateverTheTolerance()
        {
            var frames = Frames([12.5f, 12.6f]).Concat(Frames([12.5f, 12.6f], "Horsehead Nebula")).ToList();
            var keys = LightGroupKey.Assign(frames, 5.0);
            keys.Values.Distinct().Count().ShouldBe(2);
        }

        /// <summary>
        /// A mosaic's panels are filed under names of their own, and one may be taken on another night with another gain, exposure or temperature: they go into one picture all the same, under the key
        /// of most of them. Another filter or another camera makes another picture.
        /// </summary>
        [Fact]
        public void WhateverItsPanelsAreNamedAndTakenWithAMosaicIsOneGroup()
        {
            var most = Frames([12.4f, 12.4f, 12.4f], "Vela SNR panel 1");
            var other = Light(-5f, "Vela SNR panel 2", "p2.fits");
            other = other with { Meta = other.Meta with { Gain = 252, Offset = 20, ExposureDuration = TimeSpan.FromSeconds(60) } };
            var filtered = Light(12.4f, "Vela SNR panel 3", "p3.fits");
            filtered = filtered with { Meta = filtered.Meta with { Filter = Filter.HydrogenAlpha } };
            var another = Light(12.4f, "Vela SNR panel 4", "p4.fits");
            another = another with { Meta = another.Meta with { Instrument = "another camera" } };

            var keys = LightGroupKey.Assign([.. most, other, filtered, another], 0.0, mosaic: true);

            keys.Values.ShouldAllBe(static key => key.ObjectName == "Vela SNR_mosaic");
            keys[other].ShouldBe(keys[most[0]]);
            keys[other].CalibrationKey.ShouldBe(MasterGroupKey.FromFrame(most[0]));
            keys.Values.Distinct().Count().ShouldBe(3);
        }

        /// <summary>The picture is named by what its panels' names have in common, to a whole word, and by nothing where that says nothing.</summary>
        [Theory]
        [InlineData("Vela SNR", "Vela SNR")]
        [InlineData("Vela SNR", "Vela SNR panel 1", "Vela SNR panel 2", "Vela SNR panel 13")]
        [InlineData("Vela SNR", "Vela SNR", "vela snr Panel 2")]
        [InlineData("Vela", "Vela 1", "Vela 2")]
        [InlineData("M31", "M31_P1x1", "M31_P1x2", "M31_P2x1")]
        [InlineData("NGC 2237", "NGC 2237 p1", "NGC 2237 p2")]
        [InlineData(null, "Panel 1", "Panel 2")]
        [InlineData(null, "Tile_1", "Tile_2")]
        [InlineData(null, "HD 74167", "HD 73882", "HD 72127")]
        [InlineData(null, "NGC 2237", "NGC 2244")]
        [InlineData(null, "Sh2-155", "Sh2-157")]
        [InlineData(null, "Barnard 33", "Barnard 142")]
        [InlineData(null, "", " ")]
        [InlineData("Rosette", "", "Rosette")]
        public void AMosaicIsNamedByWhatItsPanelsHaveInCommon(string? expected, params string[] names)
            => LightGroupKey.InCommon(names).ShouldBe(expected);

        [Fact]
        public void AFrameWithoutATemperatureKeepsItsOwnGroup()
        {
            var frames = Frames([12.5f, 12.6f]).Concat([Light(float.NaN, path: "notemp.fits")]).ToList();
            var keys = LightGroupKey.Assign(frames, 2.0);
            var groups = keys.Values.Distinct().ToList();
            groups.Count.ShouldBe(2);
            keys[frames[2]].CalibrationKey.TemperatureC.ShouldBeNull();
        }

        // An iTelescope LRGB folder names no object, so its four filters' groups differed only by filter, which the light slug
        // left out: four masters written to one name, each over the last.
        [Fact]
        public void LightsThroughDifferentFiltersAreNamedApart()
        {
            var slugs = new[] { Filter.Luminance, Filter.Red, Filter.Green, Filter.Blue }
                .Select(f => LightGroupKey.FromFrame(Through(Light(-25f, objectName: ""), f)).Slug())
                .ToList();

            slugs.Distinct().Count().ShouldBe(4);
            slugs[1].ShouldContain("_Red");
        }

        [Fact]
        public void AnUnfilteredLightKeepsTheSlugItAlwaysHad()
            => LightGroupKey.FromFrame(Light(13f, objectName: "")).Slug().ShouldBe("light_120s_13C_g120");

        [Fact]
        public void ASlugAnEarlierGroupTookGetsTheFirstFreeSuffix()
        {
            Imaging.Stacking.StackingPipeline.UniqueSlug("light_300s", []).ShouldBe("light_300s");
            Imaging.Stacking.StackingPipeline.UniqueSlug("light_300s", ["light_300s"]).ShouldBe("light_300s_2");
            Imaging.Stacking.StackingPipeline.UniqueSlug("light_300s", ["light_300s", "light_300s_2"]).ShouldBe("light_300s_3");
        }

        private static FrameInfo Through(FrameInfo frame, Filter filter) => frame with { Meta = frame.Meta with { Filter = filter } };
    }
}
