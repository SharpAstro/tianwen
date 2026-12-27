using Shouldly;
using System;
using System.Collections.Specialized;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A wait for a slew that is cancelled, as by a run that somebody stops, aborts the slew. It gave the abort the token that had just been cancelled, with which no
/// driver does anything, and the mount slewed on with nobody waiting for it.
/// </summary>
public class CancelledSlewWaitTests(ITestOutputHelper output)
{
    /// <param name="port">The simulated mount, each driven by the driver of a real one.</param>
    /// <param name="isInThePoll">Cancelled during what the caller does at each look; else while the wait sleeps until the next one.</param>
    [Theory(Timeout = 30_000)]
    [InlineData("SkyWatcher", true)]
    [InlineData("SkyWatcher", false)]
    [InlineData("LX200", true)]
    [InlineData("LX200", false)]
    public async Task ACancelledWaitStopsTheMount(string port, bool isInThePoll)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero));
        var device = new FakeDevice(DeviceType.Mount, 1, new NameValueCollection
        {
            { "latitude", "48.2" },
            { "longitude", "16.3" },
            { "port", port },
        });
        var mount = new Mount(device, new FakeExternal(output, clock).BuildServiceProvider()).Driver;
        await mount.ConnectAsync(ct);
        await mount.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await mount.GetSiderealTimeAsync(ct) - 2), 10, ct);
        (await mount.IsSlewingAsync(ct)).ShouldBeTrue("premise: it is on its way");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The sleep between two looks is then ended by the cancel alone.
        clock.ExternalTimePump = true;
        var wait = mount.WaitForSlewCompleteAsync(async _ =>
        {
            if (isInThePoll)
            {
                await cancel.CancelAsync();
            }
        }, cancel.Token).AsTask();
        if (!isInThePoll)
        {
            await clock.WaitForFirstWaiterAsync(wait, ct);
            wait.IsCompleted.ShouldBeFalse("premise: it waits");
            await cancel.CancelAsync();
        }

        (await wait).ShouldBeFalse("the mount did not get there");
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("nobody wants it there any more");
    }

    /// <summary>The stop goes out where replies are lost, all three of the read that asks whether it still slews, and again where the first one fails.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ACancelledWaitStopsAMountThatLosesReplies()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero));
        var device = new FakeDevice(DeviceType.Mount, 1, new NameValueCollection
        {
            { "latitude", "48.2" },
            { "longitude", "16.3" },
            { "port", "LX200" },
        });
        var lossy = new LosesTheFirstStop(device, new FakeExternal(output, clock).BuildServiceProvider());
        IMountDriver mount = lossy;
        await mount.ConnectAsync(ct);
        var port = lossy.SerialDevice.ShouldNotBeNull();
        await mount.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await mount.GetSiderealTimeAsync(ct) - 2), 10, ct);
        (await mount.IsSlewingAsync(ct)).ShouldBeTrue("premise: it is on its way");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var arrived = await mount.WaitForSlewCompleteAsync(async _ =>
        {
            port.RepliesToLose = 3;
            await cancel.CancelAsync();
        }, cancel.Token);

        arrived.ShouldBeFalse("the mount did not get there");
        port.RepliesToLose.ShouldBe(0, "premise: the replies were lost");
        lossy.IsStopLost.ShouldBeTrue("premise: so was a stop");
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("nobody wants it there any more");
    }

    private sealed class LosesTheFirstStop(FakeDevice device, IServiceProvider services) : FakeMeadeLX200ProtocolMountDriver(device, services), IMountDriver
    {
        internal bool IsStopLost { get; private set; }

        async ValueTask IMountDriver.AbortSlewAsync(CancellationToken cancellationToken)
        {
            if (!IsStopLost)
            {
                IsStopLost = true;
                throw new IOException("The stop did not go out (test seam)");
            }
            await AbortSlewAsync(cancellationToken);
        }
    }
}
