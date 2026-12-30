using System;
using System.Collections.Generic;
using System.Linq;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// Pins what <see cref="StackCalibration"/> takes for a group of lights, by the dataset resolver's own gates, penalties and order.
    /// <see cref="StackCalibration.Match"/>: until 2026-08-17 the stacker's matcher never consulted gain, offset, filter or capture date at
    /// all -- a g252 dark silently calibrated g121 lights whenever it won on temperature/exposure, a mislabeled 6.7s dark-flat could
    /// calibrate 60s lights when it was the only candidate, and a Ha flat could serve an OIII group.
    /// <see cref="StackCalibration.BestFlat"/>: until 2026-12-29 a flat was priced by the degree, ten times a YEAR's price each, so a
    /// cold flat of another season went before the night's own, shot with the cooler off (#590).
    /// </summary>
    [Collection("Stacking")]
    public class StackingMasterMatchTests
    {
        private static readonly DateTimeOffset Now = new(2026, 2, 10, 12, 0, 0, TimeSpan.Zero);
        private static readonly Filter Ha = new("Ha", "Ha", Bandpass.None);
        private static readonly Filter Oiii = new("OIII", "O3", Bandpass.None);

        private static FrameInfo Frame(
            FrameType type, double expoSec, float tempC, short gain = 121, int offset = 25, Filter? filter = null, DateTimeOffset? when = null,
            string telescope = "T", int focalLength = 135, string path = "m.fits", bool isMaster = false)
            => new(path, 2, 2, 1, BitDepth.Int16, new ImageMeta(
                Instrument: "TestCam",
                ExposureStartTime: when ?? Now,
                ExposureDuration: TimeSpan.FromSeconds(expoSec),
                FrameType: type,
                Telescope: telescope,
                PixelSizeX: 3.76f,
                PixelSizeY: 3.76f,
                FocalLength: focalLength,
                FocusPos: FocuserPositions.None,
                Filter: filter ?? Filter.None,
                BinX: 1,
                BinY: 1,
                CCDTemperature: tempC,
                SensorType: SensorType.RGGB,
                BayerOffsetX: 0,
                BayerOffsetY: 0,
                RowOrder: RowOrder.TopDown,
                Latitude: float.NaN,
                Longitude: float.NaN,
                Gain: gain,
                Offset: offset)
            { IsMaster = isMaster });

        // A set of two frames of one kind, as the stack builds a master of, or one finished master of another program.
        private static MasterSet Set(FrameInfo frame)
            => frame.IsMaster
                ? StackCalibration.PlanFinished([frame], frame.FrameType, []).ShouldHaveSingleItem()
                : StackCalibration.PlanMasters([frame, frame with { Path = "2" + frame.Path }]).ShouldHaveSingleItem();

        private static List<FrameInfo> Lights(DateTimeOffset when, int count = 3, float tempC = -5, Filter? filter = null, string telescope = "T", int focalLength = 135)
            => [.. Enumerable.Range(0, count).Select(i => Frame(FrameType.Light, 60, tempC, filter: filter, when: when.AddMinutes(i), telescope: telescope, focalLength: focalLength))];

        private static MasterSet? Dark(IReadOnlyList<MasterSet> darks, MasterGroupKey light, bool requireGainMatch = true)
            => StackCalibration.Match(darks, light, StackingPipeline.MasterMatchKind.Dark, Now, requireGainMatch) is var best and >= 0 ? darks[best] : null;

        // The flat the lights take, whichever way round the candidates stand.
        private static MasterSet Flat(IReadOnlyList<MasterSet> flats, IReadOnlyList<FrameInfo> lights)
        {
            var key = MasterGroupKey.FromFrame(lights[0]);
            var best = flats[StackCalibration.BestFlat(flats, lights, key)];
            MasterSet[] turned = [.. flats.Reverse()];
            turned[StackCalibration.BestFlat(turned, lights, key)].ShouldBeSameAs(best, "the choice is not the order's");
            return best;
        }

        private static MasterGroupKey LightKey(double expoSec, float tempC, short gain = 121) => MasterGroupKey.FromFrame(Frame(FrameType.Light, expoSec, tempC, gain));

        [Fact]
        public void Dark_AWrongGainDarkIsRejected_UnlessTheGateIsLoosened()
        {
            var wrongGain = Set(Frame(FrameType.Dark, 60, -5, gain: 252));
            var lightKey = LightKey(60, -5, gain: 121);

            Dark([wrongGain], lightKey).ShouldBeNull("a wrong-gain dark mis-scales the fixed pattern; NO dark beats a wrong one");
            Dark([wrongGain], lightKey, requireGainMatch: false).ShouldBeSameAs(wrongGain, "the lenient escape hatch still serves it");
        }

        [Fact]
        public void Dark_AMislabeledDarkFlatNeverCalibratesALight()
        {
            // N.I.N.A. writes flat-matched short darks as IMAGETYP=DARK; the exposure band
            // (0.5x..2x) is what keeps a 6.7s frame from calibrating 60s lights when it is the
            // only candidate.
            Dark([Set(Frame(FrameType.Dark, 6.68, -5))], LightKey(60, -5)).ShouldBeNull();
        }

        [Fact]
        public void Dark_TheNearestEpochWins_WhenThePhysicsTie()
        {
            var early = Set(Frame(FrameType.Dark, 60, -5, when: new DateTimeOffset(2021, 9, 27, 0, 0, 0, TimeSpan.Zero)));
            var late = Set(Frame(FrameType.Dark, 60, -5, when: new DateTimeOffset(2026, 1, 29, 0, 0, 0, TimeSpan.Zero)));

            Dark([early, late], LightKey(60, -5)).ShouldBeSameAs(late);
            Dark([late, early], LightKey(60, -5)).ShouldBeSameAs(late);
        }

        [Fact]
        public void Flat_TheMatchingFilterBeatsACloserTemperature()
        {
            // A flat encodes the filter's dust and transmission, and a Ha flat is simply wrong for OIII.
            var wrongFilter = Set(Frame(FrameType.Flat, 3, -5, filter: Ha));
            var rightFilter = Set(Frame(FrameType.Flat, 3, -15, filter: Oiii));

            Flat([wrongFilter, rightFilter], Lights(Now, filter: Oiii)).ShouldBeSameAs(rightFilter);
        }

        [Theory]
        [InlineData(24)]
        [InlineData(-2)]
        public void Flat_TheNightsOwnShotWarmGoesBeforeAColdOneOfAnotherMonth(float warm)
        {
            // The lights at -5 C, their own flats shot with the cooler off or before it settled, and a set of the month before at the lights' degree.
            var own = Set(Frame(FrameType.Flat, 1, warm, when: Now.AddHours(8)));
            var cold = Set(Frame(FrameType.Flat, 1, -5, when: Now.AddDays(-30)));

            Flat([own, cold], Lights(Now)).ShouldBeSameAs(own, "the days between a flat and the lights are what its dust had time to do; its heat its own dark flats take out");
        }

        [Fact]
        public void Flat_AFlatThatStatesNoTemperatureIsNoWorseForIt()
        {
            // Priced as a hundred degrees off, it lost to any flat with a CCD-TEMP card.
            var own = Set(Frame(FrameType.Flat, 1, float.NaN, when: Now.AddHours(8)));
            var old = Set(Frame(FrameType.Flat, 1, -5, when: Now.AddDays(-200)));

            Flat([own, old], Lights(Now)).ShouldBeSameAs(own);
        }

        [Fact]
        public void Flat_TheFilterLeads_ThenTheTelescope_ThenTheDays()
        {
            var lights = Lights(Now, filter: Ha);
            // From the best to the worst; each beats all behind it, however near and cold those are.
            MasterSet[] order =
            [
                Set(Frame(FrameType.Flat, 1, 20, filter: Ha, when: Now.AddDays(3))),
                Set(Frame(FrameType.Flat, 1, 20, filter: Ha, when: Now.AddDays(-40))),
                Set(Frame(FrameType.Flat, 1, 10, filter: Ha, telescope: "", focalLength: -1, when: Now.AddDays(1))),
                Set(Frame(FrameType.Flat, 1, 0, filter: Ha, focalLength: 700, when: Now.AddHours(8))),
                Set(Frame(FrameType.Flat, 1, 0, when: Now.AddHours(8))),
            ];
            for (var i = 0; i < order.Length; i++)
            {
                Flat(order[i..], lights).ShouldBeSameAs(order[i], $"number {i}: {order[i].Key.Slug()} of {order[i].Date:yyyy-MM-dd}");
            }
        }

        [Fact]
        public void Flat_OfAnotherCameraOrFrameSizeIsNoFlatOfTheseLights()
        {
            var flat = Frame(FrameType.Flat, 1, -5);
            var lights = Lights(Now);

            StackCalibration.BestFlat([Set(flat with { Meta = flat.Meta with { Instrument = "Another" } }), Set(flat with { Width = 4 })], lights, MasterGroupKey.FromFrame(lights[0])).ShouldBe(-1);
        }

        [Theory]
        [InlineData("Ha", "OIII", false)]
        // Worked out from the colours of the night and written into its files: as known as a name the capture software wrote.
        [InlineData("Unidentified-HaOIII", "Baader Semi-APO", false)]
        // One filter in two spellings, and a filter that only one side names: nothing says that they differ.
        [InlineData("IDAS LPS D3", "IDAS LPS-D3", true)]
        [InlineData("Ha", "", true)]
        [InlineData("", "Ha", true)]
        public void Flat_OfAnotherKnownFilterIsTakenByNoLights_EvenWhenItIsTheOnlyOne(string lightFilter, string flatFilter, bool taken)
        {
            // As the bake has it since 2026-10-01. Ranked last, it was still taken where there was no other, and left more behind (1.6 %) than no flat (1.1 %).
            static Filter? Of(string name) => name.Length > 0 ? Filter.FromName(name) : Filter.None;
            var lights = Lights(Now, filter: Of(lightFilter));
            var raw = Set(Frame(FrameType.Flat, 1, -5, filter: Of(flatFilter), when: Now.AddHours(8)));
            var finished = Set(Frame(FrameType.Flat, 1, -5, filter: Of(flatFilter), when: Now.AddHours(8), isMaster: true, path: "MF-IG.fits"));

            foreach (var flat in new[] { raw, finished })
            {
                StackCalibration.BestFlat([flat], lights, MasterGroupKey.FromFrame(lights[0])).ShouldBe(taken ? 0 : -1, flat.FileName);
            }
        }

        [Fact]
        public void FlatsOfOtherFilters_NameOneFilterOnce_HoweverItIsSpelt()
        {
            var lights = Lights(Now, filter: Filter.FromName("Ha"));
            MasterSet[] flats =
            [
                Set(Frame(FrameType.Flat, 1, -5, filter: Filter.FromName("IDAS LPS D3"))),
                Set(Frame(FrameType.Flat, 1, -5, filter: Filter.FromName("IDAS LPS-D3"), when: Now.AddDays(10))),
                Set(Frame(FrameType.Flat, 1, -5, filter: Filter.FromName("OIII"))),
            ];

            StackCalibration.FlatsOfOtherFilters(flats, MasterGroupKey.FromFrame(lights[0]))
                .Select(static flat => flat.Key.FilterIdentity)
                .ShouldBe(["IDAS LPS D3", "OxygenIII"]);
        }

        [Fact]
        public void Flat_LightsOfSeveralNightsTakeTheFlatOfTheNightMostOfThemAreOf()
        {
            // The first light's night decided it alone: five lights of a first try chose the flat of the forty after them.
            var first = Set(Frame(FrameType.Flat, 1, -5, when: Now.AddHours(8)));
            var between = Set(Frame(FrameType.Flat, 1, -5, when: Now.AddDays(10)));
            var second = Set(Frame(FrameType.Flat, 1, -5, when: Now.AddDays(20).AddHours(8)));
            MasterSet[] flats = [first, between, second];

            Flat(flats, [.. Lights(Now, 5), .. Lights(Now.AddDays(20), 40)]).ShouldBeSameAs(second);
            Flat(flats, [.. Lights(Now, 40), .. Lights(Now.AddDays(20), 5)]).ShouldBeSameAs(first);
            // Two nights alike: one of their own flats serves half of them, one from between them none.
            Flat(flats, [.. Lights(Now, 20), .. Lights(Now.AddDays(20), 20)]).ShouldNotBeSameAs(between);
        }

        [Fact]
        public void Flat_AFinishedOneStandsBehindTheRawFramesOfItsNight_AndBeforeThoseOfAnotherWeek()
        {
            var raw = Set(Frame(FrameType.Flat, 1, 20, when: Now.AddHours(8)));
            // A capture's hour is not always kept: by its card this one lies nearer to the lights than the frames it was made of.
            var finished = Set(Frame(FrameType.Flat, 1, 20, when: Now, isMaster: true, path: "MF-IG.fits"));
            var older = Set(Frame(FrameType.Flat, 1, -5, when: Now.AddDays(-7)));

            Flat([raw, finished, older], Lights(Now)).ShouldBeSameAs(raw);
            Flat([finished, older], Lights(Now)).ShouldBeSameAs(finished);
        }

        [Fact]
        public void Flat_OfThoseTheDatasetBakeDoesNotRefuseTheStackTakesTheSameOne()
        {
            // The one order, asked by both over many shelves of flats. What the bake alone refuses (other optics, optics nobody states on a flat of another
            // month) the stack takes where a person put nothing better beside the lights, so those are off the shelf here. A flat of another filter is
            // on it: neither takes one.
            var random = new Random(590);
            Filter?[] filters = [Ha, Oiii, null];
            var (agreed, onlyOfAnotherFilter) = (0, 0);
            for (var shelf = 0; shelf < 300; shelf++)
            {
                List<FrameInfo> flats = [];
                for (var i = 0; i < 6; i++)
                {
                    var flat = Frame(FrameType.Flat, 1, random.Next(-10, 25), gain: (short)(random.Next(3) == 0 ? 0 : 121), filter: filters[random.Next(3)],
                        when: Now.AddDays(random.Next(-400, 40)).AddHours(random.Next(24)).AddMinutes(i), telescope: random.Next(4) == 0 ? "" : "T",
                        focalLength: random.Next(3) switch { 0 => -1, 1 => 135, _ => 400 }, path: $"{i}/flat_1.fits");
                    flats.AddRange([flat, flat with { Path = $"{i}/flat_2.fits" }]);
                }

                var lights = Lights(Now, 1, filter: filters[random.Next(3)]);
                var lightKey = MasterGroupKey.FromFrame(lights[0]);
                var groups = CalibrationResolver.GroupCalibration(flats)[FrameType.Flat];
                var kept = groups.Where(group => CalibrationResolver.StatesAnotherFilter(group.Key, lightKey)
                        || CalibrationResolver.IsFlatCandidate(group, lightKey, CalibrationResolver.CalTrain.OpticalTrain(lights[0]), Now, out _))
                    .Select(static group => group.Frames[0].Path).ToHashSet(StringComparer.Ordinal);
                var sets = StackCalibration.PlanMasters(flats).Where(set => kept.Contains(set.Frames[0].Path)).ToList();
                sets.Count.ShouldBe(kept.Count, "both combine the same frames");
                var best = StackCalibration.BestFlat(sets, lights, lightKey);
                if (CalibrationResolver.BestFlat(groups, lights[0]) is not { } bake)
                {
                    best.ShouldBe(-1, $"shelf {shelf} holds {sets.Count} flat set(s) of another filter alone");
                    onlyOfAnotherFilter += sets.Count > 0 ? 1 : 0;
                    continue;
                }

                sets[best].Frames.Select(static frame => frame.Path).ShouldBe(bake.Frames.Select(static frame => frame.Path), $"shelf {shelf}");
                agreed++;
            }

            agreed.ShouldBeGreaterThan(200, "the bake had a flat to take on most shelves");
            onlyOfAnotherFilter.ShouldBeGreaterThan(5, "and on some there was none but of another filter");
        }

        [Theory]
        [InlineData(20, 19, 20)]
        [InlineData(20, 23, 20)]
        [InlineData(24, 22, -5)]
        // A finished dark flat of Astro Pixel Processor states no temperature.
        [InlineData(24, float.NaN, 24)]
        [InlineData(float.NaN, 24, 24)]
        public void Pedestal_AnUncooledFlatTakesItsDarkFlats_NotABiasNearerInTemperature(float flatC, float darkFlatC, float biasC)
        {
            // Ten a degree made one degree cost more than all the heat a flat of a second gathers, which the bias leaves in.
            FrameInfo[] Two(FrameInfo frame) => [frame, frame with { Path = "2" + frame.Path }];
            var darkFlats = StackCalibration.PlanMasters(Two(Frame(FrameType.DarkFlat, 1, darkFlatC, when: Now.AddHours(9))));
            var biases = StackCalibration.PlanMasters(Two(Frame(FrameType.Bias, 0, biasC, when: Now.AddHours(9))));

            var flat = StackCalibration.PlanFlats(Two(Frame(FrameType.Flat, 1, flatC, when: Now.AddHours(8))), biases, [], darkFlats).ShouldHaveSingleItem();

            flat.Pedestal.ShouldBeSameAs(darkFlats[0]);
            // Written as darks, as N.I.N.A. does, they are the same frames.
            var asDarks = StackCalibration.PlanMasters(Two(Frame(FrameType.Dark, 1, darkFlatC, when: Now.AddHours(9))));
            StackCalibration.PlanFlats(Two(Frame(FrameType.Flat, 1, flatC, when: Now.AddHours(8))), biases, asDarks, []).ShouldHaveSingleItem().Pedestal.ShouldBeSameAs(asDarks[0]);
        }

        [Theory]
        // Up to 3 degrees warmer or colder than their flats, on 53 of the owner's 90 nights; a flat of a second and one of a LED panel.
        [InlineData(1, 41, -25)]
        [InlineData(1, 35, -25)]
        [InlineData(0.05, 41, -25)]
        [InlineData(0.05, 35, -25)]
        [InlineData(1, 41, 0)]
        [InlineData(0.05, 41, 0)]
        public void Pedestal_RawDarkFlatsBesideTheFlatsGoBeforeAFinishedOneThatStatesNoTemperature(double seconds, float darkFlatC, int finishedDay)
        {
            var finished = Frame(FrameType.DarkFlat, seconds, float.NaN, when: Now.AddDays(finishedDay).AddHours(9), isMaster: true, path: "MDF-IG.fits");

            Pedestal(seconds, Two(Frame(FrameType.DarkFlat, seconds, darkFlatC, when: Now.AddHours(9))), finished).ShouldBe("m.fits");
        }

        [Theory]
        [InlineData(1)]
        [InlineData(0.05)]
        public void Pedestal_AFinishedDarkFlatThatStatesNoTemperatureGoesBeforeABias(double seconds)
        {
            var finished = Frame(FrameType.DarkFlat, seconds, float.NaN, when: Now.AddHours(9), isMaster: true, path: "MDF-IG.fits");

            Pedestal(seconds, [], finished).ShouldBe("MDF-IG.fits");
        }

        [Fact]
        public void Dark_TheBakeAndTheImportPageTakeRawDarksBeforeAFinishedOneOfTheSameCards()
        {
            var light = Frame(FrameType.Light, 60, -5);
            // By its card the finished one lies nearer the lights than the frames it was made of.
            var finished = Frame(FrameType.Dark, 60, -5, when: Now.AddMinutes(-1), isMaster: true, path: "MD-IG.fits");
            var groups = CalibrationResolver.GroupCalibration([.. Two(Frame(FrameType.Dark, 60, -5, when: Now.AddHours(-1))), finished])[FrameType.Dark];

            CalibrationResolver.BestDark(groups, light).ShouldNotBeNull().IsMaster.ShouldBeFalse();
        }

        private static FrameInfo[] Two(FrameInfo frame) => [frame, frame with { Path = "2" + frame.Path }];

        // The file of the pedestal a flat of 38 degrees takes beside a bias of its night, which the stack and the bake must agree on.
        private static string Pedestal(double seconds, FrameInfo[] rawDarkFlats, FrameInfo finished)
        {
            var flats = Two(Frame(FrameType.Flat, seconds, 38, when: Now.AddHours(8)));
            var biases = Two(Frame(FrameType.Bias, 0, 38, when: Now.AddHours(8), path: "bias.fits"));
            var stack = StackCalibration.PlanFlats(
                flats, StackCalibration.PlanMasters(biases), [],
                [.. StackCalibration.PlanMasters(rawDarkFlats), .. StackCalibration.PlanFinished([finished], FrameType.DarkFlat, [])])
                .ShouldHaveSingleItem().Pedestal.ShouldNotBeNull();

            var groups = CalibrationResolver.GroupCalibration([.. flats, .. biases, .. rawDarkFlats, finished]);
            var bake = CalibrationResolver.BestFlatPedestal(groups[FrameType.Bias], groups[FrameType.DarkFlat], null, groups[FrameType.Flat].ShouldHaveSingleItem())
                .ShouldNotBeNull();
            bake.Frames[0].Path.ShouldBe(stack.Frames[0].Path, "one rule for the bake and the stack");
            return stack.Frames[0].Path;
        }

        [Fact]
        public void TheFlatsOfTwoTelescopesOfOneCameraAreTwoMastersInTwoFiles()
        {
            var frame = Frame(FrameType.Flat, 1, -5, path: "a.fits");
            FrameInfo[] frames =
            [
                frame, frame with { Path = "b.fits" },
                .. new[] { "c.fits", "d.fits" }.Select(path => frame with { Path = path, Meta = frame.Meta with { Telescope = "Refractor", FocalLength = 400 } }),
            ];

            var sets = StackCalibration.PlanMasters(frames);

            sets.Select(static set => string.Join(" ", set.Frames.Select(static each => each.Path))).Order(StringComparer.Ordinal).ShouldBe(["a.fits b.fits", "c.fits d.fits"]);
            sets.Select(static set => set.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(2, "neither is written over the other");
            StackCalibration.PlanMasters(frames[..2]).ShouldHaveSingleItem().FileName.ShouldBe("master_flat_1s_-5C_nofilter_g121.fits", "a folder of one telescope keeps the names it always had");
        }

        /// <summary>
        /// The lights of a mosaic are one group, and each night and camera setting of it takes what a stack of its lights alone would: the dark of its gain and the flat nearest to it in days. The
        /// Calibrate page tells them one by one, and never says the exposure or the gain of one night for all of them.
        /// </summary>
        [Fact]
        public void EachNightOfAMosaicTakesTheDarkAndTheFlatThatFitIt()
        {
            FrameInfo[] frames =
            [
                .. Night("Vela SNR panel 1", new(2025, 12, 17, 21, 0, 0, TimeSpan.Zero), gain: 252),
                .. Night("Vela SNR panel 2", new(2025, 12, 27, 21, 0, 0, TimeSpan.Zero), gain: 121),
                .. Night("Vela SNR panel 3", new(2026, 1, 1, 21, 0, 0, TimeSpan.Zero), gain: 121),
                .. Night("Vela SNR panel 4", new(2026, 1, 1, 22, 0, 0, TimeSpan.Zero), gain: 121),
                .. Two(Frame(FrameType.Dark, 60, -5, gain: 121, when: new(2025, 12, 20, 12, 0, 0, TimeSpan.Zero), path: "dark 121")),
                .. Two(Frame(FrameType.Dark, 60, -5, gain: 252, when: new(2025, 12, 20, 12, 0, 0, TimeSpan.Zero), path: "dark 252")),
                // Each run in a folder of its own and as long as it took to fill the sensor half on that day, which is what keeps two runs a week apart two sets.
                .. FlatRun("December", 1.31, new(2025, 12, 28, 6, 0, 0, TimeSpan.Zero)),
                .. FlatRun("January", 1, new(2026, 1, 2, 6, 0, 0, TimeSpan.Zero)),
            ];

            var groups = CalibrationInspector.Inspect(frames, new StackingOptions(string.Empty, string.Empty) { Mosaic = true }).Groups;

            groups.Select(static group => $"{group.Heading}: {group.Lights}, {group.Of(CalibrationRole.Dark).Paths[0]}, flats of {System.IO.Path.GetDirectoryName(group.Of(CalibrationRole.Flat).Paths[0])}").ShouldBe(
            [
                "Vela SNR, a mosaic · Ha · 2025-12-17, 60 s, gain 252: 4, dark 252, flats of December",
                "Vela SNR, a mosaic · Ha · 2025-12-27, 60 s, gain 121: 4, dark 121, flats of December",
                "Vela SNR, a mosaic · Ha · 2026-01-01, 60 s, gain 121: 8, dark 121, flats of January",
            ]);
            groups.Select(static group => group.Slug).Distinct().ShouldHaveSingleItem();

            static IEnumerable<FrameInfo> FlatRun(string folder, double seconds, DateTimeOffset start) => Enumerable.Range(0, 2)
                .Select(i => Frame(FrameType.Flat, seconds, -5, filter: Ha, when: start.AddMinutes(i), path: $"{folder}/{i}.fits"));

            static IEnumerable<FrameInfo> Night(string panel, DateTimeOffset start, short gain) => Enumerable.Range(0, 4)
                .Select(i => Frame(FrameType.Light, 60, -5, gain, filter: Ha, when: start.AddMinutes(i), path: $"{panel} {start:MMdd} {i}"))
                .Select(light => light with { Meta = light.Meta with { ObjectName = panel } });
        }
    }
}
