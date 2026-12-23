using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Devices.OpenPHD2;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The PHD2 driver with a PHD2 that is closed, hangs, comes back, or stands at another profile (<see cref="FakePhd2"/>). Most of these waited for ever, so
/// each has a time limit of its own.
/// </summary>
[Collection("Guider")]
public class OpenPHD2GuiderConnectionTests
{
    private const int Limit = 30_000;

    private readonly FakePhd2 _phd2 = new FakePhd2();
    private readonly FakeTimeProviderWrapper _clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The driver of a guider chosen in the equipment settings, by the profile it names there, or of PHD2 as it stands.</summary>
    private OpenPHD2GuiderDriver Driver(string? profileName = null)
    {
        var phd2 = new OpenPHD2GuiderDevice(DeviceType.Guider, OpenPHD2GuiderDevice.MakeDeviceId("localhost", 1), "PHD2");
        return Driver(profileName is null ? phd2 : phd2.WithProfile(profileName), _ => _phd2.AcceptAsync());
    }

    private OpenPHD2GuiderDriver Driver(OpenPHD2GuiderDevice device, Func<CancellationToken, Task<IUtf8TextBasedConnection>> accept)
    {
        var external = Substitute.For<IExternal>();
        external.ConnectGuiderAsync(Arg.Any<EndPoint>(), Arg.Any<CommunicationProtocol>(), Arg.Any<CancellationToken>())
            .Returns(call => accept(call.Arg<CancellationToken>()));
        return new OpenPHD2GuiderDriver(device, external, NullLogger.Instance, _clock);
    }

    private async Task<OpenPHD2GuiderDriver> ReadyAsync(string? profileName = null)
    {
        var driver = Driver(profileName);
        await driver.ConnectAsync(Token);
        await driver.ConnectEquipmentAsync(Token);
        return driver;
    }

    /// <summary>Closes PHD2 and waits until the driver has heard of it.</summary>
    private async Task<string> QuitAsync(OpenPHD2GuiderDriver driver)
    {
        var told = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.GuidingErrorEvent += (_, e) => told.TrySetResult(e.Message);
        _phd2.Quit();
        return await told.Task.WaitAsync(Token);
    }

    [Fact(Timeout = Limit)]
    public async Task APhd2ThatWasClosedIsNotConnectedAndSaysSo()
    {
        await using var driver = await ReadyAsync();
        driver.Connected.ShouldBeTrue();

        (await QuitAsync(driver)).ShouldBe("PHD2 on localhost closed the connection");

        driver.Connected.ShouldBeFalse("the socket still says that it is connected");
        await Should.ThrowAsync<GuiderException>(async () => await driver.IsGuidingAsync(Token));
        await Should.ThrowAsync<GuiderException>(async () => await driver.StopCaptureAsync(TimeSpan.FromSeconds(5), Token));
        await Should.ThrowAsync<GuiderException>(async () => await driver.ExposureTimeAsync(Token));
    }

    [Fact(Timeout = Limit)]
    public async Task ARequestPhd2DoesNotAnswerEndsAndPhd2IsGone()
    {
        await using var driver = await ReadyAsync();
        await driver.GuideAsync(0.5, 10, 50, Token);
        _phd2.SettleDone();
        (await driver.ExposureTimeAsync(Token)).ShouldBe(TimeSpan.FromSeconds(2));
        (await driver.IsGuidingAsync(Token)).ShouldBeTrue();

        var hung = _phd2.Hang();
        var asked = driver.ExposureTimeAsync(Token).AsTask();
        await hung.Asked;
        _clock.Advance(OpenPHD2GuiderDriver.ReplyTimeout);

        (await Should.ThrowAsync<GuiderException>(asked)).Message.ShouldBe("PHD2 on localhost did not answer 'get_exposure' within 30 s");
        driver.Connected.ShouldBeFalse();
        await Should.ThrowAsync<GuiderException>(async () => await driver.IsGuidingAsync(Token)); // it said "Guiding" last
    }

    [Fact(Timeout = Limit)]
    public async Task APhd2ThatHangsIsNotConnected()
    {
        await using var driver = Driver();
        var hung = _phd2.Hang();
        var connect = driver.ConnectAsync(Token).AsTask();
        await hung.Asked;
        _clock.Advance(OpenPHD2GuiderDriver.ReplyTimeout);

        (await Should.ThrowAsync<GuiderException>(connect)).Message.ShouldContain("PHD2 on localhost did not answer");
        driver.Connected.ShouldBeFalse();
    }

    [Fact(Timeout = Limit)]
    public async Task APhd2ThatDoesNotRunSaysWhatToDo()
    {
        await using var driver = Driver();
        _phd2.Quit();

        (await Should.ThrowAsync<GuiderException>(async () => await driver.ConnectAsync(Token))).Message.ShouldBe(
            "PHD2 on localhost takes no connection. Start PHD2, and check that \"Enable Server\" in its Tools menu is ticked.");
        await driver.DiscoverAsync(Token); // which finds none, and that is no error
    }

    [Fact(Timeout = Limit)]
    public async Task AComputerThatDoesNotAnswerIsGivenUp()
    {
        var reaching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var driver = Driver(new OpenPHD2GuiderDevice(new Uri("guider://OpenPHD2GuiderDevice/obs/2#PHD2")), async token =>
        {
            reaching.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("nobody is there");
        });
        var connect = driver.ConnectAsync(Token).AsTask();
        await reaching.Task;
        _clock.Advance(OpenPHD2GuiderDriver.ReplyTimeout);

        (await Should.ThrowAsync<GuiderException>(connect)).Message.ShouldBe("PHD2 instance 2 on obs cannot be reached: nothing answered within 30 s");
        driver.Connected.ShouldBeFalse();
    }

    [Fact(Timeout = Limit)]
    public async Task ADiscoveryIsNotHeldUpByAPhd2ThatHangs()
    {
        await using var driver = Driver();
        var hung = _phd2.Hang();
        var discovery = driver.DiscoverAsync(Token).AsTask();
        await hung.Asked;
        _clock.Advance(OpenPHD2GuiderDriver.ReplyTimeout);

        await discovery;
        driver.RegisteredDevices(DeviceType.Guider).ShouldBeEmpty();
    }

    [Fact(Timeout = Limit)]
    public async Task ConnectingTheEquipmentMayTakeLongerAndARequestBesideItWaits()
    {
        await using var driver = Driver();
        await driver.ConnectAsync(Token);
        var connecting = _phd2.Hold("set_connected");
        var connect = driver.ConnectEquipmentAsync(Token).AsTask();
        await connecting.Asked;
        var exposure = driver.ExposureTimeAsync(Token).AsTask();

        _clock.Advance(OpenPHD2GuiderDriver.EquipmentTimeout - TimeSpan.FromSeconds(1));
        connect.IsCompleted.ShouldBeFalse();
        exposure.IsCompleted.ShouldBeFalse("it has not had its turn, so nothing has gone unanswered");
        _phd2.Requests.ShouldNotContain("get_exposure");

        _phd2.Release("set_connected");
        await connect;
        (await exposure).ShouldBe(TimeSpan.FromSeconds(2));
        driver.Connected.ShouldBeTrue();
    }

    [Fact(Timeout = Limit)]
    public async Task ARequestThatIsNotTakenIsAGuidersFault()
    {
        // As a write that fails: the reader has not found out yet.
        var connection = Substitute.For<IUtf8TextBasedConnection>();
        connection.IsConnected.Returns(true);
        connection.ReadLineAsync(Arg.Any<CancellationToken>()).Returns(_ => new ValueTask<string?>(new TaskCompletionSource<string?>().Task));
        connection.WriteLineAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<bool>(new IOException("the connection was aborted")));
        await using var driver = Driver(new OpenPHD2GuiderDevice(new Uri("guider://OpenPHD2GuiderDevice/localhost/1#PHD2")), _ => Task.FromResult(connection));

        (await Should.ThrowAsync<GuiderException>(async () => await driver.ConnectAsync(Token))).Message.ShouldContain("the connection was aborted");
        driver.Connected.ShouldBeFalse();
    }

    [Fact(Timeout = Limit)]
    public async Task APhd2ThatWasStartedAgainGetsItsEquipmentConnected()
    {
        await using var driver = await ReadyAsync();
        await QuitAsync(driver);
        _phd2.Start();
        _phd2.EquipmentConnected.ShouldBeFalse();

        await driver.ConnectAsync(Token);

        _phd2.EquipmentConnected.ShouldBeTrue("a start of the guiding is refused without it");
        await driver.GuideAsync(0.5, 10, 50, Token);
    }

    [Fact(Timeout = Limit)]
    public async Task WithoutItsEquipmentANewConnectionIsNone()
    {
        await using var driver = await ReadyAsync();
        await QuitAsync(driver);
        _phd2.Start();
        _phd2.EquipmentFailure = "equipment failed to connect: camera";

        (await Should.ThrowAsync<GuiderException>(async () => await driver.ConnectAsync(Token))).Message.ShouldBe("equipment failed to connect: camera");
        driver.Connected.ShouldBeFalse("it would pass for ready, and nobody would ask for the camera again");

        _phd2.EquipmentFailure = null;
        await driver.ConnectAsync(Token);
        _phd2.EquipmentConnected.ShouldBeTrue();
    }

    [Fact(Timeout = Limit)]
    public async Task AGuiderThatWasDisconnectedOnPurposeLeavesTheEquipmentAlone()
    {
        await using var driver = await ReadyAsync();
        await driver.DisconnectAsync(Token);
        driver.Connected.ShouldBeFalse();
        var before = _phd2.Requests.Length;

        await driver.ConnectAsync(Token);

        _phd2.Requests[before..].ShouldBe(["get_app_state"]);
    }

    [Fact(Timeout = Limit)]
    public async Task TwoConnectsAtOnceAreOne()
    {
        await using var driver = Driver();
        var asked = _phd2.Hold("get_app_state");
        var first = driver.ConnectAsync(Token).AsTask();
        await asked.Asked;
        var second = driver.ConnectAsync(Token).AsTask();
        second.IsCompleted.ShouldBeFalse("nobody knows yet whether PHD2 is there");
        _phd2.Release("get_app_state");

        await first;
        await second;
        driver.Connected.ShouldBeTrue();
        _phd2.Requests.ShouldBe(["get_app_state"]);
    }

    [Fact(Timeout = Limit)]
    public async Task WhatPhd2DoesIsKnownOnceItIsConnected()
    {
        _phd2.Loop();
        await using var driver = Driver();
        await driver.ConnectAsync(Token);

        (await driver.IsLoopingAsync(Token)).ShouldBeTrue();
    }

    [Fact(Timeout = Limit)]
    public async Task WhatPhd2DidBeforeItWasClosedIsForgotten()
    {
        await using var driver = await ReadyAsync();
        await driver.GuideAsync(0.5, 10, 50, Token);
        _phd2.SettleDone();
        await driver.ExposureTimeAsync(Token); // its answer comes after all PHD2 has said before
        (await driver.IsGuidingAsync(Token)).ShouldBeTrue("premise");
        await QuitAsync(driver);
        _phd2.Start();
        _phd2.Greets = false;

        await driver.ConnectAsync(Token);

        (await driver.IsGuidingAsync(Token)).ShouldBeFalse("the run would take unguided lights");
    }

    [Fact(Timeout = Limit)]
    public async Task APhd2ThatSpeaksBeforeItAnswersStartsGuiding()
    {
        await using var driver = await ReadyAsync();
        _phd2.Loop();

        await driver.GuideAsync(0.5, 10, 50, Token);
        _phd2.SettleDone();
        await driver.ExposureTimeAsync(Token); // what it said before is read by then

        (await driver.IsSettlingAsync(Token)).ShouldBeFalse();
        (await driver.IsGuidingAsync(Token)).ShouldBeTrue();
    }

    [Fact(Timeout = Limit)]
    public async Task AStartThatWasGivenUpDoesNotRefuseTheNextOne()
    {
        await using var driver = await ReadyAsync();
        var errors = 0;
        driver.GuidingErrorEvent += (_, _) => errors++;
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var held = _phd2.Hold("guide");
        var start = driver.GuideAsync(0.5, 10, 50, abort.Token).AsTask();
        await held.Asked;
        await abort.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(start);
        errors.ShouldBe(0, "whoever cancels knows");

        _phd2.Release("guide");
        await driver.GuideAsync(0.5, 10, 50, Token);
        _phd2.Requests.Count(r => r is "guide").ShouldBe(2);
    }

    [Fact(Timeout = Limit)]
    public async Task ANewConnectionForgetsTheSettlingOfTheLastOne()
    {
        await using var driver = await ReadyAsync();
        await driver.GuideAsync(0.5, 10, 50, Token);
        (await driver.IsSettlingAsync(Token)).ShouldBeTrue();
        await QuitAsync(driver); // it settles for good
        _phd2.Start();

        await driver.ConnectAsync(Token);

        (await driver.IsSettlingAsync(Token)).ShouldBeFalse();
        (await driver.IsGuidingAsync(Token)).ShouldBeFalse();
        await driver.GuideAsync(0.5, 10, 50, Token);
    }

    [Fact(Timeout = Limit)]
    public async Task AnEventThatCannotBeReadCostsThatEventAlone()
    {
        await using var driver = await ReadyAsync();
        var told = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.GuidingErrorEvent += (_, e) => told.TrySetResult(e.Message);

        _phd2.Say("""{"Event":"StarLost","Frame":43}""");
        (await told.Task.WaitAsync(Token)).ShouldContain("StarLost");

        driver.Connected.ShouldBeTrue();
        (await driver.ExposureTimeAsync(Token)).ShouldBe(TimeSpan.FromSeconds(2));
    }

    [Fact(Timeout = Limit)]
    public async Task TheProfileChosenInTheSettingsIsTheOnePhd2GuidesWith()
    {
        await using var driver = await ReadyAsync("My Equipment");

        _phd2.ProfileId.ShouldBe(2);
        _phd2.EquipmentConnected.ShouldBeTrue();
        (await driver.GetActiveProfileNameAsync(Token)).ShouldBe("My Equipment");
    }

    [Fact(Timeout = Limit)]
    public async Task AChosenProfileTakesTheEquipmentOfTheOneBefore()
    {
        await using (var other = await ReadyAsync())
        {
            await other.GuideAsync(0.5, 10, 50, Token);
        }
        _phd2.EquipmentConnected.ShouldBeTrue();
        _phd2.AppState.ShouldBe("Guiding");

        await using var driver = await ReadyAsync("Rig #2");

        _phd2.ProfileId.ShouldBe(5);
        _phd2.EquipmentConnected.ShouldBeTrue();
        _phd2.AppState.ShouldBe("Stopped");
    }

    [Fact(Timeout = Limit)]
    public async Task WithTheChosenProfileInPlaceNothingIsStopped()
    {
        _phd2.ProfileId = 2;
        await using var driver = await ReadyAsync("My Equipment");

        _phd2.Requests.ShouldBe(["get_app_state", "get_profile", "set_connected"]);
    }

    [Fact(Timeout = Limit)]
    public async Task WithoutAChosenProfileItIsTheOneChosenInPhd2()
    {
        await using var driver = await ReadyAsync();
        _phd2.ProfileId.ShouldBe(1);
        await QuitAsync(driver);
        _phd2.Start();
        _phd2.ProfileId = 2; // chosen there meanwhile

        await driver.ConnectAsync(Token);

        _phd2.ProfileId.ShouldBe(2);
        _phd2.EquipmentConnected.ShouldBeTrue();
    }

    [Fact(Timeout = Limit)]
    public async Task AProfilePhd2DoesNotHaveIsSaid()
    {
        await using var driver = Driver("Old rig");
        await driver.ConnectAsync(Token);

        (await Should.ThrowAsync<GuiderException>(async () => await driver.ConnectEquipmentAsync(Token))).Message.ShouldBe(
            "PHD2 on localhost has no profile named \"Old rig\". Choose another guider in the Equipment tab, or give the profile that name in PHD2.");
        _phd2.ProfileId.ShouldBe(1);
        _phd2.EquipmentConnected.ShouldBeFalse();
    }

    [Fact(Timeout = Limit)]
    public async Task StartingToGuideWithAGuiderThatIsGoneFailsOnce()
    {
        await using var driver = await ReadyAsync();
        await QuitAsync(driver);
        var before = _clock.GetUtcNow();

        (await ((IGuider)driver).StartGuidingLoopAsync(3, Token)).ShouldBeFalse();

        _clock.GetUtcNow().ShouldBe(before, "nothing in there connects it again, so there is nothing to wait for");
    }

    /// <summary>
    /// From the answer to a start until it has settled nobody asks PHD2 anything. One that hung then was waited for by what it had said last, 1,000 times ten
    /// seconds, over a mount that tracks on.
    /// </summary>
    [Fact(Timeout = Limit)]
    public async Task APhd2ThatHangsWhileItSettlesIsGivenUp()
    {
        await using var driver = await ReadyAsync();
        var hung = new TaskCompletionSource<(FakePhd2.HeldRequest Request, DateTimeOffset Since)>(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.GuiderStateChangedEvent += (_, e) =>
        {
            if (e.Event is "SettleBegin")
            {
                hung.TrySetResult((_phd2.Hang(), _clock.GetUtcNow()));
            }
        };

        var start = ((IGuider)driver).StartGuidingLoopAsync(3, Token).AsTask();
        var (request, since) = await hung.Task;
        await request.Asked;
        _clock.Advance(OpenPHD2GuiderDriver.ReplyTimeout);

        (await start).ShouldBeFalse();
        driver.Connected.ShouldBeFalse();
        (_clock.GetUtcNow() - since).ShouldBeLessThan(3 * OpenPHD2GuiderDriver.ReplyTimeout);
    }

    /// <summary>What PHD2 said last stands for what it does while it goes on talking, and is asked for anew when it does not.</summary>
    [Fact(Timeout = Limit)]
    public async Task APhd2ThatFallsSilentIsAskedWhatItDoes()
    {
        await using var driver = await ReadyAsync();
        await driver.GuideAsync(0.5, 10, 50, Token);
        _phd2.SettleDone();
        await driver.ExposureTimeAsync(Token); // what it said before is read by then
        _phd2.StopWithoutAWord();
        var requests = _phd2.Requests.Length;

        _clock.Advance(OpenPHD2GuiderDriver.ReplyTimeout - TimeSpan.FromSeconds(1));
        (await driver.IsGuidingAsync(Token)).ShouldBeTrue();
        _phd2.Requests.Length.ShouldBe(requests, "it was heard a moment ago");

        _clock.Advance(TimeSpan.FromSeconds(1));
        (await driver.IsGuidingAsync(Token)).ShouldBeFalse();
        (await driver.GetStatusAsync(Token)).AppState.ShouldBe("Stopped");
        _phd2.Requests.Length.ShouldBe(requests + 1, "once per silence, not at every look");
    }

    [Fact(Timeout = Limit)]
    public async Task AStartPhd2RefusesIsTriedAgainAfterAPause()
    {
        await using var driver = await ReadyAsync();
        _phd2.GuideRefusals = 1;
        var askedAt = new List<DateTimeOffset>();
        _phd2.RequestTaken += method =>
        {
            if (method is "guide")
            {
                askedAt.Add(_clock.GetUtcNow());
            }
        };
        driver.GuiderStateChangedEvent += (_, e) =>
        {
            if (e.Event is "SettleBegin")
            {
                _phd2.SettleDone();
            }
        };

        (await ((IGuider)driver).StartGuidingLoopAsync(3, Token)).ShouldBeTrue();

        askedAt.Count.ShouldBe(2);
        (askedAt[1] - askedAt[0]).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(10));
    }

    /// <summary>PHD2 says that it goes on, not what it does then, and the next guide step is an exposure away: a run took it for paused and started it anew.</summary>
    [Fact(Timeout = Limit)]
    public async Task AGuiderThatGoesOnAfterAPauseIsGuidingAtOnce()
    {
        await using var driver = await ReadyAsync();
        await driver.GuideAsync(0.5, 10, 50, Token);
        _phd2.SettleDone();
        await driver.PauseAsync(Token);
        (await driver.IsGuidingAsync(Token)).ShouldBeFalse();

        await driver.UnpauseAsync(Token);

        (await driver.IsGuidingAsync(Token)).ShouldBeTrue();
    }

    [Fact(Timeout = Limit)]
    public async Task ANewCalibrationIsAskedForUntilPhd2TakesTheStart()
    {
        await using var driver = await ReadyAsync();
        await driver.ClearCalibrationAsync(Token);
        _phd2.GuideRefusals = 1;

        await Should.ThrowAsync<GuiderException>(async () => await driver.GuideAsync(0.5, 10, 50, Token));
        await driver.GuideAsync(0.5, 10, 50, Token);
        _phd2.SettleDone();
        await driver.StopCaptureAsync(TimeSpan.FromSeconds(5), Token);
        await driver.GuideAsync(0.5, 10, 50, Token);

        _phd2.Recalibrations.ShouldBe([true, false]);
    }

    [Fact(Timeout = Limit)]
    public async Task ADriverThatWasDisposedOfHasNothingToDisconnect()
    {
        var driver = await ReadyAsync();
        driver.Dispose();

        await driver.DisposeAsync();
        await driver.DisconnectAsync(Token);
        driver.Connected.ShouldBeFalse();
    }
}
