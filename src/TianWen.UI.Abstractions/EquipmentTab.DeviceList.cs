using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Right device list: discovered-device rows on the ListScrollController, plus the
    /// disconnect / cooler-off confirmation strips and the segmented On|Off connect button.
    /// </summary>
    partial class EquipmentTab<TSurface>
    {
        // -----------------------------------------------------------------------
        // Right panel: device list
        // -----------------------------------------------------------------------

        private void RenderDeviceList(
            GuiAppState appState,
            RectF32 rect)
        {
            HookAskClosers();
            var dpiScale   = DpiScale;
            var fontPath   = FontPath;
            var fontSize   = BaseFontSize * dpiScale;
            var padding    = BasePadding * dpiScale;
            var itemH      = BaseItemHeight * dpiScale;
            var headerH    = BaseHeaderHeight * dpiScale;
            var buttonH    = BaseButtonHeight * dpiScale;

            var x = rect.X;
            var y = rect.Y;
            var w = rect.Width;
            var h = rect.Height;

            // Header
            DrawText(
                "Discovered Devices".AsSpan(),
                fontPath,
                x + padding, y, w - padding * 2f, headerH,
                fontSize * 1.05f, HeaderText, TextAlign.Near, TextAlign.Center);

            RenderLayout(Layout.Builder.Spacer().Bg(SeparatorColor), new RectF32(x + padding, y + headerH - 1f, w - padding * 2f, 1f));

            var listTop    = y + headerH + padding / 2f;
            var listBottom = y + h - buttonH - padding;  // top of [Discover] button strip
            var listH      = listBottom - listTop;        // usable list height

            // Capture the list rect so the Scroll handler knows whether the wheel is over the list.
            _deviceListRect = new RectF32(x, listTop, w, listH);

            var devices  = State.DiscoveredDevices;
            var data     = appState.ActiveProfile?.Data;

            var expectedType = State.ActiveAssignment?.ExpectedDeviceType;
            // URI of the device currently assigned to the active slot (for highlighting)
            var activeSlotUri = State.ActiveAssignment is { } activeSlot && data is { } slotData
                ? EquipmentActions.GetAssignedDevice(slotData, activeSlot)
                : null;

            var totalItems = devices.Count;

            // Hand the controller this frame's geometry (viewport = list rect, one atom = one row); it owns
            // the offset + wheel/drag/thumb math, and VisibleRows() yields each visible device row's rect
            // (scrollbar column reserved, overflow clipped) -- no hand-rolled rowY / width / break here.
            _deviceScroll.SetExtent(_deviceListRect, itemH, totalItems, Scale);

            (Uri Uri, RectF32 Below)? askRow = null;
            foreach (var (i, rowRect) in _deviceScroll.VisibleRows())
            {
                var rowY = rowRect.Y;     // re-bind so the row body's existing rowY / rowW references stand
                var rowW = rowRect.Width;

                var device  = devices[i];
                var isAssigned = data is { } assignData && EquipmentActions.IsDeviceAssigned(assignData, device.DeviceUri);
                var isWrongType = expectedType.HasValue && device.DeviceType != expectedType.Value;
                // Highlight the device currently in the active slot
                var isCurrentForSlot = DeviceBase.SameDevice(device.DeviceUri, activeSlotUri);

                // Row background -- alternate odd/even rows for readability so the On|Off
                // buttons line up visually with their device. Active-slot highlight wins.
                // Every word of the row is read on the fill it gets here.
                var rowBg = isCurrentForSlot ? SlotActive.Fill : (i & 1) == 0 ? DeviceRowBg : DeviceRowBgAlt;
                RGBAColor32 OnRow(RGBAColor32 own) => isCurrentForSlot ? SlotActive.InkFor(own) : GuiTheme.ReadableInk(rowBg, own);
                // Row background as a draw-only leaf; the badge/name/status/segment content draws on top.
                // Row select is no longer a registered clickable -- a press on the row body falls through to
                // the controller (tap-on-release posts AssignDeviceSignal, drag scrolls); the On|Off segments
                // + confirm strips stay registered clickables and win first via HitTestAndDispatch.
                var rowLeaf = Layout.Builder.Spacer()
                    .Bg(rowBg);
                RenderLayout(rowLeaf, new RectF32(x, rowY, rowW, itemH));
                RenderLayout(Layout.Builder.Spacer().Bg(SeparatorColor), new RectF32(x, rowY + itemH - 1f, rowW, 1f));
                if (isCurrentForSlot)
                {
                    // Over the line under the row, which would else cut the edge's lower side.
                    RenderLayout(Layout.Builder.Spacer().WithEdgeOf(SlotActive), new RectF32(x, rowY, rowW, itemH));
                }

                // Reachability indicator + connect/disconnect switch render for EVERY discovered row (assigned or not).
                // Unassigned devices that get connected appear as "orphans": useful for ad-hoc connect of e.g. Open-Meteo
                // without first wiring it into a profile slot.
                var reach = ReachabilityOverride?.Invoke(device.DeviceUri)
                    ?? EquipmentActions.GetReachability(data, appState.LocalNode, devices, device.DeviceUri);
                // Connect with the profile URI (preserves query params like apiKey, port, baud). The discovered device URI
                // strips these; it only identifies the device.
                var connectUri = EquipmentActions.FindAssignedUri(data, device.DeviceUri) ?? device.DeviceUri;
                var pending = State.PendingTransitions.ContainsKey(connectUri);
                var glyphColor = reach switch
                {
                    EquipmentActions.DeviceReachability.Connected    => ReachConnected,
                    EquipmentActions.DeviceReachability.Disconnected => ReachDisconnected,
                    EquipmentActions.DeviceReachability.Offline      => ReachOffline,
                    _                                                => DimText
                };

                // The row's content is one tree the engine lays out across the row: [type badge][name][source][reachability]
                // [state words, switch][assigned check]. The name and the state words share what the fixed columns leave, two
                // to one, and each ends in an ellipsis where it does not fit, so a vendor-length name or a narrow list never
                // draws over a neighbour. The source tells the user at a glance whether this row is e.g. ASCOM vs native ZWO vs
                // Canon vs OnStep, which the display name only implies (and not always: "EQ6-R Pro" could be reached via
                // Skywatcher-native, ASCOM, or Alpaca, all with the same friendly name).
                // In a list narrower than BadgeRowFloor the type badge gives its room to the name and the words, which would
                // otherwise get none (the slot being assigned, and the name, already say the type).
                var cells = new List<Layout.Node>();
                if (rowW / DpiScale >= BadgeRowFloor)
                {
                    cells.Add(Layout.Builder.Text(DeviceTypeBadge(device.DeviceType).ToString(), BaseFontSize * 0.8f,
                            GuiTheme.ReadableInk(BadgeBg, isWrongType ? DimmedText : HeaderText), TextAlign.Center, TextAlign.Center)
                        .WFixed(BaseBadgeWidth - BasePadding).HFixed(BaseItemHeight * 0.7f).Bg(BadgeBg));
                }
                // The name and the state words stand whole on hover, where the column cuts them. Each is a region for that, and hands its presses
                // on to the list, whose they are: a tap assigns, a drag scrolls.
                Layout.Node OfTheList(Layout.Node cell, string part) => cell.InScrolledRow(new HitResult.ListItemHit(part, i), _deviceScroll, () => appState.NeedsRedraw = true);
                cells.Add(OfTheList(Layout.Builder.Text(device.DisplayName, BaseFontSize, OnRow(isWrongType ? DimmedText : BodyText),
                    TextAlign.Near, TextAlign.Center, trim: TextTrim.Middle).WStar(2f).WithTooltip(device.DisplayName), "DeviceName"));
                if (!string.IsNullOrEmpty(device.Source))
                {
                    cells.Add(Layout.Builder.Text(device.Source, BaseFontSize * 0.75f, OnRow(DimmedText), TextAlign.Near, TextAlign.Center));
                }
                // Reachability (display only: is the hardware reachable right now?), a filled square so it draws whatever
                // the face covers, centred in its column.
                var dotSize = MathF.Min(BaseItemHeight * 0.45f, BaseStatusGlyphWidth * 0.6f);
                cells.Add(Layout.Builder.Box(dotSize, dotSize, glyphColor).Pad((BaseStatusGlyphWidth - dotSize) / 2f, 0f));
                if (reach == EquipmentActions.DeviceReachability.Offline)
                {
                    // Offline: the word in place of the switch (no clickables).
                    cells.Add(Layout.Builder.Text("OFFLINE", BaseFontSize * 0.75f, OnRow(ReachOffline), TextAlign.Far, TextAlign.Center).WStar());
                }
                else
                {
                    var (words, connectSwitch) = ConnectSwitch(connectUri, reach, pending, rowBg);
                    cells.Add(OfTheList(words.WStar(), "DeviceState"));
                    cells.Add(connectSwitch);

                    // An unsafe Off opens the choices under the row (drawn after the row loop, over the rows below).
                    if (_disconnectAsk.IsAsking && DeviceBase.SameDevice(_disconnectAskUri, connectUri))
                    {
                        askRow = (connectUri, new RectF32(x, rowY + itemH, rowW, 0f));
                    }
                }
                // Assigned check (still answers "is this URI wired into the profile?"), its column kept when unassigned so
                // the name's width does not jitter. A drawn mark, not U+2713 in a text run: a face without the glyph drew
                // .notdef, and a colour emoji face would draw it in its own colour rather than AssignedGreen.
                cells.Add(isAssigned
                    ? Layout.Builder.Icon(Layout.IconKind.Check, BaseFontSize * Layout.Content.Icon.TextSizeRatio, OnRow(AssignedGreen)).WFixed(BaseCheckmarkWidth)
                    : Layout.Builder.Spacer().WFixed(BaseCheckmarkWidth));

                RenderLayout(Layout.Builder.HStack([.. cells]).WithGap(BasePadding).CrossCenter().Pad(BasePadding, 0f),
                    new RectF32(x, rowY, rowW, itemH));
            }

            if (askRow is { } ask)
            {
                RenderDisconnectChoices(ask.Uri, ask.Below, padding);
            }
            else if (_disconnectAsk.IsAsking)
            {
                // The asking device scrolled out of view or was removed: close, so a stale question never lingers.
                _disconnectAsk.Cancel();
            }

            // Scrollbar: the controller draws its own track + thumb at the right edge of its viewport
            // (no-op when the list fits).
            GuiTheme.Themed(_deviceScroll).DrawScrollBar(FillRect);

            // The bottom of the list area is one row the engine lays out: [Discover], and after it, while a Cover slot is being
            // assigned, the Manual Light Panel (a hand-switched panel, not discoverable) as an explicit add. Once assigned it
            // flows through the ordinary Calibrator flat path, so the user can shoot manual flats with no rig.
            // Discover is a busy button (DSN-1 v4, busy): running it shows the spinner and Discovering… in the button's own place
            // and takes no press, then the count it found stands beside it for three seconds, or the reason it failed. No Stop:
            // the node's discovery has no cancel the GUI reaches. The press's Shift (the fake devices too) is read from the
            // press the event handler saw, since a busy button's start is an Action.
            var discoverState = BusyOutcome.StateFor(State.IsDiscovering, State.DiscoverOutcome, Ui.MotionMilliseconds);
            var discover = Layout.Builder.BusyButton("Discover", "Discovering\u2026", discoverState, null, null,
                () => PostSignal(new DiscoverDevicesSignal(IncludeFake: (appState.LastClickModifiers & InputModifier.Shift) != 0)),
                GuiTheme.Theme, doneLabel: "Done", width: 120f, hit: new HitResult.ButtonHit("Discover"));
            var bottomRow = new List<Layout.Node> { discover.WStar() };
            if (State.ActiveAssignment?.ExpectedDeviceType == DeviceType.CoverCalibrator)
            {
                bottomRow.Add(TextButton("+ Manual Light Panel", Layout.ButtonKind.Standard, "AddManualCover", () => PostSignal(new AssignManualCoverSignal())));
            }
            RenderLayout(Layout.Builder.HStack([.. bottomRow]).WithGap(BasePadding),
                new RectF32(x + padding, y + h - buttonH - padding, w - padding * 2f, buttonH));
        }

        /// <summary>
        /// The cooler-off question under the telemetry controls row: Warm, then off / Off now / Cancel, the same
        /// <see cref="Layout.Builder.ConfirmChoices"/> form the device row asks with. Opened by the Cooler Off button
        /// through the state's PendingCoolerOffConfirm; any way of closing it clears that.
        /// </summary>
        private Layout.Node BuildCoolerOffChoices(Uri cameraUri)
        {
            var capUri = cameraUri;
            HookAskClosers();
            if (!_coolerOffAsk.IsAsking)
            {
                _coolerOffAsk.Ask();
            }
            return Layout.Builder.ConfirmChoices(_coolerOffAsk, GuiTheme.Theme,
                "The cooler is on. Warm the sensor before turning it off?",
                [
                    new Layout.ConfirmChoice("Warm, then off", Layout.ConfirmChoiceLook.Accent,
                        () => PostSignal(new WarmAndCoolerOffSignal(capUri))),
                    new Layout.ConfirmChoice("Off now", Layout.ConfirmChoiceLook.Outlined,
                        () => PostSignal(new SetCoolerOffSignal(capUri))),
                ]);
        }

        /// <summary>Paints the cooler-off choices alone, for a test: the telemetry panel that holds them needs a connected node.</summary>
        internal void RenderCoolerOffChoicesAt(Uri cameraUri, RectF32 rect)
            => RenderLayout(BuildCoolerOffChoices(cameraUri), rect);

        /// <summary>The sensor temperature shown beside a connected camera's switch, or null where the row does not know it.</summary>
        private string? SensorTempText(Uri deviceUri)
            => State.CameraTelemetry.TryGetValue(deviceUri.DeviceKey, out var buf) && buf.Latest is { CcdTempC: { } t }
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{t:F0} \u00b0C")
                : null;

        /// <summary>
        /// The DSN-1 v4 equipment row's control: a Small switch with the state in words beside it (Connected in Success,
        /// Connecting in Info, Not connected in DimText), so the state never rests on colour. Only the switch connects or
        /// disconnects; a press on the name or the row keeps its meaning (assign) and never connects. A transition in flight
        /// parks the knob in the middle and takes no press. A camera whose cooler is on or that is busy does not disconnect
        /// on the press: the switch rings in Warn, stays on, and the choices open under the row.
        /// </summary>
        private (Layout.Node Words, Layout.Node Switch) ConnectSwitch(
            Uri deviceUri, EquipmentActions.DeviceReachability reach, bool pending, RGBAColor32 rowBg)
        {
            var isConnected = reach == EquipmentActions.DeviceReachability.Connected;
            var palette = GuiTheme.Palette;
            var unsafeOff = false;
            DisconnectSafety observedSafety = DisconnectSafety.CoolerOn;
            if (isConnected && State.CameraTelemetry.TryGetValue(deviceUri.DeviceKey, out var buf) && buf.Latest is { } latest)
            {
                unsafeOff = latest.CoolerOn || latest.Busy;
                observedSafety = latest.CoolerOn && latest.Busy ? DisconnectSafety.BusyAndCool
                    : latest.Busy ? DisconnectSafety.Busy : DisconnectSafety.CoolerOn;
            }
            // The handler's own answer (it asks the node) opens the choices too.
            if (isConnected && !_disconnectAsk.IsAsking && DeviceBase.SameDevice(State.PendingDisconnectConfirm, deviceUri))
            {
                OpenDisconnectAsk(deviceUri, State.PendingDisconnectSafety);
            }
            var asking = _disconnectAsk.IsAsking && DeviceBase.SameDevice(_disconnectAskUri, deviceUri);

            var (words, ink) = pending
                ? (isConnected ? "Disconnecting\u2026" : "Connecting\u2026", palette.Info)
                : isConnected
                    ? (SensorTempText(deviceUri) is { } temp ? $"Connected \u00b7 {temp}" : "Connected", palette.Success)
                    : ("Not connected", palette.DimText);

            // A transition in flight still gets the handler: the changing switch registers its hit and takes the press without
            // calling it (DIR.Lib's Switch disables a changing track), so the press never falls through to the row's assign.
            var capturedUri = deviceUri;
            Action<bool> onToggle = turnOn =>
            {
                if (turnOn)
                {
                    PostSignal(new ConnectDeviceSignal(capturedUri));
                }
                else if (unsafeOff)
                {
                    OpenDisconnectAsk(capturedUri, observedSafety);
                }
                else
                {
                    PostSignal(new DisconnectDeviceSignal(capturedUri));
                }
            };

            var sw = Layout.Builder.Switch(isConnected, onToggle, GuiTheme.Theme, Layout.SwitchSize.Small,
                changing: pending, asking: asking,
                hit: new HitResult.ButtonHit(isConnected ? "Disconnect" : "Connect"));
            // The words right-aligned before the switch, which sits at the column's right edge (renders/equipment.png); cut
            // with an ellipsis where the row is too narrow for them.
            return (Layout.Builder.Text(words, BaseFontSize * 0.85f, GuiTheme.ReadableInk(rowBg, ink), TextAlign.Far, TextAlign.Center, trim: TextTrim.End)
                .WithTooltip(words), sw);
        }

        private void OpenDisconnectAsk(Uri deviceUri, DisconnectSafety safety)
        {
            _disconnectAskUri = deviceUri;
            _disconnectAskSafety = safety;
            _disconnectAsk.Ask();
        }

        /// <summary>
        /// The choices of an unsafe Off, <see cref="Layout.Builder.ConfirmChoices"/> under the device row: the question names
        /// the sensor's temperature or the busy state; Warm (or wait), then off is the safe way through, Off now skips it.
        /// </summary>
        private void RenderDisconnectChoices(Uri deviceUri, RectF32 below, float padding)
        {
            var capUri = deviceUri;
            var safety = _disconnectAskSafety;
            var temp = SensorTempText(deviceUri);
            var question = safety switch
            {
                DisconnectSafety.Busy => "The camera is exposing. Wait for the exposure before disconnecting?",
                DisconnectSafety.BusyAndCool => "The camera is exposing and cooled. Wait and warm it before disconnecting?",
                _ => temp is null ? "The sensor is cooled. Warm it before disconnecting?" : $"The sensor is at {temp}. Warm it before disconnecting?",
            };
            var first = safety == DisconnectSafety.Busy ? "Wait, then off" : "Warm, then off";
            var node = Layout.Builder.ConfirmChoices(_disconnectAsk, GuiTheme.Theme, question,
                [
                    new Layout.ConfirmChoice(first, Layout.ConfirmChoiceLook.Accent,
                        () => PostSignal(new WarmAndDisconnectDeviceSignal(capUri))),
                    new Layout.ConfirmChoice("Off now", Layout.ConfirmChoiceLook.Outlined,
                        () => PostSignal(new ForceDisconnectDeviceSignal(capUri))),
                ]);
            // The strip is as tall as the engine measures it at its width: DIR.Lib's narrow form wraps the question above the buttons.
            var stripW = below.Width - padding * 2f;
            var stripH = Layout.Engine.Measure(node, new Layout.Size<float>(stripW, float.MaxValue), MeasureContext()).Height;
            RenderLayout(node, new RectF32(below.X + padding, below.Y, stripW, stripH));
        }
    }
}
