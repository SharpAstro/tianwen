using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing.PolarAlignment;
using Xunit;
using static TianWen.Lib.Astrometry.Constants;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// Functional tests for <see cref="PolarAlignmentSession"/>. Uses an
    /// NSubstitute mount + a synthetic <see cref="ICaptureSource"/> that
    /// fakes plate-solve outputs based on the mount's known polar offset.
    /// Validates: Phase A axis recovery wiring, frame-2 retry loop,
    /// reverse-axis restore on dispose, refinement loop settling.
    /// </summary>
    [Collection("Astrometry")]
    public class PolarAlignmentSessionTests
    {
        // Standard test site: lat=45deg, long=0, sea-level, std atm.
        private static readonly PolarAlignmentSite TestSite = new(
            LatitudeDeg: 45.0, LongitudeDeg: 0.0, ElevationM: 0.0,
            PressureHPa: 1010.0, TemperatureC: 10.0);

        // Ground-truth mount-axis offset: tilted 1deg from the J2000 north pole toward RA=6h.
        private static readonly Vec3 GroundTruthAxis = PolarAxisSolver.RaDecToUnitVec(6.0, 89.0);

        [Fact]
        public async Task SolveAsync_RecoversGroundTruthAxisFromSyntheticRotation()
        {
            var mount = BuildMockMount();
            var ext = Substitute.For<IExternal>();
            var solver = Substitute.For<IPlateSolver>();
            var time = new FakeTimeProviderWrapper();

            // Capture source synthesises v1 at "any RA position", then v2 = Rotate(v1, GroundTruthAxis, delta).
            // We don't simulate the mount's actual RA: it's enough that the camera reports a v2
            // consistent with a clean rotation around the ground-truth axis.
            var source = new SyntheticAxisCaptureSource(GroundTruthAxis, deltaRad: 60.0 * DEGREES2RADIANS, timeProvider: time);

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = 60.0,
                SettleSeconds = 0, // skip settle in test
                MaxFrame2Retries = 0,
                ReferenceFrameAverages = 1,
                MinStarsForSolve = 25, // align with synthetic solver's matched-stars output (ramp + Phase B gates)
                RotationMinStars = 25, // align with synthetic solver's matched-stars output // synthetic source returns v1/v2 on call-count basis; averaging confuses it
            };

            await using var session = new PolarAlignmentSession(
                ext, mount, source, solver, time, NullLogger.Instance, TestSite, config);

            var result = await session.SolveAsync(CancellationToken.None);

            result.Success.ShouldBeTrue(result.FailureReason);
            // Recovered axis matches ground truth within sub-arcsec (synthetic geometry, no noise).
            var dot = Math.Clamp(Vec3.Dot(result.AxisJ2000, GroundTruthAxis), -1.0, 1.0);
            var angularErrorArcsec = Math.Acos(dot) * RAD2SEC;
            angularErrorArcsec.ShouldBeLessThan(2.0, $"axis recovered to {angularErrorArcsec:F3} arcsec");

            // Total error magnitude should be ~60' (1 degree offset).
            result.TotalErrorArcmin.ShouldBeInRange(40.0, 90.0,
                $"reported {result.TotalErrorArcmin:F2} arcmin (cos(45) factor not applied here)");

            // Measured rotation matches commanded to sub-arcsec on synthetic
            // input (no mount slop, no sidereal contamination). Real hardware
            // will diverge: that's the diagnostic value of exposing both.
            var measuredDeg = result.MeasuredRotationRad * RADIANS2DEGREES;
            var commandedDeg = result.CommandedRotationRad * RADIANS2DEGREES;
            commandedDeg.ShouldBe(60.0, tolerance: 0.5,
                $"commanded rotation should reflect rate*elapsed near 60deg (got {commandedDeg:F3}deg)");
            (measuredDeg - commandedDeg).ShouldBe(0.0, tolerance: 0.001,
                $"measured ({measuredDeg:F4}deg) should equal commanded ({commandedDeg:F4}deg) on noise-free synthetic input");
        }

        [Fact]
        public async Task DisposeAsync_AfterSolve_IssuesReverseMoveAxisWithNegatedRate()
        {
            var mount = BuildMockMount();
            var ext = Substitute.For<IExternal>();
            var solver = Substitute.For<IPlateSolver>();
            var time = new FakeTimeProviderWrapper();
            var source = new SyntheticAxisCaptureSource(GroundTruthAxis, deltaRad: 60.0 * DEGREES2RADIANS, timeProvider: time);

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = 60.0, SettleSeconds = 0, MaxFrame2Retries = 0,
                OnDone = PolarAlignmentOnDone.ReverseAxisBack,
                ReferenceFrameAverages = 1,
                MinStarsForSolve = 25, // align with synthetic solver's matched-stars output (ramp + Phase B gates)
                RotationMinStars = 25, // align with synthetic solver's matched-stars output
            };

            var session = new PolarAlignmentSession(ext, mount, source, solver, time, NullLogger.Instance, TestSite, config);
            (await session.SolveAsync(CancellationToken.None)).Success.ShouldBeTrue();

            await session.DisposeAsync();

            // First MoveAxis: forward at +rate. Second: stop (rate=0). Third: reverse at -rate. Fourth: stop.
            var calls = mount.ReceivedCalls();
            var moveAxisRates = new List<double>();
            foreach (var call in calls)
            {
                if (call.GetMethodInfo().Name != "MoveAxisAsync") continue;
                var args = call.GetArguments();
                moveAxisRates.Add((double)args[1]!);
            }
            moveAxisRates.Count.ShouldBeGreaterThanOrEqualTo(4);
            moveAxisRates[0].ShouldBeGreaterThan(0); // forward
            moveAxisRates[1].ShouldBe(0);            // stop
            moveAxisRates[2].ShouldBeLessThan(0);    // reverse
            moveAxisRates[3].ShouldBe(0);            // stop
            // Forward and reverse magnitudes match (symmetric restore).
            Math.Abs(Math.Abs(moveAxisRates[0]) - Math.Abs(moveAxisRates[2])).ShouldBeLessThan(1e-9);
        }

        [Fact]
        public async Task DisposeAsync_LeaveInPlace_DoesNotIssueReverseMoveAxis()
        {
            var mount = BuildMockMount();
            var ext = Substitute.For<IExternal>();
            var solver = Substitute.For<IPlateSolver>();
            var time = new FakeTimeProviderWrapper();
            var source = new SyntheticAxisCaptureSource(GroundTruthAxis, deltaRad: 60.0 * DEGREES2RADIANS, timeProvider: time);

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = 60.0, SettleSeconds = 0, MaxFrame2Retries = 0,
                OnDone = PolarAlignmentOnDone.LeaveInPlace,
                ReferenceFrameAverages = 1,
                MinStarsForSolve = 25, // align with synthetic solver's matched-stars output (ramp + Phase B gates)
                RotationMinStars = 25, // align with synthetic solver's matched-stars output
            };

            var session = new PolarAlignmentSession(ext, mount, source, solver, time, NullLogger.Instance, TestSite, config);
            (await session.SolveAsync(CancellationToken.None)).Success.ShouldBeTrue();
            await session.DisposeAsync();

            // After Phase A there should be exactly two MoveAxis calls (forward + stop). No reverse.
            int moveCount = 0;
            foreach (var call in mount.ReceivedCalls())
                if (call.GetMethodInfo().Name == "MoveAxisAsync") moveCount++;
            moveCount.ShouldBe(2, "LeaveInPlace must not issue reverse MoveAxis");
        }

        /// <summary>The claim on the mount is given back after the dispose: whatever takes the mount next must not find it on its way to the park.</summary>
        [Fact]
        public async Task DisposeAsync_Park_WaitsUntilTheMountIsParked()
        {
            var mount = BuildMockMount();
            mount.CanPark.Returns(true);
            mount.IsSlewingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true), ValueTask.FromResult(true), ValueTask.FromResult(false));
            mount.AtParkAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(false), ValueTask.FromResult(false), ValueTask.FromResult(true));
            var time = new FakeTimeProviderWrapper();
            var source = new SyntheticAxisCaptureSource(GroundTruthAxis, deltaRad: 60.0 * DEGREES2RADIANS, timeProvider: time);

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = 60.0, SettleSeconds = 0, MaxFrame2Retries = 0,
                OnDone = PolarAlignmentOnDone.Park,
                ReferenceFrameAverages = 1,
                MinStarsForSolve = 25, // align with synthetic solver's matched-stars output (ramp + Phase B gates)
                RotationMinStars = 25, // align with synthetic solver's matched-stars output
            };

            var session = new PolarAlignmentSession(Substitute.For<IExternal>(), mount, source, Substitute.For<IPlateSolver>(), time, NullLogger.Instance, TestSite, config);
            (await session.SolveAsync(CancellationToken.None)).Success.ShouldBeTrue();
            mount.ClearReceivedCalls();

            await session.DisposeAsync();

            await mount.Received(1).ParkAsync(Arg.Any<CancellationToken>());
            await mount.Received(3).AtParkAsync(Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task SolveAsync_Frame2Fails_RetriesUpToConfiguredLimit()
        {
            var mount = BuildMockMount();
            var ext = Substitute.For<IExternal>();
            var solver = Substitute.For<IPlateSolver>();
            var time = new FakeTimeProviderWrapper();

            // Source: v1 succeeds, frame-2 fails twice, then succeeds.
            var source = new SyntheticAxisCaptureSource(GroundTruthAxis, deltaRad: 60.0 * DEGREES2RADIANS)
            {
                Frame2InitialFailures = 2
            };

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = 60.0, SettleSeconds = 0, MaxFrame2Retries = 3,
                ReferenceFrameAverages = 1,
                MinStarsForSolve = 25, // align with synthetic solver's matched-stars output (ramp + Phase B gates)
                RotationMinStars = 25, // align with synthetic solver's matched-stars output
            };

            await using var session = new PolarAlignmentSession(
                ext, mount, source, solver, time, NullLogger.Instance, TestSite, config);

            var result = await session.SolveAsync(CancellationToken.None);

            result.Success.ShouldBeTrue(result.FailureReason);
            source.Frame2AttemptCount.ShouldBe(3); // 2 fails + 1 success
        }

        [Fact]
        public async Task SolveAsync_Frame2ExhaustsRetries_FailsButPreservesPhaseACompletedForReverseRestore()
        {
            var mount = BuildMockMount();
            var ext = Substitute.For<IExternal>();
            var solver = Substitute.For<IPlateSolver>();
            var time = new FakeTimeProviderWrapper();

            var source = new SyntheticAxisCaptureSource(GroundTruthAxis, deltaRad: 60.0 * DEGREES2RADIANS)
            {
                Frame2InitialFailures = 99 // never succeeds within retry budget
            };

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = 60.0, SettleSeconds = 0, MaxFrame2Retries = 2,
                ReferenceFrameAverages = 1,
                MinStarsForSolve = 25, // align with synthetic solver's matched-stars output (ramp + Phase B gates)
                RotationMinStars = 25, // align with synthetic solver's matched-stars output
            };

            var session = new PolarAlignmentSession(ext, mount, source, solver, time, NullLogger.Instance, TestSite, config);

            var result = await session.SolveAsync(CancellationToken.None);
            result.Success.ShouldBeFalse();
            result.FailureReason.ShouldNotBeNull().ShouldContain("Frame 2 plate solve failed");

            // Reverse-restore should still run because we already rotated the mount.
            await session.DisposeAsync();
            int reverseCount = 0;
            foreach (var call in mount.ReceivedCalls())
                if (call.GetMethodInfo().Name == "MoveAxisAsync" && (double)call.GetArguments()[1]! < 0) reverseCount++;
            reverseCount.ShouldBeGreaterThan(0, "reverse-restore must run even after frame-2 exhaustion");
        }

        [Fact]
        public async Task SolveAsync_WhenSourceSuppliesFailureReason_SurfacesItVerbatim()
        {
            var mount = BuildMockMount();
            var ext = Substitute.For<IExternal>();
            var solver = Substitute.For<IPlateSolver>();
            var time = new FakeTimeProviderWrapper();

            // Source returns Success=false on every rung with a structured reason; 
            // exactly what GuiderCaptureSource does when PHD2 'Save Images' is disabled.
            const string SourceReason = "Guider produced no frame on disk \u2014 enable 'Save Images' in PHD2.";
            var source = new FailingCaptureSource(SourceReason);

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = 60.0, SettleSeconds = 0, MaxFrame2Retries = 0,
                ReferenceFrameAverages = 1,
                MinStarsForSolve = 25, // align with synthetic solver's matched-stars output (ramp + Phase B gates)
                RotationMinStars = 25, // align with synthetic solver's matched-stars output
            };

            await using var session = new PolarAlignmentSession(
                ext, mount, source, solver, time, NullLogger.Instance, TestSite, config);

            var result = await session.SolveAsync(CancellationToken.None);

            result.Success.ShouldBeFalse();
            result.FailureReason.ShouldBe(SourceReason);
        }

        [Fact]
        public async Task RefineAsync_PopulatesOverlay_WithTruePoleAndAxisSkyPositions()
        {
            var mount = BuildMockMount();
            var ext = Substitute.For<IExternal>();
            var time = new FakeTimeProviderWrapper();
            var source = new SyntheticAxisCaptureSource(GroundTruthAxis, deltaRad: 60.0 * DEGREES2RADIANS, timeProvider: time);

            // Phase B uses CaptureAsync + IPlateSolver. The substitute solver
            // returns a WCS whose CenterRA / CenterDec map back to the
            // synthetic v2 unit vector that Phase A would have produced. No CD
            // matrix on the synthetic WCS so the IncrementalSolver stays
            // unseeded and the orchestrator runs the full-solve path each
            // tick -- behaviour matches the pre-incremental test contract.
            var v2 = PolarAxisSolver.Rotate(SyntheticAxisCaptureSource.SeedV1, GroundTruthAxis, 60.0 * DEGREES2RADIANS);
            var (v2Ra, v2Dec) = PolarAxisSolver.UnitVecToRaDec(v2);
            var solver = new SyntheticPlateSolver(new WCS(v2Ra, v2Dec), matchedStars: 25, timeProvider: time);

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = 60.0, SettleSeconds = 0, MaxFrame2Retries = 0,
                SmoothingWindow = 1,
                ReferenceFrameAverages = 1,
                MinStarsForSolve = 25, // align with synthetic solver's matched-stars output (ramp + Phase B gates)
                RotationMinStars = 25, // align with synthetic solver's matched-stars output
            };

            await using var session = new PolarAlignmentSession(
                ext, mount, source, solver, time, NullLogger.Instance, TestSite, config);
            (await session.SolveAsync(CancellationToken.None)).Success.ShouldBeTrue();

            using var ctsLoop = new CancellationTokenSource();
            LiveSolveResult? firstTick = null;
            await foreach (var tick in session.RefineAsync(ctsLoop.Token))
            {
                firstTick = tick;
                ctsLoop.Cancel();
                break;
            }

            firstTick.ShouldNotBeNull();
            var overlay = firstTick.Value.Overlay.ShouldNotBeNull();

            // True pole sits at J2000 (RA=0h, Dec=+90 for the northern test site).
            overlay.TruePoleRaHours.ShouldBe(0.0);
            overlay.TruePoleDecDeg.ShouldBe(90.0);
            overlay.Hemisphere.ShouldBe(Hemisphere.North);

            // Axis recovered close to ground truth (RA=6h, Dec=89), sub-arcsec on synthetic input.
            overlay.AxisRaHours.ShouldBeInRange(5.99, 6.01);
            overlay.AxisDecDeg.ShouldBeInRange(88.99, 89.01);

            overlay.RingRadiiArcmin.ShouldBe(ImmutableArray.Create(5f, 15f, 30f));
        }

        /// <summary>
        /// End-to-end correctness test for <see cref="PolarAlignmentSession.RefineAsync"/>:
        /// Phase A captures v1/v2 at sim Az=60', then the user "adjusts polar
        /// knobs" by moving the synthetic axis through a sweep
        /// [60', 45', 30', 15', 0']. Each refine tick must report an Az error
        /// matching the current sim within 2arcmin, validating that the
        /// Jacobian live tracker (LiveAxisRefiner) is wired correctly through
        /// the orchestrator -- not just unit-tested in isolation.
        ///
        /// Closes the gap between the Phase A round-trip test and the GUI: a
        /// regression that breaks the wiring (e.g. wrong v2 baseline, missing
        /// SiderealNormalise, swapped reference UTC) would surface here, not
        /// only in real hardware runs.
        /// </summary>
        [Fact]
        public async Task RefineAsync_TracksSimSweep_OverFiveTicks()
        {
            // South-hemisphere fixture matches the FakeSkywatcher unit tests so
            // we can reuse the same proven (axis -> v) synthesis path.
            const double siteLatDeg = -37.5;
            const double siteLonDeg = 145.9;
            const double siteElevM = 50.0;
            var testUtc = new DateTimeOffset(2026, 4, 27, 10, 0, 0, TimeSpan.Zero);
            var site = new PolarAlignmentSite(
                LatitudeDeg: siteLatDeg, LongitudeDeg: siteLonDeg, ElevationM: siteElevM,
                PressureHPa: 1010.0, TemperatureC: 10.0);
            const Hemisphere hemisphere = Hemisphere.South;

            var time = new FakeTimeProviderWrapper(testUtc);
            var mount = BuildMockMount();
            var ext = Substitute.For<IExternal>();

            // Phase A geometry: encoder1 at HA=3h, rotate by delta=60deg, sim Az=60'.
            const double encoder1Rad = Math.PI / 4;
            const double rotationDeg = 60.0;
            const double simInitialAz = 60.0;
            var deltaRad = rotationDeg * Math.PI / 180.0;

            var axisInitial = FakeSkywatcherMountDriver.TopocentricMisalignmentToJ2000Axis(
                siteLatDeg, siteLonDeg, siteElevM, testUtc,
                azErrArcmin: simInitialAz, altErrArcmin: 0.0, hemisphere, time);
            var (ra1, dec1) = FakeSkywatcherMountDriver.ApplyPolarMisalignment(axisInitial, hemisphere, encoder1Rad);
            var v1 = PolarAxisSolver.RaDecToUnitVec(ra1, dec1);
            var (ra2, dec2) = FakeSkywatcherMountDriver.ApplyPolarMisalignment(axisInitial, hemisphere, encoder1Rad + deltaRad);
            var v2 = PolarAxisSolver.RaDecToUnitVec(ra2, dec2);

            // Refine sweep: encoder stays at encoder1+delta (user does not
            // turn RA during refining); only the axis moves as polar knobs
            // are adjusted, sweeping sim Az from initial down through 0.
            // Plain array (not ReadOnlySpan) because the async method body
            // crosses await/yield boundaries which spans cannot survive.
            double[] simSequence = [60.0, 45.0, 30.0, 15.0, 0.0];
            var refineWcsSequence = new List<WCS>(simSequence.Length);
            foreach (var simAz in simSequence)
            {
                var axisI = FakeSkywatcherMountDriver.TopocentricMisalignmentToJ2000Axis(
                    siteLatDeg, siteLonDeg, siteElevM, testUtc,
                    azErrArcmin: simAz, altErrArcmin: 0.0, hemisphere, time);
                var (raNow, decNow) = FakeSkywatcherMountDriver.ApplyPolarMisalignment(axisI, hemisphere, encoder1Rad + deltaRad);
                refineWcsSequence.Add(new WCS(raNow, decNow));
            }

            var source = new ScriptedTwoFrameSource(v1, v2, matchedStars: 25);
            var solver = new ScriptedPlateSolver(refineWcsSequence, matchedStars: 25);

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = rotationDeg,
                SettleSeconds = 0,
                MaxFrame2Retries = 0,
                ReferenceFrameAverages = 1,
                RotationMinStars = 25,
                MinStarsForSolve = 25,
                SmoothingWindow = 1, // raw values per tick, no EWMA lag
                UseIncrementalSolver = false, // force the full-solve path each tick
                RefineFullSolveInterval = 0,
            };

            await using var session = new PolarAlignmentSession(
                ext, mount, source, solver, time, NullLogger.Instance, site, config);

            (await session.SolveAsync(CancellationToken.None)).Success.ShouldBeTrue();

            using var ctsLoop = new CancellationTokenSource();
            var observed = new List<(double azArcmin, double altArcmin)>();
            var observedWcsCenters = new List<(double ra, double dec)>();
            await foreach (var tick in session.RefineAsync(ctsLoop.Token))
            {
                // Lock in: the orchestrator must surface the live solve's WCS
                // on every successful tick. The host (PolarAlignmentRun's
                // onFrameSolved, in the GUI and the node) propagates it to the mini-viewer's
                // PreviewPlateSolveResult so the polar overlay's sky->pixel
                // projection tracks the *current* refine pose; without this
                // the overlay projects through a stale Phase-A WCS and the
                // markers land off-screen.
                tick.Wcs.ShouldNotBeNull("RefineAsync must surface the live WCS so the host can rebind viewer.Wcs each tick");
                observedWcsCenters.Add((tick.Wcs.Value.CenterRA, tick.Wcs.Value.CenterDec));
                var azArcmin = tick.AzErrorRad * RADIANS2DEGREES * 60.0;
                var altArcmin = tick.AltErrorRad * RADIANS2DEGREES * 60.0;
                observed.Add((azArcmin, altArcmin));
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"sim Az={simSequence[observed.Count - 1],5:F1}'  ->  reported Az={azArcmin,7:F2}'  Alt={altArcmin,7:F2}'");
                if (observed.Count >= simSequence.Length)
                {
                    ctsLoop.Cancel();
                    break;
                }
            }

            observed.Count.ShouldBe(simSequence.Length);
            for (int i = 0; i < simSequence.Length; i++)
            {
                observed[i].azArcmin.ShouldBe(simSequence[i], tolerance: 2.0,
                    $"tick {i}: sim Az={simSequence[i]:F1}' but reported {observed[i].azArcmin:F2}'");
                observed[i].altArcmin.ShouldBe(0.0, tolerance: 2.0,
                    $"tick {i}: pure-Az sim should give Alt~0 but reported {observed[i].altArcmin:F2}'");
            }
        }

        /// <summary>
        /// Symmetric test to <see cref="RefineAsync_TracksSimSweep_OverFiveTicks"/>
        /// but exercising the *alt* component instead of az. The original
        /// sweep test only varied azimuth; a regression that breaks alt
        /// tracking (e.g. a sign or scale bug in the J2000-axis to (az, alt)
        /// projection) wouldn't surface there.
        ///
        /// User-reported regression case: at sim Az=30', Alt=-10', recovered
        /// axis tracked az 1:1 (30 -> 0 reported correctly) but alt only
        /// tracked half (-10 -> -5 reported). This test catches that pattern.
        /// </summary>
        [Fact]
        public async Task RefineAsync_TracksAltSimSweep_OverFiveTicks()
        {
            const double siteLatDeg = -37.5;
            const double siteLonDeg = 145.9;
            const double siteElevM = 50.0;
            var testUtc = new DateTimeOffset(2026, 4, 27, 10, 0, 0, TimeSpan.Zero);
            var site = new PolarAlignmentSite(
                LatitudeDeg: siteLatDeg, LongitudeDeg: siteLonDeg, ElevationM: siteElevM,
                PressureHPa: 1010.0, TemperatureC: 10.0);
            const Hemisphere hemisphere = Hemisphere.South;

            var time = new FakeTimeProviderWrapper(testUtc);
            var mount = BuildMockMount();
            var ext = Substitute.For<IExternal>();

            const double encoder1Rad = Math.PI / 4;
            const double rotationDeg = 60.0;
            const double simInitialAlt = 60.0; // pure alt initial misalignment
            var deltaRad = rotationDeg * Math.PI / 180.0;

            var axisInitial = FakeSkywatcherMountDriver.TopocentricMisalignmentToJ2000Axis(
                siteLatDeg, siteLonDeg, siteElevM, testUtc,
                azErrArcmin: 0.0, altErrArcmin: simInitialAlt, hemisphere, time);
            var (ra1, dec1) = FakeSkywatcherMountDriver.ApplyPolarMisalignment(axisInitial, hemisphere, encoder1Rad);
            var v1 = PolarAxisSolver.RaDecToUnitVec(ra1, dec1);
            var (ra2, dec2) = FakeSkywatcherMountDriver.ApplyPolarMisalignment(axisInitial, hemisphere, encoder1Rad + deltaRad);
            var v2 = PolarAxisSolver.RaDecToUnitVec(ra2, dec2);

            double[] simSequence = [60.0, 45.0, 30.0, 15.0, 0.0];
            var refineWcsSequence = new List<WCS>(simSequence.Length);
            foreach (var simAlt in simSequence)
            {
                var axisI = FakeSkywatcherMountDriver.TopocentricMisalignmentToJ2000Axis(
                    siteLatDeg, siteLonDeg, siteElevM, testUtc,
                    azErrArcmin: 0.0, altErrArcmin: simAlt, hemisphere, time);
                var (raNow, decNow) = FakeSkywatcherMountDriver.ApplyPolarMisalignment(axisI, hemisphere, encoder1Rad + deltaRad);
                refineWcsSequence.Add(new WCS(raNow, decNow));
            }

            var source = new ScriptedTwoFrameSource(v1, v2, matchedStars: 25);
            var solver = new ScriptedPlateSolver(refineWcsSequence, matchedStars: 25);

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = rotationDeg,
                SettleSeconds = 0,
                MaxFrame2Retries = 0,
                ReferenceFrameAverages = 1,
                RotationMinStars = 25,
                MinStarsForSolve = 25,
                SmoothingWindow = 1,
                UseIncrementalSolver = false,
                RefineFullSolveInterval = 0,
            };

            await using var session = new PolarAlignmentSession(
                ext, mount, source, solver, time, NullLogger.Instance, site, config);

            (await session.SolveAsync(CancellationToken.None)).Success.ShouldBeTrue();

            using var ctsLoop = new CancellationTokenSource();
            var observed = new List<(double azArcmin, double altArcmin)>();
            await foreach (var tick in session.RefineAsync(ctsLoop.Token))
            {
                tick.Wcs.ShouldNotBeNull();
                var azArcmin = tick.AzErrorRad * RADIANS2DEGREES * 60.0;
                var altArcmin = tick.AltErrorRad * RADIANS2DEGREES * 60.0;
                observed.Add((azArcmin, altArcmin));
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"sim Alt={simSequence[observed.Count - 1],5:F1}'  ->  reported Az={azArcmin,7:F2}'  Alt={altArcmin,7:F2}'");
                if (observed.Count >= simSequence.Length)
                {
                    ctsLoop.Cancel();
                    break;
                }
            }

            observed.Count.ShouldBe(simSequence.Length);
            for (int i = 0; i < simSequence.Length; i++)
            {
                observed[i].altArcmin.ShouldBe(simSequence[i], tolerance: 2.0,
                    $"tick {i}: sim Alt={simSequence[i]:F1}' but reported {observed[i].altArcmin:F2}'");
                observed[i].azArcmin.ShouldBe(0.0, tolerance: 2.0,
                    $"tick {i}: pure-Alt sim should give Az~0 but reported {observed[i].azArcmin:F2}'");
            }
        }

        /// <summary>
        /// Combined az+alt sweep: user starts at sim Az=30', Alt=-10' and
        /// adjusts both knobs simultaneously down to (0, 0). This is the
        /// exact case the GUI surfaced as a 53%-of-expected alt undertracking
        /// while az tracked at 107%. If the bug is pure live-refiner math, this
        /// test will show it independent of plate-solve noise.
        /// </summary>
        [Fact]
        public async Task RefineAsync_TracksCombinedAzAltSweep_OverFiveTicks()
        {
            const double siteLatDeg = -37.5;
            const double siteLonDeg = 145.9;
            const double siteElevM = 50.0;
            var testUtc = new DateTimeOffset(2026, 4, 27, 10, 0, 0, TimeSpan.Zero);
            var site = new PolarAlignmentSite(
                LatitudeDeg: siteLatDeg, LongitudeDeg: siteLonDeg, ElevationM: siteElevM,
                PressureHPa: 1010.0, TemperatureC: 10.0);
            const Hemisphere hemisphere = Hemisphere.South;

            var time = new FakeTimeProviderWrapper(testUtc);
            var mount = BuildMockMount();
            var ext = Substitute.For<IExternal>();

            const double encoder1Rad = Math.PI / 4;
            const double rotationDeg = 47.289; // matches the actual GUI run
            const double simInitialAz = 30.0;
            const double simInitialAlt = -10.0;
            var deltaRad = rotationDeg * Math.PI / 180.0;

            var axisInitial = FakeSkywatcherMountDriver.TopocentricMisalignmentToJ2000Axis(
                siteLatDeg, siteLonDeg, siteElevM, testUtc,
                azErrArcmin: simInitialAz, altErrArcmin: simInitialAlt, hemisphere, time);
            var (ra1, dec1) = FakeSkywatcherMountDriver.ApplyPolarMisalignment(axisInitial, hemisphere, encoder1Rad);
            var v1 = PolarAxisSolver.RaDecToUnitVec(ra1, dec1);
            var (ra2, dec2) = FakeSkywatcherMountDriver.ApplyPolarMisalignment(axisInitial, hemisphere, encoder1Rad + deltaRad);
            var v2 = PolarAxisSolver.RaDecToUnitVec(ra2, dec2);

            // Linear sweep from (30, -10) -> (0, 0) in 5 ticks.
            (double az, double alt)[] simSequence =
                [(30.0, -10.0), (22.5, -7.5), (15.0, -5.0), (7.5, -2.5), (0.0, 0.0)];
            var refineWcsSequence = new List<WCS>(simSequence.Length);
            foreach (var (simAz, simAlt) in simSequence)
            {
                var axisI = FakeSkywatcherMountDriver.TopocentricMisalignmentToJ2000Axis(
                    siteLatDeg, siteLonDeg, siteElevM, testUtc,
                    azErrArcmin: simAz, altErrArcmin: simAlt, hemisphere, time);
                var (raNow, decNow) = FakeSkywatcherMountDriver.ApplyPolarMisalignment(axisI, hemisphere, encoder1Rad + deltaRad);
                refineWcsSequence.Add(new WCS(raNow, decNow));
            }

            var source = new ScriptedTwoFrameSource(v1, v2, matchedStars: 25);
            var solver = new ScriptedPlateSolver(refineWcsSequence, matchedStars: 25);

            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = rotationDeg,
                SettleSeconds = 0,
                MaxFrame2Retries = 0,
                ReferenceFrameAverages = 1,
                RotationMinStars = 25,
                MinStarsForSolve = 25,
                SmoothingWindow = 1,
                UseIncrementalSolver = false,
                RefineFullSolveInterval = 0,
            };

            await using var session = new PolarAlignmentSession(
                ext, mount, source, solver, time, NullLogger.Instance, site, config);

            (await session.SolveAsync(CancellationToken.None)).Success.ShouldBeTrue();

            using var ctsLoop = new CancellationTokenSource();
            var observed = new List<(double azArcmin, double altArcmin)>();
            await foreach (var tick in session.RefineAsync(ctsLoop.Token))
            {
                tick.Wcs.ShouldNotBeNull();
                var azArcmin = tick.AzErrorRad * RADIANS2DEGREES * 60.0;
                var altArcmin = tick.AltErrorRad * RADIANS2DEGREES * 60.0;
                observed.Add((azArcmin, altArcmin));
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"sim ({simSequence[observed.Count - 1].az,5:F1}',{simSequence[observed.Count - 1].alt,6:F1}')  " +
                    $"->  reported Az={azArcmin,7:F2}'  Alt={altArcmin,7:F2}'");
                if (observed.Count >= simSequence.Length)
                {
                    ctsLoop.Cancel();
                    break;
                }
            }

            observed.Count.ShouldBe(simSequence.Length);
            for (int i = 0; i < simSequence.Length; i++)
            {
                var (expAz, expAlt) = simSequence[i];
                observed[i].azArcmin.ShouldBe(expAz, tolerance: 2.0,
                    $"tick {i}: sim Az={expAz:F1}' but reported {observed[i].azArcmin:F2}'");
                observed[i].altArcmin.ShouldBe(expAlt, tolerance: 2.0,
                    $"tick {i}: sim Alt={expAlt:F1}' but reported {observed[i].altArcmin:F2}'");
            }
        }

        /// <summary>
        /// The live loop has every frame solved near where a frame last solved, phase A's second at first, and never near the mount's word, which may be off by far more than the radius: one that a hand on the knobs blurred shows no sky anywhere, and the readout waits for the answer. After three in a row that do
        /// not solve that place is doubted and the whole sky is looked over; the frame that solves is where the next one is looked for.
        /// </summary>
        [Fact]
        public async Task RefineAsync_LooksNearTheLastSolvedPlaceUntilThreeFramesInARowDoNotSolve()
        {
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 4, 27, 10, 0, 0, TimeSpan.Zero));
            var word = new WCS(2.0, -40.0);
            var (v1, v2) = (PolarAxisSolver.RaDecToUnitVec(0.0, -88.0), PolarAxisSolver.RaDecToUnitVec(4.0, -88.0));
            var solver = new AskedPlateSolver(new WCS(5.0, -87.5), matchedStars: 25, solvedCalls: [4, 5]);
            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = 60.0, SettleSeconds = 0, MaxFrame2Retries = 0, ReferenceFrameAverages = 1, RotationMinStars = 25, MinStarsForSolve = 25, SmoothingWindow = 1,
                UseIncrementalSolver = false, RefineFullSolveInterval = 0,
            };
            await using var session = new PolarAlignmentSession(Substitute.For<IExternal>(), BuildMockMount(), new ScriptedTwoFrameSource(v1, v2, matchedStars: 25, word), solver, time, NullLogger.Instance,
                new PolarAlignmentSite(LatitudeDeg: -37.5, LongitudeDeg: 145.9, ElevationM: 50.0, PressureHPa: 1010.0, TemperatureC: 10.0), config);
            (await session.SolveAsync(TestContext.Current.CancellationToken)).Success.ShouldBeTrue();

            using var enough = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await foreach (var _ in session.RefineAsync(enough.Token))
            {
                if (solver.Asked.Count == 5)
                {
                    enough.Cancel();
                    break;
                }
            }

            (double?, double?, double?) atFrame2 = (4.0, -88.0, CaptureResult.MountWordRadiusDeg);
            (double?, double?, double?) atSolved = (5.0, -87.5, CaptureResult.MountWordRadiusDeg);
            solver.Asked.Select(static asked => (Rounded(asked.Origin?.CenterRA), Rounded(asked.Origin?.CenterDec), asked.Radius))
                .ShouldBe([atFrame2, atFrame2, atFrame2, (null, null, null), atSolved]);

            static double? Rounded(double? value) => value is { } v ? Math.Round(v, 6) : null;
        }

        /// <summary>
        /// The periodic full solve of the incremental path looks about the last solved place as well: about the word of a mount that is wrong by more than the radius it would fail at every
        /// one, and after three in a row the loop would look over the whole sky again, for as long as it runs.
        /// </summary>
        [Fact(Timeout = 120_000)]
        public async Task RefineAsync_ThePeriodicFullSolveLooksNearTheLastSolvedPlace()
        {
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 4, 27, 10, 0, 0, TimeSpan.Zero));
            var word = new WCS(4.0, -48.0);
            var (v1, v2) = (PolarAxisSolver.RaDecToUnitVec(0.0, -88.0), PolarAxisSolver.RaDecToUnitVec(4.0, -88.0));
            const double pixelScaleDeg = 1.5 / 3600.0;
            var solved = new WCS(5.0, -87.5) { CRPix1 = 255.5, CRPix2 = 255.5, CD1_1 = pixelScaleDeg, CD1_2 = 0, CD2_1 = 0, CD2_2 = pixelScaleDeg };
            var solver = new AskedPlateSolver(solved, matchedStars: 25, solvedCalls: [1, 2]);
            var config = PolarAlignmentConfiguration.Default with
            {
                RotationDeg = 60.0, SettleSeconds = 0, MaxFrame2Retries = 0, ReferenceFrameAverages = 1, RotationMinStars = 25, MinStarsForSolve = 25, SmoothingWindow = 1,
                UseIncrementalSolver = true, RefineFullSolveInterval = 2,
            };
            var source = new ScriptedTwoFrameSource(v1, v2, matchedStars: 25, word, StarFrame);
            await using var session = new PolarAlignmentSession(Substitute.For<IExternal>(), BuildMockMount(), source, solver, time, NullLogger.Instance,
                new PolarAlignmentSite(LatitudeDeg: -37.5, LongitudeDeg: 145.9, ElevationM: 50.0, PressureHPa: 1010.0, TemperatureC: 10.0), config);
            (await session.SolveAsync(TestContext.Current.CancellationToken)).Success.ShouldBeTrue();

            using var enough = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var ticks = 0;
            await foreach (var _ in session.RefineAsync(enough.Token))
            {
                if (++ticks >= 4 || solver.Asked.Count == 2)
                {
                    enough.Cancel();
                    break;
                }
            }

            ticks.ShouldBe(4, "premise: a full solve, two fast refines, and the periodic full solve");
            solver.Asked.Count.ShouldBe(2);
            var periodic = solver.Asked[1];
            var lastSolved = periodic.Origin.ShouldNotBeNull();
            CoordinateUtils.AngularSeparationDeg(lastSolved.CenterRA, lastSolved.CenterDec, solved.CenterRA, solved.CenterDec).ShouldBeLessThan(0.5);
            periodic.Radius.ShouldBe(CaptureResult.MountWordRadiusDeg);
        }

        private static Image StarFrame()
        {
            const int size = 512;
            var data = SyntheticStarFieldRenderer.Render(width: size, height: size, defocusSteps: 0, offsetX: 0, offsetY: 0, hyperbolaA: 2.0, hyperbolaB: 50.0,
                exposureSeconds: 1.0, skyBackground: 50.0, readNoise: 3.0, starCount: 60, seed: 42);
            var (min, max) = (float.MaxValue, float.MinValue);
            foreach (var v in data)
            {
                (min, max) = (Math.Min(min, v), Math.Max(max, v));
            }
            var meta = new ImageMeta("synth", DateTime.UtcNow, TimeSpan.FromSeconds(1), FrameType.Light, "", 3.76f, 3.76f, 500, FocuserPositions.None, Filter.Luminance, 1, 1,
                float.NaN, SensorType.Monochrome, 0, 0, RowOrder.TopDown, float.NaN, float.NaN);
            return new Image([data], BitDepth.Float32, max, min, 0, meta);
        }

        [Fact]
        public void TryBuildCorrectionArrow_AxisOnPole_ReturnsFalse()
        {
            var pole = PolarAxisSolver.RaDecToUnitVec(0.0, 90.0);
            var anchor = PolarAxisSolver.RaDecToUnitVec(2.5, 60.0); // arbitrary
            // Axis exactly on pole -> rotation angle 0 -> sub-pixel arrow.
            PolarAlignmentSession.TryBuildCorrectionArrow(pole, pole, anchor, out _).ShouldBeFalse();
        }

        [Fact]
        public void TryBuildCorrectionArrow_OffsetAxis_ProducesArrowConsistentWithRotation()
        {
            // Axis is the pole tilted by 1 degree toward RA=6h. The corrective
            // rotation axis r = axis x pole points along ~(1, 0, 0), i.e. RA=0h
            // on the equator. Pick an anchor *off* that rotation axis so the
            // rotation has a non-zero effect: RA=6h, Dec=0 sits at (0, 1, 0),
            // perpendicular to r.
            var pole = PolarAxisSolver.RaDecToUnitVec(0.0, 90.0);
            var axis = PolarAxisSolver.RaDecToUnitVec(6.0, 89.0);
            var anchor = PolarAxisSolver.RaDecToUnitVec(6.0, 0.0);

            PolarAlignmentSession.TryBuildCorrectionArrow(axis, pole, anchor, out var arrow).ShouldBeTrue();

            // Round-trip: convert arrow back to unit vectors and confirm both
            // sit on the unit sphere and end != start by a non-zero angle.
            var startVec = PolarAxisSolver.RaDecToUnitVec(arrow.StartRaHours, arrow.StartDecDeg);
            var endVec = PolarAxisSolver.RaDecToUnitVec(arrow.EndRaHours, arrow.EndDecDeg);
            var startToAnchorDot = Math.Clamp(Vec3.Dot(startVec, anchor), -1.0, 1.0);
            Math.Acos(startToAnchorDot).ShouldBe(0.0, tolerance: 1e-9, "start should match anchor");
            var moveAngleArcmin = Math.Acos(Math.Clamp(Vec3.Dot(startVec, endVec), -1.0, 1.0))
                * RADIANS2DEGREES * 60.0;
            moveAngleArcmin.ShouldBeGreaterThan(0.5,
                $"corrective rotation = 1deg should produce a non-zero arrow length on a non-degenerate anchor (got {moveAngleArcmin:F2}')");
        }

        // --- helpers ---

        private static IMountDriver BuildMockMount()
        {
            var mount = Substitute.For<IMountDriver>();
            mount.Connected.Returns(true);
            mount.CanMoveAxis(TelescopeAxis.Primary).Returns(true);
            mount.AxisRates(TelescopeAxis.Primary).Returns(new[] { new AxisRate(8.0) });
            mount.CanPark.Returns(false);
            mount.MoveAxisAsync(Arg.Any<TelescopeAxis>(), Arg.Any<double>(), Arg.Any<CancellationToken>())
                 .Returns(ValueTask.CompletedTask);
            return mount;
        }

        /// <summary>
        /// Synthetic <see cref="ICaptureSource"/>: returns a fixed v1 and a v2
        /// that's a pure rotation of v1 by the configured delta around the
        /// ground-truth axis. Lets us drive the orchestrator end-to-end without
        /// needing real plate solving or pixel rendering.
        /// </summary>
        private sealed class SyntheticAxisCaptureSource : ICaptureSource
        {
            internal static readonly Vec3 SeedV1 = PolarAxisSolver.RaDecToUnitVec(0.0, 60.0); // arbitrary

            private readonly Vec3 _groundTruthAxis;
            private readonly double _deltaRad;
            private readonly ITimeProvider? _timeProvider;
            private DateTimeOffset _v1CaptureUtc;

            public SyntheticAxisCaptureSource(Vec3 groundTruthAxis, double deltaRad, ITimeProvider? timeProvider = null)
            {
                _groundTruthAxis = groundTruthAxis;
                _deltaRad = deltaRad;
                _timeProvider = timeProvider;
            }

            public string DisplayName => "Synthetic";
            public double FocalLengthMm => 200;
            public double ApertureMm => 50;
            public double PixelSizeMicrons => 3.0;

            public int CaptureCount { get; private set; }
            public int Frame2AttemptCount { get; private set; }
            /// <summary>Number of times frame-2 capture should fail before succeeding.</summary>
            public int Frame2InitialFailures { get; set; }

            public ValueTask<CaptureResult> CaptureAsync(TimeSpan exposure, CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                // Refinement-loop only: returns a stub mono image. The paired
                // SyntheticPlateSolver supplies the actual WCS; the
                // IncrementalSolver stays unseeded because the synthetic WCS
                // has no CD matrix.
                var stub = Image.FromChannel(new float[2, 2], maxValue: 1f, minValue: 0f);
                return ValueTask.FromResult(new CaptureResult(
                    Success: true, Image: stub, OwnershipTransferredToUi: false,
                    SearchOrigin: null, ExposureUsed: exposure, FitsPath: null));
            }

            public ValueTask<CaptureAndSolveResult> CaptureAndSolveAsync(TimeSpan exposure, IPlateSolver solver, CancellationToken ct = default)
            {
                CaptureCount++;
                ct.ThrowIfCancellationRequested();

                if (CaptureCount == 1)
                {
                    // Frame 1 always solves at the first ramp rung.
                    if (_timeProvider is { } tp1) _v1CaptureUtc = tp1.GetUtcNow();
                    return ValueTask.FromResult(new CaptureAndSolveResult(
                        Success: true, Wcs: null, WcsCenter: SeedV1,
                        StarsMatched: 25, ExposureUsed: exposure, FitsPath: null));
                }

                // Subsequent calls represent frame 2 retries or refinement ticks.
                Frame2AttemptCount++;
                if (Frame2AttemptCount <= Frame2InitialFailures)
                {
                    return ValueTask.FromResult(new CaptureAndSolveResult(
                        Success: false, Wcs: null, WcsCenter: default,
                        StarsMatched: 0, ExposureUsed: exposure, FitsPath: null));
                }

                // v2 in v1's J2000 frame is a pure rotation of v1 around the
                // (J2000) ground-truth axis. Real life: the mount's RA-axis is
                // mechanically fixed in TOPO, so its J2000 representation
                // rotates with sidereal motion between v1 and v2 captures.
                // Apply that forward sidereal rotation here so the routine's
                // sidereal-back-correction in Phase A is exercised faithfully
                // -- otherwise the test would falsely pass against a routine
                // that ignores the J2000-axis drift (the bug the user surfaced
                // as a residual gauge reading at sim=0,0).
                var v2InV1Frame = PolarAxisSolver.Rotate(SeedV1, _groundTruthAxis, _deltaRad);
                Vec3 v2;
                if (_timeProvider is { } tp2)
                {
                    var dt = (tp2.GetUtcNow() - _v1CaptureUtc).TotalSeconds;
                    var rot = SiderealRateRadPerSec * dt;
                    var c = Math.Cos(rot);
                    var s = Math.Sin(rot);
                    v2 = new Vec3(
                        c * v2InV1Frame.X - s * v2InV1Frame.Y,
                        s * v2InV1Frame.X + c * v2InV1Frame.Y,
                        v2InV1Frame.Z);
                }
                else
                {
                    v2 = v2InV1Frame;
                }
                return ValueTask.FromResult(new CaptureAndSolveResult(
                    Success: true, Wcs: null, WcsCenter: v2,
                    StarsMatched: 25, ExposureUsed: exposure, FitsPath: null));
            }

            // Standard sidereal rate in J2000 RA (rad/s). Match constant in
            // PolarAlignmentSession.SiderealNormalise; declared internal there
            // so we redeclare locally rather than bleeding it through public API.
            private const double SiderealRateRadPerSec = 7.2921159e-5;
        }

        /// <summary>
        /// Test plate solver that returns a fixed WCS regardless of input.
        /// Pairs with <see cref="SyntheticAxisCaptureSource"/>'s CaptureAsync
        /// to drive Phase B without a real solver.
        /// </summary>
        private sealed class SyntheticPlateSolver : IPlateSolver
        {
            private readonly WCS _wcsAnchor;
            private readonly int _matchedStars;
            private readonly ITimeProvider? _timeProvider;
            private readonly DateTimeOffset _anchorUtc;
            private const double SiderealRateRadPerSec = 7.2921159e-5;

            public SyntheticPlateSolver(WCS wcs, int matchedStars, ITimeProvider? timeProvider = null)
            {
                _wcsAnchor = wcs;
                _matchedStars = matchedStars;
                _timeProvider = timeProvider;
                _anchorUtc = timeProvider?.GetUtcNow() ?? default;
            }

            public string Name => "SyntheticPlateSolver";
            public float Priority => 1.0f;
            public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);

            // The stored WCS represents a topo-fixed pose at _anchorUtc. To
            // mimic real plate-solver behaviour, every call returns the WCS
            // sidereal-forward-rotated to "now". The orchestrator's
            // SiderealNormalise(now -> referenceUtc) then unwinds the drift,
            // so axis recovery and live refining stay anchored in the reference
            // J2000 frame regardless of how much fake time has elapsed.
            private WCS WcsAtNow()
            {
                if (_timeProvider is not { } tp) return _wcsAnchor;
                var dt = (tp.GetUtcNow() - _anchorUtc).TotalSeconds;
                if (Math.Abs(dt) < 1e-3) return _wcsAnchor;
                var rotRad = SiderealRateRadPerSec * dt;
                // Forward sidereal rotation around +Z (NCP) shifts RA by exactly
                // rotRad in radians. Dec is invariant (rotation around the pole).
                var raRad = _wcsAnchor.CenterRA * Math.PI / 12.0 + rotRad;
                // Wrap to [0, 2pi).
                raRad %= 2.0 * Math.PI;
                if (raRad < 0) raRad += 2.0 * Math.PI;
                return _wcsAnchor with { CenterRA = raRad * 12.0 / Math.PI };
            }

            public Task<PlateSolveResult> SolveFileAsync(string fitsFile, ImageDim? imageDim = null, float range = 0.03f, WCS? searchOrigin = null, double? searchRadius = null, CancellationToken cancellationToken = default)
                => Task.FromResult(new PlateSolveResult(WcsAtNow(), TimeSpan.FromMilliseconds(1)) { MatchedStars = _matchedStars });
            public Task<PlateSolveResult> SolveImageAsync(Image image, ImageDim? imageDim = null, float range = 0.03f, WCS? searchOrigin = null, double? searchRadius = null, CancellationToken cancellationToken = default)
                => Task.FromResult(new PlateSolveResult(WcsAtNow(), TimeSpan.FromMilliseconds(1)) { MatchedStars = _matchedStars });
        }

        /// <summary>
        /// Capture source that scripts Phase A (returns fixed v1 on call 1, v2 on
        /// call 2+) and stub images for Phase B. Pairs with
        /// <see cref="ScriptedPlateSolver"/> to drive a full Phase A + sim-sweep
        /// refine through the orchestrator.
        /// </summary>
        private sealed class ScriptedTwoFrameSource(Vec3 v1, Vec3 v2, int matchedStars, WCS? mountsWord = null, Func<Image>? liveFrame = null) : ICaptureSource
        {
            private int _captureAndSolveCount;

            public string DisplayName => "ScriptedTwoFrame";
            public double FocalLengthMm => 200;
            public double ApertureMm => 50;
            public double PixelSizeMicrons => 3.0;

            public ValueTask<CaptureResult> CaptureAsync(TimeSpan exposure, CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                // Refine path consumes the WCS off the paired plate solver, not
                // off the image -- a 2x2 stub keeps allocations minimal.
                // A test of the fast path hands in a picture with stars instead.
                var stub = liveFrame?.Invoke() ?? Image.FromChannel(new float[2, 2], maxValue: 1f, minValue: 0f);
                return ValueTask.FromResult(new CaptureResult(
                    Success: true, Image: stub, OwnershipTransferredToUi: false,
                    SearchOrigin: mountsWord, ExposureUsed: exposure, FitsPath: null));
            }

            public ValueTask<CaptureAndSolveResult> CaptureAndSolveAsync(TimeSpan exposure, IPlateSolver solver, CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                _captureAndSolveCount++;
                var v = _captureAndSolveCount == 1 ? v1 : v2;
                return ValueTask.FromResult(new CaptureAndSolveResult(
                    Success: true, Wcs: null, WcsCenter: v,
                    StarsMatched: matchedStars, ExposureUsed: exposure, FitsPath: null));
            }
        }

        /// <summary>
        /// Plate solver that returns a scripted sequence of WCS solutions, one
        /// per <c>SolveImageAsync</c> call. Used by the sim-sweep integration
        /// test to feed each refine tick a different ground-truth axis.
        /// </summary>
        private sealed class ScriptedPlateSolver(IReadOnlyList<WCS> wcsSequence, int matchedStars) : IPlateSolver
        {
            private int _index;

            public string Name => "ScriptedPlateSolver";
            public float Priority => 1.0f;
            public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
            public Task<PlateSolveResult> SolveFileAsync(string fitsFile, ImageDim? imageDim = null, float range = 0.03f, WCS? searchOrigin = null, double? searchRadius = null, CancellationToken cancellationToken = default)
                => Task.FromResult(NextResult());
            public Task<PlateSolveResult> SolveImageAsync(Image image, ImageDim? imageDim = null, float range = 0.03f, WCS? searchOrigin = null, double? searchRadius = null, CancellationToken cancellationToken = default)
                => Task.FromResult(NextResult());

            private PlateSolveResult NextResult()
            {
                // Clamp at the last entry so an over-long refine doesn't throw;
                // the test asserts the exact tick count separately.
                var i = Math.Min(_index, wcsSequence.Count - 1);
                _index++;
                return new PlateSolveResult(wcsSequence[i], TimeSpan.FromMilliseconds(1)) { MatchedStars = matchedStars };
            }
        }

        /// <summary>Notes where it is told to look, and solves its calls of those numbers alone, the first being 1.</summary>
        private sealed class AskedPlateSolver(WCS wcs, int matchedStars, int[] solvedCalls) : IPlateSolver
        {
            public List<(WCS? Origin, double? Radius)> Asked { get; } = [];

            public string Name => "AskedPlateSolver";
            public float Priority => 1.0f;
            public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
            public Task<PlateSolveResult> SolveFileAsync(string fitsFile, ImageDim? imageDim = null, float range = 0.03f, WCS? searchOrigin = null, double? searchRadius = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException("The live loop solves the picture that it holds.");
            public Task<PlateSolveResult> SolveImageAsync(Image image, ImageDim? imageDim = null, float range = 0.03f, WCS? searchOrigin = null, double? searchRadius = null, CancellationToken cancellationToken = default)
            {
                Asked.Add((searchOrigin, searchRadius));
                return Task.FromResult(new PlateSolveResult(solvedCalls.Contains(Asked.Count) ? wcs : null, TimeSpan.FromMilliseconds(1)) { MatchedStars = matchedStars });
            }
        }

        /// <summary>
        /// Minimal source that fails every capture with a structured reason; used to
        /// pin the orchestrator's failure-reason propagation behaviour (Phase 5: PHD2
        /// 'Save Images' disabled message must reach the user).
        /// </summary>
        private sealed class FailingCaptureSource(string reason) : ICaptureSource
        {
            public string DisplayName => "FailingSource";
            public double FocalLengthMm => 200;
            public double ApertureMm => 50;
            public double PixelSizeMicrons => 3.0;

            public ValueTask<CaptureResult> CaptureAsync(TimeSpan exposure, CancellationToken ct = default) =>
                ValueTask.FromResult(new CaptureResult(
                    Success: false, Image: null, OwnershipTransferredToUi: false,
                    SearchOrigin: null, ExposureUsed: exposure, FitsPath: null,
                    FailureReason: reason));

            public ValueTask<CaptureAndSolveResult> CaptureAndSolveAsync(TimeSpan exposure, IPlateSolver solver, CancellationToken ct = default) =>
                ValueTask.FromResult(new CaptureAndSolveResult(
                    Success: false, Wcs: null, WcsCenter: default,
                    StarsMatched: 0, ExposureUsed: exposure, FitsPath: null,
                    FailureReason: reason));
        }
    }
}
