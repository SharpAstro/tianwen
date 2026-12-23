using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Session tab's settings of each telescope's camera: they outlive an edit of the profile, are pressed and typed on the page, and what is
/// typed is taken as it is typed.
/// </summary>
[Collection("UI")]
public class SessionTabCameraSettingsTests
{
    private const int Width = 1500;
    private const int Height = 2600;

    private static OTAData Telescope(string name, string camera, int focalLength = 530, int? aperture = null)
        => new OTAData(name, focalLength, Camera: new Uri($"Camera://FakeDevice/{camera}#{camera}"), Cover: null, Focuser: null, FilterWheel: null,
            PreferOutwardFocus: null, OutwardIsPositive: null, Aperture: aperture);

    private static Profile Rig(Guid id, params ImmutableArray<OTAData> telescopes)
        => new Profile(id, "Observatory", new ProfileData(Mount: NoneDevice.Instance.DeviceUri, Guider: NoneDevice.Instance.DeviceUri, OTAs: telescopes));

    /// <summary>
    /// Every edit of the profile, every discovery and every profile the node pushes lays the settings out again. Each used to put every camera
    /// back to -10 °C and to the gain and offset it started with, and the next save kept that.
    /// </summary>
    [Fact]
    public void WhatWasSetForACameraOutlivesAnEditOfTheProfile()
    {
        var id = Guid.NewGuid();
        var state = new SessionTabState();
        state.InitializeFromProfile(Rig(id, Telescope("Main", "A"), Telescope("Second", "B")), capabilitiesOf: null);
        state.ChangeCamera(0, static c => c with { SetpointTempC = -20, Gain = 56, Offset = 9 });
        state.ChangeCamera(1, static c => c with { SetpointTempC = -5 });

        // Renamed, given an aperture, and its two cameras changed places.
        var edited = Rig(id, Telescope("Wide", "B", aperture: 100), Telescope("Long", "A"), Telescope("Third", "C"));
        state.NeedsReinitialization(edited).ShouldBeTrue();
        state.InitializeFromProfile(edited, capabilitiesOf: null);

        state.CameraSettings.Select(static c => (c.OtaName, (int)c.SetpointTempC, c.Gain, c.Offset)).ShouldBe(
        [
            ("Wide", -5, null, null),
            ("Long", -20, 56, 9),
            ("Third", PerOtaCameraSettings.DefaultSetpointTempC, null, null),
        ]);
        state.NeedsReinitialization(edited).ShouldBeFalse();
    }

    [Fact]
    public void AnotherProfileStartsWithNothingSet()
    {
        var state = new SessionTabState();
        state.InitializeFromProfile(Rig(Guid.NewGuid(), Telescope("Main", "A")), capabilitiesOf: null);
        state.ChangeCamera(0, static c => c with { SetpointTempC = -20, Gain = 56 });

        state.InitializeFromProfile(Rig(Guid.NewGuid(), Telescope("Main", "A")), capabilitiesOf: null);

        var camera = state.CameraSettings.ShouldHaveSingleItem();
        ((int)camera.SetpointTempC, camera.Gain).ShouldBe((PerOtaCameraSettings.DefaultSetpointTempC, null), "its settings are in that profile's own file");
    }

    [Fact]
    public void AChangeAsksToBeSavedAndOneThatChangesNothingDoesNot()
    {
        var state = new SessionTabState();
        state.InitializeFromProfile(Rig(Guid.NewGuid(), Telescope("Main", "A")), capabilitiesOf: null);
        state.IsDirty.ShouldBeFalse();

        state.ChangeCamera(0, static c => c with { SetpointTempC = PerOtaCameraSettings.DefaultSetpointTempC });
        state.ChangeCamera(1, static c => c with { Gain = 100 });
        state.IsDirty.ShouldBeFalse("nothing changed, and there is no second telescope");

        state.ChangeCamera(0, static c => c with { Gain = 100 });
        state.IsDirty.ShouldBeTrue();
    }

    /// <summary>The page of a rig on which <paramref name="telescopes"/> stand, pressed and typed at through the router as the window does.</summary>
    private sealed class Page : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new RgbaImageRenderer(Width, Height);
        private readonly GuiAppState _app;
        private readonly SessionTab<RgbaImage> _tab;
        private readonly InputRouter _router;
        private readonly SignalBus _bus = new SignalBus();
        private readonly BackgroundTaskTracker _tracker = new BackgroundTaskTracker();

        public Page(PlannerState planner, params ImmutableArray<OTAData> telescopes)
        {
            Planner = planner;
            _app = new GuiAppState { ActiveProfile = Rig(Guid.NewGuid(), telescopes) };
            _tab = new SessionTab<RgbaImage>(_renderer) { Bus = _bus };
            _router = new InputRouter(_tab.Ui, _tracker, () => { }) { Widgets = () => [_tab] };
            // As the window does (its Program).
            _bus.Subscribe<DeactivateTextInputSignal>(_ => _tab.Ui.Focus.Blur());
            Paint();
        }

        public PlannerState Planner { get; }

        public SessionTabState State => _tab.State;

        public PerOtaCameraSettings Camera => State.CameraSettings[0];

        public void Paint()
        {
            _tab.Render(_app, Planner, new RectF32(0, 0, Width, Height));
            _router.AfterPaint();
        }

        private ClickableRegion Region(string action)
            => _tab.GetRegisteredRegions().Where(r => r.Result is HitResult.ButtonHit hit && hit.Action == action).ShouldHaveSingleItem(action);

        public (float X, float Y) Place(string action)
        {
            var region = Region(action);
            return (region.X + region.Width / 2f, region.Y + region.Height / 2f);
        }

        /// <summary>Whether a press on it does anything: a button that has nowhere to go keeps its place, dimmed.</summary>
        public bool IsLit(string action) => Region(action).OnClick is not null;

        public bool Offers(string action) => _tab.GetRegisteredRegions().Any(r => r.Result is HitResult.ButtonHit hit && hit.Action == action);

        public void Press(string action, InputModifier modifiers = InputModifier.None, int clicks = 1)
        {
            var (x, y) = Place(action);
            for (var click = 1; click <= clicks; click++)
            {
                _router.Handle(new InputEvent.MouseDown(x, y, Modifiers: modifiers, ClickCount: click));
                _router.Handle(new InputEvent.MouseUp(x, y));
                Paint();
            }
        }

        public void Type(string text)
        {
            _router.Handle(new InputEvent.TextInput(text));
            Paint();
        }

        public void Key(InputKey key)
        {
            _router.Handle(new InputEvent.KeyDown(key));
            Paint();
        }

        /// <summary>Enter, and what follows from it: the router runs a field's commit on a thread of the pool, and that asks over the bus.</summary>
        public async Task EnterAsync()
        {
            _router.Handle(new InputEvent.KeyDown(InputKey.Enter));
            await _tracker.DrainAsync();
            _bus.ProcessPending(_tracker);
            Paint();
        }

        public void Dispose() => _renderer.Dispose();
    }

    [Fact]
    public void ThePlusOfAGainNobodySetSetsOneAndTheMinusTakesItBack()
    {
        using var page = new Page(new PlannerState(), Telescope("Main", "A"));
        page.Camera.Gain.ShouldBeNull();

        page.Press("Inc:Gain:0");
        page.Camera.Gain.ShouldBe(0);
        page.Press("Inc:Gain:0");
        page.Camera.Gain.ShouldBe(10);
        page.Press("Inc:Gain:0", InputModifier.Shift);
        page.Camera.Gain.ShouldBe(11, "with Shift by one, or a gain of 56 or 111 could not be reached");

        page.Press("Dec:Gain:0");
        page.Press("Dec:Gain:0");
        page.Camera.Gain.ShouldBe(0);
        page.Press("Dec:Gain:0");
        page.Camera.Gain.ShouldBeNull("below the lowest there is only the camera's own");
        page.State.IsDirty.ShouldBeTrue();
    }

    /// <summary>A button that has nowhere to go is dimmed: a press that does nothing should not look like one that does.</summary>
    [Fact]
    public void TheButtonsAreDimmedAtTheEndsOfTheRange()
    {
        using var page = new Page(new PlannerState(), Telescope("Main", "A"));
        page.State.ChangeCamera(0, static c => c with { SetpointTempC = -40 });
        page.Paint();
        (page.IsLit("Dec:Gain:0"), page.IsLit("Inc:Gain:0")).ShouldBe((false, true), "under the camera's own there is nothing");
        (page.IsLit("Dec:Setpoint:0"), page.IsLit("Inc:Setpoint:0")).ShouldBe((false, true), "the lowest");

        page.State.ChangeCamera(0, static c => c with { SetpointTempC = 30, Gain = 100 });
        page.Paint();
        (page.IsLit("Dec:Gain:0"), page.IsLit("Inc:Gain:0")).ShouldBe((true, true));
        (page.IsLit("Dec:Setpoint:0"), page.IsLit("Inc:Setpoint:0")).ShouldBe((true, false), "the highest");
    }

    /// <summary>
    /// What is typed is taken as it is typed: Start, pressed beside an open field, sends what the field says. It used to send the value from
    /// before, unless Enter came first.
    /// </summary>
    [Fact]
    public async Task ATypedGainIsTakenAsItIsTyped()
    {
        using var page = new Page(new PlannerState(), Telescope("Main", "A"));

        page.Press("Edit:Gain:0", clicks: 2);
        page.State.EditingCameraSetting.ShouldBe((0, CameraSettingKind.Gain));
        page.Type("56");

        page.Camera.Gain.ShouldBe(56, "before Enter");
        await page.EnterAsync();
        page.Camera.Gain.ShouldBe(56);
        page.State.EditingCameraSetting.ShouldBeNull("Enter closes the field");
    }

    [Fact]
    public void EscapePutsBackWhatWasThereBefore()
    {
        using var page = new Page(new PlannerState(), Telescope("Main", "A"));
        page.State.ChangeCamera(0, static c => c with { Offset = 21 });

        page.Press("Edit:Offset:0", clicks: 2);
        page.Type("5");
        page.Camera.Offset.ShouldBe(5);
        page.Key(InputKey.Escape);

        page.Camera.Offset.ShouldBe(21);
        page.State.EditingCameraSetting.ShouldBeNull();
    }

    /// <summary>A press beside an open field takes the keyboard from it, and it closes with what was typed in it.</summary>
    [Fact]
    public void APressElsewhereClosesTheFieldAndKeepsWhatWasTyped()
    {
        using var page = new Page(new PlannerState(), Telescope("Main", "A"));

        page.Press("Edit:Setpoint:0", clicks: 2);
        page.Type("-25");
        page.Press("Inc:Gain:0");

        ((int)page.Camera.SetpointTempC, page.Camera.Gain).ShouldBe((-25, 0));
        page.State.EditingCameraSetting.ShouldBeNull();
        page.Offers("Edit:Setpoint:0").ShouldBeTrue("the value is back in the place of the field");
    }

    /// <summary>One field serves all of a page's settings: opened on the next, it holds that one's value and changes that one.</summary>
    [Fact]
    public void TheFieldOpenedOnTheNextSettingIsThatOnes()
    {
        using var page = new Page(new PlannerState(), Telescope("Main", "A"));
        page.State.ChangeCamera(0, static c => c with { Gain = 100, Offset = 21 });
        page.Paint();

        page.Press("Edit:Gain:0", clicks: 2);
        page.Type("56");
        page.Press("Edit:Offset:0", clicks: 2);

        page.State.CameraSettingInput.Text.ShouldBe("21");
        page.Type("30");
        (page.Camera.Gain, page.Camera.Offset).ShouldBe((56, 30));
    }

    [Fact]
    public void WhileASessionRunsNoFieldOpensAndNothingSteps()
    {
        using var page = new Page(new PlannerState(), Telescope("Main", "A"));
        page.State.IsSessionRunning = true;
        page.Paint();

        page.Offers("Edit:Gain:0").ShouldBeFalse();
        page.Press("Inc:Gain:0");
        page.Press("Dec:Setpoint:0");

        ((int)page.Camera.SetpointTempC, page.Camera.Gain).ShouldBe((PerOtaCameraSettings.DefaultSetpointTempC, null));
    }

    /// <summary>
    /// A target's row says the exposure the run takes it at: the configured default where one is set, and not the f-ratio's. An exposure set
    /// there is saved with the plan; it used to last until the program closed.
    /// </summary>
    [Fact]
    public void ATargetsExposureStartsAtTheConfiguredDefaultAndIsSaved()
    {
        var planner = new PlannerState { Proposals = [new ProposedObservation(new Target(5.58, -5.39, "M42", null))] };
        using var page = new Page(planner, Telescope("Main", "A", focalLength: 300, aperture: 100));
        page.State.Configuration = page.State.Configuration with { DefaultSubExposure = TimeSpan.FromSeconds(300) };
        page.Paint();

        SessionContent.GetObservationRows(page.State, planner).ShouldHaveSingleItem().Exposure.ShouldBe(SessionContent.FormatExposure(TimeSpan.FromSeconds(300)));
        planner.IsDirty.ShouldBeFalse();
        page.Press("Inc:Exp:0");
        planner.Proposals[0].SubExposure.ShouldBe(TimeSpan.FromSeconds(360));
        planner.IsDirty.ShouldBeTrue();

        page.Press("EditExp:0", clicks: 2);
        page.Type("90");
        planner.Proposals[0].SubExposure.ShouldBe(TimeSpan.FromSeconds(90), "taken as it is typed");
        page.Key(InputKey.Escape);
        planner.Proposals[0].SubExposure.ShouldBe(TimeSpan.FromSeconds(360));
    }

    /// <summary>The plan can change under an open field: what is typed on goes to no other target.</summary>
    [Fact]
    public void AnExposureTypedForATargetThatLeftThePlanChangesNoOther()
    {
        var planner = new PlannerState
        {
            Proposals =
            [
                new ProposedObservation(new Target(5.58, -5.39, "M42", null)),
                new ProposedObservation(new Target(9.926, 69.07, "M81", null)),
            ],
        };
        using var page = new Page(planner, Telescope("Main", "A"));

        page.Press("EditExp:0", clicks: 2);
        planner.Proposals = planner.Proposals.RemoveAt(0);
        page.Type("90");

        planner.Proposals.ShouldHaveSingleItem().SubExposure.ShouldBeNull();
    }

    /// <summary>What each telescope's camera is kept at goes with a start, found by the camera; nothing goes that nobody set.</summary>
    [Fact]
    public void AStartSendsWhatWasSetForEachCameraAndNothingElse()
    {
        var rig = Rig(Guid.NewGuid(), Telescope("Main", "A"), Telescope("Second", "B"));
        var state = new SessionTabState();
        state.InitializeFromProfile(rig, capabilitiesOf: null);
        state.ChangeCamera(0, static c => c with { SetpointTempC = -20 });
        state.ChangeCamera(1, static c => c with { SetpointTempC = -5, Gain = 56, Offset = 9 });

        var asked = SessionStartPlan.ForFlats(state, rig.Data.ShouldNotBeNull());

        asked.SetpointCCDTemperature.TempC.ShouldBe((sbyte)-20);
        asked.CameraSettings.ShouldBe(
        [
            new TelescopeCameraSettings(0, new SetpointTemp(-20, SetpointTempKind.Normal)),
            new TelescopeCameraSettings(1, new SetpointTemp(-5, SetpointTempKind.Normal), Gain: 56, Offset: 9),
        ]);

        // Another rig's run, started from this window: the tab's settings are for this computer's cameras.
        var remote = Rig(Guid.NewGuid(), Telescope("Theirs", "X"), Telescope("Ours, lent", "B"));
        SessionStartPlan.ForFlats(state, remote.Data.ShouldNotBeNull()).CameraSettings.ShouldBe(
            [new TelescopeCameraSettings(1, new SetpointTemp(-5, SetpointTempKind.Normal), Gain: 56, Offset: 9)]);
    }
}
