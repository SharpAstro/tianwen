using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Hosting;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.RemoteClient;
using Xunit;
using static TianWen.Lib.Tests.Functional.NodeWait;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// Moving a focuser, a filter wheel or a mount through the node, with no session running (P2 part 4 of
/// docs/plans/hardware-in-the-server.md, #929): a move is a job that ends when the device has settled, a second move
/// is refused rather than joined, a stop ends the job it stops, a goto is the GUI's own (<c>MountGoto</c>), and the
/// session-scoped routes from before the device plane now reach a device with no session at all.
/// </summary>
[Collection("Hosting")]
public class MotionOperationTests(ITestOutputHelper outputHelper) : IAsyncLifetime
{
    private NodeHarness _node = null!;

    public async ValueTask InitializeAsync() => _node = await NodeHarness.StartAsync(outputHelper, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

    private IDeviceHub Hub => _node.App.Services.GetRequiredService<IDeviceHub>();

    private TianWenNodeClient Client => NodeTestClients.ClientOf(_node.Client);

    // The fake mount's own site, so the profile's transform and the mount's sidereal time agree.
    private static readonly FakeDevice Mount = new FakeDevice(DeviceType.Mount, 1);
    private static readonly FakeDevice Focuser = new FakeDevice(DeviceType.Focuser, 1);
    private static readonly FakeDevice Wheel = new FakeDevice(DeviceType.FilterWheel, 1);

    /// <summary>An active profile naming the fake mount, focuser and wheel, at the fake mount's site.</summary>
    private async Task ActiveRigAsync(CancellationToken ct)
    {
        var ota = new OTAData("Motion OTA", 400, new FakeDevice(DeviceType.Camera, 1).DeviceUri, null, Focuser.DeviceUri, Wheel.DeviceUri, null, null);
        var profile = new Profile(Guid.NewGuid(), "Motion rig",
            new ProfileData(Mount.DeviceUri, NoneDevice.Instance.DeviceUri, [ota], SiteLatitude: 48.2, SiteLongitude: 16.3));
        await profile.SaveAsync(_node.App.Services.GetRequiredService<IExternal>(), ct);
        await _node.App.Services.GetRequiredService<IHostedSession>().SetActiveProfileAsync(profile.ProfileId, ct);
    }

    private Task<JobDto> UntilEndedAsync(string id, CancellationToken ct) =>
        UntilAsync<JobDto>($"job {id} to end", async token =>
        {
            var job = (await Client.GetJobAsync(id, token)).Value;
            return (job is { State: not JobState.Running } ? job : null, job is null ? "not found" : $"{job.State}: {job.Step}");
        }, ct);

    [Fact(Timeout = 60_000)]
    public async Task AFocuserMovesToAPositionAndByStepsAsJobsThatEndWhenItHasStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var focuser = (IFocuserDriver)await Hub.ConnectAsync(Focuser, ct);
        var start = await focuser.GetPositionAsync(ct);

        var to = (await Client.MoveFocuserAsync(new FocuserMoveRequestDto { DeviceUri = Focuser.DeviceUri.ToString(), Position = start + 200 }, ct)).Value.ShouldNotBeNull();
        (await UntilEndedAsync(to.Id, ct)).State.ShouldBe(JobState.Succeeded);
        (await focuser.GetPositionAsync(ct)).ShouldBe(start + 200);
        (await focuser.GetIsMovingAsync(ct)).ShouldBeFalse("the job ends when the focuser has stopped");

        var by = (await Client.MoveFocuserAsync(new FocuserMoveRequestDto { DeviceUri = Focuser.DeviceUri.ToString(), Steps = -100 }, ct)).Value.ShouldNotBeNull();
        (await UntilEndedAsync(by.Id, ct)).State.ShouldBe(JobState.Succeeded);
        (await focuser.GetPositionAsync(ct)).ShouldBe(start + 100);

        (await Client.MoveFocuserAsync(new FocuserMoveRequestDto { DeviceUri = Focuser.DeviceUri.ToString() }, ct)).StatusCode.ShouldBe(400);
        (await Client.MoveFocuserAsync(new FocuserMoveRequestDto { DeviceUri = Focuser.DeviceUri.ToString(), Position = 1, Steps = 1 }, ct)).StatusCode.ShouldBe(400);
        (await Client.MoveFocuserAsync(new FocuserMoveRequestDto { DeviceUri = Focuser.DeviceUri.ToString(), Position = focuser.MaxStep + 1 }, ct)).StatusCode.ShouldBe(400);
    }

    // The fake walks 200 steps a second, so a move to the far end of its travel holds the focuser for seconds.
    [Fact(Timeout = 60_000)]
    public async Task ASecondMoveIsRefusedAndAStopEndsTheFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var focuser = (IFocuserDriver)await Hub.ConnectAsync(Focuser, ct);
        var start = await focuser.GetPositionAsync(ct);
        var target = start > focuser.MaxStep / 2 ? 0 : focuser.MaxStep;
        Math.Abs(target - start).ShouldBeGreaterThanOrEqualTo(600, $"a move long enough to catch in flight, from {start} in 0..{focuser.MaxStep}");

        var started = await Client.MoveFocuserAsync(new FocuserMoveRequestDto { DeviceUri = Focuser.DeviceUri.ToString(), Position = target }, ct);
        var moving = started.Value.ShouldNotBeNull(started.Error);
        await UntilAsync("the focuser to move", async token => (await focuser.GetIsMovingAsync(token), "not moving yet"), ct);

        var second = await Client.MoveFocuserAsync(new FocuserMoveRequestDto { DeviceUri = Focuser.DeviceUri.ToString(), Steps = 10 }, ct);
        second.StatusCode.ShouldBe(409, "a move to another position is not the same move");
        second.Error.ShouldNotBeNull().ShouldContain("moving", Case.Insensitive, "the refusal says what holds the device, not a job id");

        (await Client.StopFocuserAsync(Focuser.DeviceUri, ct)).IsSuccess.ShouldBeTrue("a stop is the one command the running job does not refuse");
        (await UntilEndedAsync(moving.Id, ct)).State.ShouldBe(JobState.Cancelled);
        (await focuser.GetIsMovingAsync(ct)).ShouldBeFalse();
        (await focuser.GetPositionAsync(ct)).ShouldNotBe(target, "it stopped on the way");
    }

    [Fact(Timeout = 60_000)]
    public async Task AFilterWheelTurnsToAPositionAsAJob()
    {
        var ct = TestContext.Current.CancellationToken;
        var wheel = (IFilterWheelDriver)await Hub.ConnectAsync(Wheel, ct);
        var position = wheel.Filters.Count - 1;

        var job = (await Client.ChangeFilterAsync(Wheel.DeviceUri, position, ct)).Value.ShouldNotBeNull();

        job.Kind.ShouldBe("filter");
        (await UntilEndedAsync(job.Id, ct)).State.ShouldBe(JobState.Succeeded);
        (await wheel.GetPositionAsync(ct)).ShouldBe(position);
        (await Client.ChangeFilterAsync(Wheel.DeviceUri, wheel.Filters.Count, ct)).StatusCode.ShouldBe(400);
    }

    [Fact(Timeout = 60_000)]
    public async Task AGotoIsTheGuisOwnAndEndsWhenTheMountHasLanded()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);
        var goto_ = new MountGotoRequestDto { DeviceUri = Mount.DeviceUri.ToString(), RaJ2000 = await mount.GetRightAscensionAsync(ct), DecJ2000 = 85, Name = "near the pole" };

        var refused = await Client.GotoAsync(goto_, ct);
        refused.StatusCode.ShouldBe(409, "a goto takes its site from the active profile, and there is none yet");

        await ActiveRigAsync(ct);
        var job = (await Client.GotoAsync(goto_, ct)).Value.ShouldNotBeNull();

        job.Kind.ShouldBe("slew");
        var landed = await UntilEndedAsync(job.Id, ct);
        landed.State.ShouldBe(JobState.Succeeded, landed.Error);
        landed.Step.ShouldNotBeNull().ShouldContain("near the pole");
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse();
        (await mount.GetDeclinationAsync(ct)).ShouldBe(85, 0.01);
    }

    // Only a goto at a pole asks the site latitude (to tell the mount's own pole): any other Dec never reads it.
    [Fact(Timeout = 60_000)]
    public async Task AGotoAwayFromThePoleNeverReadsTheSiteLatitude()
    {
        var ct = TestContext.Current.CancellationToken;
        var fake = (await Hub.ConnectAsync(Mount, ct)).ShouldBeOfType<FakeMountDriver>();
        fake.CanFindHome = true;
        await ActiveRigAsync(ct);
        // Where the mount points in RA, so the slew is the Dec alone and short whatever the hour (see the next test).
        var ra = await fake.GetRightAscensionAsync(ct);
        var reads = fake.SiteLatitudeReads;

        var job = (await Client.GotoAsync(new MountGotoRequestDto { DeviceUri = Mount.DeviceUri.ToString(), RaJ2000 = ra, DecJ2000 = 70 }, ct)).Value.ShouldNotBeNull();
        await UntilEndedAsync(job.Id, ct);

        fake.SiteLatitudeReads.ShouldBe(reads, "a Dec away from a pole needs no site");
    }

    // The pole of the site's own hemisphere has no right ascension: on a mount that can find home a goto there IS going
    // home. Any other Dec, and the other hemisphere's pole, is an ordinary slew.
    // The fake mount slews in real time at 1.5 degrees a second, from its pole: a goto to Dec 40 was 50 degrees, 33 s on an
    // idle machine, and a runner that skips slew ticks takes far longer (#2000, #2001: cancelled at 60 s on CI, the pole rows
    // always passing, since they never slew). There was no hang, only a real-time slew too long for the budget: the ordinary
    // row now goes to Dec 70 at the mount's own RA (20 degrees, about 13 s), still far from the 0.5 degree pole tolerance, and the ceiling stays
    // generous; the test still ends the moment the job does.
    [Theory(Timeout = 180_000)]
    [InlineData(90.0, 1, "is at home")]
    [InlineData(89.7, 1, "is at home")]
    [InlineData(70.0, 0, null)]
    [InlineData(-90.0, 0, null)]
    public async Task AGotoAtTheSitesPoleGoesHomeAndAnyOtherDoesNot(double dec, int expectedHomeCalls, string? expectedStep)
    {
        var ct = TestContext.Current.CancellationToken;
        var fake = (await Hub.ConnectAsync(Mount, ct)).ShouldBeOfType<FakeMountDriver>();
        fake.CanFindHome = true;
        await ActiveRigAsync(ct); // site latitude 48.2: north

        // The fake slews at a fixed rate on the REAL clock, from where it parked (RA = LST - 6 h): aimed at RA 0, how far it had
        // to go was the time of day, up to two minutes against the 60 s bound (#2025's CI). Aimed where it already points in RA,
        // and a Dec 20 degrees off the pole, the slew is the Dec alone, about 13 s, whatever the hour.
        var job = (await Client.GotoAsync(new MountGotoRequestDto { DeviceUri = Mount.DeviceUri.ToString(), RaJ2000 = await fake.GetRightAscensionAsync(ct), DecJ2000 = dec }, ct)).Value.ShouldNotBeNull();
        var ended = await UntilEndedAsync(job.Id, ct);

        fake.FindHomeCalls.ShouldBe(expectedHomeCalls);
        if (expectedStep is not null)
        {
            ended.State.ShouldBe(JobState.Succeeded, ended.Error);
            ended.Step.ShouldNotBeNull().ShouldContain(expectedStep);
        }
    }

    // What only the mount's geometry can answer fails the job with its reason, rather than being a request refusal.
    [Fact(Timeout = 60_000)]
    public async Task AGotoBelowTheHorizonFailsSayingSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);
        await ActiveRigAsync(ct);

        var job = (await Client.GotoAsync(new MountGotoRequestDto { DeviceUri = Mount.DeviceUri.ToString(), RaJ2000 = 0, DecJ2000 = -80 }, ct)).Value.ShouldNotBeNull();

        var failed = await UntilEndedAsync(job.Id, ct);
        failed.State.ShouldBe(JobState.Failed);
        failed.Error.ShouldNotBeNull().ShouldContain("below the horizon");
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("nothing was commanded");
    }

    [Fact(Timeout = 60_000)]
    public async Task AMountParksUnparksAndTracksWithNoSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);

        var park = (await Client.ParkMountAsync(Mount.DeviceUri, ct)).Value.ShouldNotBeNull();
        (await UntilEndedAsync(park.Id, ct)).State.ShouldBe(JobState.Succeeded);
        (await mount.AtParkAsync(ct)).ShouldBeTrue();

        var unpark = (await Client.UnparkMountAsync(Mount.DeviceUri, ct)).Value.ShouldNotBeNull();
        (await UntilEndedAsync(unpark.Id, ct)).State.ShouldBe(JobState.Succeeded);
        (await mount.AtParkAsync(ct)).ShouldBeFalse();

        (await Client.SetMountTrackingAsync(Mount.DeviceUri, true, ct)).IsSuccess.ShouldBeTrue();
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue();
        (await Client.SetMountTrackingAsync(Mount.DeviceUri, false, ct)).IsSuccess.ShouldBeTrue();
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    [Fact(Timeout = 60_000)]
    public async Task ADeviceARunHoldsIsNotMovedAndTheRunIsNamed()
    {
        var ct = TestContext.Current.CancellationToken;
        await Hub.ConnectAsync(Mount, ct);
        await Hub.ConnectAsync(Focuser, ct);
        await ActiveRigAsync(ct);
        Hub.TryAcquireLease(Mount.DeviceUri, "Session run", out var mountLease).ShouldBeTrue();
        Hub.TryAcquireLease(Focuser.DeviceUri, "Session run", out var focuserLease).ShouldBeTrue();
        using (mountLease)
        using (focuserLease)
        {
            foreach (var refused in new[]
            {
                (await Client.GotoAsync(new MountGotoRequestDto { DeviceUri = Mount.DeviceUri.ToString(), RaJ2000 = 1, DecJ2000 = 85 }, ct)).Error,
                (await Client.ParkMountAsync(Mount.DeviceUri, ct)).Error,
                (await Client.SetMountTrackingAsync(Mount.DeviceUri, false, ct)).Error,
                (await Client.StopMountAsync(Mount.DeviceUri, ct)).Error,
                (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Primary, 1.0, ct)).Error,
                (await Client.NudgeMountAsync(Mount.DeviceUri, GuideDirection.East, 30, ct)).Error,
                (await Client.MoveFocuserAsync(new FocuserMoveRequestDto { DeviceUri = Focuser.DeviceUri.ToString(), Steps = 10 }, ct)).Error,
                (await Client.StopFocuserAsync(Focuser.DeviceUri, ct)).Error,
            })
            {
                refused.ShouldNotBeNull().ShouldContain("Session run");
            }
        }
    }

    /// <summary>
    /// A nudge is one guide-rate pulse, sized from the axis's guide rate and capped at two seconds, as a job that ends when
    /// the mount reports the pulse done (P6 part 1): the planetary panel's coarse recentre, through the node. The pulse runs
    /// on after its start returns, so a job that ended at the start would leave the mount still pulsing.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountIsNudgedByOnePulseAsAJobThatEndsWhenThePulseIsDone()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);

        // 60 arcsec asks for more than the two-second cap at the fake's guide rate, so the pulse outlasts the request.
        var nudge = (await Client.NudgeMountAsync(Mount.DeviceUri, GuideDirection.East, 60, ct)).Value.ShouldNotBeNull();
        (await Client.NudgeMountAsync(Mount.DeviceUri, GuideDirection.West, 10, ct)).StatusCode
            .ShouldBe(409, "the mount is the first nudge's until its pulse is done");

        var ended = await UntilEndedAsync(nudge.Id, ct);
        ended.State.ShouldBe(JobState.Succeeded, ended.Error);
        ended.Step.ShouldNotBeNull().ShouldContain("nudged East by 60 arcsec");
        (await mount.IsPulseGuidingAsync(ct)).ShouldBeFalse("the job ends when the pulse has");

        (await Client.NudgeMountAsync(Mount.DeviceUri, GuideDirection.North, 0, ct)).StatusCode.ShouldBe(400);
        (await Client.NudgeMountAsync(Mount.DeviceUri, GuideDirection.North, -5, ct)).StatusCode.ShouldBe(400);
    }

    /// <summary>A mount with no guide rate on the axis cannot have its pulse sized, and the job says so rather than a nudge it never made.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ANudgeOnAnAxisWithNoGuideRateFailsSayingSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);
        var rate = await mount.GetGuideRateDeclinationAsync(ct);
        await mount.SetGuideRateDeclinationAsync(0, ct);
        try
        {
            var nudge = (await Client.NudgeMountAsync(Mount.DeviceUri, GuideDirection.North, 20, ct)).Value.ShouldNotBeNull();

            var ended = await UntilEndedAsync(nudge.Id, ct);
            ended.State.ShouldBe(JobState.Failed);
            ended.Error.ShouldNotBeNull().ShouldContain("guide rate");
        }
        finally
        {
            await mount.SetGuideRateDeclinationAsync(rate, CancellationToken.None);
        }
    }

    // Part 5: a move-axis is LEASED. Nobody renewing it is a client that died mid-move, and the axis must stop by itself.
    [Fact(Timeout = 60_000)]
    public async Task AMoveAxisNobodyRenewsStopsByItself()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);
        var ra = await mount.GetRightAscensionAsync(ct);

        var job = (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Primary, 1.0, ct)).Value.ShouldNotBeNull();
        job.Kind.ShouldBe("move-axis");
        // The lease is only NodeWire.MoveAxisLease long, so a poll for "moving" on a loaded runner can start after it lapsed (#2000):
        // wait for the end instead, and read the motion off where the axis got to.
        var stopped = await UntilEndedAsync(job.Id, ct);
        stopped.State.ShouldBe(JobState.Succeeded);
        stopped.Step.ShouldNotBeNull().ShouldContain("nothing renewed");
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("the lease lapsed and the node stopped the axis");
        (await mount.GetRightAscensionAsync(ct)).ShouldNotBe(ra, "the axis moved while it was leased");
    }

    [Fact(Timeout = 60_000)]
    public async Task ARenewedMoveAxisOutlivesItsLeaseAndStopsWhenAsked()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);
        var job = (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Seconary, -1.0, ct)).Value.ShouldNotBeNull();

        // Held for twice the lease, renewed every half second as a client holding the button does.
        var until = DateTimeOffset.UtcNow + Hosting.Api.NodeWire.MoveAxisLease * 2;
        while (DateTimeOffset.UtcNow < until)
        {
            (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Seconary, -1.0, ct)).Value.ShouldNotBeNull().Id.ShouldBe(job.Id, "a renewal is the same motion");
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
        (await Client.GetJobAsync(job.Id, ct)).Value.ShouldNotBeNull().State.ShouldBe(JobState.Running);

        // Another kind of job waits for the motion to end.
        (await Client.GotoAsync(new MountGotoRequestDto { DeviceUri = Mount.DeviceUri.ToString(), RaJ2000 = 1, DecJ2000 = 85 }, ct)).StatusCode.ShouldBe(409);

        (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Seconary, 0, ct)).IsSuccess.ShouldBeTrue();
        var stopped = await UntilEndedAsync(job.Id, ct);
        stopped.State.ShouldBe(JobState.Succeeded);
        stopped.Step.ShouldNotBeNull().ShouldNotContain("nothing renewed");
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse();
        (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Seconary, 0, ct)).IsNotFound.ShouldBeTrue("nothing is moving to stop");
    }

    [Fact(Timeout = 60_000)]
    public async Task AStopEndsAMoveAxisAndARateTheAxisCannotTakeIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);

        (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Primary, 99, ct)).StatusCode.ShouldBe(400);

        var job = (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Primary, 0.5, ct)).Value.ShouldNotBeNull();
        (await Client.StopMountAsync(Mount.DeviceUri, ct)).IsSuccess.ShouldBeTrue();

        (await UntilEndedAsync(job.Id, ct)).State.ShouldBe(JobState.Cancelled);
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse();
    }

    // Only MountJog.Max ("as fast as it goes") becomes the axis's top; any other rate past the top is a wrong unit or a typo,
    // refused rather than run at full speed.
    [Fact(Timeout = 60_000)]
    public async Task OnlyMaxIsClampedToTheAxisTopAndARateJustPastTheTopIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);
        var top = mount.AxisRates(TelescopeAxis.Primary)[0].Maximum;

        (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Primary, top * 1.2, ct)).StatusCode.ShouldBe(400, "a rate past the top that is not Max");

        var max = (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Primary, MountJog.MaxRateDegPerSec, ct)).Value.ShouldNotBeNull("Max runs at the axis's top");
        (await Client.StopMountAsync(Mount.DeviceUri, ct)).IsSuccess.ShouldBeTrue();
        (await UntilEndedAsync(max.Id, ct)).State.ShouldBe(JobState.Cancelled);
    }

    // A held move on a mount that is not tracking starts tracking first (the owner, 2026-10-30): after Home, which stops
    // tracking, OnStep ignored moves, so a move did nothing and said nothing.
    [Fact(Timeout = 60_000)]
    public async Task AHeldMoveOnAMountThatIsNotTrackingStartsTrackingFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);
        (await Client.SetMountTrackingAsync(Mount.DeviceUri, false, ct)).IsSuccess.ShouldBeTrue();
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse("precondition");

        var job = (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Primary, 0.5, ct)).Value.ShouldNotBeNull();
        await UntilAsync("tracking to start for the move", async token => (await mount.IsTrackingAsync(token), "still not tracking"), ct);
        (await Client.StopMountAsync(Mount.DeviceUri, ct)).IsSuccess.ShouldBeTrue();

        (await UntilEndedAsync(job.Id, ct)).State.ShouldBe(JobState.Cancelled);
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue("the mount is left tracking after the move");
        (await mount.GetTrackingSpeedAsync(ct)).ShouldBe(TrackingSpeed.Sidereal);
    }

    // A mount that will not start tracking fails the held move naming why, and no axis is commanded.
    [Fact(Timeout = 60_000)]
    public async Task AHeldMoveOnAMountThatWillNotTrackFailsNamingItAndMovesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);
        var fake = mount.ShouldBeOfType<FakeMountDriver>();
        (await Client.SetMountTrackingAsync(Mount.DeviceUri, false, ct)).IsSuccess.ShouldBeTrue();
        fake.RefusesTracking = true;

        var job = (await Client.MoveAxisAsync(Mount.DeviceUri, TelescopeAxis.Primary, 0.5, ct)).Value.ShouldNotBeNull();

        var failed = await UntilEndedAsync(job.Id, ct);
        failed.State.ShouldBe(JobState.Failed);
        failed.Error.ShouldNotBeNull().ShouldContain("did not start tracking");
        (await fake.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    // Nothing unparks a mount by itself (the owner, 2026-10-30): a goto on a parked mount fails saying so, and it stays parked.
    [Fact(Timeout = 60_000)]
    public async Task AGotoOnAParkedMountFailsSayingSoAndNeverUnparksIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);
        await ActiveRigAsync(ct);
        var park = (await Client.ParkMountAsync(Mount.DeviceUri, ct)).Value.ShouldNotBeNull();
        (await UntilEndedAsync(park.Id, ct)).State.ShouldBe(JobState.Succeeded);

        var job = (await Client.GotoAsync(new MountGotoRequestDto { DeviceUri = Mount.DeviceUri.ToString(), RaJ2000 = await mount.GetRightAscensionAsync(ct), DecJ2000 = 85, Name = "near the pole" }, ct)).Value.ShouldNotBeNull();

        var failed = await UntilEndedAsync(job.Id, ct);
        failed.State.ShouldBe(JobState.Failed);
        failed.Error.ShouldNotBeNull().ShouldContain("is parked: unpark it");
        (await mount.AtParkAsync(ct)).ShouldBeTrue("a goto never unparks");
    }

    /// <summary>A mount that does not say whether it is parked was sent off as one that is not, or failed the goto with the driver's own words alone.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AGotoWhereTheMountDoesNotSayWhetherItIsParkedFailsSayingSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (FakeMountDriver)await Hub.ConnectAsync(Mount, ct);
        await ActiveRigAsync(ct);
        mount.UnansweredReads[nameof(IMountDriver.AtParkAsync)] = int.MaxValue;

        var job = (await Client.GotoAsync(new MountGotoRequestDto { DeviceUri = Mount.DeviceUri.ToString(), RaJ2000 = await mount.GetRightAscensionAsync(ct), DecJ2000 = 85, Name = "near the pole" }, ct)).Value.ShouldNotBeNull();

        var failed = await UntilEndedAsync(job.Id, ct);
        failed.State.ShouldBe(JobState.Failed);
        failed.Error.ShouldNotBeNull().ShouldContain("does not say whether it is parked");
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse();
    }

    [Fact(Timeout = 60_000)]
    public async Task AFocuserMoveLastsOverLostReplies()
    {
        var ct = TestContext.Current.CancellationToken;
        var focuser = (FakeFocuserDriver)await Hub.ConnectAsync(Focuser, ct);
        var start = await focuser.GetPositionAsync(ct);
        focuser.UnansweredReads[nameof(IFocuserDriver.GetIsMovingAsync)] = 2;
        focuser.UnansweredReads[nameof(IFocuserDriver.GetPositionAsync)] = 1;

        var job = (await Client.MoveFocuserAsync(new FocuserMoveRequestDto { DeviceUri = Focuser.DeviceUri.ToString(), Position = start + 200 }, ct)).Value.ShouldNotBeNull();

        var ended = await UntilEndedAsync(job.Id, ct);
        ended.State.ShouldBe(JobState.Succeeded, ended.Error);
        (await focuser.GetIsMovingAsync(ct)).ShouldBeFalse();
        (await focuser.GetPositionAsync(ct)).ShouldBe(start + 200);
        focuser.UnansweredReads.Values.ShouldAllBe(static left => left == 0, "premise: the replies were lost");
    }

    // Tracking at a named rate, and what a mount that cannot go home or set its park answers: words, never a 500.
    [Fact(Timeout = 60_000)]
    public async Task TrackingTakesANamedRateAndHomeAndSetParkRefuseInWordsWhereTheMountCannot()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);

        (await Client.SetMountTrackingAsync(Mount.DeviceUri, true, TrackingSpeed.Lunar, ct)).IsSuccess.ShouldBeTrue();
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue();
        (await mount.GetTrackingSpeedAsync(ct)).ShouldBe(TrackingSpeed.Lunar);

        var home = await Client.HomeMountAsync(Mount.DeviceUri, ct);
        (home.StatusCode, home.Error).ShouldBe((400, $"{mount.Name} cannot go home by itself"));
        var setPark = await Client.SetMountParkAsync(Mount.DeviceUri, ct);
        setPark.StatusCode.ShouldBe(400);
        setPark.Error.ShouldNotBeNull().ShouldContain("cannot set its park position");
    }

    // The session-scoped routes from before the device plane answered 404 with no session; re-pointed at it, they reach
    // the active profile's devices.
    [Fact(Timeout = 60_000)]
    public async Task TheOldMountAndOtaRoutesReachTheActiveProfilesDevicesWithNoSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = (IMountDriver)await Hub.ConnectAsync(Mount, ct);
        var focuser = (IFocuserDriver)await Hub.ConnectAsync(Focuser, ct);

        (await StatusAsync("/api/v1/mount/tracking?on=true", ct)).ShouldBe(404, "no session, and no active profile yet");

        await ActiveRigAsync(ct);
        (await StatusAsync("/api/v1/mount/tracking?on=true", ct)).ShouldBe(200);
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue();

        var target = await focuser.GetPositionAsync(ct) + 50;
        (await StatusAsync($"/api/v1/ota/0/focuser/move?position={target}", ct)).ShouldBe(202, "a move is a job now");
        await UntilAsync("the focuser to arrive", async token => (await focuser.GetPositionAsync(token) == target && !await focuser.GetIsMovingAsync(token), "on its way"), ct);
    }

    private async Task<int> StatusAsync(string path, CancellationToken ct)
    {
        using var response = await _node.Client.PostAsync(path, content: null, ct);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return body.RootElement.GetProperty("statusCode").GetInt32();
    }
}
