using Shouldly;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

[Collection("Session")]
public class SessionAutoFocusTests(ITestOutputHelper output)
{
    private const int TrueBestFocusPosition = 1000;

    /// <summary>
    /// Creates a Session with the focuser configured for auto-focus testing:
    /// synthetic star generation enabled and focuser moved away from best focus.
    /// </summary>
    private async Task<SessionTestContext> CreateAutoFocusSessionAsync(CancellationToken cancellationToken = default)
    {
        // NOT 'await using': this is a FACTORY and it hands ownership to the caller, whose own
        // 'await using' disposes it. Disposing here would cancel the context's token and return a
        // dead context. That was already true before teardown did anything, the no-op Dispose just
        // hid it.
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: cancellationToken);

        ctx.Camera.TrueBestFocus = TrueBestFocusPosition;

        // Move focuser to a starting position away from best focus
        var positionBeforeMove = await ctx.Focuser.GetPositionAsync(cancellationToken);
        await ctx.Focuser.BeginMoveAsync(TrueBestFocusPosition + 50, cancellationToken);

        while (await ctx.Focuser.GetIsMovingAsync(cancellationToken))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        var positionAfterMove = await ctx.Focuser.GetPositionAsync(cancellationToken);
        positionAfterMove.ShouldBe(TrueBestFocusPosition + 50, "focuser should have moved to starting position");
        positionAfterMove.ShouldNotBe(positionBeforeMove, "focuser position should have changed");

        return ctx;
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenSyntheticStarsWhenAutoFocusThenFindsCorrectBestFocusPosition()
    {
        // given
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAutoFocusSessionAsync(ct);

        // when
        var (converged, baseline) = await ctx.Session.AutoFocusAsync(0, ct);

        // then: should converge
        converged.ShouldBeTrue("auto-focus should converge");
        baseline.IsValid.ShouldBeTrue("baseline should be valid");
        baseline.MedianHfd.ShouldBeGreaterThan(0, "baseline HFD should be positive");

        // focuser should be near the true best focus position
        var finalPos = await ctx.Focuser.GetPositionAsync(ct);
        output.WriteLine($"True best focus: {TrueBestFocusPosition}, found: {finalPos}, baseline HFD: {baseline.MedianHfd:F2}");

        Math.Abs(finalPos - TrueBestFocusPosition).ShouldBeLessThan(30, "focuser should be within 30 steps of true best focus");
    }

    /// <summary>
    /// A focuser that stops saying whether it moves costs this autofocus, not the run. An ASCOM one's lost reply read as "not moving", and the V was measured
    /// while the focuser was on its way; any other driver's was thrown out of the run.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AFocuserThatStopsAnsweringCostsTheAutoFocusAndNotTheRun()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAutoFocusSessionAsync(ct);
        ctx.Focuser.UnansweredReads[nameof(IFocuserDriver.GetIsMovingAsync)] = int.MaxValue;

        var (converged, _) = await ctx.Session.AutoFocusAsync(0, ct);

        converged.ShouldBeFalse();
        ctx.Session.ActiveFocusSamples.ShouldBeEmpty();
    }

    /// <summary>One that something holds went on saying that it moves, and the run waited for it over a tracking mount until somebody came.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AFocuserThatIsStuckCostsTheAutoFocusAndNotTheRun()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAutoFocusSessionAsync(ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        var hourAngleBefore = ctx.Session.MountState.HourAngle;
        ctx.Focuser.IsStuck = true;

        var (converged, _) = await ctx.Session.AutoFocusAsync(0, ct);

        converged.ShouldBeFalse();
        (await ctx.Focuser.GetIsMovingAsync(ct)).ShouldBeFalse("it was halted");
        (ctx.Session.MountState.HourAngle - hourAngleBefore).ShouldBeGreaterThan(4.5 / 60, "the mount was looked at all the while, which is what keeps its limits");
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenAFocuserWhoseCounterGoesNegativeWhenBestFocusIsBelowZeroThenAutoFocusFindsIt()
    {
        // A QHY QFOC's counter is signed (it read -559 on connect, #1763). With best focus at -40 and the focuser at 10,
        // the 200-step sweep must run from -90 to 110 around it: clamped to start at 0 it saw only one arm of the V, and
        // the best focus it fitted was clamped to 0 again before the move.
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        const int bestFocus = -40;
        ctx.Focuser.MinStep = -2000;
        ctx.Camera.TrueBestFocus = bestFocus;
        await ctx.Focuser.BeginMoveAsync(10, ct);
        while (await ctx.Focuser.GetIsMovingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }

        var (converged, _) = await ctx.Session.AutoFocusAsync(0, ct);

        converged.ShouldBeTrue("auto-focus should converge across zero");
        var finalPos = await ctx.Focuser.GetPositionAsync(ct);
        output.WriteLine($"True best focus: {bestFocus}, found: {finalPos}");
        finalPos.ShouldBeLessThan(0, "best focus is below zero, and nothing may clamp it to 0");
        Math.Abs(finalPos - bestFocus).ShouldBeLessThan(30, "focuser should be within 30 steps of true best focus");
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenAutoFocusWhenBacklashConfiguredThenApproachesFromBelow()
    {
        // given: focuser starts above best focus, backlash = 20
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAutoFocusSessionAsync(ct);

        // when
        var (converged, _) = await ctx.Session.AutoFocusAsync(0, ct);

        // then: should still converge despite backlash
        converged.ShouldBeTrue("auto-focus should converge with backlash compensation");

        var finalPos = await ctx.Focuser.GetPositionAsync(ct);
        output.WriteLine($"Final position: {finalPos}");
        Math.Abs(finalPos - TrueBestFocusPosition).ShouldBeLessThan(30);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenSyntheticStarsWhenAutoFocusAllTelescopesThenBaselineHfdStored()
    {
        // given
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAutoFocusSessionAsync(ct);

        // when
        var allConverged = await ctx.Session.AutoFocusAllTelescopesAsync(ct);

        // then
        allConverged.ShouldBeTrue("all telescopes should converge");

        // Verify baseline metrics are stored for the current observation
        ctx.Session.BaselineByObservation.ShouldContainKey(0);
        var baselines = ctx.Session.BaselineByObservation[0];
        baselines.Length.ShouldBe(1);
        baselines[0].IsValid.ShouldBeTrue("baseline should be valid");
        baselines[0].MedianHfd.ShouldBeGreaterThan(0);
        baselines[0].MedianFwhm.ShouldBeGreaterThan(0);
        baselines[0].StarCount.ShouldBeGreaterThan(3);
        output.WriteLine($"Baseline HFD: {baselines[0].MedianHfd:F2}, FWHM: {baselines[0].MedianFwhm:F2}, Stars: {baselines[0].StarCount}");
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenSyntheticStarFieldWhenImageTakenAtBestFocusThenStarsDetectedWithGoodHFD()
    {
        // given: camera at best focus
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProviderWrapper();
        var external = new FakeExternal(output, timeProvider);
        var cameraDevice = new FakeDevice(DeviceType.Camera, 1);
        await using var cameraDriver = new FakeCameraDriver(cameraDevice, external.BuildServiceProvider());
        await cameraDriver.ConnectAsync(ct);
        cameraDriver.TrueBestFocus = TrueBestFocusPosition;
        cameraDriver.BinX = 1;
        cameraDriver.NumX = 512;
        cameraDriver.NumY = 512;
        cameraDriver.FocusPosition = TrueBestFocusPosition; // at perfect focus

        // when: take an exposure
        await cameraDriver.StartExposureAsync(TimeSpan.FromSeconds(2), cancellationToken: ct);
        await timeProvider.SleepAsync(TimeSpan.FromSeconds(3), ct);
        var image = await ((ICameraDriver)cameraDriver).GetImageAsync(ct);

        // then: should produce detectable stars with tight HFD
        image.ShouldNotBeNull();
        var stars = await image.FindStarsAsync(0, snrMin: 10, cancellationToken: ct);
        output.WriteLine($"Stars detected: {stars.Count}");
        stars.Count.ShouldBeGreaterThan(3, "should detect stars in synthetic image");

        var medianHfd = stars.MapReduceStarProperty(SampleKind.HFD, AggregationMethod.Median);
        output.WriteLine($"Median HFD at best focus: {medianHfd:F2}");
        medianHfd.ShouldBeGreaterThan(0);

        // At perfect focus, HFD should be small (the hyperbola minimum A ≈ 2.0)
        medianHfd.ShouldBeLessThan(10.0f, "HFD at best focus should be small");
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenSyntheticStarFieldWhenDefocusedThenHFDIncreases()
    {
        // given
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProviderWrapper();
        var external = new FakeExternal(output, timeProvider);
        var cameraDevice = new FakeDevice(DeviceType.Camera, 1);
        await using var cameraDriver = new FakeCameraDriver(cameraDevice, external.BuildServiceProvider());
        await cameraDriver.ConnectAsync(ct);
        cameraDriver.TrueBestFocus = TrueBestFocusPosition;
        cameraDriver.BinX = 1;
        cameraDriver.NumX = 512;
        cameraDriver.NumY = 512;

        // when: take image at focus
        cameraDriver.FocusPosition = TrueBestFocusPosition;
        await cameraDriver.StartExposureAsync(TimeSpan.FromSeconds(2), cancellationToken: ct);
        await timeProvider.SleepAsync(TimeSpan.FromSeconds(3), ct);
        var focusedImage = await ((ICameraDriver)cameraDriver).GetImageAsync(ct);

        // and: take image defocused by 100 steps
        cameraDriver.FocusPosition = TrueBestFocusPosition + 100;
        await cameraDriver.StartExposureAsync(TimeSpan.FromSeconds(2), cancellationToken: ct);
        await timeProvider.SleepAsync(TimeSpan.FromSeconds(3), ct);
        var defocusedImage = await ((ICameraDriver)cameraDriver).GetImageAsync(ct);

        // then: defocused HFD should be larger
        focusedImage.ShouldNotBeNull();
        defocusedImage.ShouldNotBeNull();

        var focusedStars = await focusedImage.FindStarsAsync(0, snrMin: 10, cancellationToken: ct);
        var defocusedStars = await defocusedImage.FindStarsAsync(0, snrMin: 10, cancellationToken: ct);

        focusedStars.Count.ShouldBeGreaterThan(0, "should detect stars at focus");
        defocusedStars.Count.ShouldBeGreaterThan(0, "should detect stars when defocused");

        var focusedHfd = focusedStars.MapReduceStarProperty(SampleKind.HFD, AggregationMethod.Median);
        var defocusedHfd = defocusedStars.MapReduceStarProperty(SampleKind.HFD, AggregationMethod.Median);

        output.WriteLine($"Focused HFD: {focusedHfd:F2}, Defocused HFD: {defocusedHfd:F2}");
        defocusedHfd.ShouldBeGreaterThan(focusedHfd, "defocused image should have larger HFD");
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenVCurveSamplesWhenHyperbolaFitThenBestFocusMatchesTruePosition()
    {
        // given: collect V-curve data from synthetic images at known positions
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProviderWrapper();
        var external = new FakeExternal(output, timeProvider);
        var cameraDevice = new FakeDevice(DeviceType.Camera, 1);
        await using var cameraDriver = new FakeCameraDriver(cameraDevice, external.BuildServiceProvider());
        await cameraDriver.ConnectAsync(ct);
        cameraDriver.TrueBestFocus = TrueBestFocusPosition;
        cameraDriver.BinX = 1;
        cameraDriver.NumX = 512;
        cameraDriver.NumY = 512;

        var sampleMap = new MetricSampleMap(SampleKind.HFD, AggregationMethod.Median);
        var stepSize = 50;
        var startPos = TrueBestFocusPosition - 200;

        for (var i = 0; i < 9; i++)
        {
            var pos = startPos + i * stepSize;
            cameraDriver.FocusPosition = pos;
            await cameraDriver.StartExposureAsync(TimeSpan.FromSeconds(2), cancellationToken: ct);
            await timeProvider.SleepAsync(TimeSpan.FromSeconds(3), ct);
            var image = await ((ICameraDriver)cameraDriver).GetImageAsync(ct);
            image.ShouldNotBeNull();

            var stars = await image.FindStarsAsync(0, snrMin: 10, cancellationToken: ct);
            if (stars.Count > 3)
            {
                var hfd = stars.MapReduceStarProperty(SampleKind.HFD, AggregationMethod.Median);
                sampleMap.AddSampleAtFocusPosition(pos, hfd);
                output.WriteLine($"Pos={pos} Stars={stars.Count} HFD={hfd:F2}");
            }
            else
            {
                output.WriteLine($"Pos={pos} too few stars ({stars.Count})");
            }
        }

        // when: fit hyperbola
        var success = sampleMap.TryGetBestFocusSolution(out var solution, out var min, out var max);

        // then
        success.ShouldBeTrue("hyperbola fit should succeed");
        solution.ShouldNotBeNull();
        output.WriteLine($"Best focus: {solution.Value.BestFocus:F1}, A={solution.Value.A:F2}, B={solution.Value.B:F2}, Error={solution.Value.Error:F4}");

        Math.Abs(solution.Value.BestFocus - TrueBestFocusPosition).ShouldBeLessThan(30,
            $"fitted best focus ({solution.Value.BestFocus:F1}) should be within 30 steps of true ({TrueBestFocusPosition})");
    }
}
