using Shouldly;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Pins that a configured mechanical limit actually stops the mount, which is what turns
/// <see cref="MountLimits"/> from a tested pure function into a protected rig.
/// </summary>
/// <remarks>
/// <para>Enforcement lives on <c>PollDeviceStatesAsync</c>, not on the imaging tick, because the
/// poll is what every slew wait and focus routine already calls. A limit that fired only between
/// exposures would watch a mount drive into a pier during a goto and say nothing, so these tests
/// drive the poll directly rather than a whole run.</para>
///
/// <para><b>Tracking is switched on explicitly in every case.</b> A freshly built test session has
/// not initialised a mount, so tracking starts OFF -- asserting "still tracking" without turning it
/// on first passes for the wrong reason and would keep passing with enforcement deleted.</para>
/// </remarks>
[Collection("Session")]
public class SessionMountLimitTests(ITestOutputHelper output)
{
    /// <summary>Warn at 5 min past the meridian, act at 10 by stopping tracking.</summary>
    private static MountLimitConfiguration StopTrackingPastTheMeridian => new MountLimitConfiguration(
        Enabled: true,
        MeridianWarnMinutes: 5.0,
        MeridianActionExtraMinutes: 5.0,
        MeridianResponse: MountLimitResponse.StopTracking);

    /// <param name="pointingState">
    /// Forced onto the fake AFTER the sync (a sync clears it). Defaults to through-the-pole -- counterweight
    /// down while looking east, the state a GEM is in until it flips -- because that is the state in which
    /// tracking past the meridian carries the tube toward the pier. The fake left to itself reports
    /// Normal for any HA &gt;= 0, i.e. a mount that flipped the instant it crossed, in which the meridian
    /// limit is rightly silent; every "it stops the mount" case below would fail against that default.
    /// </param>
    private static async Task<SessionTestContext> TrackingRigAsync(
        ITestOutputHelper output, MountLimitConfiguration? limits, double hourAngleHours, CancellationToken ct,
        PointingState? pointingState = PointingState.ThroughThePole, SessionConfiguration? configuration = null)
    {
        var ctx = await SessionTestHelper.CreateSessionAsync(output, configuration, mountLimits: limits, cancellationToken: ct);

        // SYNC rather than slew. A slew only BEGINS here, and the fake advances with the fake clock
        // which this test never pumps -- so a slewed mount stays exactly where it was and every
        // assertion below would pass for the wrong reason. Sync places it instantly.
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        var ra = ((lst - hourAngleHours) % 24.0 + 24.0) % 24.0;
        await ctx.Mount.SyncRaDecAsync(ra, 45.0, ct);
        if (pointingState is { } forced)
        {
            // Forcing a state is what makes the fake's state MEASURED; left alone it is computed from the
            // hour angle and the limit rightly refuses to trust it (see the computed-state test below).
            await ctx.Mount.SetSideOfPierAsync(forced, ct);
            (await ctx.Mount.GetSideOfPierAsync(ct)).ShouldBe(forced);
        }
        await ctx.Mount.SetTrackingAsync(true, ct);

        (await ctx.Mount.GetHourAngleAsync(ct)).ShouldBe(hourAngleHours, tolerance: 1e-3);
        return ctx;
    }

    [Fact]
    public async Task AMountWithinItsLimitsIsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        // 1 min east of the meridian: approaching, but not even at the warn threshold.
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, -1.0 / 60.0, ct);

        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse();
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task PastTheWarnThresholdItWarnsAndDoesNotTouchTheMount()
    {
        var ct = TestContext.Current.CancellationToken;
        // 7 min past the meridian: over the 5 min warn threshold, under the 10 min action one.
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 7.0 / 60.0, ct);

        await ctx.Session.PollDeviceStatesAsync(ct);

        var verdict = ctx.Session.MountLimitVerdict;
        verdict.IsBreached.ShouldBeTrue();
        verdict.IsWarningOnly.ShouldBeTrue();
        verdict.Kind.ShouldBe(MountLimitKind.Meridian);

        // A warning is a warning: the mount keeps imaging.
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task PastTheActionThresholdTheMountIsStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        // 15 min past the meridian, comfortably beyond the 10 min action threshold.
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct);

        await ctx.Session.PollDeviceStatesAsync(ct);

        var verdict = ctx.Session.MountLimitVerdict;
        verdict.IsBreached.ShouldBeTrue();
        verdict.IsWarningOnly.ShouldBeFalse();
        verdict.Kind.ShouldBe(MountLimitKind.Meridian);

        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse("the limit must actually stop the mount");
    }

    [Fact]
    public async Task AMountThatHasFlippedIsLeftAloneHoweverFarPastTheMeridianItTracks()
    {
        var ct = TestContext.Current.CancellationToken;
        // 1 h past the meridian in the NORMAL pointing state: ASCOM pierEast, counterweight down while
        // looking west, which is where a GEM is AFTER its meridian flip. Tracking west from there moves
        // the tube AWAY from the pier, so no hour angle is too large. This is the case the first cut got
        // wrong: it read the hour angle alone and stopped every rig ~30 min after a successful flip.
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct, PointingState.Normal);

        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse("a flipped mount tracking west is moving away from the pier");
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task AFlippedMountPointingEastIsStoppedTheSameAsAnUnflippedOnePointingWest()
    {
        var ct = TestContext.Current.CancellationToken;
        // The mirror case: Normal (the looking-west, counterweight-down state) but 1 h EAST of the
        // meridian is counterweight-up by the same amount as through-the-pole 1 h west. A wrong-way goto
        // puts a rig here, and "east = rising = safe" must not wave it through.
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, -1.0, ct, PointingState.Normal);

        await ctx.Session.PollDeviceStatesAsync(ct);

        var verdict = ctx.Session.MountLimitVerdict;
        verdict.Kind.ShouldBe(MountLimitKind.Meridian);
        verdict.IsWarningOnly.ShouldBeFalse();
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task ASkyWatcherVerdictIsMeasuredOnTheAxisNotEstimatedFromTheSky()
    {
        var ct = TestContext.Current.CancellationToken;
        // The SkyWatcher driver models its RA axis, so the session reads the mechanical tier. A sync WEST of the
        // meridian puts the Dec encoder in the Normal half (a sync at home takes the counterweight-down half instead,
        // since home is the boundary); a sync 1 h EAST then keeps the Normal solution -- the axis at (HA - 6 h) x 15 =
        // -105 deg, counterweight 15 deg above horizontal -- which is 60 min of hour angle past the meridian limit in
        // BOTH tiers; the verdict must say it came from the axis.
        var ctx = await SessionTestHelper.CreateSessionAsync(
            output, mountPort: "SkyWatcher", mountLimits: StopTrackingPastTheMeridian, cancellationToken: ct);
        await ctx.Mount.SetSiteLatitudeAsync(48.2, ct);
        await ctx.Mount.SetSiteLongitudeAsync(16.3, ct);
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        await ctx.Mount.SyncRaDecAsync(((lst - 1.0) % 24.0 + 24.0) % 24.0, 45.0, ct);
        await ctx.Mount.SyncRaDecAsync(((lst + 1.0) % 24.0 + 24.0) % 24.0, 45.0, ct);
        await ctx.Mount.SetTrackingAsync(true, ct);
        (await ctx.Mount.GetAxisAngleAsync(TelescopeAxis.Primary, ct)).ShouldNotBeNull().ShouldBe(-105.0, 0.01, "premise: the driver models its axis");

        await ctx.Session.PollDeviceStatesAsync(ct);

        var verdict = ctx.Session.MountLimitVerdict;
        verdict.Kind.ShouldBe(MountLimitKind.Meridian);
        verdict.Basis.ShouldBe(MountLimitBasis.AxisAngle);
        verdict.ExceededBy.ShouldBe(50.0, 0.05); // 60 min past, action at 10
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task APlainFakeHasNoAxisModelSoItsVerdictIsEstimatedFromTheSky()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct);
        (await ctx.Mount.GetAxisAngleAsync(TelescopeAxis.Primary, ct)).ShouldBeNull("premise: FakeMountDriver keeps the interface default");

        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.MountLimitVerdict.Basis.ShouldBe(MountLimitBasis.HourAngle);
    }

    [Fact]
    public async Task AComputedPointingStateIsNotTrustedSoAComputedNormalStillStops()
    {
        var ct = TestContext.Current.CancellationToken;
        // Nothing forced: the fake derives Normal from HA >= 0 ("the firmware flipped"), a PREDICTION. Trusted,
        // that would read as post-flip and silence the limit on exactly the rig tracking into its pier
        // (the LX200-base case). Untrusted, the hour-angle tier fires as it did before pointing states.
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct, pointingState: null);
        ctx.Mount.PointingStateSource.ShouldBe(PointingStateSource.Computed, "premise");
        (await ctx.Mount.GetSideOfPierAsync(ct)).ShouldBe(PointingState.Normal, "premise: the computed answer says flipped");

        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Meridian);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    /// <summary>
    /// #1483, through the session's own limit path on the fake SkyGuider Pro, a tracker with no tracking-off: the limit
    /// is reached, no stop is asked of a driver that would refuse it, and the verdict the operator reads says the mount
    /// is still turning and has to be stopped by hand.
    /// </summary>
    [Fact]
    public async Task OnAMountThatCannotStopTrackingTheLimitSaysSoAndAsksForNoStop()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(
            output, mountPort: "SGP", mountLimits: StopTrackingPastTheMeridian, cancellationToken: ct);
        ctx.Mount.CanSetTracking.ShouldBeFalse("premise: this mount has no tracking-off");
        await ctx.Mount.SetSiteLatitudeAsync(48.2, ct);
        await ctx.Mount.SetSiteLongitudeAsync(16.3, ct);
        // An hour past the meridian, by a sync: the driver's pointing state is computed, so the hour-angle tier answers.
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        await ctx.Mount.SyncRaDecAsync(((lst - 1.0) % 24.0 + 24.0) % 24.0, 45.0, ct);

        await ctx.Session.PollDeviceStatesAsync(ct);

        var verdict = ctx.Session.MountLimitVerdict;
        verdict.Kind.ShouldBe(MountLimitKind.Meridian, verdict.Describe());
        verdict.MountCannotBeStopped.ShouldBeTrue();
        verdict.Describe().ShouldStartWith("Stop the mount by hand.");
        verdict.Describe().ShouldNotContain("Will stop tracking");
        // The session's log is not read here: the line that acts is the verdict's own ActingNote, pinned in
        // MountLimitsTests and read off the watcher's log in MountLimitWatcherTests.
        verdict.ActingNote().ShouldStartWith("No command is sent");
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeTrue("nothing on the wire stops this mount");

        // Once latched it still says so, where it used to read "tracking is stopped".
        await ctx.Session.PollDeviceStatesAsync(ct);
        var latched = ctx.Session.MountLimitVerdict;
        latched.Latched.ShouldBeTrue("premise: still in the limit, already acted");
        latched.Describe().ShouldContain("still turning");
        latched.Describe().ShouldNotContain("tracking is stopped");
    }

    [Fact]
    public async Task AMountThatStopsTrackingOnItsOwnIsReadAsADriverEnforcedLimitNotAFault()
    {
        var ct = TestContext.Current.CancellationToken;
        // No limits configured at all: the driver's limit exists whether or not ours does. The session
        // saw tracking on, then the mount stopped by itself (GSServer / OnStep / an ASCOM driver acting
        // on its own limit). Two polls (the debounce), and the run is told to end as a limit stop.
        var ctx = await TrackingRigAsync(output, null, 0.5, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse("premise: tracking, nothing wrong");

        await ctx.Mount.SetTrackingAsync(false, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse("one poll is a possible goto-completion race, not a stop");
        await ctx.Session.PollDeviceStatesAsync(ct);

        var verdict = ctx.Session.MountLimitVerdict;
        verdict.Kind.ShouldBe(MountLimitKind.DriverEnforced);
        verdict.Describe().ShouldContain("not a fault");
    }

    [Fact]
    public async Task TheSessionsOwnLimitStopIsNotReadAsADriverEnforcedOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct);

        // The configured limit stops the mount; the poll then keeps seeing "not tracking" for as long as
        // the run lasts. That stop is ours and must keep its own name.
        await ctx.Session.PollDeviceStatesAsync(ct);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse("premise: the limit acted");
        await ctx.Session.PollDeviceStatesAsync(ct);
        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Meridian);
    }

    [Fact]
    public async Task ASlewingSkyWatcherWithTrackingOffIsNotADriverEnforcedStop()
    {
        var ct = TestContext.Current.CancellationToken;
        // A Synta goto runs the axes "running, not tracking" until it arrives -- the same signature as a
        // stop. Slewing must gate the detector, however many polls the goto takes.
        var ctx = await SessionTestHelper.CreateSessionAsync(output, mountPort: "SkyWatcher", cancellationToken: ct);
        await ctx.Mount.SetSiteLatitudeAsync(48.2, ct);
        await ctx.Mount.SetSiteLongitudeAsync(16.3, ct);
        await ctx.Mount.SetTrackingAsync(true, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);

        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        await ctx.Mount.BeginSlewRaDecAsync(((lst + 3.0) % 24.0 + 24.0) % 24.0, 45.0, ct);
        (await ctx.Mount.IsSlewingAsync(ct)).ShouldBeTrue("premise");
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse("premise: axes run in goto mode, not tracking");
        for (var i = 0; i < 4; i++)
        {
            await ctx.Session.PollDeviceStatesAsync(ct);
        }

        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse();
    }

    [Fact]
    public async Task AHomedSkyWatcherProducesNoVerdict()
    {
        var ct = TestContext.Current.CancellationToken;
        // The one position every session passes through before its first slew, on the driver whose
        // pointing state comes from the Dec encoder rather than from the hour angle. The first poll of a
        // run happens right here, so a false verdict at home would end every night before it began.
        // Asserts its premise: the mount is actually at the pole, not wherever a sync left it.
        var ctx = await SessionTestHelper.CreateSessionAsync(
            output, mountPort: "SkyWatcher", mountLimits: StopTrackingPastTheMeridian, cancellationToken: ct);
        // What InitialisationAsync does before the first poll (Session.Lifecycle.cs): push the site to
        // the mount. Home is encoder zero, read as HA = +6 h at the site's pole, as it physically is
        // (counterweight down); the mount's own axis angle decides the limit there, so no verdict. It
        // used to be re-synced to (LST, pole), HA = 0, which wrote the RA encoder a quarter turn off and
        // sent every later goto 90 degrees too far (2026-10-31). A poll before the site is set cannot
        // build a J2000 transform either, so the session never issues one; a mount connected with NO
        // site at all is the residual edge only the sessionless watcher can see.
        await ctx.Mount.SetSiteLatitudeAsync(48.2, ct);
        await ctx.Mount.SetSiteLongitudeAsync(16.3, ct);
        await ctx.Mount.SetTrackingAsync(true, ct);
        (await ctx.Mount.GetDeclinationAsync(ct)).ShouldBe(90.0, tolerance: 0.01, "premise: parked at the pole");
        (await ctx.Mount.GetHourAngleAsync(ct)).ShouldBe(6.0, tolerance: 1e-3, "premise: home is HA 6 h, counterweight down, nothing re-synced");

        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse();
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task TheActionFiresOnceAndThenDowngradesToAWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct);

        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.IsWarningOnly.ShouldBeFalse();

        // The mount is still past the limit, and the poll runs continuously. Without the latch the
        // action re-fires every tick -- which for a Park response re-commands the park slew forever
        // so it never arrives (GSS's SlewState != SlewType.SlewPark guard). It must DOWNGRADE to a
        // warning rather than clear, so the user goes on being told they are still in the limit.
        await ctx.Session.PollDeviceStatesAsync(ct);

        var second = ctx.Session.MountLimitVerdict;
        second.IsBreached.ShouldBeTrue("still past the limit, so still reported");
        second.Response.ShouldBe(MountLimitResponse.Warn, "the action is latched to fire once per entry");
    }

    /// <summary>
    /// A mount that stands past its limit, where the node stopped it in the evening or where it is parked, goes no further: it is reported, nothing is commanded,
    /// and the run goes on. Once it tracks there, the limit acts.
    /// </summary>
    [Fact]
    public async Task AMountThatStandsPastItsLimitIsOnlyReportedUntilItTracks()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct);
        await ctx.Mount.SetTrackingAsync(false, ct);

        await ctx.Session.PollDeviceStatesAsync(ct);

        var atRest = ctx.Session.MountLimitVerdict;
        atRest.Kind.ShouldBe(MountLimitKind.Meridian);
        atRest.MountDoesNotTrack.ShouldBeTrue();
        atRest.IsAlarm.ShouldBeFalse();

        await ctx.Mount.SetTrackingAsync(true, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);

        var acted = ctx.Session.MountLimitVerdict;
        acted.IsAlarm.ShouldBeTrue();
        acted.Latched.ShouldBeFalse("the limit acts here for the first time");
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    /// <summary>
    /// A goto that goes past the limit is ended there. A SkyWatcher that was only told to stop its tracking took the goto up again at the next question whether it
    /// still slews, and went on to where it was sent.
    /// </summary>
    [Fact]
    public async Task AGotoPastTheLimitIsEndedWhereItComesToIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SkyWatcherRigAsync(StopTrackingPastTheMeridian, hourAngleHours: 1.0, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse("premise: an hour west of the meridian, counterweight down");

        // The same place with the tube on the other side of the pier, which is an hour past the limit.
        await ctx.Mount.SetSideOfPierAsync(PointingState.ThroughThePole, ct);
        await PollUntilItStandsAsync(ctx, ct);

        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Meridian, ctx.Session.MountLimitVerdict.Describe());
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
        var stoppedAt = await PrimaryAxisAsync(ctx, ct);
        Math.Abs(stoppedAt).ShouldBeInRange(92.5, 98, "it was sent to 105 degrees");
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(30), ct);
        (await ctx.Mount.IsSlewingAsync(ct)).ShouldBeFalse();
        (await PrimaryAxisAsync(ctx, ct)).ShouldBe(stoppedAt);
    }

    /// <summary>A goto leaves a low place through low places, which is not what the horizon limit is for. An OnStep says that it tracks on its way, too.</summary>
    [Fact]
    public async Task AGotoPastALowPlaceIsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        // The run's own site, from which it works the altitude out: without one there is no horizon limit.
        var ctx = await SessionTestHelper.CreateSessionAsync(output, SessionTestHelper.DefaultConfiguration with { SiteLatitude = 48.2, SiteLongitude = 16.3 },
            mountPort: "OnStep", mountLimits: new MountLimitConfiguration(Enabled: true), cancellationToken: ct);
        await ctx.Mount.SetSiteLatitudeAsync(48.2, ct);
        await ctx.Mount.SetSiteLongitudeAsync(16.3, ct);
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        // 8 degrees up in the north west, where the limit is 10.
        await ctx.Mount.SyncRaDecAsync(CoordinateUtils.ConditionRA(lst - 9.0), 41.4, ct);
        await ctx.Mount.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(lst - 3.0), 45.0, ct);

        await ctx.Session.PollDeviceStatesAsync(ct);

        var onItsWay = ctx.Session.MountState;
        (onItsWay.IsSlewing, onItsWay.IsTracking).ShouldBe((true, true), "premise");
        onItsWay.Altitude.ShouldBeInRange(1, 9.5, "premise: below the limit");
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse(ctx.Session.MountLimitVerdict.Describe());
        await PollUntilItStandsAsync(ctx, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        (await ctx.Mount.GetHourAngleAsync(ct)).ShouldBe(3.0, 0.1, "it got there");
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse();
    }

    /// <summary>
    /// A flip whose goto the limit ended is not tried again: the limit has acted, so nothing would stop the next goto. The limit lies far before the meridian
    /// here. So the goto comes to it with the tube still on its old side, which reads as a flip that fell short, and that is what another try is for.
    /// </summary>
    [Fact]
    public async Task AFlipThatTheLimitEndedIsNotTriedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        // 7.5 degrees of the RA axis to either side. On its way over, the mount is clear of the limit in between.
        var limits = StopTrackingPastTheMeridian with { MeridianWarnMinutes = -330.0, MeridianActionExtraMinutes = 0.0 };
        var ctx = await SkyWatcherRigAsync(limits, hourAngleHours: -0.1, ct);
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        await ctx.Mount.SyncRaDecAsync(CoordinateUtils.ConditionRA(lst + 0.1), -15.0, ct);
        await ctx.Mount.SetTrackingAsync(false, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        Math.Abs(await PrimaryAxisAsync(ctx, ct)).ShouldBe(88.5, 0.5, "premise: before the flip");

        var acrossTheMeridian = new ScheduledObservation(
            new Target(CoordinateUtils.ConditionRA(lst - 0.05), -15.0, "Past the meridian", null), ctx.TimeProvider.GetUtcNow(), TimeSpan.FromHours(1),
            AcrossMeridian: true, FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)), Gain: null, Offset: null);
        var flip = await ctx.Session.PerformMeridianFlipAsync(acrossTheMeridian, alreadyFlipped: false, ct);

        flip.Success.ShouldBeFalse();
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Meridian);
        Math.Abs(await PrimaryAxisAsync(ctx, ct)).ShouldBeInRange(7.5, 15, "where the limit stopped it; a flip lands at 88 degrees");
    }

    /// <summary>A goto that is still under way as the flip begins is waited for, and the limit can end it in that wait. The flip's own goto must not follow.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AFlipWhoseWaitForAGotoTheLimitEndedSendsNoGotoOfItsOwn()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SkyWatcherRigAsync(StopTrackingPastTheMeridian, hourAngleHours: 1.0, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        // As in AGotoPastTheLimitIsEndedWhereItComesToIt: a goto to an hour past the limit, which nothing has looked at yet.
        await ctx.Mount.SetSideOfPierAsync(PointingState.ThroughThePole, ct);
        (await ctx.Mount.IsSlewingAsync(ct)).ShouldBeTrue("premise: a goto is under way");
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse("premise: the limit has not acted yet");

        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        var acrossTheMeridian = new ScheduledObservation(
            new Target(CoordinateUtils.ConditionRA(lst - 0.05), -15.0, "Past the meridian", null), ctx.TimeProvider.GetUtcNow(), TimeSpan.FromHours(1),
            AcrossMeridian: true, FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)), Gain: null, Offset: null);
        var flip = await ctx.Session.PerformMeridianFlipAsync(acrossTheMeridian, alreadyFlipped: false, ct);

        flip.Success.ShouldBeFalse();
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Meridian);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
        Math.Abs(await PrimaryAxisAsync(ctx, ct)).ShouldBeInRange(92.5, 98, "where the limit ended the goto");
    }

    /// <summary>
    /// A run that is stopped while the flip waits for a goto under way sends no goto of its own. An ASCOM driver sends one whatever its token says, which the fake
    /// mount is told to do here, so the wait has to throw.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ARunStoppedWhileTheFlipWaitsForASlewSendsNoGoto()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, null, 1.0, ct);
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        await ctx.Mount.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(lst - 4.0), 45.0, ct);
        (await ctx.Mount.IsSlewingAsync(ct)).ShouldBeTrue("premise: a goto is under way");
        var fake = ctx.Mount.ShouldBeOfType<FakeMountDriver>();
        fake.IgnoresTheToken = true;
        var sentBefore = fake.LastCommandedHourAngle;

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ctx.TimeProvider.ExternalTimePump = true;
        var flip = ctx.Session.PerformMeridianFlipAsync(AcrossTheMeridian(ctx, lst), alreadyFlipped: false, cancel.Token).AsTask();
        await ctx.TimeProvider.WaitForFirstWaiterAsync(flip, ct);
        flip.IsCompleted.ShouldBeFalse("premise: it waits");
        ctx.TimeProvider.ExternalTimePump = false;
        await cancel.CancelAsync();

        var stopped = await Record.ExceptionAsync(() => flip);
        fake.LastCommandedHourAngle.ShouldBe(sentBefore, "no goto goes out for a stopped run");
        stopped.ShouldBeAssignableTo<OperationCanceledException>();
    }

    /// <summary>A limit that parks the mount during a goto the run waits for: a Stop then does not end the park, which the end of the run lets be too.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ARunStoppedDuringALimitsParkLetsTheParkRunOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SkyWatcherRigAsync(StopTrackingPastTheMeridian with { MeridianResponse = MountLimitResponse.Park }, hourAngleHours: 1.0, ct, withRunClock: true);
        await ctx.Session.PollDeviceStatesAsync(ct);
        // As in AFlipWhoseWaitForAGotoTheLimitEndedSendsNoGotoOfItsOwn: a goto to an hour past the limit, which the wait is the first to look at.
        await ctx.Mount.SetSideOfPierAsync(PointingState.ThroughThePole, ct);
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ctx.TimeProvider.ExternalTimePump = true;
        var flip = ctx.Session.PerformMeridianFlipAsync(AcrossTheMeridian(ctx, lst), alreadyFlipped: false, cancel.Token).AsTask();
        await ctx.TimeProvider.WaitForFirstWaiterAsync(flip, ct);
        // The goto comes to the limit after 55.5 s, and the clock waits for each look of the run at it. On a busy machine one look that took more than 50 ms just before the limit
        // cost a step of 5 s, and with it the minute (twice on CI, #2996).
        var isAwake = () => ctx.RunClock is { Asleep: 0 };
        await ctx.TimeProvider.PumpUntilAsync(
            () => ctx.Session.MountLimitVerdict.Kind is MountLimitKind.Meridian, TimeSpan.FromMinutes(1), cancellationToken: ct, clockHeld: isAwake, ends: flip);
        // And some seconds on, so that the limit's park has gone out whole.
        var seen = ctx.TimeProvider.GetUtcNow();
        await ctx.TimeProvider.PumpUntilAsync(
            () => ctx.TimeProvider.GetUtcNow() >= seen + TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), cancellationToken: ct, clockHeld: isAwake, ends: flip);
        flip.IsCompleted.ShouldBeFalse("premise: it waits for the park");
        ctx.TimeProvider.ExternalTimePump = false;
        await cancel.CancelAsync();

        var stopped = await Record.ExceptionAsync(() => flip);
        (await ctx.Mount.IsSlewingAsync(ct)).ShouldBeTrue("the park is still under way");
        await PollUntilItStandsAsync(ctx, ct);
        (await PrimaryAxisAsync(ctx, ct)).ShouldBe(0, 0.1, "parked at home");
        stopped.ShouldBeAssignableTo<OperationCanceledException>();
    }

    private static ScheduledObservation AcrossTheMeridian(SessionTestContext ctx, double lst)
        => new ScheduledObservation(
            new Target(CoordinateUtils.ConditionRA(lst - 0.05), -15.0, "Past the meridian", null), ctx.TimeProvider.GetUtcNow(), TimeSpan.FromHours(1),
            AcrossMeridian: true, FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)), Gain: null, Offset: null);

    /// <summary>A run that waits for a silent mount looks at the limits, so one can act there. The mount is not to be set to track again after it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountItsLimitStoppedIsNotSetToTrackAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        var limit = ctx.Session.MountLimitVerdict.Describe();

        (await ctx.Session.EnsureMountTracksAsync(ct)).ShouldBe(limit);

        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    /// <summary>A limit that acted before the guider is calibrated, in the autofocus or the cloud gate, is not answered by the goto to where it calibrates.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AStageAfterALimitSendsNoGoto()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        var limit = ctx.Session.MountLimitVerdict.Describe();

        var failure = await Should.ThrowAsync<SessionFailedException>(async () => await ctx.Session.CalibrateGuiderAsync(ct));

        failure.Message.ShouldBe(limit);
        (await ctx.Mount.IsSlewingAsync(ct)).ShouldBeFalse();
        (await ctx.Mount.GetDeclinationAsync(ct)).ShouldBe(45.0, tolerance: 1e-3, "where the limit stopped it; the guider calibrates at 0");
    }

    /// <summary>
    /// The side the tube came from says nothing of where a goto put it down. Judged by it, as the question for the new one got no answer, a mount two hours west
    /// of the meridian was two hours past its limit.
    /// </summary>
    [Fact]
    public async Task AfterAGotoTheMountIsNotJudgedByTheSideItCameFrom()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, -2.0, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        await ctx.Mount.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await ctx.Mount.GetSiderealTimeAsync(ct) - 2.0), 45.0, ct);
        await PollUntilItStandsAsync(ctx, ct);
        var unanswered = ctx.Mount.ShouldBeOfType<FakeMountDriver>().UnansweredReads;

        unanswered[nameof(IMountDriver.GetSideOfPierAsync)] = 100;
        await ctx.Session.PollDeviceStatesAsync(ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse(ctx.Session.MountLimitVerdict.Describe());

        unanswered[nameof(IMountDriver.GetSideOfPierAsync)] = 0;
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse(ctx.Session.MountLimitVerdict.Describe());
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    /// <summary>
    /// A goto that lands while the mount is being read is judged at the next look. In this one the hour angle is still of the west and the pier side is of the
    /// east already, which together are an hour past the limit.
    /// </summary>
    [Fact]
    public async Task AGotoThatLandsWhileTheMountIsReadIsJudgedAtTheNextLook()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct, PointingState.Normal);
        var mount = ctx.Mount.ShouldBeOfType<FakeMountDriver>();
        await ctx.Session.PollDeviceStatesAsync(ct);

        await mount.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(await mount.GetSiderealTimeAsync(ct) + 1.0), 45.0, ct);
        mount.ReadAsked = read =>
        {
            if (read is nameof(IMountDriver.GetSideOfPierAsync))
            {
                ctx.TimeProvider.Advance(TimeSpan.FromMinutes(2));
            }
        };
        await ctx.Session.PollDeviceStatesAsync(ct);
        mount.ReadAsked = null;
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("premise: it landed as the pier side was asked for");
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse(ctx.Session.MountLimitVerdict.Describe());

        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse(ctx.Session.MountLimitVerdict.Describe());
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    /// <summary>
    /// #3021: a goto that lands just east of the meridian on a computed-pier mount must latch its
    /// pier side at the landing itself. Without a poll when the wait sees the mount stand, a clock
    /// that runs past the meridian before the next poll latches the post-flip side and silences the
    /// meridian limit for the rest of the target.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(-1.0)]
    [InlineData(-1.0 / 60.0)]
    public async Task AGotoThatLandsJustEastOfTheMeridianStillStopsAtTheLimitWhenTheNextPollIsMinutesLater(double startHourAngleHours)
    {
        var ct = TestContext.Current.CancellationToken;
        // No forced pier side: FakeMountDriver computes it from HA (the LX200-style case).
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, startHourAngleHours, ct, pointingState: null);
        ctx.Mount.PointingStateSource.ShouldBe(PointingStateSource.Computed, "premise");

        // Aim 1 minute east of the meridian: the goto lands east (ThroughThePole), and the landing
        // poll inside WaitWhileSlewingAsync latches that side immediately.
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        var target = new Target(CoordinateUtils.ConditionRA(lst + 1.0 / 60.0), 45.0, "JustEast", null);
        var outcome = await ctx.Session.GotoTargetAsync(target, ct);

        outcome.ShouldBe(Session.GotoOutcome.Arrived);
        (await ctx.Mount.GetHourAngleAsync(ct)).ShouldBeLessThan(0.0, "premise: landed east of the meridian");
        (await ctx.Session.GetSideOfPierAsync(ct)).ShouldBe(PointingState.ThroughThePole,
            "the landing poll must latch the east-side pointing state before the meridian is crossed");

        // Five minutes pass before the next poll: the target has crossed the meridian, so the
        // driver's computed report now reads Normal, while the tube stayed ThroughThePole.
        ctx.TimeProvider.Advance(TimeSpan.FromMinutes(5));
        (await ctx.Mount.GetSideOfPierAsync(ct)).ShouldBe(PointingState.Normal,
            "premise: the computed report has turned over after crossing the meridian");
        await ctx.Session.PollDeviceStatesAsync(ct);
        (await ctx.Session.GetSideOfPierAsync(ct)).ShouldBe(PointingState.ThroughThePole,
            "a later poll must not overwrite the landed pointing state");

        // Advance past the 10-minute action threshold: the meridian limit must stop tracking.
        ctx.TimeProvider.Advance(TimeSpan.FromMinutes(10));
        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Meridian);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse("the meridian limit must still stop the mount");
    }

    /// <summary>
    /// A short goto over the meridian that nobody saw slew: two replies got lost, and by the third the mount stood. It is judged by the side it landed on. By the
    /// side it came from it was past its limit a quarter of an hour later, and the run ended there.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AGotoThatNobodySawSlewIsJudgedByTheSideItLandedOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, -1.0, ct, pointingState: null);
        var mount = ctx.Mount.ShouldBeOfType<FakeMountDriver>();
        (await ctx.Session.GotoTargetAsync(await FromTheMeridianAsync(ctx, minutes: -1.0, dec: 45.0, ct), ct)).ShouldBe(Session.GotoOutcome.Arrived);
        (await ctx.Session.GetSideOfPierAsync(ct)).ShouldBe(PointingState.ThroughThePole, "premise: it came from this side");

        var looks = 0;
        mount.ReadAsked = read => looks += read is nameof(IMountDriver.GetSideOfPierAsync) ? 1 : 0;
        mount.UnansweredReads[nameof(IMountDriver.IsSlewingAsync)] = 2;
        (await ctx.Session.GotoTargetAsync(await FromTheMeridianAsync(ctx, minutes: 1.0, dec: 45.0, ct), ct)).ShouldBe(Session.GotoOutcome.Arrived);
        mount.ReadAsked = null;

        looks.ShouldBe(1, "premise: the one look at the landing, and none at a mount that slews");
        ctx.TimeProvider.Advance(TimeSpan.FromMinutes(15));
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse(ctx.Session.MountLimitVerdict.Describe());
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue();
        (await ctx.Session.GetSideOfPierAsync(ct)).ShouldBe(PointingState.Normal);
    }

    /// <summary>
    /// A goto that lands past a limit says so itself, because the mount is looked at as it lands. It answered that it had arrived before, and its caller went on
    /// with a mount that the next poll stopped. The landing is the first place where it shows: a mount whose axis is not read is not judged on its way.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AGotoThatLandsPastALimitSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian with { HorizonActionDeg = 40.0 }, -0.5, ct, pointingState: null,
            SessionTestHelper.DefaultConfiguration with { SiteLatitude = 48.2, SiteLongitude = 16.3 });
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountState.Altitude.ShouldBeGreaterThan(45.0, "premise: it sets out from well above the limit");
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse(ctx.Session.MountLimitVerdict.Describe());

        // West of the meridian, where it sinks, at an altitude of about 35 degrees: above the lowest that the run observes at, and below the limit.
        var outcome = await ctx.Session.GotoTargetAsync(await FromTheMeridianAsync(ctx, minutes: 10.0, dec: -7.0, ct), ct);

        outcome.ShouldBe(Session.GotoOutcome.MountEndsTheRun);
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Horizon);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    private static async Task<Target> FromTheMeridianAsync(SessionTestContext ctx, double minutes, double dec, CancellationToken ct)
        => new Target(CoordinateUtils.ConditionRA(await ctx.Mount.GetSiderealTimeAsync(ct) - (minutes / 60.0)), dec, $"{minutes} min past the meridian", null);

    /// <summary>A stop that gets lost on its way is told again at the next look, and the mount is not taken to have stopped.</summary>
    [Fact]
    public async Task AStopThatGetsLostIsToldAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(output, StopTrackingPastTheMeridian, 1.0, ct);
        ctx.Mount.ShouldBeOfType<FakeMountDriver>().LostStops = 3;

        await ctx.Session.PollDeviceStatesAsync(ct);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeTrue("premise: none of the three tries got there");

        await ctx.Session.PollDeviceStatesAsync(ct);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
        ctx.Session.MountLimitVerdict.Latched.ShouldBeFalse();

        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.Latched.ShouldBeTrue();
    }

    /// <summary>A limit that parks the mount takes it out of the limit. It stays what the run ended on: "within all configured mount limits" is no reason.</summary>
    [Fact]
    public async Task ALimitThatParksTheMountStaysWhatTheRunEndedOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SkyWatcherRigAsync(StopTrackingPastTheMeridian with { MeridianResponse = MountLimitResponse.Park }, hourAngleHours: 1.0, ct);
        // An hour east with the tube on the side it has in the west, as in ASkyWatcherVerdictIsMeasuredOnTheAxisNotEstimatedFromTheSky.
        await ctx.Mount.SyncRaDecAsync(CoordinateUtils.ConditionRA(await ctx.Mount.GetSiderealTimeAsync(ct) + 1.0), 45.0, ct);

        await ctx.Session.PollDeviceStatesAsync(ct);
        await PollUntilItStandsAsync(ctx, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);

        (await PrimaryAxisAsync(ctx, ct)).ShouldBe(0, 0.1, "premise: parked at home");
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Meridian);
    }

    /// <summary>A tracking SkyWatcher, which models its axes, <paramref name="hourAngleHours"/> west of the meridian with its counterweight down.</summary>
    /// <param name="withRunClock">For a test that pumps the clock, which it has wait for the run (<see cref="SessionTestContext.RunClock"/>).</param>
    private async Task<SessionTestContext> SkyWatcherRigAsync(MountLimitConfiguration limits, double hourAngleHours, CancellationToken ct, bool withRunClock = false)
    {
        var ctx = await SessionTestHelper.CreateSessionAsync(output, mountPort: "SkyWatcher", mountLimits: limits, withRunClock: withRunClock, cancellationToken: ct);
        await ctx.Mount.SetSiteLatitudeAsync(48.2, ct);
        await ctx.Mount.SetSiteLongitudeAsync(16.3, ct);
        await ctx.Mount.SyncRaDecAsync(CoordinateUtils.ConditionRA(await ctx.Mount.GetSiderealTimeAsync(ct) - hourAngleHours), 45.0, ct);
        await ctx.Mount.SetTrackingAsync(true, ct);
        return ctx;
    }

    /// <summary>Polls four times a second for as long as the mount slews, as a run does while it waits for a goto.</summary>
    private static async Task PollUntilItStandsAsync(SessionTestContext ctx, CancellationToken ct)
    {
        for (var look = 0; look < 1000 && await ctx.Mount.IsSlewingAsync(ct); look++)
        {
            await ctx.Session.PollDeviceStatesAsync(ct);
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(250), ct);
        }
        (await ctx.Mount.IsSlewingAsync(ct)).ShouldBeFalse();
    }

    private static async Task<double> PrimaryAxisAsync(SessionTestContext ctx, CancellationToken ct)
        => (await ctx.Mount.GetAxisAngleAsync(TelescopeAxis.Primary, ct)).ShouldNotBeNull();

    [Fact]
    public async Task LimitsThatAreNotConfiguredDoNothingAtAll()
    {
        var ct = TestContext.Current.CancellationToken;

        // A profile that never configured limits deserialises to null. Well past where the limit
        // above would have acted, and nothing happens -- opt-in is the point, because a limit
        // firing on a rig nobody measured is worse than no limit.
        var ctx = await TrackingRigAsync(output, null, 1.0, ct);

        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse();
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task ADisabledConfigurationIsAlsoInert()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await TrackingRigAsync(
            output, StopTrackingPastTheMeridian with { Enabled = false }, 1.0, ct);

        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse();
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }
}
