using System;
using System.Collections.Immutable;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using Xunit;
using static TianWen.Lib.Tests.PooledFramesTests;

namespace TianWen.Lib.Tests;

/// <summary>
/// What a light says of itself as it is calibrated, its part of the dark's warmth and how far its greens stand apart (<see cref="LightSays"/>): a stack calibrates each light three times and asks it once.
/// </summary>
public class LightSaysTests
{
    [Theory]
    [MemberData(nameof(Masters), MemberType = typeof(PooledFramesTests))]
    public void CalibratedByWhatItSaidBefore_ALightIsWhatItWas(string which)
    {
        var (calibrator, plane) = (CalibratorOf(which), Light());
        var first = calibrator.Apply(Pooled(plane), out LightSays said);

        var second = calibrator.Apply(Pooled(plane), out LightSays again, said);

        again.ShouldBeSameAs(said);
        said.GreensApart.ShouldBeGreaterThan(0f);
        (said.Warmth is not null).ShouldBe(which is "a warmer dark" or "all of them");
        Different(second, first).ShouldBe(0);
        first.Release();
        second.Release();
    }

    /// <summary>It is not asked: told that its greens are on one level, they are left where they are, and told that it has none of the dark's warmth, none of it goes.</summary>
    [Fact]
    public void ItIsNotAskedAgain()
    {
        var (calibrator, plane) = (CalibratorOf("a warmer dark"), Light());
        var own = calibrator.Apply(Pooled(plane), out LightSays said);
        var warmth = said.Warmth.ShouldNotBeNull();

        var greensLeft = calibrator.Apply(Pooled(plane), out LightSays _, said with { GreenStep = 0f, GreensApart = 0f });
        var noWarmth = calibrator.Apply(Pooled(plane), out LightSays _, said with { Warmth = warmth with { Parts = [.. warmth.Parts.Select(static _ => 0f)] } });

        GreenBalance.StepOf(own).Step.ShouldBe(0f);
        GreenBalance.StepOf(greensLeft).Step.ShouldBe(said.GreenStep, 1f, "but for the photosites under the droplet");
        Different(noWarmth, own).ShouldBeGreaterThan(plane.Length / 20);
        foreach (var image in (Image[])[own, greensLeft, noWarmth])
        {
            image.Release();
        }
    }

    /// <summary>Another dark has other warm photosites and another flat other greens, so what the light said of the first ones is worth nothing.</summary>
    [Fact]
    public void ByOtherMastersItIsAskedAnew()
    {
        var (one, plane) = (CalibratorOf("all of them"), Light());
        var dark = one.Dark.ShouldNotBeNull().Multiply(1.5f);
        var other = one with { Dark = dark, Warmth = DarkWarmth.Of(dark, isMosaic: true) };
        one.Apply(Pooled(plane), out LightSays said).Release();
        var expected = other.Apply(Pooled(plane), out LightSays asked);

        var calibrated = other.Apply(Pooled(plane), out LightSays says, said);

        says.ShouldNotBeSameAs(said);
        (says.GreenStep, says.OfTheWarm).ShouldBe((asked.GreenStep, asked.OfTheWarm));
        says.OfTheWarm.ShouldNotBe(said.OfTheWarm);
        Different(calibrated, expected).ShouldBe(0);
        expected.Release();
        calibrated.Release();
    }

    [Fact]
    public void WhatLayOnTheSensorIsNoOtherMaster()
    {
        var calibrator = CalibratorOf("all of them");
        CalibratorOf("all of them").Apply(Pooled(Light()), out LightSays elsewhere).Release();
        calibrator.Apply(Pooled(Light()), out LightSays said).Release();

        said.HoldsFor(calibrator with { Covered = [new SensorPlace(20.0, 30.0, 5.0)] }).ShouldBeTrue("it is asked of every light again");
        said.HoldsFor(calibrator with { Flat = null }).ShouldBeFalse();
        said.HoldsFor(calibrator with { Pedestal = 6f }).ShouldBeFalse();
        elsewhere.HoldsFor(calibrator).ShouldBeFalse("masters that are alike are not the same");
    }

    private static int Different(Image one, Image other)
        => one.GetChannelSpan(0).ToArray().Zip(other.GetChannelSpan(0).ToArray(), static (a, b) => BitConverter.SingleToInt32Bits(a) != BitConverter.SingleToInt32Bits(b)).Count(static off => off);
}
