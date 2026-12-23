using System;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Extensions;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Static helpers for the live session tab: phase labels, colors, formatting,
    /// plus I/O helpers for preview capture / snapshot / focuser jog. These are
    /// pure-dependency helpers (no signal bus, no DI container) so they're directly
    /// testable with fakes.
    /// </summary>
    public static class LiveSessionActions
    {
        /// <summary>User-facing label for a session phase.</summary>
        public static string PhaseLabel(SessionPhase phase) => phase switch
        {
            SessionPhase.NotStarted => "Not Started",
            SessionPhase.Initialising => "Initialising",
            SessionPhase.WaitingForDark => "Waiting for Dark",
            SessionPhase.Cooling => "Cooling",
            SessionPhase.RoughFocus => "Rough Focus",
            SessionPhase.AutoFocus => "Auto-Focus",
            SessionPhase.CalibratingGuider => "Calibrating Guider",
            SessionPhase.Observing => "Observing",
            SessionPhase.Flats => "Taking Flats",
            SessionPhase.Finalising => "Finalising",
            SessionPhase.Complete => "Complete",
            SessionPhase.Failed => "Failed",
            SessionPhase.Aborted => "Aborted",
            _ => phase.ToString()
        };

        /// <summary>Color for the phase pill in the top strip.</summary>
        /// <remarks>
        /// A phase is a severity, so it reads off the semantic roles rather than a private set of
        /// hues. Waiting and cooling are both "informational, nothing wrong", separated by weight
        /// (waiting is muted back toward the panel) rather than by hue, since Night has no second
        /// cool hue to give them. Muted by a fifth, not by half: the label stands on it, and no ink of
        /// Night's reads on a colour half way to its panel (<see cref="GuiTheme.InkOn"/>).
        /// </remarks>
        public static RGBAColor32 PhaseColor(SessionPhase phase) => phase switch
        {
            SessionPhase.Observing => GuiTheme.Palette.Success,
            SessionPhase.Complete => GuiTheme.Palette.Success,
            SessionPhase.Failed => GuiTheme.Palette.Error,
            SessionPhase.Aborted => GuiTheme.Palette.Warn,
            SessionPhase.WaitingForDark => GuiTheme.Mix(GuiTheme.Palette.PanelBg, GuiTheme.Palette.Info, 0.8f),
            SessionPhase.Cooling => GuiTheme.Palette.Info,
            _ => GuiTheme.Palette.DimText
        };

        /// <summary>Color for the mode pill in the top strip, where no session runs.</summary>
        /// <remarks>
        /// The four modes separate by WEIGHT as much as by hue, so they stay distinguishable in
        /// Night where there is only one hue to spend. Flats keeps a warn-toned pill because the
        /// mode is literally about a light source, and that reads in every state. No weight lies near
        /// the half, where Night has no ink that reads: the pill's word is on it.
        /// </remarks>
        public static RGBAColor32 ModeColor(LiveSessionMode mode) => mode switch
        {
            LiveSessionMode.PolarAlign => GuiTheme.Palette.Info,                                                // informational, PA running
            LiveSessionMode.Planetary => GuiTheme.Mix(GuiTheme.Palette.PanelBg, GuiTheme.Palette.Accent, 0.25f), // muted
            LiveSessionMode.Flats => GuiTheme.Mix(GuiTheme.Palette.PanelBg, GuiTheme.Palette.Warn, 0.8f),        // the panel is on
            _ => GuiTheme.Mix(GuiTheme.Palette.PanelBg, GuiTheme.Palette.Accent, 0.65f),                         // plain preview
        };

        /// <summary>
        /// UI label for a per-frame filter name. A camera with no filter wheel reports
        /// the <see cref="Filter.Unknown"/> sentinel (DisplayName "Unknown"); surface the
        /// caller's <paramref name="fallback"/> (e.g. "L" for luminance, "--" for "none")
        /// instead of the raw sentinel string.
        /// </summary>
        public static string FilterDisplayLabel(string? filterName, string fallback)
            => filterName is { Length: > 0 } name && name != Filter.Unknown.DisplayName ? name : fallback;

        /// <summary>
        /// UI label for a focus position: the number, negative ones included, or "--" for
        /// <see cref="FocuserPositions.None"/> (#1764). ONE rule for every panel, the TUI's too.
        /// </summary>
        public static string FocusPositionLabel(int position)
            => FocuserPositions.IsKnown(position) ? position.ToString(CultureInfo.InvariantCulture) : "--";

        /// <summary>Format a timespan as a duration (e.g. "4h 56m" or "23m 45s").</summary>
        public static string FormatDuration(TimeSpan ts)
        {
            if (ts.TotalHours >= 1)
            {
                return $"{(int)ts.TotalHours}h {ts.Minutes:D2}m";
            }
            if (ts.TotalMinutes >= 1)
            {
                return $"{(int)ts.TotalMinutes}m {ts.Seconds:D2}s";
            }
            return $"{(int)ts.TotalSeconds}s";
        }

        /// <summary>Phase-specific status text with countdowns and context.</summary>
        public static string PhaseStatusText(LiveSessionState state, ITimeProvider timeProvider)
        {
            // Use CurrentActivity if available: it's more specific than the phase-level text
            if (state.CurrentActivity is { Length: > 0 } activity)
            {
                return activity;
            }

            var obs = state.ActiveSession?.Observations;
            var first = obs is { Count: > 0 } ? obs[0] : (ScheduledObservation?)null;
            var utcNow = timeProvider.GetUtcNow();

            return state.Phase switch
            {
                SessionPhase.Initialising => "Connecting devices\u2026",

                SessionPhase.WaitingForDark when first is { } f =>
                    utcNow < f.Start - TimeSpan.FromMinutes(10)
                        ? $"Next: {f.Target.Name} at {f.Start.ToOffset(state.SiteTimeZone):HH:mm} (in {FormatDuration(f.Start - TimeSpan.FromMinutes(10) - utcNow)})"
                        : $"Next: {f.Target.Name} \u2014 starting soon",

                SessionPhase.WaitingForDark => "Waiting for dark\u2026",

                // Temperature comes from the cooling samples. (This used to interpolate a Setup
                // driver value into a string that was then discarded via `is var _` -- a dead
                // placeholder, removed with the ISessionTelemetry split since telemetry carries
                // no driver graph.)
                SessionPhase.Cooling =>
                    state.CoolingSamples is { Length: > 0 } samples
                        ? $"Cooling: {samples[^1].TemperatureC:F0}\u00B0C \u2192 setpoint {samples[^1].SetpointTempC:F0}\u00B0C"
                        : "Cooling cameras\u2026",

                SessionPhase.RoughFocus => "Rough focus: slewing to zenith, detecting stars\u2026",
                SessionPhase.AutoFocus => state.FocusHistory is { Length: > 0 } fh
                    ? $"Auto-focus: last HFD {fh[^1].BestHfd:F1}\" @ pos {fh[^1].BestPosition}"
                    : "Auto-focus: scanning V-curve\u2026",
                SessionPhase.CalibratingGuider => "Calibrating guider\u2026",

                SessionPhase.Observing when state.ActiveObservation is { } ao =>
                    $"Imaging: {ao.Target.Name} ({state.TotalFramesWritten} frames, {FormatDuration(state.TotalExposureTime)})",

                SessionPhase.Finalising =>
                    state.CoolingSamples is { Length: > 0 } ws
                        ? $"Finalising: warming {ws[^1].TemperatureC:F0}\u00B0C \u2192 ambient"
                        : "Finalising: parking mount, warming cameras\u2026",

                SessionPhase.Complete => $"Session complete: {state.TotalFramesWritten} frames, {FormatDuration(state.TotalExposureTime)}",
                SessionPhase.Aborted => "Session aborted",
                SessionPhase.Failed => "Session failed",

                _ => ""
            };
        }

        /// <summary>Format guide RMS as a compact string (e.g. "Total: 1.2\" Ra: 0.8\" Dec: 0.9\"").</summary>
        public static string FormatGuideRms(TianWen.Lib.Devices.Guider.GuideStats? stats)
        {
            if (stats is null)
            {
                return "Guiding: --";
            }
            return $"RMS: {stats.TotalRMS:F1}\" Ra: {stats.RaRMS:F1}\" Dec: {stats.DecRMS:F1}\"";
        }

        /// <summary>Format exposure log entry as a compact TUI row.</summary>
        public static string FormatExposureLogRow(ExposureLogEntry entry, TimeSpan siteTimeZone)
        {
            var target = ColumnText.Of(entry.TargetName, 12);
            var filter = ColumnText.Of(entry.FilterName, 6);
            var hfd = entry.MedianHfd > 0 ? $"{entry.MedianHfd:F1}\"" : "--";
            var stars = entry.StarCount > 0 ? $"{entry.StarCount}" : "--";
            return $"{entry.Timestamp.ToOffset(siteTimeZone):HH:mm} {target,-12} {filter,-6} {hfd,5} {stars,4}\u2605";
        }

        /// <summary>Format focus history entry as a compact row.</summary>
        public static string FormatFocusHistoryRow(FocusRunRecord record, TimeSpan siteTimeZone)
        {
            return $"{record.Timestamp.ToOffset(siteTimeZone):HH:mm} {record.OtaName} {record.FilterName} {record.BestHfd:F1}\" @{record.BestPosition}";
        }

        /// <summary>
        /// Standard astrophotography exposure-time ladder in seconds. The preview stepper
        /// walks this list in both directions; longer exposures (&gt;5 min) are intentionally
        /// absent since preview mode is for framing / focus checks, not sub-framing. It reaches down
        /// to 1 ms in the same 1-2-5 steps since the Preview has a live view (#1111): a bright target,
        /// daylight focusing or a flat panel wants far less than the 0.1 s it once stopped at, and a
        /// Canon's live view shows its exposure simulated.
        /// </summary>
        public static readonly ImmutableArray<double> PreviewExposureSteps =
            [0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 3, 5, 10, 15, 30, 60, 120, 300];

        /// <summary>
        /// Returns the next value on the <see cref="PreviewExposureSteps"/> ladder above or
        /// below <paramref name="current"/>. <paramref name="direction"/> &gt; 0 steps up,
        /// &lt; 0 steps down, 0 returns <paramref name="current"/> unchanged. At the ends
        /// of the ladder the value clamps to the min / max step.
        /// </summary>
        public static double StepExposure(double current, int direction)
        {
            var steps = PreviewExposureSteps;
            if (direction > 0)
            {
                for (var i = 0; i < steps.Length; i++)
                {
                    if (steps[i] > current + 0.001)
                    {
                        return steps[i];
                    }
                }
                return steps[^1];
            }
            if (direction < 0)
            {
                for (var i = steps.Length - 1; i >= 0; i--)
                {
                    if (steps[i] < current - 0.001)
                    {
                        return steps[i];
                    }
                }
                return steps[0];
            }
            return current;
        }

        /// <summary>
        /// Returns the new preview gain for one OTA given the current user-override
        /// (<paramref name="current"/>, <c>null</c> means "use camera default"),
        /// the camera capability telemetry, and a signed direction (+1 / -1).
        /// <para>
        /// For numeric-gain cameras the step is <c>max(1, (GainMax-GainMin) / 20)</c>,
        /// clamped to <see cref="PreviewOTATelemetry.GainMin"/> / <see cref="PreviewOTATelemetry.GainMax"/>.
        /// For mode-gain (DSLR ISO) cameras the step is ±1 index into
        /// <see cref="PreviewOTATelemetry.GainModes"/>, clamped to the list bounds.
        /// If the camera supports neither, the effective gain is returned unchanged.
        /// </para>
        /// </summary>
        public static int StepGain(int? current, PreviewOTATelemetry tel, int direction)
        {
            // Treat "no override" as starting from whatever the camera reports so the
            // first click visibly moves off the default instead of jumping to zero. A camera
            // that cannot say starts at its lowest: any other gain would be a guess.
            if ((current ?? tel.KnownGain) is not { } effective)
            {
                return tel.UsesGainValue ? tel.GainMin : 0;
            }

            if (tel.UsesGainValue && tel.GainMax > tel.GainMin)
            {
                var step = Math.Max(1, (tel.GainMax - tel.GainMin) / 20);
                var next = effective + direction * step;
                return Math.Clamp(next, tel.GainMin, tel.GainMax);
            }

            if (tel.UsesGainMode && tel.GainModes.Length > 0)
            {
                var next = effective + direction;
                return Math.Clamp(next, 0, tel.GainModes.Length - 1);
            }

            return effective;
        }

        /// <summary>
        /// Compact label for a preview exposure duration in seconds; shows minutes above
        /// 60s (e.g. "2m"), seconds with up to 4 significant digits below (e.g. "0.5s", "30s").
        /// </summary>
        public static string FormatExposureLabel(double sec)
            => sec >= 60 ? $"{sec / 60:F0}m"
                : sec < 0.1 ? $"{sec * 1000:G4}ms"
                : $"{sec:G4}s";

        /// <summary>
        /// Label for a preview gain value. <paramref name="gain"/> <c>null</c> means the
        /// user hasn't overridden the camera default; the returned string wraps the value
        /// in parentheses so the caller can render it dimly to signal "not overridden".
        /// <para>
        /// Returns an empty string for cameras that support neither numeric nor mode gain.
        /// </para>
        /// </summary>
        public static string FormatGainLabel(int? gain, PreviewOTATelemetry tel)
        {
            if (tel.UsesGainValue && tel.GainMax > tel.GainMin)
            {
                return gain is { } stated ? $"Gain: {stated}"
                    : tel.KnownGain is { } present ? $"Gain: ({present})"
                    : "Gain: camera";
            }
            if (tel.UsesGainMode && tel.GainModes.Length > 0)
            {
                if ((gain ?? tel.KnownGain) is not { } effective)
                {
                    return "Gain: camera";
                }
                var modeName = effective >= 0 && effective < tel.GainModes.Length
                    ? tel.GainModes[effective]
                    : $"#{effective}";
                return gain.HasValue ? modeName : $"({modeName})";
            }
            return string.Empty;
        }
    }
}
