using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using DIR.Lib;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Sequencing.PolarAlignment;
using TianWen.UI.Abstractions.Overlays;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Per-OTA panels: exposure countdown/state, cooling mini-sparkline, exposure log.
    /// </summary>
    public partial class LiveSessionTab<TSurface>
    {
        private void RenderOTAPanels(LiveSessionState state, RectF32 rect,
            float fontSize, float pad, float rowH, ITimeProvider timeProvider)
        {
            RenderLayout(Layout.Builder.Spacer().Bg(PanelBg), rect);

            if (!state.IsRunning)
            {
                RenderPreviewOTAPanels(state, rect, fontSize, pad, rowH, timeProvider);
                return;
            }

            var fontPath = FontPath;

            if (state.ActiveSession is not { } session)
            {
                DrawText("Starting\u2026", fontPath,
                    rect.X, rect.Y, rect.Width, rect.Height,
                    fontSize, DimText, TextAlign.Center, TextAlign.Center);
                return;
            }

            var otaCount = session.TelescopeDisplays.Length;
            if (otaCount == 0)
            {
                return;
            }

            _otaPanelFills.Clear();

            // Columns: one VStack per OTA, 1px full-height dividers between them (a coloured Box node, not a
            // Fill painter). Mirrors RenderPreviewOTAPanels.
            var columns = new List<Layout.Node>(otaCount * 2);
            for (var i = 0; i < otaCount; i++)
            {
                if (i > 0)
                {
                    columns.Add(Layout.Builder.Box(1f, 0f, SeparatorColor).WFixed(1f).HStar());
                }
                columns.Add(BuildRunningOtaColumn(state, session, i, fontSize, timeProvider).WStar());
            }
            var columnsRow = Layout.Builder.HStack([.. columns]);

            var tree = DockMountSection(columnsRow, BuildRunningMountSection(state, session), rect);

            PushClip(rect.X, rect.Y, rect.Width, rect.Height);
            RenderLayout(tree, rect, drawFill: DispatchOtaPanelFill);
            PopClip();
        }

        /// <summary>
        /// Docks a mount section to the bottom of the per-OTA columns, sized by the engine's own measurement of the
        /// section at this width (an Auto strip), so the height can never disagree with the rows it holds. Left out
        /// when it would eat more than 65% of the height.
        /// </summary>
        private Layout.Node DockMountSection(Layout.Node columns, Layout.Node mount, RectF32 rect, bool columnsMustFit = false)
        {
            // The one measure beside the tree: "drop the strip if it would eat the panel" is a decision about whether to
            // build the dock at all, which the engine has no declaration for; the strip's own height is still the engine's.
            var measuredH = MeasureLayout(mount, new Layout.Size<float>(rect.Width, float.MaxValue)).Height;
            // The Preview's columns hold buttons a button tall that must not run into the strip: with no room for both, the
            // columns win, never a button drawn over the strip.
            var columnsFit = !columnsMustFit
                || MeasureLayout(columns, new Layout.Size<float>(rect.Width, float.MaxValue)).Height <= rect.Height - measuredH;
            return columnsFit && rect.Height - measuredH > rect.Height * 0.35f
                ? Layout.Builder.Dock(columns, new Layout.DockChild(Layout.DockSide.Bottom, mount, Layout.Sizing.Auto))
                : columns;
        }

        /// <summary>
        /// Builds one running-session per-OTA column as a padded VStack: camera name, temperature + cooling
        /// sparkline (a keyed <see cref="Layout.Content.Fill"/> raster), focuser + filter readouts, the
        /// exposure state (label + progress bar), and the V-curve chart (raster) filling the remaining height
        /// during focus phases.
        /// </summary>
        private Layout.Node BuildRunningOtaColumn(LiveSessionState state, ISessionTelemetry session, int i,
            float fontSize, ITimeProvider timeProvider)
        {
                        var display = session.TelescopeDisplays[i];
            var cameraStates = state.CameraStates;
            var coolingSamples = state.CoolingSamples;
            var smallFsDevice = fontSize * 0.85f; // device px for the V-curve raster painter
            var rows = new List<Layout.Node>();

            // OTA header (camera name)
            rows.Add(Layout.Builder.Text(display.CameraName, BaseFontSize, HeaderText).RowH(BaseRowHeight));

            // Temperature + power from the latest cooling sample for this camera + a mini sparkline.
            var lastTemp = double.NaN;
            var lastPower = double.NaN;
            var lastSetpoint = double.NaN;
            for (var j = coolingSamples.Length - 1; j >= 0; j--)
            {
                if (coolingSamples[j].CameraIndex == i)
                {
                    lastTemp = coolingSamples[j].TemperatureC;
                    lastPower = coolingSamples[j].CoolerPowerPercent;
                    lastSetpoint = coolingSamples[j].SetpointTempC;
                    break;
                }
            }

            if (!double.IsNaN(lastTemp))
            {
                var tempColor = CameraTempColors[i % CameraTempColors.Length];
                var tempText = $"{lastTemp:F0}\u00b0C  {lastPower:F0}%";
                if (!double.IsNaN(lastSetpoint))
                {
                    tempText += $"  \u2192 {lastSetpoint:F0}\u00b0C";
                }
                rows.Add(Layout.Builder.Text(tempText, BaseFontSize * 0.85f, tempColor).RowH(BaseRowHeight));

                var sparkKey = $"otaSpark:{i}";
                _otaPanelFills[sparkKey] = r => CoolingSparklineRenderer.Render(Renderer, r, coolingSamples, i, DpiScale,
                    tempColor, CameraPowerColors[i % CameraPowerColors.Length]);
                rows.Add(Layout.Builder.Fill(key: sparkKey).RowH(60f));
            }
            rows.Add(Layout.Builder.Spacer().RowH(BasePadding));

            // Focuser position + temperature + moving state
            if (display.HasFocuser && i < cameraStates.Length)
            {
                var cs = cameraStates[i];
                var focLabel = $"Foc: {LiveSessionActions.FocusPositionLabel(cs.FocusPosition)}";
                if (!double.IsNaN(cs.FocuserTemperature))
                {
                    focLabel += $"  {cs.FocuserTemperature:F1}\u00b0C";
                }
                if (cs.FocuserIsMoving)
                {
                    focLabel += "  \u21c4 Moving";
                }
                rows.Add(Layout.Builder.Text(focLabel, BaseFontSize, cs.FocuserIsMoving ? StatusSlewing : BodyText).RowH(BaseRowHeight));
            }

            // Filter
            if (display.HasFilterWheel)
            {
                var filterName = i < cameraStates.Length
                    ? LiveSessionActions.FilterDisplayLabel(cameraStates[i].FilterName, "--")
                    : "--";
                rows.Add(Layout.Builder.Text($"FW: {filterName}", BaseFontSize * 0.85f, BodyText).RowH(BaseRowHeight));
            }

            // Exposure state (label + progress bar) or Idle
            rows.Add(Layout.Builder.Spacer().RowH(BasePadding));
            rows.Add(i < cameraStates.Length
                ? BuildExposureState(cameraStates[i], fontSize, timeProvider)
                : Layout.Builder.Text("Idle", BaseFontSize * 0.85f, DimText).RowH(BaseRowHeight));

            // V-curve chart (fills the remaining column height) during focus phases.
            var activeSamples = state.ActiveFocusSamples;
            var lastFocusRun = state.FocusHistory is { Length: > 0 } fh ? fh[^1] : default(FocusRunRecord?);
            var showVCurve = activeSamples.Length >= 2
                || (lastFocusRun?.Curve.Length >= 2
                    && state.Phase is SessionPhase.AutoFocus or SessionPhase.CalibratingGuider or SessionPhase.RoughFocus);
            if (showVCurve)
            {
                var chartSamples = activeSamples.Length >= 2
                    ? activeSamples
                    : lastFocusRun?.Curve ?? [];
                var vcurveKey = $"otaVCurve:{i}";
                _otaPanelFills[vcurveKey] = r =>
                {
                    if (r.Height > 40)
                    {
                        VCurveChartRenderer.Render(Renderer, r, chartSamples, lastFocusRun, DpiScale, FontPath, smallFsDevice);
                    }
                };
                rows.Add(Layout.Builder.Fill(key: vcurveKey).Stretch());
            }

            return Layout.Builder.VStack([.. rows]).Pad(BasePadding);
        }

        /// <summary>
        /// Builds the exposure-state node for one OTA: "Idle" / "Downloading #n" text, or (while exposing) a
        /// VStack of a countdown label + a <see cref="Layout.Builder.Progress"/> with the remaining seconds
        /// centred on it. The bar is a declarative node (track + fractional fill + label), not a hand-drawn
        /// FillRect gauge.
        /// </summary>
        private Layout.Node BuildExposureState(CameraExposureState cs, float fontSize, ITimeProvider timeProvider)
        {
            if (cs.State == CameraState.Idle)
            {
                return Layout.Builder.Text("Idle", BaseFontSize * 0.85f, DimText).RowH(BaseRowHeight);
            }

            if (cs.State == CameraState.Download || cs.State == CameraState.Reading)
            {
                return Layout.Builder.Text($"Downloading #{cs.FrameNumber}\u2026", BaseFontSize * 0.85f, HeaderText).RowH(BaseRowHeight);
            }

            // Exposing -- countdown label + progress bar with the remaining time overlaid.
            var elapsed = timeProvider.GetUtcNow() - cs.ExposureStart;
            var totalSec = cs.SubExposure.TotalSeconds;
            var elapsedSec = Math.Min(elapsed.TotalSeconds, totalSec);
            var fraction = totalSec > 0 ? (float)(elapsedSec / totalSec) : 0f;

            var filterLabel = LiveSessionActions.FilterDisplayLabel(cs.FilterName, "L");
            var expLabel = $"{filterLabel} #{cs.FrameNumber} ({elapsedSec:F0}/{totalSec:F0}s)";
            var remaining = cs.SubExposure - elapsed;
            var remText = remaining.TotalSeconds > 0 ? $"{remaining.TotalSeconds:F0}s" : null;

            return Layout.Builder.VStack(
                    Layout.Builder.Text(expLabel, BaseFontSize * 0.85f, BodyText).RowH(BaseRowHeight),
                    Layout.Builder.Progress(fraction, ProgressBg, ProgressFill, remText, BaseFontSize * 0.65f, BrightText)
                        .RowH(BaseProgressBarH))
                .WStar();
        }

        /// <summary>
        /// Builds the bottom-pinned mount status block for a running session (dot + name, status/pier, RA/HA,
        /// Dec, and an optional target row) as a padded VStack, prefixed by a full-width hairline divider (a
        /// coloured Box node, not a Fill painter). Docked full-width at the panel bottom by
        /// <see cref="RenderOTAPanels"/>.
        /// </summary>
        private Layout.Node BuildRunningMountSection(LiveSessionState state, ISessionTelemetry session)
        {
            var ms = state.MountState;
            var dotColor = ms.IsSlewing ? StatusSlewing : ms.IsTracking ? StatusTracking : DimText;
            var pierLabel = ms.PierSide.PierLetter;
            var mountStatus = ms.IsSlewing ? "Slewing" : ms.IsTracking ? "Tracking" : "Idle";
            var statusColor = ms.IsSlewing ? StatusSlewing : ms.IsTracking ? StatusTracking : DimText;
            // Unknown until the session's first poll, or with no mount connected before it (MountState.Unknown): dashes,
            // never NaN, which the sexagesimal formatters refuse.
            var raStr = double.IsNaN(ms.RightAscension) ? "--" : Lib.Astrometry.CoordinateUtils.HoursToHMS(ms.RightAscension, precision: Lib.Astrometry.SexagesimalPrecision.Second);
            var haStr = double.IsNaN(ms.HourAngle) ? "HA --" : $"HA {ms.HourAngle:+0.00;-0.00}h";
            var decStr = double.IsNaN(ms.Declination) ? "--" : Lib.Astrometry.CoordinateUtils.DegreesToDMS(ms.Declination, precision: Lib.Astrometry.SexagesimalPrecision.Second);

            var nameRow = Layout.Builder.HStack(
                    Layout.Builder.Text("\u25cf", BaseFontSize * 0.7f, dotColor, TextAlign.Center, TextAlign.Center).WFixed(BaseRowHeight * 0.6f).HStar(),
                    Layout.Builder.Text(session.MountDisplayName, BaseFontSize * 0.85f, HeaderText).WStar().HStar())
                .RowH(BaseRowHeight);
            var statusRow = Layout.Builder.Text($"{mountStatus}  {pierLabel}", BaseFontSize * 0.85f, statusColor).RowH(BaseRowHeight);
            var raHaRow = Layout.Builder.Text($"RA {raStr}  {haStr}", BaseFontSize * 0.85f, BodyText).RowH(BaseRowHeight);
            var decRow = Layout.Builder.Text($"Dec {decStr}", BaseFontSize * 0.85f, BodyText).RowH(BaseRowHeight);

            var content = state.ActiveObservation is { Target: var target }
                ? Layout.Builder.VStack(nameRow, statusRow, raHaRow, decRow,
                    Layout.Builder.Text($"\u2609 {target.Name}", BaseFontSize * 0.85f, DimText).RowH(BaseRowHeight)).Pad(BasePadding)
                : Layout.Builder.VStack(nameRow, statusRow, raHaRow, decRow).Pad(BasePadding);

            // Full-width hairline divider above the block (a coloured Box node, not a Fill painter).
            return Layout.Builder.VStack(
                Layout.Builder.Box(0f, 1f, SeparatorColor).RowH(1f),
                content);
        }

        // Tiny temperature + power cooling sparkline moved to the paint-owning CoolingSparklineRenderer.

        // -----------------------------------------------------------------------
        // Preview mode: OTA panels from profile + hub telemetry
        // -----------------------------------------------------------------------

        /// <summary>
        /// Exposure-log scroll (DIR.Lib atom model, one atom = one log row): bottom-anchored
        /// tail-follow -- pinned to the newest entry until the user wheels up into history, and
        /// re-pinned automatically when the log resets (a session restart clears it, the content
        /// fits again, and the controller's fits-again rule restores the pin -- no bootstrapper
        /// reset needed). Mode=None keeps the historical no-scrollbar look; wheel AND body
        /// drag-to-scroll are viewport-gated by the controller (the old code scrolled the log from
        /// anywhere on the tab, and a press on the log could grab the preview pan).
        /// </summary>
        private readonly ListScrollController _logScroll = new ListScrollController
        {
            Anchor = ScrollAnchor.Bottom,
            SnapToAtom = true,
            Mode = ScrollBarMode.None,
        };

        private void RenderExposureLog(LiveSessionState state, RectF32 rect,
            float fontSize, float pad, float rowH)
        {
            RenderLayout(Layout.Builder.Spacer().Bg(PanelBg), rect);

            // Separator on left edge
            RenderLayout(Layout.Builder.Spacer().Bg(SeparatorColor), new RectF32(rect.X, rect.Y, 1, rect.Height));

            if (!state.IsRunning && state.Mode == LiveSessionMode.PolarAlign)
            {
                RenderPolarSidePanel(state, rect, fontSize, pad, rowH);
                return;
            }

            // Flats mode never sets IsRunning (RunFlatsOnlyAsync is not the full RunAsync), so the tab
            // keeps the preview layout + mode pill; the run's live state is the view's node's, as its mirror reports it
            // (IsFlatRunGoingOn) and PollSession snapshots it.
            if (state.Mode == LiveSessionMode.Flats)
            {
                RenderFlatsSidePanel(state, rect, fontSize, pad, rowH);
                return;
            }

            var fontPath = FontPath;

            if (!state.IsRunning)
            {
                // Preview mode: show header + plate solve result if available
                DrawText("Preview Mode", fontPath,
                    rect.X + pad, rect.Y, rect.Width - pad * 2, rowH,
                    fontSize * 0.85f, HeaderText, TextAlign.Near, TextAlign.Center);

                if (state.PreviewPlateSolveResult is { } solveResult)
                {
                    var solveY = rect.Y + rowH + pad;
                    if (solveResult.Solution is { } wcs)
                    {
                        DrawText($"RA  {wcs.CenterRA:F4}h", fontPath,
                            rect.X + pad, solveY, rect.Width - pad * 2, rowH,
                            fontSize * 0.8f, BodyText, TextAlign.Near, TextAlign.Center);
                        solveY += rowH;
                        DrawText($"Dec {wcs.CenterDec:F3}\u00b0", fontPath,
                            rect.X + pad, solveY, rect.Width - pad * 2, rowH,
                            fontSize * 0.8f, BodyText, TextAlign.Near, TextAlign.Center);
                        solveY += rowH;
                        DrawText($"Scale {wcs.PixelScaleArcsec:F2}\"/px", fontPath,
                            rect.X + pad, solveY, rect.Width - pad * 2, rowH,
                            fontSize * 0.8f, DimText, TextAlign.Near, TextAlign.Center);
                        solveY += rowH;
                        DrawText($"Solved in {solveResult.Elapsed.TotalSeconds:F1}s  {solveResult.MatchedStars} matched", fontPath,
                            rect.X + pad, solveY, rect.Width - pad * 2, rowH,
                            fontSize * 0.75f, DimText, TextAlign.Near, TextAlign.Center);
                    }
                    else
                    {
                        DrawText("Solve: no match", fontPath,
                            rect.X + pad, solveY, rect.Width - pad * 2, rowH,
                            fontSize * 0.8f, DimText, TextAlign.Near, TextAlign.Center);
                    }
                }
                return;
            }

            // Header
            DrawText("Exposure Log", fontPath,
                rect.X + pad, rect.Y, rect.Width - pad * 2, rowH,
                fontSize * 0.85f, HeaderText, TextAlign.Near, TextAlign.Center);

            // Column layout -- fixed pixel positions for alignment with proportional fonts
            var colY = rect.Y + rowH;
            var x0 = rect.X + pad;
            var w = rect.Width;
            var colTime = x0;
            var colTarget = x0 + w * 0.14f;
            var colFilter = x0 + w * 0.55f;
            var colHfd = x0 + w * 0.73f;
            var colStars = x0 + w * 0.88f;
            var smallFs = fontSize * 0.75f;
            var rowFs = fontSize * 0.8f;

            RenderLayout(Layout.Builder.Spacer().Bg(HeaderBg), new RectF32(rect.X, colY, rect.Width, rowH));
            DrawText("Time", fontPath, colTime, colY, colTarget - colTime, rowH, smallFs, DimText, TextAlign.Near, TextAlign.Center);
            DrawText("Target", fontPath, colTarget, colY, colFilter - colTarget, rowH, smallFs, DimText, TextAlign.Near, TextAlign.Center);
            DrawText("Filter", fontPath, colFilter, colY, colHfd - colFilter, rowH, smallFs, DimText, TextAlign.Near, TextAlign.Center);
            DrawText("HFD", fontPath, colHfd, colY, colStars - colHfd, rowH, smallFs, DimText, TextAlign.Near, TextAlign.Center);
            DrawText("\u2605", fontPath, colStars, colY, rect.X + rect.Width - colStars - pad, rowH, smallFs, DimText, TextAlign.Near, TextAlign.Center);

            var log = state.ExposureLog;

            // Hand the controller this frame's rows viewport (below the two header rows). Geometry
            // refreshes even when the log is empty so a stale viewport can never eat wheel input;
            // the bottom anchor + fits-again re-pin do the tail-follow (see the field doc).
            var rowsTop = colY + rowH + pad;
            _logScroll.SetExtent(
                new RectF32(rect.X, rowsTop, rect.Width, rect.Height - rowH * 2 - pad * 2),
                rowH, log.Length, Scale);

            if (log.Length == 0)
            {
                DrawText("No frames yet", fontPath,
                    rect.X, colY + rowH, rect.Width, rowH * 2,
                    fontSize * 0.85f, DimText, TextAlign.Center, TextAlign.Center);
                return;
            }

            var y = rowsTop;
            foreach (var (i, rowRect) in _logScroll.VisibleRows())
            {
                var entry = log[i];
                var rowY = rowRect.Y;
                var bg = (i % 2 == 0) ? PanelBg : RowAltBg;
                RenderLayout(Layout.Builder.Spacer().Bg(bg), new RectF32(rowRect.X, rowY, rowRect.Width, rowRect.Height));

                var target = entry.TargetName.Length > 10 ? entry.TargetName[..10] : entry.TargetName;
                var filterRaw = LiveSessionActions.FilterDisplayLabel(entry.FilterName, "L");
                var filter = filterRaw.Length > 6 ? filterRaw[..6] : filterRaw;
                var hfd = entry.MedianHfd > 0 ? $"{entry.MedianHfd:F1}\"" : "--";
                var stars = entry.StarCount > 0 ? $"{entry.StarCount}" : "--";

                DrawText(entry.Timestamp.ToOffset(state.SiteTimeZone).ToString("HH:mm"), fontPath, colTime, rowY, colTarget - colTime, rowH, rowFs, DimText, TextAlign.Near, TextAlign.Center);
                DrawText(target, fontPath, colTarget, rowY, colFilter - colTarget, rowH, rowFs, BodyText, TextAlign.Near, TextAlign.Center);
                DrawText(filter, fontPath, colFilter, rowY, colHfd - colFilter, rowH, rowFs, DimText, TextAlign.Near, TextAlign.Center);
                DrawText(hfd, fontPath, colHfd, rowY, colStars - colHfd, rowH, rowFs, BodyText, TextAlign.Far, TextAlign.Center);
                DrawText(stars, fontPath, colStars, rowY, rect.X + rect.Width - colStars - pad, rowH, rowFs, BodyText, TextAlign.Far, TextAlign.Center);
                y = rowY + rowH;
            }

            // Focus history below exposure log if space allows
            var remainH = rect.Y + rect.Height - y;
            if (remainH > rowH * 3 && state.FocusHistory.Length > 0)
            {
                RenderLayout(Layout.Builder.Spacer().Bg(SeparatorColor), new RectF32(rect.X, y, rect.Width, 1));
                y += pad;

                DrawText("Focus History", fontPath,
                    rect.X + pad, y, rect.Width - pad * 2, rowH,
                    fontSize * 0.85f, HeaderText, TextAlign.Near, TextAlign.Center);
                y += rowH;

                var history = state.FocusHistory;
                var focusStartIdx = Math.Max(0, history.Length - (int)((remainH - rowH * 2) / rowH));
                for (var i = focusStartIdx; i < history.Length && y < rect.Y + rect.Height - rowH; i++)
                {
                    var row = LiveSessionActions.FormatFocusHistoryRow(history[i], state.SiteTimeZone);
                    var bg = (i % 2 == 0) ? PanelBg : RowAltBg;
                    RenderLayout(Layout.Builder.Spacer().Bg(bg), new RectF32(rect.X, y, rect.Width, rowH));
                    DrawText(row, fontPath,
                        rect.X + pad, y, rect.Width - pad * 2, rowH,
                        fontSize * 0.75f, BodyText, TextAlign.Near, TextAlign.Center);
                    y += rowH;
                }
            }
        }

        // -----------------------------------------------------------------------
        // Abort confirmation overlay
        // -----------------------------------------------------------------------
    }
}
