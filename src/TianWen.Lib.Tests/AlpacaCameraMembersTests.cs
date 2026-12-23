using System;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Alpaca;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What an Alpaca camera is set to by a name is sent as the name's place in the list that it gave at the connect.</summary>
public class AlpacaCameraMembersTests(ITestOutputHelper output)
{
    /// <summary>
    /// The node takes a mode in any case, and this driver knew it in one: a request for "fast" was answered with success and changed nothing. A mode the
    /// camera does not have changed nothing either, and darks were taken in the wrong one.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AReadoutModeIsMatchedByItsNameInAnyCaseAndAnotherIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubAlpacaServer { ["readoutmodes"] = """["Normal","Fast"]""" };
        ICameraDriver camera = new AlpacaCameraDriver(server.DeviceOf(DeviceType.Camera), new FakeExternal(output).BuildServiceProvider());
        await camera.ConnectAsync(ct);

        await camera.SetReadoutModeAsync("fast", ct);
        server.SentTo("readoutmode").ShouldHaveSingleItem().ShouldContain("ReadoutMode=1");

        (await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await camera.SetReadoutModeAsync("Faster", ct))).Message.ShouldContain("one of Normal, Fast");
        await camera.SetReadoutModeAsync(null, ct);
        server.SentTo("readoutmode").Length.ShouldBe(1);
    }
}
