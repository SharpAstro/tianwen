using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using TianWen.DAL;
using TianWen.Lib.Devices;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What a camera is asked about its gain and its offset (<see cref="CameraGainExtensions"/>): whether it has one, which values it takes, and what
/// it reads, where an unknown is null and never a number.
/// </summary>
[Collection("Devices")]
public class CameraGainTests(ITestOutputHelper output)
{
    /// <summary>
    /// A ZWO's, a QHY's, a Player One's. Its driver answered that it takes neither a number nor a name for its gain, so the Preview had no gain to
    /// set and rough focus never raised it, and that its offset is a name, out of a list that throws.
    /// </summary>
    [Fact]
    public async Task ANativeCameraTakesANumberForItsGainAndForItsOffset()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);

        (camera.UsesGainValue, camera.UsesGainMode).ShouldBe((true, false));
        (camera.UsesOffsetValue, camera.UsesOffsetMode).ShouldBe((true, false));
        (camera.GainMin, camera.GainMax, camera.OffsetMin, camera.OffsetMax).ShouldBe(((short)0, (short)100, 0, 100));

        await camera.SetGainAsync(56, ct);
        await camera.SetOffsetAsync(9, ct);

        (state.Controls[CMOSControlType.Gain], state.Controls[CMOSControlType.BlackLevel]).ShouldBe((56, 9));
        (await camera.ReadGainAsync(ct), await camera.ReadOffsetAsync(ct)).ShouldBe((56, 9));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(570, true)]
    [InlineData(571, false)]
    public void ANumberIsTakenInTheCamerasRange(int value, bool taken)
    {
        var camera = Camera(gain: 139, offset: 21);

        camera.GainRefusal(value).ShouldBe(taken ? null : "Cam takes a gain between 0 and 570");
        camera.OffsetRefusal(value).ShouldBe(taken ? null : "Cam takes an offset between 0 and 570");
        camera.GainRefusal(value, "telescope 2's camera").ShouldBe(taken ? null : "telescope 2's camera takes a gain between 0 and 570");
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void ANameIsTakenByItsPlaceInTheList(int value, bool taken)
    {
        var camera = Substitute.For<ICameraDriver>();
        camera.Name.Returns("Canon");
        camera.UsesGainMode.Returns(true);
        camera.Gains.Returns(["ISO 100", "ISO 200", "ISO 400"]);

        camera.HasGain.ShouldBeTrue();
        camera.GainRefusal(value).ShouldBe(taken ? null : "Canon takes a gain mode between 0 and 2");
        camera.HasOffset.ShouldBeFalse();
        camera.OffsetRefusal(value).ShouldBe("Canon has no offset to set");
    }

    /// <summary>A camera that cannot say answers the lowest number there is, which was shown, sent on and written down as its gain.</summary>
    [Fact]
    public async Task WhatACameraCannotSayIsUnknownAndNoNumber()
    {
        var ct = TestContext.Current.CancellationToken;

        var mute = Camera(gain: short.MinValue, offset: int.MinValue);
        (await mute.ReadGainAsync(ct), await mute.ReadOffsetAsync(ct)).ShouldBe(((int?)null, (int?)null));

        var speaking = Camera(gain: 0, offset: 0);
        (await speaking.ReadGainAsync(ct), await speaking.ReadOffsetAsync(ct)).ShouldBe(((int?)0, (int?)0));
    }

    [Fact]
    public async Task ACameraWithoutAGainIsNotAskedForIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = Substitute.For<ICameraDriver>();
        camera.Name.Returns("Cam");

        (await camera.ReadGainAsync(ct)).ShouldBeNull();
        (await camera.ReadOffsetAsync(ct)).ShouldBeNull();
        camera.GainRefusal(0).ShouldBe("Cam has no gain to set");

        await camera.DidNotReceive().GetGainAsync(Arg.Any<CancellationToken>());
        await camera.DidNotReceive().GetOffsetAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("Camera://FakeDevice/FakeCamera1?gain=150&offset=25#Camera", 150, 25)]
    [InlineData("Camera://FakeDevice/FakeCamera1?gain=0#Camera", 0, null)]
    [InlineData("Camera://FakeDevice/FakeCamera1?gain=&offset=x#Camera", null, null)]
    [InlineData("Camera://FakeDevice/FakeCamera1#Camera", null, null)]
    public void TheProfileKeepsAGainAndAnOffsetOnTheCamerasAddress(string address, int? gain, int? offset)
        => (new Uri(address).ProfileGain, new Uri(address).ProfileOffset).ShouldBe((gain, offset));

    /// <summary>A camera called "Cam" that takes 0 to 570 for both.</summary>
    private static ICameraDriver Camera(short gain, int offset)
    {
        var camera = Substitute.For<ICameraDriver>();
        camera.Name.Returns("Cam");
        camera.UsesGainValue.Returns(true);
        camera.GainMin.Returns((short)0);
        camera.GainMax.Returns((short)570);
        camera.GetGainAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(gain));
        camera.UsesOffsetValue.Returns(true);
        camera.OffsetMin.Returns(0);
        camera.OffsetMax.Returns(570);
        camera.GetOffsetAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(offset));
        return camera;
    }
}
