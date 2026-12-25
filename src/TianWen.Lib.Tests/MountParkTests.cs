using Shouldly;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The one wait for a park of every caller but a run: a job of the node, the end of a polar alignment.</summary>
public class MountParkTests(ITestOutputHelper output)
{
    private async Task<(FakeMountDriver Mount, FakeTimeProviderWrapper Clock)> ConnectAsync(CancellationToken ct)
    {
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
        var mount = new FakeMountDriver(new FakeDevice(DeviceType.Mount, 1), new FakeExternal(output, clock).BuildServiceProvider());
        await mount.ConnectAsync(ct);
        return (mount, clock);
    }

    /// <summary>ASCOM has a driver say that the mount is parked before it says that it no longer slews, and there are drivers that say it as the mount sets out.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMountIsWaitedForUntilItIsParkedAndNoLongerSlews(bool saysParkedAsItSetsOut)
    {
        var ct = TestContext.Current.CancellationToken;
        var (mount, clock) = await ConnectAsync(ct);
        mount.SaysParkedAsItSetsOut = saysParkedAsItSetsOut;
        mount.ParkTakesPolls = 5;

        await MountPark.ParkAsync(mount, "The mount", clock, ct);

        mount.ParkTakesPolls.ShouldBe(0);
        (await mount.AtParkAsync(ct)).ShouldBeTrue();
    }

    /// <summary>One that somebody stopped on its way, or that never says that it is parked, was waited for five minutes.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AMountThatStandsAndDoesNotSayThatItIsParkedIsGivenUpSoon()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mount, clock) = await ConnectAsync(ct);
        mount.ParkTakesPolls = 5;
        mount.Parked = () => _ = clock.CreateTimer(_ => _ = mount.AbortSlewAsync(ct).AsTask(), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        var setOutAt = clock.GetUtcNow();

        var stopped = await Should.ThrowAsync<InvalidOperationException>(() => MountPark.ParkAsync(mount, "The mount", clock, ct).AsTask());

        stopped.Message.ShouldBe("The mount has stopped and does not say that it is parked. Check where it stands.");
        (clock.GetUtcNow() - setOutAt).ShouldBeLessThan(TimeSpan.FromMinutes(1));
    }

    [Fact(Timeout = 30_000)]
    public async Task AMountThatSlewsOnIsGivenUpAfterFiveMinutes()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mount, clock) = await ConnectAsync(ct);
        mount.ParkTakesPolls = int.MaxValue;
        var setOutAt = clock.GetUtcNow();

        var tooLong = await Should.ThrowAsync<TimeoutException>(() => MountPark.ParkAsync(mount, "The mount", clock, ct).AsTask());

        tooLong.Message.ShouldBe("The mount did not report itself parked within 5 minutes");
        (clock.GetUtcNow() - setOutAt).ShouldBeInRange(MountPark.LongestPark, MountPark.LongestPark + TimeSpan.FromSeconds(1));
    }
}
