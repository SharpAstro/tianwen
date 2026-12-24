using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What a mount is told at its limit where a command does not go as it should. What comes before it, on mounts that turn, is in
/// <see cref="SessionMountLimitTests"/> and <see cref="MountLimitWatcherTests"/>.
/// </summary>
public class MountLimitActionTests
{
    private static MountLimitVerdict PastTheMeridian(MountLimitResponse response) => new MountLimitVerdict(MountLimitKind.Meridian, response, ExceededBy: 5);

    private static IMountDriver AMountThatTracks()
    {
        var mount = Substitute.For<IMountDriver>();
        mount.TimeProvider.Returns(new FakeTimeProviderWrapper());
        mount.Logger.Returns(NullLogger.Instance);
        mount.Connected.Returns(true);
        mount.CanSetTracking.Returns(true);
        mount.CanPark.Returns(true);
        return mount;
    }

    /// <summary>A goto runs out for a second or two after it was ended, and an LX200 refuses a word about its tracking until it stands.</summary>
    [Fact]
    public async Task TheTrackingIsStoppedOnceTheGotoHasRunOut()
    {
        var mount = AMountThatTracks();
        var looksLeft = 3;
        var tracks = true;
        mount.IsSlewingAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(looksLeft-- > 0));
        mount.SetTrackingAsync(false, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (looksLeft >= 0)
            {
                return ValueTask.FromException(new InvalidOperationException("Cannot set tracking=False while slewing"));
            }
            tracks = false;
            return ValueTask.CompletedTask;
        });

        var done = await MountLimitAction.CarryOutAsync(
            mount, PastTheMeridian(MountLimitResponse.StopTracking), isSlewing: true, NullLogger.Instance, TestContext.Current.CancellationToken);

        done.ShouldBeTrue();
        tracks.ShouldBeFalse();
        await mount.Received(1).AbortSlewAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>A mount that has stopped and does not park is done with: it stands, and nobody sends it on its way again.</summary>
    [Fact]
    public async Task AParkThatFailsLeavesAStoppedMountWhichIsNotToldAgain()
    {
        var mount = AMountThatTracks();
        mount.ParkAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromException(new IOException("no answer")));

        var done = await MountLimitAction.CarryOutAsync(
            mount, PastTheMeridian(MountLimitResponse.Park), isSlewing: false, NullLogger.Instance, TestContext.Current.CancellationToken);

        done.ShouldBeTrue();
        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
    }

    /// <summary>A mount that did not take the stop still turns: it is told again, and is not sent across a path nothing has checked meanwhile.</summary>
    [Fact]
    public async Task AMountThatDidNotStopIsToldAgainAndIsNotParkedMeanwhile()
    {
        var mount = AMountThatTracks();
        mount.SetTrackingAsync(false, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromException(new IOException("no answer")));

        var done = await MountLimitAction.CarryOutAsync(
            mount, PastTheMeridian(MountLimitResponse.Park), isSlewing: false, NullLogger.Instance, TestContext.Current.CancellationToken);

        done.ShouldBeFalse();
        await mount.DidNotReceive().ParkAsync(Arg.Any<CancellationToken>());
    }
}
