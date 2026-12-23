using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TianWen.Lib.Devices;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Display-model for one OTA's camera settings row: <paramref name="Settings"/> is its settings in one line, each with its name.
    /// </summary>
    public readonly record struct CameraSettingsRow(
        string OtaName,
        string FRatioLabel,
        string Settings);

    /// <summary>
    /// Display-model for one observation row in the session tab.
    /// </summary>
    public readonly record struct ObservationRow(
        int Index,
        string TargetName,
        string TimeWindow,
        string Duration,
        string Exposure,
        string FrameEstimate,
        bool IsWarning);

    /// <summary>
    /// Shared content model for the session tab. Provides display-ready data
    /// from <see cref="SessionTabState"/> and <see cref="PlannerState"/>.
    /// Both GPU and TUI hosts consume these methods.
    /// </summary>
    public static class SessionContent
    {
        /// <summary>
        /// Formats a sub-exposure duration for display.
        /// </summary>
        public static string FormatExposure(TimeSpan ts)
        {
            if (ts.TotalMinutes >= 1 && ts.TotalSeconds % 60 == 0)
            {
                return $"{(int)ts.TotalMinutes}min";
            }
            return $"{(int)ts.TotalSeconds}s";
        }

        /// <summary>
        /// Returns the default sub-exposure in seconds from the first OTA's f-ratio,
        /// or 120 if no cameras are configured.
        /// </summary>
        public static int DefaultExposureSeconds(SessionTabState sessionState)
        {
            return sessionState.CameraSettings is [var first, ..]
                ? SessionTabState.DefaultExposureFromFRatio(first.FRatio)
                : 120;
        }

        /// <summary>
        /// The effective default sub-exposure for a proposal that has no per-target override:
        /// the session config's <see cref="SessionConfiguration.DefaultSubExposure"/> when set,
        /// otherwise the per-OTA f-ratio default (<see cref="DefaultExposureSeconds"/>). This is
        /// the SINGLE source of truth shared by the Session-tab display AND schedule building,
        /// so what the user sees on the target rows is exactly what the session captures. The old
        /// code displayed the f-ratio default but scheduled a hardcoded 120s -- "exposure is 120s,
        /// not the one I set in the session".
        /// </summary>
        public static TimeSpan EffectiveDefaultSubExposure(SessionTabState sessionState)
            => sessionState.Configuration.DefaultSubExposure
               ?? TimeSpan.FromSeconds(DefaultExposureSeconds(sessionState));

        /// <summary>
        /// Builds display-ready camera settings rows from the session state. <paramref name="readingOf"/> answers what a camera reads now
        /// (<see cref="GuiAppState.CameraReadingOf"/>).
        /// </summary>
        public static List<CameraSettingsRow> GetCameraRows(SessionTabState sessionState, Func<Uri?, CameraReading?>? readingOf = null)
        {
            var cameras = sessionState.CameraSettings;
            var rows = new List<CameraSettingsRow>(cameras.Length);

            foreach (var cam in cameras)
            {
                var fRatioLabel = !double.IsNaN(cam.FRatio) ? $"f/{cam.FRatio:0.#}" : "";
                var now = readingOf?.Invoke(cam.Camera);
                rows.Add(new CameraSettingsRow(cam.OtaName, fRatioLabel, string.Join("  ", CameraSettingsForm.Kinds
                    .Where(kind => CameraSettingsForm.Has(cam, kind))
                    .Select(kind => $"{kind}: {CameraSettingsForm.Show(cam, kind, now).Text}"))));
            }

            return rows;
        }

        /// <summary>
        /// Builds display-ready observation rows from session and planner state.
        /// </summary>
        public static List<ObservationRow> GetObservationRows(SessionTabState sessionState, PlannerState plannerState, ITimeProvider? timeProvider = null)
        {
            var proposals = plannerState.Proposals;
            var sliders = plannerState.HandoffSliders;
            var dark = plannerState.AstroDark;
            var twilight = plannerState.AstroTwilight;
            var tz = plannerState.SiteTimeZone;
            var defaultExposure = EffectiveDefaultSubExposure(sessionState);

            var rows = new List<ObservationRow>(proposals.Length);

            for (var i = 0; i < proposals.Length; i++)
            {
                var proposal = proposals[i];

                // Compute window, clipped to "now" for remaining time estimate
                var windowStart = i > 0 && i - 1 < sliders.Length ? sliders[i - 1] : dark;
                var windowEnd = i < sliders.Length ? sliders[i] : twilight;
                var effectiveStart = windowStart;
                if (timeProvider is not null)
                {
                    var utcNow = timeProvider.GetUtcNow();
                    if (utcNow > windowStart && utcNow < windowEnd)
                    {
                        effectiveStart = utcNow;
                    }
                }
                var window = effectiveStart != default && windowEnd != default
                    ? windowEnd - effectiveStart
                    : TimeSpan.Zero;

                var subExp = proposal.SubExposure ?? defaultExposure;
                var expStr = FormatExposure(subExp);

                var frameCount = window > TimeSpan.Zero
                    ? SessionTabState.EstimateFrameCount(window, subExp)
                    : 0;
                var frameStr = frameCount > 0 ? $"~{frameCount}" : "\u2014";

                string timeWindow;
                string duration;
                bool isWarning;

                if (window > TimeSpan.Zero)
                {
                    var startStr = windowStart.ToOffset(tz).ToString("HH:mm");
                    var endStr = windowEnd.ToOffset(tz).ToString("HH:mm");
                    timeWindow = $"{startStr}-{endStr}";
                    duration = window.TotalHours >= 1
                        ? $"{(int)window.TotalHours}h {window.Minutes:D2}m"
                        : $"{(int)window.TotalMinutes}m";
                    isWarning = window.TotalHours < 1.5;
                }
                else
                {
                    timeWindow = "";
                    duration = "";
                    isWarning = false;
                }

                rows.Add(new ObservationRow(i + 1, proposal.Target.Name, timeWindow, duration, expStr, frameStr, isWarning));
            }

            return rows;
        }

        /// <summary>
        /// Formats the right panel (camera settings + observation list) as markdown for the TUI.
        /// </summary>
        public static string FormatRightPanelMarkdown(SessionTabState sessionState, PlannerState plannerState, ITimeProvider? timeProvider = null,
            Func<Uri?, CameraReading?>? readingOf = null)
        {
            var sb = new StringBuilder();

            // Camera settings
            sb.AppendLine("## Camera Settings");
            sb.AppendLine();

            var cameraRows = GetCameraRows(sessionState, readingOf);
            if (cameraRows.Count == 0)
            {
                sb.AppendLine("*No cameras configured.*");
            }
            else
            {
                foreach (var cam in cameraRows)
                {
                    var fStr = cam.FRatioLabel.Length > 0 ? $" {cam.FRatioLabel}" : "";
                    sb.AppendLine($"**{cam.OtaName}**{fStr}");
                    sb.AppendLine($"  {cam.Settings}");
                    sb.AppendLine();
                }
            }

            // Observation list
            sb.AppendLine("## Observations");
            sb.AppendLine();

            var obsRows = GetObservationRows(sessionState, plannerState, timeProvider);
            if (obsRows.Count == 0)
            {
                sb.AppendLine("*No targets pinned.*");
                sb.AppendLine("Use Planner tab to add targets.");
                return sb.ToString();
            }

            foreach (var obs in obsRows)
            {
                sb.AppendLine($"{obs.Index}. **{obs.TargetName}**");

                if (obs.TimeWindow.Length > 0)
                {
                    sb.AppendLine($"   {obs.TimeWindow} ({obs.Duration}) | {obs.Exposure} | {obs.FrameEstimate} frames");
                }
                else
                {
                    sb.AppendLine($"   {obs.Exposure} | {obs.FrameEstimate} frames");
                }

                sb.AppendLine();
            }

            return sb.ToString();
        }
    }
}
