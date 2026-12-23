using System;
using System.IO;
using System.Threading.Tasks;
using Shouldly;
using TianWen.DAL;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A native camera whose SDK refuses a control read faults it, as every driver does (<c>docs/architecture/driver-resilience.md</c>). It answered with the
/// neutral value: no gain, no temperature, a cooler that is off, none of which a retry can tell from the truth.
/// </summary>
[Collection("Devices")]
public class DALCameraUnansweredReadTests(ITestOutputHelper output)
{
    [Fact(Timeout = 30_000)]
    public async Task AControlTheSdkDoesNotAnswerForIsAFaultAndNoValue()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);
        (await camera.GetGainAsync(ct), await camera.GetOffsetAsync(ct), await camera.GetCCDTemperatureAsync(ct), await camera.GetCoolerOnAsync(ct))
            .ShouldBe(((short)40, 10, 20.0, false), "premise: the camera answers for each, with what a native camera is opened at");

        foreach (var control in (CMOSControlType[])[CMOSControlType.Gain, CMOSControlType.BlackLevel, CMOSControlType.TemperatureDeci, CMOSControlType.CoolerOn])
        {
            state.Controls.TryRemove(control, out _).ShouldBeTrue();
        }

        await ShouldFaultAsync(() => camera.GetGainAsync(ct), "gain");
        await ShouldFaultAsync(() => camera.GetOffsetAsync(ct), "offset");
        await ShouldFaultAsync(() => camera.GetCCDTemperatureAsync(ct), "sensor temperature");
        await ShouldFaultAsync(() => camera.GetCoolerOnAsync(ct), "cooler state");

        // Closed, it has not failed to answer: nobody asked it.
        await camera.DisconnectAsync(ct);
        (await camera.GetGainAsync(ct), await camera.GetOffsetAsync(ct), await camera.GetCCDTemperatureAsync(ct), await camera.GetCoolerOnAsync(ct))
            .ShouldBe((short.MinValue, int.MinValue, double.NaN, false));
        state.CallsWhileClosed.ShouldBe(0);

        async Task ShouldFaultAsync<T>(Func<ValueTask<T>> read, string what)
        {
            // The call itself throws nothing: its task faults.
            var asked = read();
            (await Should.ThrowAsync<IOException>(async () => await asked)).Message
                .ShouldBe($"Could not read the {what} of {camera.Name}: its SDK answered {CMOSErrorCode.InvalidControlType}");
        }
    }

    /// <summary>A gain outside the range the SDK names was answered, and is no gain: an unknown, and not asked for again.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AnAnswerOutsideTheRangeIsStillAnUnknown()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);

        state.Controls[CMOSControlType.Gain] = camera.GainMax + 1;
        state.Controls[CMOSControlType.BlackLevel] = camera.OffsetMin - 1;

        (await camera.GetGainAsync(ct), await camera.GetOffsetAsync(ct)).ShouldBe((short.MinValue, int.MinValue));
    }
}
