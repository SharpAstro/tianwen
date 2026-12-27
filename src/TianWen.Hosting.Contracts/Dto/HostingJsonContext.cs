using System.Collections.Generic;
using System.Text.Json.Serialization;
using TianWen.Hosting.Api;

namespace TianWen.Hosting.Dto;

/// <summary>
/// AOT-safe JSON source generator context for all native-v1 Hosting API DTOs.
/// <para>
/// <b>Public, and deliberately shared.</b> It lives in <c>TianWen.Hosting.Contracts</c> so the server
/// (<c>TianWen.Hosting</c>, via <c>ConfigureHttpJsonOptions</c>) and any client
/// (<c>TianWen.RemoteClient</c>) serialize the same contract through the same generated metadata --
/// one source of truth rather than a hand-copied DTO set that silently drifts. Adding a type here
/// therefore covers both directions at once.
/// </para>
/// <para>
/// The ninaAPI v2 shim keeps its own <c>NinaApiJsonContext</c> in <c>TianWen.Hosting</c> (PascalCase,
/// single-OTA): no client of ours speaks it, so it is not part of the shared contract.
/// </para>
/// </summary>
[JsonSerializable(typeof(ResponseEnvelope<SessionStateDto>))]
[JsonSerializable(typeof(ResponseEnvelope<MountStateDto>))]
[JsonSerializable(typeof(ResponseEnvelope<GuiderStateDto>))]
[JsonSerializable(typeof(ResponseEnvelope<OtaCameraStateDto>))]
[JsonSerializable(typeof(ResponseEnvelope<OtaInfoDto>))]
[JsonSerializable(typeof(ResponseEnvelope<OtaInfoDto[]>))]
[JsonSerializable(typeof(ResponseEnvelope<string>))]
[JsonSerializable(typeof(ResponseEnvelope<string[]>))]
[JsonSerializable(typeof(ResponseEnvelope<PendingTarget[]>))]
[JsonSerializable(typeof(ResponseEnvelope<ProfileDetailDto>))]
[JsonSerializable(typeof(ResponseEnvelope<Api.ProfileSummaryDto>))]
[JsonSerializable(typeof(ResponseEnvelope<Api.ProfileSummaryDto[]>))]
[JsonSerializable(typeof(ResponseEnvelope<SessionConfigApiDto>))]
[JsonSerializable(typeof(SessionConfigApiDto))]
[JsonSerializable(typeof(FlatsRequestDto))]
[JsonSerializable(typeof(DarkLibraryRequestDto))]
[JsonSerializable(typeof(PreviewExposureRequestDto))]
[JsonSerializable(typeof(ResponseEnvelope<PlateSolutionDto>))]
[JsonSerializable(typeof(ResponseEnvelope<DarkLibraryStateDto>))]
[JsonSerializable(typeof(PolarAlignmentRequestDto))]
[JsonSerializable(typeof(ResponseEnvelope<PolarStateDto>))]
[JsonSerializable(typeof(PlanetaryRequestDto))]
[JsonSerializable(typeof(PlanetaryControlsDto))]
[JsonSerializable(typeof(PlanetaryRecordRequestDto))]
[JsonSerializable(typeof(PlanetaryReframeRequestDto))]
[JsonSerializable(typeof(PlanetaryFindRequestDto))]
[JsonSerializable(typeof(PlanetaryFindGoRequestDto))]
[JsonSerializable(typeof(PlanetarySequenceRequestDto))]
[JsonSerializable(typeof(ResponseEnvelope<PlanetaryStateDto>))]
[JsonSerializable(typeof(LiveViewRequestDto))]
[JsonSerializable(typeof(LiveViewControlsDto))]
[JsonSerializable(typeof(ResponseEnvelope<LiveViewStateDto>))]
[JsonSerializable(typeof(GuidingRequestDto))]
[JsonSerializable(typeof(ResponseEnvelope<GuidingStateDto>))]
[JsonSerializable(typeof(PendingTarget))]
[JsonSerializable(typeof(Api.CreateProfileRequest))]
[JsonSerializable(typeof(Api.SetProfileRequest))]
[JsonSerializable(typeof(Api.UpdateProfileRequest))]
[JsonSerializable(typeof(ProfileChangedDto))]
[JsonSerializable(typeof(UsbChangeDto))]
[JsonSerializable(typeof(ResponseEnvelope<UsbChangeDto[]>))]
[JsonSerializable(typeof(FrameAvailableDto))]
[JsonSerializable(typeof(FrameSlotDto))]
[JsonSerializable(typeof(WebSocketEventDto))]
[JsonSerializable(typeof(ResponseEnvelope<WebSocketEventDto>))]
[JsonSerializable(typeof(ResponseEnvelope<NotificationDto[]>))]
[JsonSerializable(typeof(ResponseEnvelope<DeviceDto[]>))]
[JsonSerializable(typeof(ResponseEnvelope<DeviceStateDto[]>))]
[JsonSerializable(typeof(DeviceStateDto))]
[JsonSerializable(typeof(DeviceRequestDto))]
[JsonSerializable(typeof(MountRestorePositionRequestDto))]
[JsonSerializable(typeof(DisconnectRequestDto))]
[JsonSerializable(typeof(ResponseEnvelope<DisconnectCheckDto>))]
[JsonSerializable(typeof(CoolRequestDto))]
[JsonSerializable(typeof(CameraSettingsRequestDto))]
[JsonSerializable(typeof(ResponseEnvelope<CameraSettingsDto>))]
[JsonSerializable(typeof(FocuserMoveRequestDto))]
[JsonSerializable(typeof(FilterChangeRequestDto))]
[JsonSerializable(typeof(MountGotoRequestDto))]
[JsonSerializable(typeof(MountTrackingRequestDto))]
[JsonSerializable(typeof(MoveAxisRequestDto))]
[JsonSerializable(typeof(MountNudgeRequestDto))]
[JsonSerializable(typeof(DeviceSettingRequestDto))]
[JsonSerializable(typeof(BlindSolveKeyRequestDto))]
[JsonSerializable(typeof(ResponseEnvelope<DeviceSettingDto>))]
[JsonSerializable(typeof(ResponseEnvelope<DeviceSecretDto>))]
[JsonSerializable(typeof(ScheduledObservationDto))]
[JsonSerializable(typeof(ScheduledObservationDto[]))]
[JsonSerializable(typeof(EnhanceRequestDto))]
[JsonSerializable(typeof(EnhanceStatusDto))]
[JsonSerializable(typeof(ResponseEnvelope<EnhanceStatusDto>))]
[JsonSerializable(typeof(ResponseEnvelope<JobDto>))]
[JsonSerializable(typeof(ResponseEnvelope<JobDto[]>))]
[JsonSerializable(typeof(ResponseEnvelope<NodeInfoDto>))]
[JsonSerializable(typeof(ResponseEnvelope<NodeShareDto>))]
[JsonSerializable(typeof(NodeShareRequest))]
[JsonSerializable(typeof(ControlRequestDto))]
[JsonSerializable(typeof(ControlRequestPollDto))]
[JsonSerializable(typeof(ControlKeyDto))]
[JsonSerializable(typeof(ResponseEnvelope<ControlRevealDto>))]
[JsonSerializable(typeof(ResponseEnvelope<ControlAnswerReplyDto>))]
[JsonSerializable(typeof(ControlAnswerDto))]
[JsonSerializable(typeof(AppAllowDto))]
[JsonSerializable(typeof(ResponseEnvelope<ControlRequestTicketDto>))]
[JsonSerializable(typeof(ResponseEnvelope<ControlRequestOutcomeDto>))]
[JsonSerializable(typeof(ResponseEnvelope<NodeAccessDto>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
// The RUNTIME types of the values in an event payload (a Dictionary<string, object?>). The source generator
// emits metadata only for types a registered root mentions, and an object value of any other type fails at
// SEND time: SCOUT-COMPLETED's int[] never went out on either socket, and the ninaAPI socket could not send
// GUIDE-STEP, FRAME-WRITTEN or NOTIFICATION at all (P0b item 16, #752). BroadcastEventSerializationTests
// sends every event through both contexts.
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(int[]))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public partial class HostingJsonContext : JsonSerializerContext
{
}
