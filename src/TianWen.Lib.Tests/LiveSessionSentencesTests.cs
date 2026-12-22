using System;
using System.Linq;
using DIR.Lib;
using NSubstitute;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Sequencing.PolarAlignment;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The sentences of the live session's side panel stand whole on it: what the flats' source does, what a flat run is at, and what a polar
/// alignment says, the reason it failed among them. Each was one line in a box of two or three rows, so its end was an ellipsis. Where the
/// window is too short for a panel's rows they scroll, and its buttons stay where they are.
/// </summary>
[Collection("UI")]
public class LiveSessionSentencesTests
{
    internal static readonly DateTimeOffset Now = new DateTimeOffset(2026, 12, 23, 11, 0, 0, TimeSpan.Zero);

    /// <summary>The longest reason a polar alignment gives.</summary>
    private const string WhyItFailed = "Frame 2 plate solve failed after 3 attempts at locked exposure 1500ms; check that the mount has settled and stars are still in frame.";

    private const string AFlat = "OTA 1 · Hydrogen alpha 3 nm narrowband (Astrodon) · flat 12/25";

    /// <summary>A panel in the state <paramref name="name"/> says, the sentence on it, and the button at its bottom that must stay where it is.</summary>
    internal static (LiveSessionState State, string Sentence, string Button) Panel(string name)
    {
        switch (name)
        {
            case "flats by calibrator":
                return Setup(FlatIlluminationChoice.Calibrator);
            case "flats at dusk":
                return Setup(FlatIlluminationChoice.SkyDusk);
            case "flats at dawn":
                return Setup(FlatIlluminationChoice.SkyDawn);
            case "flat run":
                var run = Substitute.For<ISessionTelemetry>();
                run.Run.Returns(ReportedRun.Flats);
                return (new LiveSessionState { Mode = LiveSessionMode.Flats, ActiveSession = run, Phase = SessionPhase.Flats, CurrentActivity = AFlat }, AFlat, "FlatsCancel");
            case "polar alignment failed":
                return (Polar(PolarAlignmentPhase.Failed, WhyItFailed), WhyItFailed, "PolarCancel");
            case "polar alignment refining":
                const string Refining = "Refining...";
                var refining = Polar(PolarAlignmentPhase.Refining, Refining);
                refining.PolarPhaseAResult = new TwoFrameSolveResult(Success: true, FailureReason: null, AxisJ2000: default, AzErrorRad: 0.002, AltErrorRad: -0.001,
                    ChordAngleObservedRad: 0.0021, ChordAnglePredictedRad: 0.00211, LockedExposure: TimeSpan.FromMilliseconds(800), StarsMatchedFrame1: 42, StarsMatchedFrame2: 39);
                refining.LastPolarSolve = new LiveSolveResult(StarsMatched: 42, ExposureUsed: TimeSpan.FromMilliseconds(800), FitsPath: null, AzErrorRad: 0.002, AltErrorRad: -0.001,
                    SmoothedAzErrorRad: 0.002, SmoothedAltErrorRad: -0.001, IsSettled: true, IsAligned: false, ConsecutiveFailedSolves: 0, AxisJ2000: default, Overlay: null,
                    Wcs: new WCS(2.5, 89.2));
                return (refining, Refining, "PolarCancel");
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, "no such panel");
        }

        static (LiveSessionState, string, string) Setup(FlatIlluminationChoice source)
            => (new LiveSessionState { Mode = LiveSessionMode.Flats, FlatSetupSource = source }, LiveSessionTab<RgbaImage>.FlatSourceHint(source), "FlatsSetupBack");

        static LiveSessionState Polar(PolarAlignmentPhase phase, string status)
            => new LiveSessionState { Mode = LiveSessionMode.PolarAlign, PolarPhase = phase, PolarStatusMessage = status };
    }

    /// <summary>A session at work with two telescopes: the first two thirds through an exposure, the second fetching its last one.</summary>
    internal static LiveSessionState Observing()
    {
        var observation = new ScheduledObservation(new Target(18.06, -24.38, "M8, the Lagoon Nebula", null), Now.AddHours(-1), TimeSpan.FromHours(3), AcrossMeridian: true,
            [new FilterExposure(0, TimeSpan.FromSeconds(120))], Gain: null, Offset: null);
        var session = Substitute.For<ISessionTelemetry>();
        session.Run.Returns(ReportedRun.Session);
        session.MountDisplayName.Returns("Sky-Watcher EQ6-R Pro");
        session.TelescopeDisplays.Returns([
            new TelescopeDisplayInfo("ZWO ASI2600MM Pro", HasFocuser: true, HasFilterWheel: true),
            new TelescopeDisplayInfo("ZWO ASI294MC Pro", HasFocuser: true, HasFilterWheel: false)]);
        session.Observations.Returns(new ScheduledObservationTree([observation]));
        return new LiveSessionState
        {
            IsRunning = true,
            Phase = SessionPhase.Observing,
            ActiveSession = session,
            ActiveObservation = observation,
            CurrentObservationIndex = 0,
            TotalFramesWritten = 23,
            TotalExposureTime = TimeSpan.FromMinutes(46),
            LastGuideStats = GuideStats.FromRms(0.62, 0.41, 0.46, 1.2, 1.4),
            MountState = new MountState(18.06, -24.38, -0.7, PointingState.Normal, IsSlewing: false, IsTracking: true),
            PhaseTimeline =
            [
                new PhaseTimestamp(SessionPhase.Cooling, Now.AddMinutes(-90)), new PhaseTimestamp(SessionPhase.AutoFocus, Now.AddMinutes(-70)),
                new PhaseTimestamp(SessionPhase.CalibratingGuider, Now.AddMinutes(-65)), new PhaseTimestamp(SessionPhase.Observing, Now.AddMinutes(-60)),
            ],
            CoolingSamples =
            [
                .. from minute in Enumerable.Range(0, 12)
                   from camera in new[] { (Index: 0, Power: 46), (Index: 1, Power: 71) }
                   let cooled = Math.Min(1.0, minute / 8.0)
                   select new CoolingSample(Now.AddSeconds(-20).AddMinutes(minute - 11), camera.Index, 12.0 - 22.0 * cooled, -10.0, camera.Power * cooled),
            ],
            CameraStates =
            [
                new CameraExposureState(0, Now.AddSeconds(-80), TimeSpan.FromSeconds(120), 12, "Hydrogen alpha", 9812, CameraState.Exposing, FocuserTemperature: 11.4),
                new CameraExposureState(1, Now.AddSeconds(-62), TimeSpan.FromSeconds(60), 24, null, 1204, CameraState.Download, FocuserTemperature: 10.9),
            ],
            FocusHistory = [new FocusRunRecord(Now.AddMinutes(-66), "Takahashi FSQ-106EDX4", "Luminance", 9806, 2.1f, [(9700, 5.2f), (9806, 2.1f), (9900, 4.9f)])],
            ExposureLog =
            [
                new ExposureLogEntry(Now.AddMinutes(-5), "M8, the Lagoon Nebula", "Hydrogen alpha", TimeSpan.FromSeconds(120), 10, 2.3f, 812),
                new ExposureLogEntry(Now.AddMinutes(-2), "M8, the Lagoon Nebula", "Hydrogen alpha", TimeSpan.FromSeconds(120), 11, 2.4f, 796),
            ],
        };
    }

    public static TheoryData<string> Sentences => ["flats by calibrator", "flats at dusk", "flats at dawn", "flat run", "polar alignment failed"];

    [Theory]
    [MemberData(nameof(Sentences))]
    public void ASentenceStandsWholeOnItsPanel(string panel)
    {
        var (state, sentence, _) = Panel(panel);
        foreach (var (width, height, scale) in new[] { (1600u, 900u, 1f), (1600u, 900u, 1.5f), (1000u, 640u, 1f) })
        {
            using var renderer = new WireframeRenderer(width, height);
            Drawn(renderer, state, scale);

            // A text for a word, in the order they are read.
            string.Join(' ', renderer.Frame.Texts.Where(IsWhole).Select(static t => t.Text)).ShouldContain(sentence, customMessage: $"{width}x{height} at {scale}");
        }
    }

    /// <summary>
    /// In a window too short for its rows a panel scrolls them, to the last word or gauge, and nothing of them is ever drawn on the buttons.
    /// The error gauges fill what the rows leave, and were painted on over Cancel and Done where that was less than they need.
    /// </summary>
    [Theory]
    [InlineData("flats by calibrator", 520, 1.5f, "shoot.")]
    [InlineData("flat run", 360, 1.5f, "12/25")]
    [InlineData("polar alignment failed", 480, 1.5f, "frame.")]
    [InlineData("polar alignment refining", 520, 1f, "Aligned")]
    [InlineData("polar alignment refining", 700, 1.5f, "Aligned")]
    public void InAShortWindowThePanelsRowsScrollAboveItsButtons(string panel, int height, float scale, string last)
    {
        var (state, _, button) = Panel(panel);
        using var renderer = new WireframeRenderer(1200, (uint)height);
        var tab = Drawn(renderer, state, scale);
        var atRest = Button(renderer, button);
        renderer.Frame.Texts.Any(t => t.Text == last && IsWhole(t)).ShouldBeFalse("premise: the window is too short for all of the rows");
        OnTheButtons(renderer).ShouldBeEmpty();

        // The wheel, over the rows just above the buttons.
        tab.HandleInput(new InputEvent.Scroll(-100f, atRest.X + 4f, atRest.Y - 20f * scale)).ShouldBeTrue();
        renderer.Begin();
        tab.Render(state, new RectF32(0f, 0f, 1200f, height), new FakeTimeProviderWrapper(Now));

        renderer.Frame.Texts.Any(t => t.Text == last && IsWhole(t)).ShouldBeTrue($"\"{last}\" is scrolled into view");
        Button(renderer, button).ShouldBe(atRest);
        OnTheButtons(renderer).ShouldBeEmpty();

        // Every text seen on one of the panel's buttons that is not that button's own.
        static string[] OnTheButtons(WireframeRenderer renderer)
        {
            string[] own = ["Cancel", "Start", "Done"];
            var buttons = renderer.Frame.Regions.Where(static r => r.Result is HitResult.ButtonHit { Action: "FlatsSetupBack" or "FlatsSetupStart" or "FlatsCancel" or "PolarCancel" or "PolarDone" }).ToList();
            buttons.Count.ShouldBe(buttons.Any(static b => b.Result is HitResult.ButtonHit { Action: "FlatsCancel" }) ? 1 : 2);
            return [.. renderer.Frame.Texts.Where(t => !own.Contains(t.Text) && buttons.Any(b => Meet(t.Visible, b.Rect))).Select(static t => t.Text)];
        }
    }

    /// <summary>Whether the solves have settled and the mount is aligned is told by a light that is filled once it is so and empty until then, not by its colour alone.</summary>
    [Fact]
    public void AnAlignmentsLightIsEmptyUntilWhatItSaysIsSo()
    {
        var (state, _, _) = Panel("polar alignment refining");
        using var renderer = new WireframeRenderer(1600, 900);
        Drawn(renderer, state, 1f);

        Filled("Settled").ShouldBeTrue();
        Filled("Aligned").ShouldBeFalse();

        // The light stands before its word, half way up the word's row. An empty one shows the panel, which the word stands on too.
        bool Filled(string word)
        {
            var text = renderer.Frame.Texts.Single(t => t.Text == word).Box;
            return Under(text.X - 12f, text.Y + text.Height / 2f) != Under(text.X + 2f, text.Y + text.Height / 2f);
        }

        RGBAColor32 Under(float x, float y)
            => renderer.Frame.Fills.Last(f => x >= f.Rect.X && x < f.Rect.X + f.Rect.Width && y >= f.Rect.Y && y < f.Rect.Y + f.Rect.Height).Color;
    }

    /// <summary>A line of the log says its names whole on hover, and a drag that begins on one scrolls the log all the same.</summary>
    [Fact]
    public void ADragOnALineOfTheLogScrollsIt()
    {
        var state = Observing();
        state.ExposureLog = [.. Enumerable.Range(1, 80).Select(static i => new ExposureLogEntry(Now.AddMinutes(i - 81), $"Field {i}", "L", TimeSpan.FromSeconds(60), i, 2.3f, 800))];
        using var renderer = new WireframeRenderer(1600, 900);
        var tab = Drawn(renderer, state, 1f);
        var newest = Lines()[^1];
        newest.Text.ShouldBe("Field 80");

        var (x, y) = (newest.Box.X + 5f, newest.Box.Y + newest.Box.Height / 2f);
        UiRouting.Route(tab, new InputEvent.MouseDown(x, y), new InputEvent.MouseMove(x, y + 100f), new InputEvent.MouseUp(x, y + 100f));
        renderer.Begin();
        tab.Render(state, new RectF32(0f, 0f, renderer.Width, renderer.Height), new FakeTimeProviderWrapper(Now));

        Lines().ShouldNotContain(static t => t.Text == "Field 80");

        WireframeText[] Lines() => [.. renderer.Frame.Texts.Where(static t => t.Text.StartsWith("Field ", StringComparison.Ordinal)).OrderBy(static t => t.Box.Y)];
    }

    /// <summary>The camera an alignment looks through is chosen before it starts. While it runs the choice says why it takes no press; a press did nothing.</summary>
    [Fact]
    public void AnAlignmentSaysWhyItsSourceIsFixed()
    {
        const string Why = "The source is fixed while an alignment runs.";
        using var renderer = new WireframeRenderer(1600, 900);
        Drawn(renderer, Panel("polar alignment refining").State, 1f).GetRegisteredRegions().Count(static r => r.Tooltip == Why).ShouldBe(2, "both choices");

        var setup = new LiveSessionState { Mode = LiveSessionMode.PolarAlign };
        var regions = Drawn(renderer, setup, 1f).GetRegisteredRegions();
        regions.ShouldNotContain(static r => r.Tooltip == Why);
        regions.Single(static r => r.Result is HitResult.ButtonHit { Action: "PolarSrcGuider" }).OnClick.ShouldNotBeNull()(InputModifier.None);
        setup.PolarAlignUseGuider.ShouldBeTrue();
    }

    private static LiveSessionTab<RgbaImage> Drawn(WireframeRenderer renderer, LiveSessionState state, float scale)
    {
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
        renderer.Begin();
        tab.Render(state, new RectF32(0f, 0f, renderer.Width, renderer.Height), new FakeTimeProviderWrapper(Now));
        return tab;
    }

    private static RectF32 Button(WireframeRenderer renderer, string action)
        => renderer.Frame.Regions.Single(r => r.Result is HitResult.ButtonHit hit && hit.Action == action).Rect;

    internal static bool IsWhole(WireframeText text)
        => text.Visible.Width >= text.Ink.Width - 0.5f && text.Visible.Height >= text.Ink.Height - 0.5f;

    internal static bool Meet(RectF32 a, RectF32 b)
        => MathF.Min(a.X + a.Width, b.X + b.Width) - MathF.Max(a.X, b.X) > 1f && MathF.Min(a.Y + a.Height, b.Y + b.Height) - MathF.Max(a.Y, b.Y) > 1f;
}
