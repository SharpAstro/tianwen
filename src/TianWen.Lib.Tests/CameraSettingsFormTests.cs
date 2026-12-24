using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// How the Session tab shows, steps and takes a camera's setpoint, gain and offset (<see cref="CameraSettingsForm"/>), in the window and in the
/// terminal alike. A gain or an offset nobody set stays unset, and says in brackets what the run will find.
/// </summary>
public class CameraSettingsFormTests
{
    private const CameraSettingKind Setpoint = CameraSettingKind.Setpoint;
    private const CameraSettingKind Gain = CameraSettingKind.Gain;
    private const CameraSettingKind Offset = CameraSettingKind.Offset;

    private static PerOtaCameraSettings Camera(string query = "", params string[] gains) => new PerOtaCameraSettings
    {
        OtaName = "Main telescope",
        FocalLength = 530,
        Camera = new Uri($"Camera://FakeDevice/FakeCamera1{query}#Camera"),
        GainModes = gains,
    };

    /// <summary>What a connected camera reads that takes a gain of <paramref name="min"/> to <paramref name="max"/>, and an offset up to 100.</summary>
    private static CameraReading Reads(short gain, short min = 0, short max = 570)
        => default(CameraReading) with { UsesGainValue = true, Gain = gain, GainMin = min, GainMax = max, OffsetMin = 0, OffsetMax = 100 };

    [Fact]
    public void WhatNobodySetSaysInBracketsWhatTheRunFinds()
    {
        var unset = CameraSettingsForm.Show(Camera(), Gain, now: null);
        (unset.Text, unset.IsSet, unset.CanChange).ShouldBe((CameraSettingsForm.CamerasOwn, false, true));

        CameraSettingsForm.Show(Camera(), Gain, Reads(139)).Text.ShouldBe("(139)");
        CameraSettingsForm.Show(Camera(), Gain, Reads(short.MinValue)).Text.ShouldBe(CameraSettingsForm.CamerasOwn, "a camera that cannot say its gain");
        // The run takes the profile's before the camera's own, so the profile's is what is shown.
        CameraSettingsForm.Show(Camera("?gain=100&offset=30"), Gain, Reads(139)).Text.ShouldBe("(100)");
        CameraSettingsForm.Show(Camera("?gain=100&offset=30"), Offset, Reads(139)).Text.ShouldBe("(30)");

        var set = CameraSettingsForm.Show(Camera("?gain=100") with { Gain = 56 }, Gain, Reads(139));
        (set.Text, set.IsSet).ShouldBe(("56", true));
    }

    /// <summary>The offset a connected camera stands at is shown and stepped off like the gain: one press of + must not send 0 to a camera at 30.</summary>
    [Fact]
    public void TheOffsetTheCameraStandsAtIsShownAndSteppedOff()
    {
        var now = Reads(139) with { Offset = 30 };

        CameraSettingsForm.Show(Camera(), Offset, now).Text.ShouldBe("(30)");
        CameraSettingsForm.Step(Camera(), Offset, up: true, fine: false, now).Offset.ShouldBe(40);
        CameraSettingsForm.Step(Camera(), Offset, up: false, fine: true, now).Offset.ShouldBe(29);
        CameraSettingsForm.Show(Camera(), Offset, Reads(139)).Text.ShouldBe(CameraSettingsForm.CamerasOwn, "a camera that cannot say its offset");
    }

    /// <summary>What a value is for, and where one in brackets comes from: each of the four says something of its own.</summary>
    [Fact]
    public void EveryValueSaysOnHoverWhereItComesFrom()
    {
        string[] hints =
        [
            CameraSettingsForm.Show(Camera() with { Gain = 56 }, Gain, Reads(139)).Hint,
            CameraSettingsForm.Show(Camera("?gain=100"), Gain, Reads(139)).Hint,
            CameraSettingsForm.Show(Camera(), Gain, Reads(139)).Hint,
            CameraSettingsForm.Show(Camera(), Gain, now: null).Hint,
        ];

        hints.Distinct().Count().ShouldBe(hints.Length);
        hints[0].ShouldContain("darks");
        hints[1].ShouldContain("profile");
        hints.ShouldAllBe(static hint => hint.Contains("Double-click to type", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ACameraWithNamedGainsShowsAndStepsThroughItsNames()
    {
        var canon = Camera("", "ISO 100", "ISO 200", "ISO 400");

        CameraSettingsForm.Kinds.Where(kind => CameraSettingsForm.Has(canon with { HasCooling = false }, kind)).ShouldBe([Gain],
            "a DSLR has no cooler, and no offset to set");
        CameraSettingsForm.CanType(canon, Gain, now: null).ShouldBeFalse();
        CameraSettingsForm.Show(canon, Gain, now: null).Text.ShouldBe(CameraSettingsForm.CamerasOwn);

        var first = CameraSettingsForm.Step(canon, Gain, up: true, fine: false, now: null);
        CameraSettingsForm.Show(first, Gain, now: null).Text.ShouldBe("ISO 100");
        var last = CameraSettingsForm.Step(CameraSettingsForm.Step(first, Gain, up: true, fine: false, now: null), Gain, up: true, fine: false, now: null);
        CameraSettingsForm.Show(last, Gain, now: null).Text.ShouldBe("ISO 400");
        CameraSettingsForm.CanStep(last, Gain, up: true, now: null).ShouldBeFalse("there is none above it");
        CameraSettingsForm.Step(first, Gain, up: false, fine: false, now: null).Gain.ShouldBeNull("below the lowest is the camera's own");
    }

    /// <summary>A DSLR behind an ASCOM driver is listed like any other camera, and gives the names of its gains once it is connected.</summary>
    [Fact]
    public void ACameraThatNamesItsGainsOnceItIsConnectedStepsThroughThem()
    {
        var now = Reads(1, short.MinValue, short.MinValue) with { UsesGainValue = false, UsesGainMode = true, GainModes = ["ISO 100", "ISO 200", "ISO 400"] };

        CameraSettingsForm.CanType(Camera(), Gain, now: null).ShouldBeTrue("nobody knows of the names yet");
        CameraSettingsForm.CanType(Camera(), Gain, now).ShouldBeFalse();
        CameraSettingsForm.Show(Camera(), Gain, now).Text.ShouldBe("(ISO 200)");

        var set = CameraSettingsForm.Step(Camera(), Gain, up: true, fine: false, now);
        CameraSettingsForm.Show(set, Gain, now).Text.ShouldBe("ISO 400");
        CameraSettingsForm.CanStep(set, Gain, up: true, now).ShouldBeFalse("there is none above it");
        CameraSettingsForm.Show(Camera() with { Gain = 100 }, Gain, now).Text.ShouldBe("Mode 100", "typed as a number, before it was connected");
        CameraSettingsForm.Has(Camera(), Offset).ShouldBeTrue("an ASCOM camera may have an offset beside its named gains");
    }

    /// <summary>The first press moves off the value in brackets, so it is seen to do something, and with Shift every value can be reached.</summary>
    [Fact]
    public void APressMovesOffWhatIsShownByTheCamerasRange()
    {
        CameraSettingsForm.Step(Camera(), Gain, up: true, fine: false, Reads(139)).Gain.ShouldBe(149);
        CameraSettingsForm.Step(Camera(), Gain, up: false, fine: true, Reads(139)).Gain.ShouldBe(138);
        CameraSettingsForm.Step(Camera("?gain=100"), Gain, up: true, fine: false, Reads(139)).Gain.ShouldBe(110);
        CameraSettingsForm.Step(Camera() with { Gain = 565 }, Gain, up: true, fine: false, Reads(139)).Gain.ShouldBe(570, "held in the camera's range");
        CameraSettingsForm.Step(Camera() with { Gain = 5 }, Gain, up: true, fine: false, Reads(5, max: 20)).Gain.ShouldBe(6, "a short range is walked by one");
        CameraSettingsForm.Step(Camera() with { Gain = 500 }, Gain, up: true, fine: false, Reads(500, max: 5000)).Gain.ShouldBe(600, "a long one by a hundred");
        CameraSettingsForm.Step(Camera() with { Offset = 10 }, Offset, up: true, fine: false, now: null).Offset.ShouldBe(20);
        CameraSettingsForm.Step(Camera(), Setpoint, up: false, fine: false, now: null).SetpointTempC.ShouldBe((sbyte)-11);
    }

    [Fact]
    public void AnOffsetIsHeldInTheRangeTheCameraSays()
    {
        var now = Reads(139) with { Offset = 95 };

        CameraSettingsForm.Step(Camera(), Offset, up: true, fine: false, now).Offset.ShouldBe(100);
        CameraSettingsForm.Type(Camera(), Offset, "700", now).Offset.ShouldBe(100);
    }

    [Fact]
    public void BelowTheLowestValueThereIsOnlyTheCamerasOwn()
    {
        var lowest = Camera() with { Gain = 0, Offset = 0 };

        CameraSettingsForm.Step(lowest, Gain, up: false, fine: false, now: null).Gain.ShouldBeNull();
        CameraSettingsForm.Step(lowest, Offset, up: false, fine: false, now: null).Offset.ShouldBeNull();
        CameraSettingsForm.CanStep(Camera(), Gain, up: false, now: null).ShouldBeFalse("nothing is below what is not set and not known");
        CameraSettingsForm.CanStep(Camera(), Gain, up: true, now: null).ShouldBeTrue();
        CameraSettingsForm.CanStep(Camera() with { SetpointTempC = -40 }, Setpoint, up: false, now: null).ShouldBeFalse();
    }

    [Theory]
    [InlineData("56", 56)]
    [InlineData(" 111 ", 111)]
    [InlineData("700", 570)]
    [InlineData("-5", 0)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("high", 139)]
    public void ATypedGainIsHeldInTheCamerasRangeAndAnEmptyFieldTakesItBack(string typed, int? gain)
        => CameraSettingsForm.Type(Camera() with { Gain = 139 }, Gain, typed, Reads(200)).Gain.ShouldBe(gain);

    [Theory]
    [InlineData("-20", -20)]
    [InlineData("-20 \u00b0C", -20)]
    [InlineData("5c", 5)]
    [InlineData("-300", -40)]
    [InlineData("", (int)PerOtaCameraSettings.DefaultSetpointTempC)]
    public void ATypedSetpointIsATemperature(string typed, int setpoint)
        => CameraSettingsForm.Type(Camera() with { SetpointTempC = -7 }, Setpoint, typed, now: null).SetpointTempC.ShouldBe((sbyte)setpoint);

    /// <summary>A connected camera that has no gain, or no offset, says so and offers nothing to press.</summary>
    [Theory]
    [InlineData(Gain, "This camera has no gain to set.")]
    [InlineData(Offset, "This camera has no offset to set.")]
    public void ACameraWithoutItSaysNone(CameraSettingKind kind, string hint)
    {
        var none = CameraSettingsForm.Show(Camera(), kind, default(CameraReading));

        none.ShouldBe(new ShownCameraSetting("None", hint, IsSet: false, CanChange: false));
    }

    /// <summary>An offset can be the place of a name in a list, as a gain can. It showed as the bare place.</summary>
    [Fact]
    public void AnOffsetOutOfAListGoesByItsName()
    {
        var now = Reads(139) with { Offset = 1, OffsetMax = 2, OffsetModes = ["Low", "Normal", "High"] };

        CameraSettingsForm.CanType(Camera(), Offset, now).ShouldBeFalse();
        CameraSettingsForm.Show(Camera(), Offset, now).Text.ShouldBe("(Normal)");
        CameraSettingsForm.Show(Camera() with { Offset = 2 }, Offset, now).Text.ShouldBe("High");
        CameraSettingsForm.Step(Camera(), Offset, up: true, fine: false, now).Offset.ShouldBe(2);
        CameraSettingsForm.CanStep(Camera() with { Offset = 2 }, Offset, up: true, now).ShouldBeFalse();
    }
}
