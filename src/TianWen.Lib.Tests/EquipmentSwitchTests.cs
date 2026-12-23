using System;
using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Equipment tab's device rows as DSN-1 v4's "Equipment" screen draws them, read off the CPU renderer: a Small switch
/// with its state in words (Connected, Connecting, Not connected), only the switch connecting or disconnecting, a
/// transition in flight taking no press, and an unsafe Off (cooler on, busy) asking in place through
/// <c>ConfirmChoices</c> with the switch still on. Reachability comes from <c>ReachabilityOverride</c>, since a connected
/// device needs a node connection a unit test cannot build.
/// </summary>
[Collection(ThemeCollection.Name)]
public class EquipmentSwitchTests
{
    private const int Width = 1200;
    private const int Height = 800;
    private const string AskId = "equipment-disconnect-confirm";

    private static readonly FakeDevice Camera = new(DeviceType.Camera, 1);

    private sealed class Rig : IDisposable
    {
        public RgbaImageRenderer Renderer { get; } = new(Width, Height);
        public EquipmentTab<RgbaImage> Tab { get; }
        public SignalBus Bus { get; } = new();
        public List<object> Signals { get; } = [];
        public GuiAppState App { get; } = new() { ActiveProfile = new Profile(Guid.NewGuid(), "Test", ProfileData.Empty) };

        public Rig(EquipmentActions.DeviceReachability reach, bool pending = false, double? ccd = null, bool coolerOn = false, bool busy = false, float dpi = 1f)
        {
            Tab = new EquipmentTab<RgbaImage>(Renderer) { DpiScale = dpi, FontPath = AppFace.Text, Bus = Bus };
            Tab.State.DiscoveredDevices = [Camera];
            Tab.ReachabilityOverride = _ => reach;
            if (pending) Tab.State.PendingTransitions[Camera.DeviceUri] = 0;
            if (ccd is not null || coolerOn || busy)
            {
                var buffer = new CameraTelemetryBuffer();
                buffer.Add(new CameraTelemetrySample(DateTimeOffset.UnixEpoch, ccd, null, -10, 50, coolerOn, busy));
                Tab.State.CameraTelemetry[Camera.DeviceUri.DeviceKey] = buffer;
            }
            Bus.Subscribe<ConnectDeviceSignal>(s => Signals.Add(s));
            Bus.Subscribe<DisconnectDeviceSignal>(s => Signals.Add(s));
            Bus.Subscribe<WarmAndDisconnectDeviceSignal>(s => Signals.Add(s));
            Bus.Subscribe<ForceDisconnectDeviceSignal>(s => Signals.Add(s));
            Bus.Subscribe<WarmAndCoolerOffSignal>(s => Signals.Add(s));
            Bus.Subscribe<SetCoolerOffSignal>(s => Signals.Add(s));
            Paint();
        }

        public void Paint() => Tab.Render(App, new RectF32(0, 0, Width, Height));

        /// <summary>Delivers what was posted, repaints, and returns the signals seen so far.</summary>
        public IReadOnlyList<object> Pump()
        {
            Bus.ProcessPending(new BackgroundTaskTracker());
            Paint();
            return Signals;
        }

        public (float X, float Y, float W, float H)? Switch()
        {
            var r = Tab.GetRegisteredRegions().Where(r => r.Result is HitResult.ButtonHit { Action: "Connect" or "Disconnect" }).ToList();
            return r.Count == 0 ? null : (r[0].X, r[0].Y, r[0].Width, r[0].Height);
        }

        public (float X, float Y, float W, float H) Choice(int index)
        {
            var r = Tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ListItemHit li && li.ListId == AskId && li.Index == index);
            return (r.X, r.Y, r.Width, r.Height);
        }

        public bool HasChoices => Tab.GetRegisteredRegions().Any(r => r.Result is HitResult.ListItemHit li && li.ListId == AskId);

        public RGBAColor32 Pixel(float x, float y)
        {
            var px = Renderer.Surface.Pixels;
            var i = ((int)y * Width + (int)x) * 4;
            return new RGBAColor32(px[i], px[i + 1], px[i + 2], 255);
        }

        public void PressCentre((float X, float Y, float W, float H) r, int clicks = 1)
            => UiRouting.RoutePress(Tab, r.X + r.W / 2f, r.Y + r.H / 2f, clicks: clicks);

        public void Dispose() => Renderer.Dispose();
    }

    private static bool KnobIsRight(Rig rig, (float X, float Y, float W, float H) sw)
    {
        // The knob is lighter or darker than its track; compare the two ends of the track at its vertical centre.
        var track = rig.Pixel(sw.X + sw.W / 2f, sw.Y + 1.5f);
        var left = rig.Pixel(sw.X + sw.H / 2f, sw.Y + sw.H / 2f);
        return left == track;
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void ANotConnectedRowIsASmallSwitchWithTheKnobAtTheStartAndItsStateInWords(float dpi)
    {
        using var rig = new Rig(EquipmentActions.DeviceReachability.Disconnected, dpi: dpi);

        var sw = rig.Switch().ShouldNotBeNull();
        sw.W.ShouldBe(30f * dpi, 1f, "a Small track is 30 design units wide");
        sw.H.ShouldBe(16f * dpi, 1f, "and 16 high");
        KnobIsRight(rig, sw).ShouldBeFalse("off: the knob is at the start");
        rig.Tab.GetRegisteredRegions().Count(r => r.Result is HitResult.ButtonHit { Action: "Connect" }).ShouldBe(1, "its hit is Connect");
    }

    [Fact]
    public void AConnectedRowHasItsKnobAtTheEndAndOffersDisconnect()
    {
        using var rig = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: -10.2);

        var sw = rig.Switch().ShouldNotBeNull();
        KnobIsRight(rig, sw).ShouldBeTrue("on: the knob is at the end");
        rig.Tab.GetRegisteredRegions().Count(r => r.Result is HitResult.ButtonHit { Action: "Disconnect" }).ShouldBe(1);
    }

    /// <summary>
    /// The words sit right-aligned BEFORE the switch, which keeps the column's right edge (renders/equipment.png): the Success
    /// ink of Connected is found left of the track and none right of it.
    /// </summary>
    [Fact]
    public void AConnectedCamerasWordsNameItsSensorTemperatureInTheSuccessColourBeforeTheSwitch()
    {
        using var rig = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: -10.2);
        var palette = GuiTheme.Palette;
        var sw = rig.Switch().ShouldNotBeNull();

        bool SuccessIn(int fromX, int toX)
        {
            for (var x = Math.Max(0, fromX); x < Math.Min(Width, toX); x++)
            {
                for (var y = (int)sw.Y; y < (int)(sw.Y + sw.H); y++)
                {
                    if (rig.Pixel(x, y) == palette.Success) return true;
                }
            }
            return false;
        }

        SuccessIn((int)sw.X - 150, (int)sw.X - 2).ShouldBeTrue("Connected is drawn in Success, left of the switch");
        SuccessIn((int)(sw.X + sw.W + 2), (int)(sw.X + sw.W + 150)).ShouldBeFalse("and nothing of it right of the switch");
    }

    /// <summary>
    /// A transition in flight parks the knob in the middle, and its switch still takes the press, doing nothing with it: the
    /// press neither connects nor falls through to the row's tap, which would assign the device to an armed slot. A press on
    /// the row body beside it does assign, so the second half is not vacuous.
    /// </summary>
    [Fact]
    public void ARowInFlightParksTheKnobInTheMiddleAndItsSwitchSwallowsThePress()
    {
        float x, y, w, h;
        using (var still = new Rig(EquipmentActions.DeviceReachability.Disconnected))
        {
            var geometry = still.Switch().ShouldNotBeNull();
            (x, y, w, h) = geometry;
        }
        using var rig = new Rig(EquipmentActions.DeviceReachability.Disconnected, pending: true);
        var assigned = new List<AssignDeviceSignal>();
        rig.Bus.Subscribe<AssignDeviceSignal>(s => assigned.Add(s));

        var sw = rig.Switch().ShouldNotBeNull("the switch in flight keeps its hit");
        sw.X.ShouldBe(x, 0.5f, "in the same place");
        var track = rig.Pixel(x + w / 2f, y + 1.5f);
        rig.Pixel(x + w / 2f, y + h / 2f).ShouldNotBe(track, "the knob is in the middle");

        void Tap(float px, float py) => UiRouting.Route(rig.Tab,
            new InputEvent.MouseDown(px, py), new InputEvent.MouseUp(px, py));

        Tap(x + w / 2f, y + h / 2f);
        rig.Pump().ShouldBeEmpty("a transition in flight neither connects nor disconnects");
        assigned.ShouldBeEmpty("and the press on its switch does not fall through to the row's assign");

        Tap(x - 200f, y + h / 2f);
        rig.Pump();
        assigned.Count.ShouldBe(1, "a tap on the row body beside it assigns");
    }

    /// <summary>
    /// The list cuts a long name, and in a narrow window the words before the switch too. Both stand whole on hover, and a tap on either is still
    /// the row's: it assigns.
    /// </summary>
    [Theory]
    [InlineData("DeviceName")]
    [InlineData("DeviceState")]
    public void ADevicesNameAndStateStandWholeOnHoverAndATapOnThemAssigns(string part)
    {
        using var rig = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: -10.2);
        var assigned = new List<AssignDeviceSignal>();
        rig.Bus.Subscribe<AssignDeviceSignal>(s => assigned.Add(s));

        var cell = rig.Tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ListItemHit li && li.ListId == part);
        cell.Tooltip.ShouldBe(part == "DeviceName" ? Camera.DisplayName : "Connected \u00b7 -10 \u00b0C");

        var (x, y) = (cell.X + cell.Width / 2f, cell.Y + cell.Height / 2f);
        UiRouting.Route(rig.Tab, new InputEvent.MouseDown(x, y), new InputEvent.MouseUp(x, y));
        rig.Pump().ShouldBeEmpty("neither is the switch");
        assigned.ShouldBe([new AssignDeviceSignal(0)]);
    }

    /// <summary>A slot of the profile cuts a long name at its column and says it whole on hover. An empty one has nothing to say.</summary>
    [Fact]
    public void ASlotSaysItsDevicesWholeNameOnHover()
    {
        const string mount = "Sky-Watcher EQ6-R Pro (serial EQ6R-20230417-00981) via EQMOD on COM12";
        using var rig = new Rig(EquipmentActions.DeviceReachability.Disconnected);
        rig.App.ActiveProfile = new Profile(Guid.NewGuid(), "Test", ProfileData.Empty with { Mount = new Uri($"Mount://FakeDevice/FakeMount1#{mount}") });
        rig.Paint();

        string? OnHover(string field) => rig.Tab.GetRegisteredRegions()
            .Single(r => r.Result is HitResult.SlotHit<AssignTarget> { Slot: AssignTarget.ProfileLevel p } && p.Field == field).Tooltip;
        OnHover("Mount").ShouldBe(mount);
        OnHover("Weather").ShouldBeNull();
    }

    [Fact]
    public void APressOnTheRowOrTheNameNeverConnects()
    {
        using var rig = new Rig(EquipmentActions.DeviceReachability.Disconnected);
        var sw = rig.Switch().ShouldNotBeNull();

        // Name column: left of the switch on the same row.
        UiRouting.RoutePress(rig.Tab, sw.X - 200f, sw.Y + sw.H / 2f);
        // Row padding beside the switch.
        UiRouting.RoutePress(rig.Tab, sw.X - 3f, sw.Y + sw.H / 2f);
        rig.Pump().OfType<ConnectDeviceSignal>().ShouldBeEmpty("only the switch connects");
    }

    [Fact]
    public void APressOnTheSwitchPostsConnectWhenOffAndDisconnectWhenOnAndSafe()
    {
        using (var off = new Rig(EquipmentActions.DeviceReachability.Disconnected))
        {
            off.PressCentre(off.Switch().ShouldNotBeNull());
            off.Pump().ShouldBe([new ConnectDeviceSignal(Camera.DeviceUri)]);
        }
        using (var on = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: 18, coolerOn: false))
        {
            on.PressCentre(on.Switch().ShouldNotBeNull());
            on.Pump().ShouldBe([new DisconnectDeviceSignal(Camera.DeviceUri)]);
        }
    }

    [Fact]
    public void AnUnsafeOffPostsNothingRingsWarnKeepsTheSwitchOnAndShowsTheChoices()
    {
        using var rig = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: -10.2, coolerOn: true);
        var sw = rig.Switch().ShouldNotBeNull();

        rig.PressCentre(sw);
        rig.Pump().ShouldBeEmpty("nothing is posted until a choice is made");

        rig.HasChoices.ShouldBeTrue("Warm, then off / Off now / Cancel open under the row");
        var after = rig.Switch().ShouldNotBeNull();
        KnobIsRight(rig, after).ShouldBeTrue("the switch stays on");
        rig.Tab.GetRegisteredRegions().Count(r => r.Result is HitResult.ButtonHit { Action: "Disconnect" }).ShouldBe(1, "still the Disconnect switch");

        // The ring is the Warn colour, just outside the track (the outer ring sits focus width + gap out).
        var ring = GuiTheme.Metrics.FocusRingWidth + GuiTheme.Metrics.FocusRingGap;
        var sample = rig.Pixel(after.X - ring + GuiTheme.Metrics.FocusRingWidth / 2f, after.Y + after.H / 2f);
        var warn = GuiTheme.Palette.Warn;
        Math.Abs(sample.Red - warn.Red).ShouldBeLessThan(48);
        Math.Abs(sample.Green - warn.Green).ShouldBeLessThan(48);
        Math.Abs(sample.Blue - warn.Blue).ShouldBeLessThan(48);
    }

    [Fact]
    public void WarmThenOffPostsItsSignalAndCloses()
    {
        using var rig = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: -10.2, coolerOn: true);
        rig.PressCentre(rig.Switch().ShouldNotBeNull());
        rig.Paint();

        rig.PressCentre(rig.Choice(0));
        rig.Pump().ShouldBe([new WarmAndDisconnectDeviceSignal(Camera.DeviceUri)]);
        rig.HasChoices.ShouldBeFalse("a choice closes the question");
    }

    [Fact]
    public void OffNowPostsTheForceSignalAndCloses()
    {
        using var rig = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: -10.2, coolerOn: true);
        rig.PressCentre(rig.Switch().ShouldNotBeNull());
        rig.Paint();

        rig.PressCentre(rig.Choice(1));
        rig.Pump().ShouldBe([new ForceDisconnectDeviceSignal(Camera.DeviceUri)]);
        rig.HasChoices.ShouldBeFalse();
    }

    [Fact]
    public void CancelEscapeAndAPressElsewhereCloseWithTheSwitchStillOnAndPostNothing()
    {
        foreach (var how in new[] { "cancel", "escape", "elsewhere" })
        {
            using var rig = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: -10.2, coolerOn: true);
            rig.PressCentre(rig.Switch().ShouldNotBeNull());
            rig.Paint();
            rig.HasChoices.ShouldBeTrue(how);

            switch (how)
            {
                case "cancel": rig.PressCentre(rig.Choice(2)); break;
                case "escape": UiRouting.RouteKey(rig.Tab, InputKey.Escape); break;
                default: UiRouting.RoutePress(rig.Tab, 5f, 5f); break;
            }

            rig.Pump().ShouldBeEmpty($"{how}: nothing posted");
            rig.HasChoices.ShouldBeFalse($"{how}: closed");
            KnobIsRight(rig, rig.Switch().ShouldNotBeNull()).ShouldBeTrue($"{how}: the switch is still on");
        }
    }

    [Fact]
    public void TheSecondPressOfADoubleClickLandsNothing()
    {
        using var rig = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: -10.2, coolerOn: true);
        rig.PressCentre(rig.Switch().ShouldNotBeNull());
        rig.Paint();

        // The press that opened the question was the first of a double-click; the second lands on the strip's own choice.
        rig.PressCentre(rig.Choice(1), clicks: 2);
        rig.Pump().ShouldBeEmpty("the second press of a double-click confirms nothing");
        rig.HasChoices.ShouldBeTrue("the question stays open");
    }

    [Fact]
    public void ABusyCameraWordsItsQuestionFromItsOwnState()
    {
        using var rig = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: 18, busy: true);
        rig.PressCentre(rig.Switch().ShouldNotBeNull());
        rig.Paint();

        rig.HasChoices.ShouldBeTrue("a busy camera's Off asks too");
        rig.PressCentre(rig.Choice(0));
        rig.Pump().ShouldBe([new WarmAndDisconnectDeviceSignal(Camera.DeviceUri)], "wait for the exposure, then off");
    }

    /// <summary>
    /// The telemetry cooler-off question's strip, painted through the tab on a tall window: its row is as tall as its choices,
    /// so none is squeezed to nothing, none rides up over the controls row it sits under, and none lies over another.
    /// </summary>
    [Fact]
    public void TheCoolerOffQuestionsRowIsAsTallAsItsChoicesAndKeepsClearOfTheControlsAbove()
    {
        const int tallHeight = 1600;
        var camera = Camera.DeviceUri;
        var none = NoneDevice.Instance.DeviceUri;
        var app = new GuiAppState
        {
            ActiveProfile = new Profile(Guid.NewGuid(), "One camera",
                new ProfileData(Mount: none, Guider: none,
                    OTAs: [new OTAData("Main", 1000, Camera: camera, Cover: null, Focuser: null, FilterWheel: null, PreferOutwardFocus: null, OutwardIsPositive: null)])),
        };
        using var renderer = new RgbaImageRenderer(Width, tallHeight);
        var tab = new EquipmentTab<RgbaImage>(renderer) { FontPath = AppFace.Text, Bus = new SignalBus() };
        tab.ReachabilityOverride = _ => EquipmentActions.DeviceReachability.Connected;
        var buffer = new CameraTelemetryBuffer();
        buffer.Add(new CameraTelemetrySample(DateTimeOffset.UnixEpoch, -10.2, null, -10, 50, CoolerOn: true, Busy: false));
        tab.State.CameraTelemetry[camera.DeviceKey] = buffer;
        tab.State.ExpandedDeviceSettingsUri = $"CoolerPane:{camera.DeviceKey}";
        void Paint() => tab.Render(app, new RectF32(0, 0, Width, tallHeight));

        Paint();
        var coolerOff = tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ButtonHit b && b.Action == $"CoolerOff_{camera.DeviceKey}");
        UiRouting.RoutePress(tab, coolerOff.X + coolerOff.Width / 2f, coolerOff.Y + coolerOff.Height / 2f);
        Paint();
        Paint();

        var choices = tab.GetRegisteredRegions()
            .Where(r => r.Result is HitResult.ListItemHit { ListId: "equipment-cooler-off-confirm" }).ToList();
        choices.Count.ShouldBeGreaterThan(0, "the question is on screen");
        choices.ShouldAllBe(c => c.Height > 0 && c.Width > 0, "every choice is painted with room, none squeezed to nothing");
        var controls = tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ButtonHit b && b.Action == $"CoolerOff_{camera.DeviceKey}");
        choices.ShouldAllBe(c => c.Y >= controls.Y + controls.Height - 0.5f,
            "the strip's row is its own height, so no choice rides up over the controls row it sits under");
        for (var i = 0; i < choices.Count; i++)
        {
            for (var j = i + 1; j < choices.Count; j++)
            {
                var a = choices[i];
                var b = choices[j];
                var overlaps = a.X < b.X + b.Width - 0.5f && b.X < a.X + a.Width - 0.5f
                    && a.Y < b.Y + b.Height - 0.5f && b.Y < a.Y + a.Height - 0.5f;
                overlaps.ShouldBeFalse($"choices {i} and {j} do not lie over each other");
            }
        }
    }

    /// <summary>
    /// Two OTAs whose cameras are both connected and cooled, painted through the tab: it builds one camera section per OTA each
    /// frame, and the second's build must not end the question the first's Cooler Off opened. Once the asking camera is no
    /// longer connected, the next paint ends the question and clears the pending field the TUI reads.
    /// </summary>
    [Fact]
    public void AnotherConnectedCamerasSectionDoesNotCancelTheCoolerOffQuestion()
    {
        const int tallHeight = 1600;
        var first = Camera.DeviceUri;
        var second = new FakeDevice(DeviceType.Camera, 2).DeviceUri;
        var connected = new HashSet<Uri> { first, second };
        var none = NoneDevice.Instance.DeviceUri;
        static OTAData Ota(string name, Uri camera)
            => new(name, 1000, Camera: camera, Cover: null, Focuser: null, FilterWheel: null, PreferOutwardFocus: null, OutwardIsPositive: null);
        var app = new GuiAppState
        {
            ActiveProfile = new Profile(Guid.NewGuid(), "Two cameras",
                new ProfileData(Mount: none, Guider: none, OTAs: [Ota("Main", first), Ota("Wide", second)])),
        };

        using var renderer = new RgbaImageRenderer(Width, tallHeight);
        var tab = new EquipmentTab<RgbaImage>(renderer) { FontPath = AppFace.Text, Bus = new SignalBus() };
        tab.ReachabilityOverride = uri => connected.Contains(uri)
            ? EquipmentActions.DeviceReachability.Connected
            : EquipmentActions.DeviceReachability.Disconnected;
        foreach (var camera in new[] { first, second })
        {
            var buffer = new CameraTelemetryBuffer();
            buffer.Add(new CameraTelemetrySample(DateTimeOffset.UnixEpoch, -10.2, null, -10, 50, CoolerOn: true, Busy: false));
            tab.State.CameraTelemetry[camera.DeviceKey] = buffer;
        }
        tab.State.ExpandedDeviceSettingsUri = $"CoolerPane:{first.DeviceKey}";
        void Paint() => tab.Render(app, new RectF32(0, 0, Width, tallHeight));
        bool Asking() => tab.GetRegisteredRegions().Any(r => r.Result is HitResult.ListItemHit { ListId: "equipment-cooler-off-confirm" });

        Paint();
        var coolerOff = tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ButtonHit b && b.Action == $"CoolerOff_{first.DeviceKey}");
        UiRouting.RoutePress(tab, coolerOff.X + coolerOff.Width / 2f, coolerOff.Y + coolerOff.Height / 2f);
        tab.State.PendingCoolerOffConfirm.ShouldBe(first, "the first camera's Cooler Off asks");

        Paint();
        Paint();
        Asking().ShouldBeTrue("the second camera's section, built after the first's every frame, left the question open");
        tab.State.PendingCoolerOffConfirm.ShouldBe(first);

        connected.Remove(first);
        Paint();
        Asking().ShouldBeFalse("a camera no longer connected has no question to ask");
        tab.State.PendingCoolerOffConfirm.ShouldBeNull("the paint that found the asking camera gone ended the question");
    }

    [Fact]
    public void TheCoolerOffStripsChoicesPostTheirSignals()
    {
        foreach (var (index, expected) in new (int, object)[]
        {
            (0, new WarmAndCoolerOffSignal(Camera.DeviceUri)),
            (1, new SetCoolerOffSignal(Camera.DeviceUri)),
        })
        {
            using var rig = new Rig(EquipmentActions.DeviceReachability.Connected, ccd: -10.2, coolerOn: true);
            rig.Tab.RenderCoolerOffChoicesAt(Camera.DeviceUri, new RectF32(40, 600, 800, 80));

            var choice = rig.Tab.GetRegisteredRegions()
                .Single(r => r.Result is HitResult.ListItemHit li && li.ListId == "equipment-cooler-off-confirm" && li.Index == index);
            UiRouting.RoutePress(rig.Tab, choice.X + choice.Width / 2f, choice.Y + choice.Height / 2f);
            rig.Pump().ShouldBe([expected]);
        }
    }
}
