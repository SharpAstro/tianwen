using TianWen.Lib.Devices;
using System;
using System.Collections.Immutable;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// The kind of UI control to render for a config field.
    /// </summary>
    public enum ConfigFieldKind
    {
        /// <summary>Integer stepper with [-]/[+] buttons.</summary>
        IntStepper,
        /// <summary>Floating-point stepper with [-]/[+] buttons.</summary>
        FloatStepper,
        /// <summary>TimeSpan stepper (displayed as minutes or seconds).</summary>
        TimeSpanStepper,
        /// <summary>Nullable TimeSpan stepper (None / value).</summary>
        NullableTimeSpanStepper,
        /// <summary>Boolean toggle (ON/OFF).</summary>
        BoolToggle,
        /// <summary>Enum cycle button.</summary>
        EnumCycle,
    }

    /// <summary>
    /// Describes a single field in the session configuration form.
    /// </summary>
    public sealed class ConfigFieldDescriptor(
        string label,
        ConfigFieldKind kind,
        string unit,
        Func<SessionConfiguration, string> formatValue,
        Func<SessionConfiguration, SessionConfiguration> increment,
        Func<SessionConfiguration, SessionConfiguration> decrement,
        Func<SessionConfiguration, ProfileData?, string?>? caveat = null,
        string? name = null,
        string? description = null)
    {
        /// <summary>The short label: the terminal UI's, and the key of every hit name (<c>Toggle:&lt;Label&gt;</c>).</summary>
        public string Label { get; } = label;

        /// <summary>
        /// The full name the graphical Session page shows (<c>Unpark mount</c> where <see cref="Label"/> is the cut
        /// <c>Unpark Mount</c>); the label when none was given.
        /// </summary>
        public string Name { get; } = name ?? label;

        /// <summary>One line saying what the preference does, shown under <see cref="Name"/>; empty when none was given.</summary>
        public string Description { get; } = description ?? "";
        public ConfigFieldKind Kind { get; } = kind;
        public string Unit { get; } = unit;
        public Func<SessionConfiguration, string> FormatValue { get; } = formatValue;
        public Func<SessionConfiguration, SessionConfiguration> Increment { get; } = increment;
        public Func<SessionConfiguration, SessionConfiguration> Decrement { get; } = decrement;

        /// <summary>
        /// A short warning about the field's CURRENT value relative to the active PROFILE, or null when
        /// there is none -- e.g. a flip deadline the profile's mount safety limit will clamp. A session
        /// preference can be legal on its own and still be overridden by a fact about the rig; the editor
        /// says so beside the value rather than letting the clamp act silently at 2am. Renderers show it
        /// in the warning colour; the TUI appends it to the value.
        /// </summary>
        public Func<SessionConfiguration, ProfileData?, string?>? Caveat { get; } = caveat;
    }

    /// <summary>
    /// A named group of configuration fields.
    /// </summary>
    public sealed class ConfigGroup(string name, ImmutableArray<ConfigFieldDescriptor> fields)
    {
        public string Name { get; } = name;
        public ImmutableArray<ConfigFieldDescriptor> Fields { get; } = fields;
    }

    /// <summary>
    /// Renderer-agnostic grouping of <see cref="SessionConfiguration"/> fields.
    /// Both GUI and TUI iterate these groups to build their respective UIs.
    /// </summary>
    public static class SessionConfigGroups
    {
        public static ImmutableArray<ConfigGroup> Groups { get; } = BuildGroups();

        private static string FormatTimeSpan(TimeSpan ts)
        {
            if (ts.TotalHours >= 1)
            {
                return $"{ts.TotalHours:0.#}h";
            }
            if (ts.TotalMinutes >= 1)
            {
                return $"{ts.TotalMinutes:0}min";
            }
            return $"{ts.TotalSeconds:0}s";
        }

        // A wait that is not set is no wait of none: the run then waits for its default, so that is what the row says.
        private static string FormatNullableTimeSpan(TimeSpan? ts, TimeSpan unset)
        {
            return ts.HasValue ? FormatTimeSpan(ts.Value) : $"Auto ({FormatTimeSpan(unset)})";
        }

        private static TimeSpan StepTimeSpan(TimeSpan ts, TimeSpan step, bool up)
        {
            var result = up ? ts + step : ts - step;
            return result < TimeSpan.Zero ? TimeSpan.Zero : result;
        }

        private static TimeSpan? StepNullableTimeSpan(TimeSpan? ts, TimeSpan step, TimeSpan initial, bool up)
        {
            if (!ts.HasValue)
            {
                return up ? initial : null;
            }

            if (!up && ts.Value <= step)
            {
                return null;
            }

            var result = up ? ts.Value + step : ts.Value - step;
            return result < TimeSpan.Zero ? null : result;
        }

        /// <summary>
        /// The mount safety limit is the ULTIMATE clamp on the flip deadline
        /// (<see cref="MountLimitConfiguration.ClampFlipLatestMinutes"/>): a deadline past the limit's action
        /// threshold less the clearance is never honoured, the mount would be stopped instead. Say so here,
        /// where the deadline is being set, rather than only in the log the night it happens.
        /// </summary>
        internal static string? FlipDeadlineCaveat(SessionConfiguration config, ProfileData? profile)
        {
            if (profile?.MountLimits is not { Enabled: true } limits)
            {
                return null;
            }
            var clamped = limits.ClampFlipLatestMinutes(config.MeridianFlipLatestMinutesAfter);
            return clamped < config.MeridianFlipLatestMinutesAfter
                ? $"mount limit clamps this to {clamped:F0} min"
                : null;
        }

        private static ImmutableArray<ConfigGroup> BuildGroups()
        {
            return
            [
                // CCD setpoint temp is per-camera (shown in Camera Settings panel, not here)
                new ConfigGroup("Cooling Rates",
                [
                    new ConfigFieldDescriptor(
                        "Cooldown Rate", ConfigFieldKind.FloatStepper, "°C/min",
                        c => $"{c.CooldownMaxRate:0.0}",
                        c => c with { CooldownMaxRate = Math.Clamp(c.CooldownMaxRate + 0.5, 0.5, CameraCoolingRamp.FastestMaxRateCPerMinute) },
                        c => c with { CooldownMaxRate = Math.Clamp(c.CooldownMaxRate - 0.5, 0.5, CameraCoolingRamp.FastestMaxRateCPerMinute) },
                        name: "Cooldown rate",
                        description: "Fastest rate the camera cools at when a session starts"),
                    new ConfigFieldDescriptor(
                        "Warmup Rate", ConfigFieldKind.FloatStepper, "°C/min",
                        c => $"{c.WarmupMaxRate:0.0}",
                        c => c with { WarmupMaxRate = Math.Clamp(c.WarmupMaxRate + 0.5, 0.5, CameraCoolingRamp.FastestMaxRateCPerMinute) },
                        c => c with { WarmupMaxRate = Math.Clamp(c.WarmupMaxRate - 0.5, 0.5, CameraCoolingRamp.FastestMaxRateCPerMinute) },
                        name: "Warmup rate",
                        description: "Fastest rate the camera warms at when a session ends"),
                ]),

                new ConfigGroup("Guiding",
                [
                    new ConfigFieldDescriptor(
                        "Dither Pixels", ConfigFieldKind.FloatStepper, "px",
                        c => $"{c.DitherPixel:0.0}",
                        c => c with { DitherPixel = Math.Min(c.DitherPixel + 0.5, 50.0) },
                        c => c with { DitherPixel = Math.Max(c.DitherPixel - 0.5, 0.0) },
                        name: "Dither distance",
                        description: "How far the guider moves the frame between dithers"),
                    new ConfigFieldDescriptor(
                        "Settle Pixels", ConfigFieldKind.FloatStepper, "px",
                        c => $"{c.SettlePixel:0.0}",
                        c => c with { SettlePixel = Math.Min(c.SettlePixel + 0.1, 10.0) },
                        c => c with { SettlePixel = Math.Max(c.SettlePixel - 0.1, 0.1) },
                        name: "Settle tolerance",
                        description: "How close guiding must be to the target before exposing again"),
                    new ConfigFieldDescriptor(
                        "Dither Every Nth", ConfigFieldKind.IntStepper, "",
                        c => $"{c.DitherEveryNthFrame}",
                        c => c with { DitherEveryNthFrame = Math.Min(c.DitherEveryNthFrame + 1, 20) },
                        c => c with { DitherEveryNthFrame = Math.Max(c.DitherEveryNthFrame - 1, 1) },
                        name: "Dither every Nth frame",
                        description: "Frames taken between two dithers"),
                    new ConfigFieldDescriptor(
                        "Settle Time", ConfigFieldKind.TimeSpanStepper, "",
                        c => FormatTimeSpan(c.SettleTime),
                        c => c with { SettleTime = StepTimeSpan(c.SettleTime, TimeSpan.FromSeconds(5), true) },
                        c => c with { SettleTime = StepTimeSpan(c.SettleTime, TimeSpan.FromSeconds(5), false) },
                        name: "Settle time",
                        description: "How long guiding must stay within tolerance before exposing"),
                    new ConfigFieldDescriptor(
                        "Guiding Tries", ConfigFieldKind.IntStepper, "",
                        c => $"{c.GuidingTries}",
                        c => c with { GuidingTries = Math.Min(c.GuidingTries + 1, 10) },
                        c => c with { GuidingTries = Math.Max(c.GuidingTries - 1, 1) },
                        name: "Guiding attempts",
                        description: "How many times starting the guider is tried before giving up"),
                    new ConfigFieldDescriptor(
                        "Recovery Grace", ConfigFieldKind.NullableTimeSpanStepper, "",
                        c => FormatNullableTimeSpan(c.GuiderRecoveryGrace, SessionConfiguration.DefaultGuiderRecoveryGrace),
                        c => c with { GuiderRecoveryGrace = StepNullableTimeSpan(c.GuiderRecoveryGrace, TimeSpan.FromMinutes(1), SessionConfiguration.DefaultGuiderRecoveryGrace, true) },
                        c => c with { GuiderRecoveryGrace = StepNullableTimeSpan(c.GuiderRecoveryGrace, TimeSpan.FromMinutes(1), SessionConfiguration.DefaultGuiderRecoveryGrace, false) },
                        name: "Guider recovery grace",
                        description: "Longest a lost guide star is waited for before the run moves on"),
                ]),

                new ConfigGroup("Horizon",
                [
                    new ConfigFieldDescriptor(
                        "Min Altitude", ConfigFieldKind.IntStepper, "°",
                        c => $"{c.MinHeightAboveHorizon}",
                        c => c with { MinHeightAboveHorizon = (byte)Math.Min(c.MinHeightAboveHorizon + 5, 60) },
                        c => c with { MinHeightAboveHorizon = (byte)Math.Max(c.MinHeightAboveHorizon - 5, 5) },
                        name: "Minimum altitude",
                        description: "Targets below this are not started"),
                    new ConfigFieldDescriptor(
                        "Max Wait Rising", ConfigFieldKind.NullableTimeSpanStepper, "",
                        c => FormatNullableTimeSpan(c.MaxWaitForRisingTarget, SessionConfiguration.DefaultMaxWaitForRisingTarget),
                        c => c with { MaxWaitForRisingTarget = StepNullableTimeSpan(c.MaxWaitForRisingTarget, TimeSpan.FromMinutes(15), SessionConfiguration.DefaultMaxWaitForRisingTarget, true) },
                        c => c with { MaxWaitForRisingTarget = StepNullableTimeSpan(c.MaxWaitForRisingTarget, TimeSpan.FromMinutes(15), SessionConfiguration.DefaultMaxWaitForRisingTarget, false) },
                        name: "Wait for a rising target",
                        description: "Longest wait before moving on"),
                    // ON: the run unparks a parked mount once the wait for dark is over (N.I.N.A.'s sequence start); OFF: a
                    // parked mount ends the run at its start. A goto or Home never unparks either way.
                    new ConfigFieldDescriptor(
                        "Unpark Mount", ConfigFieldKind.BoolToggle, "",
                        c => c.UnparkMount ? "ON" : "OFF",
                        c => c with { UnparkMount = !c.UnparkMount },
                        c => c with { UnparkMount = !c.UnparkMount },
                        name: "Unpark mount",
                        description: "Unpark a parked mount once the wait for dark is over"),
                ]),

                // The flip settings' first UI. All three in MINUTES of hour angle, the unit the mount safety
                // limit shares with them (docs/plans/mount-safety-limits.md, "one unit for the meridian"),
                // and the deadline carries a caveat when the profile's limit would clamp it: the clamp keeps
                // the rig safe silently, the editor says so out loud.
                new ConfigGroup("Meridian Flip",
                [
                    new ConfigFieldDescriptor(
                        "Pause Before", ConfigFieldKind.IntStepper, "min",
                        c => $"{c.MeridianFlipObstructionZoneMinutesBefore:F0}",
                        c => c with { MeridianFlipObstructionZoneMinutesBefore = Math.Min(c.MeridianFlipObstructionZoneMinutesBefore + 5, 60) },
                        c => c with { MeridianFlipObstructionZoneMinutesBefore = Math.Max(c.MeridianFlipObstructionZoneMinutesBefore - 5, 0) },
                        name: "Pause before the meridian",
                        description: "Minutes before the meridian from which imaging pauses until the flip"),
                    new ConfigFieldDescriptor(
                        "Flip Earliest", ConfigFieldKind.IntStepper, "min",
                        c => $"{c.MeridianFlipEarliestMinutesAfter:F0}",
                        c => c with { MeridianFlipEarliestMinutesAfter = Math.Min(c.MeridianFlipEarliestMinutesAfter + 5, c.MeridianFlipLatestMinutesAfter) },
                        c => c with { MeridianFlipEarliestMinutesAfter = Math.Max(c.MeridianFlipEarliestMinutesAfter - 5, 0) },
                        name: "Earliest flip",
                        description: "Minutes after the meridian before a flip may start"),
                    new ConfigFieldDescriptor(
                        "Flip Latest", ConfigFieldKind.IntStepper, "min",
                        c => $"{c.MeridianFlipLatestMinutesAfter:F0}",
                        c => c with { MeridianFlipLatestMinutesAfter = Math.Min(c.MeridianFlipLatestMinutesAfter + 5, 180) },
                        c => c with { MeridianFlipLatestMinutesAfter = Math.Max(c.MeridianFlipLatestMinutesAfter - 5, c.MeridianFlipEarliestMinutesAfter) },
                        caveat: FlipDeadlineCaveat,
                        name: "Latest flip",
                        description: "Minutes after the meridian by which the flip must have happened"),
                ]),

                new ConfigGroup("Focusing",
                [
                    new ConfigFieldDescriptor(
                        "AF Range", ConfigFieldKind.IntStepper, "steps",
                        c => $"{c.AutoFocusRange}",
                        c => c with { AutoFocusRange = Math.Min(c.AutoFocusRange + 10, 500) },
                        c => c with { AutoFocusRange = Math.Max(c.AutoFocusRange - 10, 50) },
                        name: "Autofocus range",
                        description: "Focuser travel covered by one autofocus run"),
                    new ConfigFieldDescriptor(
                        "AF Step Count", ConfigFieldKind.IntStepper, "",
                        c => $"{c.AutoFocusStepCount}",
                        c => c with { AutoFocusStepCount = Math.Min(c.AutoFocusStepCount + 2, 21) },
                        c => c with { AutoFocusStepCount = Math.Max(c.AutoFocusStepCount - 2, 3) },
                        name: "Autofocus steps",
                        description: "Positions sampled in one autofocus run"),
                    new ConfigFieldDescriptor(
                        "Focus Drift Thr.", ConfigFieldKind.FloatStepper, "",
                        c => $"{c.FocusDriftThreshold:0.00}",
                        c => c with { FocusDriftThreshold = MathF.Min(c.FocusDriftThreshold + 0.01f, 2.0f) },
                        c => c with { FocusDriftThreshold = MathF.Max(c.FocusDriftThreshold - 0.01f, 1.01f) },
                        name: "Focus drift threshold",
                        description: "How far the stars may blur past the baseline before refocusing"),
                    new ConfigFieldDescriptor(
                        "Focus Filter", ConfigFieldKind.EnumCycle, "",
                        c => c.FocusFilterStrategy switch
                        {
                            FocusFilterStrategy.UseLuminance => "Luminance",
                            FocusFilterStrategy.UseScheduledFilter => "Scheduled",
                            _ => "Auto",
                        },
                        c => c with { FocusFilterStrategy = (FocusFilterStrategy)(((int)c.FocusFilterStrategy + 1) % 3) },
                        c => c with { FocusFilterStrategy = (FocusFilterStrategy)(((int)c.FocusFilterStrategy + 2) % 3) },
                        name: "Focus filter",
                        description: "Which filter autofocus runs through"),
                    new ConfigFieldDescriptor(
                        "Refocus on New", ConfigFieldKind.BoolToggle, "",
                        c => c.AlwaysRefocusOnNewTarget ? "ON" : "OFF",
                        c => c with { AlwaysRefocusOnNewTarget = !c.AlwaysRefocusOnNewTarget },
                        c => c with { AlwaysRefocusOnNewTarget = !c.AlwaysRefocusOnNewTarget },
                        name: "Refocus on a new target",
                        description: "Run autofocus before the first frame of each target"),
                    new ConfigFieldDescriptor(
                        "Baseline HFD N", ConfigFieldKind.IntStepper, "",
                        c => $"{c.BaselineHfdFrameCount}",
                        c => c with { BaselineHfdFrameCount = Math.Min(c.BaselineHfdFrameCount + 1, 10) },
                        c => c with { BaselineHfdFrameCount = Math.Max(c.BaselineHfdFrameCount - 1, 1) },
                        name: "Baseline frames",
                        description: "Frames averaged to set the focus baseline"),
                    new ConfigFieldDescriptor(
                        "Save Intermed.", ConfigFieldKind.BoolToggle, "",
                        c => c.SaveIntermediates ? "ON" : "OFF",
                        c => c with { SaveIntermediates = !c.SaveIntermediates },
                        c => c with { SaveIntermediates = !c.SaveIntermediates },
                        name: "Save intermediate frames",
                        description: "Keep every autofocus frame on disk"),
                ]),

                new ConfigGroup("Imaging",
                [
                    new ConfigFieldDescriptor(
                        "Default Sub Exp", ConfigFieldKind.NullableTimeSpanStepper, "",
                        c => c.DefaultSubExposure is { } exposure ? FormatTimeSpan(exposure) : "Auto (f-ratio)",
                        c => c with { DefaultSubExposure = StepNullableTimeSpan(c.DefaultSubExposure, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), true) },
                        c => c with { DefaultSubExposure = StepNullableTimeSpan(c.DefaultSubExposure, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), false) },
                        name: "Default sub-exposure",
                        description: "Exposure used for a target that states none"),
                ]),

                new ConfigGroup("Mosaic",
                [
                    new ConfigFieldDescriptor(
                        "Mosaic Overlap", ConfigFieldKind.FloatStepper, "",
                        c => $"{c.MosaicOverlap:0.00}",
                        c => c with { MosaicOverlap = Math.Min(c.MosaicOverlap + 0.05, 0.5) },
                        c => c with { MosaicOverlap = Math.Max(c.MosaicOverlap - 0.05, 0.0) },
                        name: "Mosaic overlap",
                        description: "Share of each panel that overlaps its neighbour"),
                    new ConfigFieldDescriptor(
                        "Mosaic Margin", ConfigFieldKind.FloatStepper, "",
                        c => $"{c.MosaicMargin:0.00}",
                        c => c with { MosaicMargin = Math.Min(c.MosaicMargin + 0.05, 0.5) },
                        c => c with { MosaicMargin = Math.Max(c.MosaicMargin - 0.05, 0.0) },
                        name: "Mosaic margin",
                        description: "Extra border kept around the mosaic's outline"),
                ]),

                new ConfigGroup("Conditions",
                [
                    new ConfigFieldDescriptor(
                        "Deterioration Thr.", ConfigFieldKind.FloatStepper, "",
                        c => $"{c.ConditionDeteriorationThreshold:0.00}",
                        c => c with { ConditionDeteriorationThreshold = MathF.Min(c.ConditionDeteriorationThreshold + 0.05f, 1.0f) },
                        c => c with { ConditionDeteriorationThreshold = MathF.Max(c.ConditionDeteriorationThreshold - 0.05f, 0.1f) },
                        name: "Deterioration threshold",
                        description: "Imaging pauses below this share of a clear sky's starlight"),
                    new ConfigFieldDescriptor(
                        "Recovery Timeout", ConfigFieldKind.NullableTimeSpanStepper, "",
                        c => FormatNullableTimeSpan(c.ConditionRecoveryTimeout, SessionConfiguration.DefaultConditionRecoveryTimeout),
                        c => c with { ConditionRecoveryTimeout = StepNullableTimeSpan(c.ConditionRecoveryTimeout, TimeSpan.FromMinutes(5), SessionConfiguration.DefaultConditionRecoveryTimeout, true) },
                        c => c with { ConditionRecoveryTimeout = StepNullableTimeSpan(c.ConditionRecoveryTimeout, TimeSpan.FromMinutes(5), SessionConfiguration.DefaultConditionRecoveryTimeout, false) },
                        name: "Recovery timeout",
                        description: "Longest wait for conditions to recover before moving on"),
                ]),
            ];
        }

    }
}
