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

namespace TianWen.Lib.Tests;

/// <summary>
/// A flat belongs to the f-number it was shot at: a lens shades its corners by it, and between f/2.8 and f/3.2 of the lens these numbers are from by 1 % in green and 3 % in red. The f-number is read off the
/// folder's name before the card, for a lens is stopped down by hand and the capture program is not told.
/// </summary>
public class FocalRatioTests
{
    private static readonly DateTimeOffset NewYear = new(2026, 1, 1, 21, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("D:/Vela/2025-12-17 Panel 1 f3.2/LIGHT/a.fits", 3.2)]
    [InlineData("D:/Vela/2026-01-05 Panel 5-10 f2.8/FLAT/a.fits", 2.8)]
    [InlineData("D:/Vela f2.8/Panel 1 F3.2/a.fits", 3.2)] // the nearest folder says it
    [InlineData("D:/Vela/f2,8/a.fits", 2.8)]
    [InlineData("D:/Vela/night_f-6.3_red/a.fits", 6.3)]
    [InlineData("D:/WO ZS61 f5.9/a.fits", 5.9)]
    [InlineData("D:/Newton 200 f4/a.fits", 4.0)]
    [InlineData("D:/SCT F10/a.fits", 10.0)]
    [InlineData("D:/Vela/LIGHT/a f3.2.fits", null)] // a file's own name is the program's
    [InlineData("D:/M 31 f1/f2/a.fits", null)] // fields are counted so
    [InlineData("D:/Samyang 135mm f2.0/a.fits", null)] // the lens, not how it was set
    [InlineData("D:/Vela/half3.2/pdf4/f40/f3.2.1/a.fits", null)]
    [InlineData("a.fits", null)]
    public void AFolderSaysTheFNumber(string path, double? expected) => FocalRatio.InTheNamesOf(path).ShouldBe(expected);

    [Fact]
    public void WhatAPersonWroteGoesBeforeTheCard()
    {
        var meta = new ImageMeta { StatedFRatio = 2.8, FocalLength = 135, Aperture = 68 };

        FocalRatio.OnTheCardsOf(meta).ShouldBe(2.8);
        FocalRatio.OnTheCardsOf(meta with { StatedFRatio = null }).ShouldNotBeNull().ShouldBe(1.985, 0.001);
        FocalRatio.OnTheCardsOf(new ImageMeta { StatedFRatio = 0 }).ShouldBeNull();
        FocalRatio.Of(new FrameInfo("D:/Panel 1 f3.2/a.fits", 2, 2, 1, BitDepth.Int16, meta)).ShouldBe(3.2);
        FocalRatio.Of(new FrameInfo("D:/Panel 1/a.fits", 2, 2, 1, BitDepth.Int16, meta)).ShouldBe(2.8);
    }

    [Theory]
    [InlineData(2.8, 3.2, true)]
    [InlineData(5.9, 6.03, false)] // one telescope, rounded in two ways
    [InlineData(4.0, 4.0, false)]
    [InlineData(2.8, null, false)]
    [InlineData(null, null, false)]
    public void TwoSettingsOfALensDiffer(double? one, double? other, bool expected)
    {
        FocalRatio.Differ(one, other).ShouldBe(expected);
        FocalRatio.Differ(other, one).ShouldBe(expected);
    }

    /// <summary>The lens was opened from f/3.2 to f/2.8 between two flat runs. The night after it takes the run at its own f-number, four days off, and not the one of the day before; the stack and the bake alike.</summary>
    [Fact]
    public void TheFlatAtTheLightsFNumberGoesBeforeANearerOne()
    {
        var flats = Run(NewYear.AddDays(-5), 1.31, "Panel 2 f3.2").Concat(Run(NewYear, 1, "Panel 3+4 f2.8")).ToArray();

        Chosen(flats, Lights(NewYear.AddDays(-4), "Panel 3 f2.8")).ShouldBe("Panel 3+4 f2.8");
        Chosen(flats, Lights(NewYear.AddDays(-4), "Panel 2 f3.2")).ShouldBe("Panel 2 f3.2");
        // One that nobody stated an f-number for differs from nothing: the nearer run, as ever.
        Chosen(flats, Lights(NewYear.AddDays(-4), "Panel 3")).ShouldBe("Panel 2 f3.2");
    }

    /// <summary>But dust moves: a flat of the year before at the lights' own f-number is further off than one of the same week at another.</summary>
    [Fact]
    public void AFlatOfTheYearBeforeDoesNot()
    {
        var flats = Run(NewYear.AddDays(-5), 1.31, "f3.2").Concat(Run(NewYear.AddDays(-370), 1, "f2.8")).ToArray();

        Chosen(flats, Lights(NewYear.AddDays(-4), "f2.8")).ShouldBe("f3.2");
    }

    /// <summary>Flats of two f-numbers never share a master, though they were shot in one hour at one exposure; nor do their masters share a file in the bake.</summary>
    [Fact]
    public void FlatsOfTwoFNumbersAreTwoMasters()
    {
        var flats = Run(NewYear, 1, "f3.2").Concat(Run(NewYear.AddMinutes(20), 1, "f2.8")).ToArray();

        var sets = StackCalibration.PlanMasters(flats);
        sets.Select(static set => set.Frames.Count).ShouldBe([2, 2]);
        sets.Select(static set => set.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(2);
        CalibrationResolver.GroupCalibration(flats)[FrameType.Flat].Select(static group => group.EpochSuffix).Order(StringComparer.Ordinal).ShouldBe(["_f2.8", "_f3.2"]);
        CalibrationResolver.GroupCalibration(flats[..2])[FrameType.Flat].ShouldHaveSingleItem().EpochSuffix.ShouldBeEmpty("a master that shares its name with none keeps it");
    }

    /// <summary>The Calibrate page says which f-number the flat has, and what to do where it is not the lights'.</summary>
    [Fact]
    public void ThePageSaysAtWhichFNumber()
    {
        var lights = Lights(NewYear, "f2.8");

        var same = CalibrationInspector.Inspect([.. lights, .. Run(NewYear, 1, "f2.8")]).Groups.ShouldHaveSingleItem().Of(CalibrationRole.Flat);
        same.Reasons.ShouldContain("at f/2.8 as the lights");
        same.Fix.ShouldBeEmpty();

        var other = CalibrationInspector.Inspect([.. lights, .. Run(NewYear, 1, "f3.2")]).Groups.ShouldHaveSingleItem().Of(CalibrationRole.Flat);
        other.Reasons.ShouldContain("at f/3.2, the lights at f/2.8: none at theirs is near enough in time");
        other.Fix.ShouldStartWith("Shoot flats at f/2.8 and add them to the capture");
    }

    // The folder of the flat that the lights take, from the stack and from the bake.
    private static string Chosen(FrameInfo[] flats, List<FrameInfo> lights)
    {
        var sets = StackCalibration.PlanMasters(flats);
        var stack = sets[StackCalibration.BestFlat(sets, lights, MasterGroupKey.FromFrame(lights[0]))].Frames[0];
        var bake = CalibrationResolver.BestFlat(CalibrationResolver.GroupCalibration(flats)[FrameType.Flat], lights[0]).ShouldNotBeNull().Frames[0];
        bake.Path.ShouldBe(stack.Path, "one order for the bake and the stack");
        return System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(stack.Path)) ?? "";
    }

    private static List<FrameInfo> Lights(DateTimeOffset start, string folder) => [.. Enumerable.Range(0, 4).Select(i => Frame(FrameType.Light, 60, start.AddMinutes(i), $"{folder}/light {i}.fits"))];

    private static IEnumerable<FrameInfo> Run(DateTimeOffset start, double seconds, string folder)
        => Enumerable.Range(0, 2).Select(i => Frame(FrameType.Flat, seconds, start.AddMinutes(i), $"{folder}/{i}.fits"));

    private static FrameInfo Frame(FrameType type, double seconds, DateTimeOffset start, string path) => new(path, 2, 2, 1, BitDepth.Int16, new ImageMeta(
        Instrument: "TestCam", ExposureStartTime: start, ExposureDuration: TimeSpan.FromSeconds(seconds), FrameType: type, Telescope: "Samyang", PixelSizeX: 3.76f, PixelSizeY: 3.76f, FocalLength: 135,
        FocusPos: FocuserPositions.None, Filter: Filter.None, BinX: 1, BinY: 1, CCDTemperature: -5, SensorType: SensorType.RGGB, BayerOffsetX: 0, BayerOffsetY: 0, RowOrder: RowOrder.TopDown,
        Latitude: float.NaN, Longitude: float.NaN, Gain: 121, Offset: 20));
}
