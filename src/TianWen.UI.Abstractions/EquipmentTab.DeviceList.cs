using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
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
            var badgeW     = BaseBadgeWidth * dpiScale;
            var checkW     = BaseCheckmarkWidth * dpiScale;
            var statusW    = BaseStatusGlyphWidth * dpiScale;
            var connBtnW   = BaseConnectBtnWidth * dpiScale;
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
                var baseBg = (i & 1) == 0 ? DeviceRowBg : DeviceRowBgAlt;
                // Row background as a draw-only leaf; the badge/name/status/segment content draws on top.
                // Row select is no longer a registered clickable -- a press on the row body falls through to
                // the controller (tap-on-release posts AssignDeviceSignal, drag scrolls); the On|Off segments
                // + confirm strips stay registered clickables and win first via HitTestAndDispatch.
                var rowLeaf = Layout.Builder.Spacer()
                    .Bg(isCurrentForSlot ? SlotActive : baseBg);
                RenderLayout(rowLeaf, new RectF32(x, rowY, rowW, itemH));
                RenderLayout(Layout.Builder.Spacer().Bg(SeparatorColor), new RectF32(x, rowY + itemH - 1f, rowW, 1f));

                // Type badge
                var badgeText = DeviceTypeBadge(device.DeviceType);
                var textColor = isWrongType ? DimmedText : BodyText;

                RenderLayout(Layout.Builder.Spacer().Bg(BadgeBg), new RectF32(x + padding, rowY + itemH * 0.15f, badgeW - padding, itemH * 0.7f));
                DrawText(
                    badgeText,
                    fontPath,
                    x + padding, rowY, badgeW, itemH,
                    fontSize * 0.8f, isWrongType ? DimmedText : HeaderText, TextAlign.Center, TextAlign.Center);

                // Reserve right-edge columns: [power status][On|Off button][check assigned]
                // Even when not assigned we keep the layout stable so name widths don't jitter.
                var rightReserved = padding + checkW + padding + connBtnW + padding + statusW;

                // Device name + source moniker. The source tells the user at a glance
                // whether this discovered row is e.g. ASCOM vs native ZWO vs Canon vs
                // OnStep, which otherwise is only implied by the display name (and not
                // always -- "EQ6-R Pro" could be reached via Skywatcher-native, ASCOM,
                // or Alpaca, all with the same friendly name).
                var nameX = x + badgeW + padding;
                var sourceText = device.Source;
                var sourceW = string.IsNullOrEmpty(sourceText)
                    ? 0f
                    : Renderer.MeasureText(sourceText.AsSpan(), fontPath, fontSize * 0.75f).Width + padding;
                var nameW = rowW - badgeW - padding * 2f - rightReserved - sourceW;
                DrawText(
                    device.DisplayName.AsSpan(),
                    fontPath,
                    nameX, rowY, nameW, itemH,
                    fontSize, textColor, TextAlign.Near, TextAlign.Center);
                if (sourceW > 0f)
                {
                    DrawText(
                        sourceText.AsSpan(),
                        fontPath,
                        nameX + nameW, rowY, sourceW, itemH,
                        fontSize * 0.75f, DimmedText, TextAlign.Near, TextAlign.Center);
                }

                // Right-edge columns laid out from the right margin inward.
                var checkColX  = x + rowW - padding - checkW;
                var btnColX    = checkColX - padding - connBtnW;
                var statusColX = btnColX - padding - statusW;

                // Assigned checkmark (still answers "is this URI wired into the profile?"). A drawn mark, not
                // U+2713 in a text run: a face without the glyph drew .notdef, and a colour emoji face would
                // draw it in its own colour rather than AssignedGreen.
                if (isAssigned)
                {
                    RenderLayout(
                        Layout.Builder.Icon(Layout.IconKind.Check, BaseFontSize * Layout.Content.Icon.TextSizeRatio, AssignedGreen),
                        new RectF32(checkColX, rowY, checkW, itemH));
                }

                // Reachability indicator + connect/disconnect button render for EVERY discovered
                // row (assigned or not). Unassigned devices that get connected appear as
                // "orphans" -- useful for ad-hoc connect of e.g. Open-Meteo without first
                // wiring it into a profile slot.
                var reach = ReachabilityOverride?.Invoke(device.DeviceUri)
                    ?? EquipmentActions.GetReachability(data, appState.LocalNode, devices, device.DeviceUri);
                {
                    var connectUriForPending = EquipmentActions.FindAssignedUri(data, device.DeviceUri) ?? device.DeviceUri;
                    var pending = State.PendingTransitions.ContainsKey(connectUriForPending);

                    // Status indicator (display only -- answers "is hardware reachable right now?").
                    // Drawn as a filled square via FillRect so it renders regardless of font coverage.
                    var glyphColor = reach switch
                    {
                        EquipmentActions.DeviceReachability.Connected    => ReachConnected,
                        EquipmentActions.DeviceReachability.Disconnected => ReachDisconnected,
                        EquipmentActions.DeviceReachability.Offline      => ReachOffline,
                        _                                                => DimText
                    };
                    var dotSize = MathF.Min(itemH * 0.45f, statusW * 0.6f);
                    var dotX = statusColX + (statusW - dotSize) * 0.5f;
                    var dotY = rowY + (itemH - dotSize) * 0.5f;
                    FillRect(dotX, dotY, dotSize, dotSize, glyphColor);

                    if (reach == EquipmentActions.DeviceReachability.Offline)
                    {
                        // Offline: render OFFLINE label in place of the segmented button (no clickables).
                        DrawText(
                            "OFFLINE".AsSpan(),
                            fontPath,
                            btnColX, rowY, connBtnW, itemH,
                            fontSize * 0.75f, ReachOffline, TextAlign.Center, TextAlign.Center);
                    }
                    else
                    {
                        // Connect with the profile URI (preserves query params like apiKey, port, baud).
                        // The discovered device URI strips these -- we only use it to identify the device.
                        var connectUri = EquipmentActions.FindAssignedUri(data, device.DeviceUri) ?? device.DeviceUri;

                        RenderConnectSwitch(connectUri, btnColX, rowY, connBtnW, itemH, reach, pending);

                        // An unsafe Off opens the choices under the row (drawn after the row loop, over the rows below).
                        if (_disconnectAsk.IsAsking && DeviceBase.SameDevice(_disconnectAskUri, connectUri))
                        {
                            askRow = (connectUri, new RectF32(x, rowY + itemH, rowW, 0f));
                        }
                    }
                }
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
            _deviceScroll.DrawScrollBar(FillRect);

            // [Discover] button at the bottom of the list area
            var discoverBtnY = y + h - buttonH - padding;
            // When a Cover slot is being assigned, offer the Manual Light Panel (a hand-switched dumb
            // panel -- not discoverable) as an explicit add beside [Discover]. Once assigned it flows
            // through the ordinary Calibrator flat path, so the user can shoot manual flats with no rig.
            var manualTaken = 0f;
            if (State.ActiveAssignment?.ExpectedDeviceType == DeviceType.CoverCalibrator)
            {
                const string manualLabel = "+ Manual Light Panel";
                var manualBtnW = Renderer.MeasureText(manualLabel.AsSpan(), fontPath, fontSize).Width + padding * 4f;
                var manualBtnX = x + w - padding - manualBtnW;
                RenderButton(manualLabel, manualBtnX, discoverBtnY, manualBtnW, buttonH, fontPath, fontSize, CreateButton, BodyText, "AddManualCover",
                    _ => PostSignal(new AssignManualCoverSignal()));
                manualTaken = manualBtnW + padding;
            }

            // Discover is a busy button (DSN-1 v4, busy): running it shows the spinner and Discovering… in the button's own place
            // and takes no press, then the count it found stands beside it for three seconds, or the reason it failed. No Stop:
            // the node's discovery has no cancel the GUI reaches. The press's Shift (the fake devices too) is read from the
            // press the event handler saw, since a busy button's start is an Action.
            var discoverState = BusyOutcome.StateFor(State.IsDiscovering, State.DiscoverOutcome, Ui.MotionMilliseconds);
            var discover = Layout.Builder.BusyButton("Discover", "Discovering\u2026", discoverState, null, null,
                () => PostSignal(new DiscoverDevicesSignal(IncludeFake: (appState.LastClickModifiers & InputModifier.Shift) != 0)),
                GuiTheme.Theme, doneLabel: "Done", width: 120f, hit: new HitResult.ButtonHit("Discover"));
            RenderLayout(discover, new RectF32(x + padding, discoverBtnY, w - padding * 2f - manualTaken, buttonH));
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
        private void RenderConnectSwitch(
            Uri deviceUri, float x, float y, float w, float h,
            EquipmentActions.DeviceReachability reach, bool pending)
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
            // The words right-aligned before the switch, which sits at the column's right edge (renders/equipment.png).
            RenderLayout(
                Layout.Builder.HStack(Layout.Builder.Text(words, BaseFontSize * 0.85f, ink, TextAlign.Far, TextAlign.Center).WStar(), sw)
                    .WithGap(6f).CrossCenter(),
                new RectF32(x, y, w, h));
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
            var stripH = GuiTheme.Metrics.ButtonHeight * ChoicesStripRatio * DpiScale;
            RenderLayout(node, new RectF32(below.X + padding, below.Y, below.Width - padding * 2f, stripH));
        }
    }
}
