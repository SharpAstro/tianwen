using System;
using System.IO;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Persists and restores session configuration state keyed by profile.
/// Files stored under {AppDataFolder}/Session/{profileId}.json.
/// </summary>
public static class SessionPersistence
{
    /// <summary>
    /// Saves the current session configuration to disk.
    /// </summary>
    public static Task SaveAsync(SessionTabState state, Profile profile, IExternal external, CancellationToken ct)
        => external.AtomicWriteJsonAsync(
            GetSessionFilePath(profile, external),
            CreateDto(state),
            SessionConfigJsonContext.Default.SessionConfigDto,
            ct);

    /// <summary>
    /// Attempts to load a previously saved session configuration. Returns true if state was restored.
    /// A camera gets the settings that were saved for it, whichever OTA it was on then, and never those of a different
    /// camera (its gain, offset and setpoint are nobody else's).
    /// </summary>
    public static async Task<bool> TryLoadAsync(SessionTabState state, Profile? profile, IExternal external, CancellationToken ct,
        Func<Uri, CameraCapabilities?>? capabilitiesOf = null)
    {
        if (profile is null)
        {
            return false;
        }

        // Ensure per-OTA camera settings are populated before restoring saved values
        state.InitializeFromProfile(profile, capabilitiesOf);

        var dto = await external.TryReadJsonAsync(
            GetSessionFilePath(profile, external),
            SessionConfigJsonContext.Default.SessionConfigDto, logger: null, ct);

        if (dto is null)
        {
            return false;
        }

        // Restore configuration
        state.Configuration = new SessionConfiguration(
            SetpointCCDTemperature: new SetpointTemp(dto.SetpointTempC, dto.SetpointTempKind),
            CooldownMaxRate: dto.CooldownMaxRate > 0 ? dto.CooldownMaxRate : CameraCoolingRamp.DefaultCoolingMaxRateCPerMinute,
            WarmupMaxRate: dto.WarmupMaxRate > 0 ? dto.WarmupMaxRate : CameraCoolingRamp.DefaultWarmingMaxRateCPerMinute,
            MinHeightAboveHorizon: dto.MinHeightAboveHorizon,
            DitherPixel: dto.DitherPixel,
            SettlePixel: dto.SettlePixel,
            DitherEveryNthFrame: dto.DitherEveryNthFrame,
            SettleTime: TimeSpan.FromSeconds(dto.SettleTimeSeconds),
            GuidingTries: dto.GuidingTries,
            AutoFocusRange: dto.AutoFocusRange,
            AutoFocusStepCount: dto.AutoFocusStepCount,
            FocusDriftThreshold: dto.FocusDriftThreshold,
            MaxWaitForRisingTarget: dto.MaxWaitForRisingTargetMinutes.HasValue
                ? TimeSpan.FromMinutes(dto.MaxWaitForRisingTargetMinutes.Value)
                : null,
            AlwaysRefocusOnNewTarget: dto.AlwaysRefocusOnNewTarget,
            BaselineHfdFrameCount: dto.BaselineHfdFrameCount,
            DefaultSubExposure: dto.DefaultSubExposureSeconds.HasValue
                ? TimeSpan.FromSeconds(dto.DefaultSubExposureSeconds.Value)
                : null,
            FocusFilterStrategy: dto.FocusFilterStrategy,
            MosaicOverlap: dto.MosaicOverlap,
            MosaicMargin: dto.MosaicMargin,
            ConditionDeteriorationThreshold: dto.ConditionDeteriorationThreshold,
            ConditionRecoveryTimeout: dto.ConditionRecoveryTimeoutMinutes.HasValue
                ? TimeSpan.FromMinutes(dto.ConditionRecoveryTimeoutMinutes.Value)
                : null,
            GuiderRecoveryGrace: dto.GuiderRecoveryGraceMinutes.HasValue
                ? TimeSpan.FromMinutes(dto.GuiderRecoveryGraceMinutes.Value)
                : null,
            MeridianFlipObstructionZoneMinutesBefore: dto.MeridianFlipObstructionZoneMinutesBefore
                ?? SessionTabState.DefaultConfiguration.MeridianFlipObstructionZoneMinutesBefore,
            MeridianFlipEarliestMinutesAfter: dto.MeridianFlipEarliestMinutesAfter ?? SessionTabState.DefaultConfiguration.MeridianFlipEarliestMinutesAfter,
            MeridianFlipLatestMinutesAfter: dto.MeridianFlipLatestMinutesAfter ?? SessionTabState.DefaultConfiguration.MeridianFlipLatestMinutesAfter,
            SaveIntermediates: dto.SaveIntermediates,
            UnparkMount: dto.UnparkMount);

        state.RestoreCameras(camera =>
        {
            foreach (var saved in dto.CameraSettings ?? [])
            {
                if (DeviceBase.SameDevice(saved.CameraUri, camera.Camera))
                {
                    return camera with { SetpointTempC = saved.SetpointTempC, Gain = saved.GainThatWasSet, Offset = saved.OffsetThatWasSet };
                }
            }
            return camera;
        });

        state.NeedsRedraw = true;
        return true;
    }

    private static SessionConfigDto CreateDto(SessionTabState state)
    {
        var config = state.Configuration;
        var cameras = state.CameraSettings;
        var cameraSettings = new PerOtaCameraSettingsDto[cameras.Length];
        for (var i = 0; i < cameras.Length; i++)
        {
            var cam = cameras[i];
            cameraSettings[i] = new PerOtaCameraSettingsDto(cam.SetpointTempC, cam.Gain, cam.Offset, cam.Camera, OnlyWhatWasSet: true);
        }

        return new SessionConfigDto(
            SetpointTempC: config.SetpointCCDTemperature.TempC,
            SetpointTempKind: config.SetpointCCDTemperature.Kind,
            CooldownMaxRate: config.CooldownMaxRate,
            WarmupMaxRate: config.WarmupMaxRate,
            MinHeightAboveHorizon: config.MinHeightAboveHorizon,
            DitherPixel: config.DitherPixel,
            SettlePixel: config.SettlePixel,
            DitherEveryNthFrame: config.DitherEveryNthFrame,
            SettleTimeSeconds: config.SettleTime.TotalSeconds,
            GuidingTries: config.GuidingTries,
            AutoFocusRange: config.AutoFocusRange,
            AutoFocusStepCount: config.AutoFocusStepCount,
            FocusDriftThreshold: config.FocusDriftThreshold,
            MaxWaitForRisingTargetMinutes: config.MaxWaitForRisingTarget?.TotalMinutes,
            AlwaysRefocusOnNewTarget: config.AlwaysRefocusOnNewTarget,
            BaselineHfdFrameCount: config.BaselineHfdFrameCount,
            DefaultSubExposureSeconds: config.DefaultSubExposure?.TotalSeconds,
            FocusFilterStrategy: config.FocusFilterStrategy,
            MosaicOverlap: config.MosaicOverlap,
            MosaicMargin: config.MosaicMargin,
            ConditionDeteriorationThreshold: config.ConditionDeteriorationThreshold,
            ConditionRecoveryTimeoutMinutes: config.ConditionRecoveryTimeout?.TotalMinutes,
            GuiderRecoveryGraceMinutes: config.GuiderRecoveryGrace?.TotalMinutes,
            CameraSettings: cameraSettings,
            SaveIntermediates: config.SaveIntermediates,
            UnparkMount: config.UnparkMount,
            MeridianFlipObstructionZoneMinutesBefore: config.MeridianFlipObstructionZoneMinutesBefore,
            MeridianFlipEarliestMinutesAfter: config.MeridianFlipEarliestMinutesAfter,
            MeridianFlipLatestMinutesAfter: config.MeridianFlipLatestMinutesAfter);
    }

    private static string GetSessionFilePath(Profile profile, IExternal external)
    {
        var profileId = profile.ProfileId.ToString("D");
        return Path.Combine(external.AppDataFolder.FullName, "Session", profileId + ".json");
    }
}

/// <summary>DTO for a saved session configuration.</summary>
public record SessionConfigDto(
    sbyte SetpointTempC,
    SetpointTempKind SetpointTempKind,
    double CooldownMaxRate,
    double WarmupMaxRate,
    byte MinHeightAboveHorizon,
    double DitherPixel,
    double SettlePixel,
    int DitherEveryNthFrame,
    double SettleTimeSeconds,
    int GuidingTries,
    int AutoFocusRange,
    int AutoFocusStepCount,
    float FocusDriftThreshold,
    double? MaxWaitForRisingTargetMinutes,
    bool AlwaysRefocusOnNewTarget,
    int BaselineHfdFrameCount,
    double? DefaultSubExposureSeconds,
    FocusFilterStrategy FocusFilterStrategy,
    double MosaicOverlap,
    double MosaicMargin,
    float ConditionDeteriorationThreshold,
    double? ConditionRecoveryTimeoutMinutes,
    PerOtaCameraSettingsDto[] CameraSettings,
    double? GuiderRecoveryGraceMinutes = null,
    bool SaveIntermediates = false,
    // Defaults ON, as SessionConfiguration's does, so a file saved before the setting existed keeps unparking as it did.
    bool UnparkMount = true,
    // Null in a file saved before they were, which reads as the defaults: the form showed all three, and each start of the program put them back.
    double? MeridianFlipObstructionZoneMinutesBefore = null,
    double? MeridianFlipEarliestMinutesAfter = null,
    double? MeridianFlipLatestMinutesAfter = null);

/// <summary>DTO for per-OTA camera settings.</summary>
/// <param name="Gain">The gain somebody set, null for none; in a file without <paramref name="OnlyWhatWasSet"/> the one the tab showed, set or not.</param>
/// <param name="Offset">The offset, as the gain.</param>
/// <param name="OnlyWhatWasSet">Whether gain and offset are there only where somebody set them; false in a file saved before that was told apart.</param>
public record PerOtaCameraSettingsDto(sbyte SetpointTempC, int? Gain, int? Offset, Uri? CameraUri, bool OnlyWhatWasSet = false)
{
    /// <summary>
    /// The gain somebody set. A file from before runs were sent one holds the number the tab started with, the profile's or 120, for every camera
    /// nobody touched, and that is not a gain to change a camera to now that a run does.
    /// </summary>
    [JsonIgnore]
    public int? GainThatWasSet => OnlyWhatWasSet || Gain != (CameraUri?.ProfileGain ?? 120) ? Gain : null;

    /// <summary>The offset somebody set, as <see cref="GainThatWasSet"/>; the tab started with the profile's, or 0.</summary>
    [JsonIgnore]
    public int? OffsetThatWasSet => OnlyWhatWasSet || Offset != (CameraUri?.ProfileOffset ?? 0) ? Offset : null;
}

[JsonSerializable(typeof(SessionConfigDto))]
internal partial class SessionConfigJsonContext : JsonSerializerContext
{
}
