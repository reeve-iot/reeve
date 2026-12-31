using Reeve.Contracts;
using Reeve.Contracts.Cameras;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Requests;
using Reeve.ContractsCodegen.Zod;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class DevicesArea : ContractArea
{
    private const string MayBeAbsent = "the backend does not always write it";
    private const string LeanList = "the lean device list leaves null members out";

    public override string Name => "devices";

    public override void Define(AreaBuilder area)
    {
        DefineCapabilities(area);
        DefineDevices(area);
        DefineTypedDevices(area);
        DefineEvents(area);
        DefinePhysicalDevices(area);
        DefineLogicalDevices(area);
        DefineOnboarding(area);
    }

    private static void DefineCapabilities(AreaBuilder area)
    {
        area.Response<CapabilityAvailabilityDescriptor>()
            .Response<CanonicalCapabilityStateValue>()
            .Request<CanonicalDeviceCommandRequest>()
            .Rename<DeviceType>("CanonicalDeviceType")
            .Rename<ColorModel>("CanonicalColorModel")
            .Rename<ColorValue>("CanonicalColorValue");

        area.Member<CapabilityAvailability>(nameof(CapabilityAvailability.IsCritical)).Default(false, LeanList)
            .Member<CapabilityAvailability>(nameof(CapabilityAvailability.AllowedTokens)).Optional(LeanList)
            .Member<CapabilityAvailability>(nameof(CapabilityAvailability.Unit)).Optional(LeanList)
            .Member<CapabilityAvailability>(nameof(CapabilityAvailability.Min)).Optional(LeanList)
            .Member<CapabilityAvailability>(nameof(CapabilityAvailability.Max)).Optional(LeanList)
            .Member<CapabilityAvailability>(nameof(CapabilityAvailability.Step)).Optional(LeanList)
            .Member<CapabilityAvailability>(nameof(CapabilityAvailability.ChannelLabels)).Optional(LeanList)
            .Member<CapabilityAvailability>(nameof(CapabilityAvailability.Channels)).Optional(LeanList)
            .Member<CapabilityAvailability>(nameof(CapabilityAvailability.Options)).Optional(LeanList)
            .Member<ChannelDeclaration>(nameof(ChannelDeclaration.SourceId)).Optional(LeanList)
            .Member<ChannelDeclaration>(nameof(ChannelDeclaration.Controllable)).Default(true, LeanList)
            .Member<ChannelDeclaration>(nameof(ChannelDeclaration.Members)).Optional(LeanList)
            .Member<ChannelMemberDeclaration>(nameof(ChannelMemberDeclaration.Min)).Optional(LeanList)
            .Member<ChannelMemberDeclaration>(nameof(ChannelMemberDeclaration.Max)).Optional(LeanList)
            .Member<ChannelMemberDeclaration>(nameof(ChannelMemberDeclaration.Step)).Optional(LeanList)
            .Member<ChannelMemberDeclaration>(nameof(ChannelMemberDeclaration.AllowedTokens)).Optional(LeanList)
            .Member<CapabilityOption>(nameof(CapabilityOption.SourceId)).Optional(LeanList)
            .Member<CapabilityOption>(nameof(CapabilityOption.Semantics)).Optional(LeanList)
            .Member<CanonicalCapabilityStateValue>(nameof(CanonicalCapabilityStateValue.Toggle)).Optional(LeanList)
            .Member<CanonicalCapabilityStateValue>(nameof(CanonicalCapabilityStateValue.Number)).Optional(LeanList)
            .Member<CanonicalCapabilityStateValue>(nameof(CanonicalCapabilityStateValue.Text)).Optional(LeanList)
            .Member<CanonicalCapabilityStateValue>(nameof(CanonicalCapabilityStateValue.Color)).Optional(LeanList)
            .Member<CanonicalCapabilityStateValue>(nameof(CanonicalCapabilityStateValue.Tokens)).Optional(LeanList)
            .Member<ColorValue>(nameof(ColorValue.Hue)).Optional(LeanList)
            .Member<ColorValue>(nameof(ColorValue.Saturation)).Optional(LeanList)
            .Member<ColorValue>(nameof(ColorValue.X)).Optional(LeanList)
            .Member<ColorValue>(nameof(ColorValue.Y)).Optional(LeanList)
            .Member<ColorValue>(nameof(ColorValue.White)).Optional(LeanList)
            .Member<ColorValue>(nameof(ColorValue.WarmWhite)).Optional(LeanList)
            .Member<ColorValue>(nameof(ColorValue.ColdWhite)).Optional(LeanList);
    }

    private static void DefineDevices(AreaBuilder area)
    {
        area.Response<DeviceCapabilityResponse>()
            .Response<DeviceCommandResponse>()
            .Response<DeviceCommandLogResponse>()
            .Response<DeviceHistoryResponse>()
            .Response<DeviceStateChangedEvent>()
            .Response<DeviceSourceStateChangedEvent>()
            .Response<DeviceDefinitionChangedEvent>()
            .Response<DeviceSourceDefinition>()
            .Response<DeviceAvailabilityChangedEvent>()
            .Response<DeviceCommandStatusChangedEvent>()
            .Response<UnmappedPropertyValueType>()
            .Request<RawPropertyWriteRequest>()
            .Request<CanonicalCommandByValueRequest>();

        area.Member<DeviceStateChangedEvent>(nameof(DeviceStateChangedEvent.DeviceType)).Optional(MayBeAbsent)
            .Member<DeviceStateChangedEvent>(nameof(DeviceStateChangedEvent.DeviceSourceId)).Optional(MayBeAbsent)
            .Member<DeviceStateChangedEvent>(nameof(DeviceStateChangedEvent.Silent)).Optional(MayBeAbsent)
            .Member<DeviceStateChangedEvent>(nameof(DeviceStateChangedEvent.CanonicalState)).Optional(MayBeAbsent)
            .Member<DeviceStateChangedEvent>(nameof(DeviceStateChangedEvent.SourceState)).Optional(MayBeAbsent)
            .Member<DeviceStateChangedEvent>(nameof(DeviceStateChangedEvent.SourceCanonicalState)).Optional(MayBeAbsent)
            .Member<DeviceSourceStateChangedEvent>(nameof(DeviceSourceStateChangedEvent.CanonicalState)).Optional(MayBeAbsent)
            .Member<DeviceDefinitionChangedEvent>(nameof(DeviceDefinitionChangedEvent.AvailabilityDescriptor)).Optional(MayBeAbsent)
            .Member<DeviceSourceDefinition>(nameof(DeviceSourceDefinition.AvailabilityDescriptor)).Optional(MayBeAbsent);
    }

    private static void DefineTypedDevices(AreaBuilder area)
    {
        area.Response<TypedDeviceSummaryResponse>()
            .Response<TypedDeviceDetailResponse>()
            .Response<CameraStreamInfoResponse>()
            .Rename<TypedDeviceSummaryResponse>("TypedDeviceSummary")
            .Rename<TypedDeviceDetailResponse>("TypedDeviceDetail")
            .HandWritten<BasicTilePresentation>("../basicTilePreferences", "basicTilePresentationSchema")
            .HandWritten<BasicTileStateLineDto>("../basicTilePreferences", "basicTileStateLineSchema");

        TypedDeviceTolerances<TypedDeviceSummaryResponse>(area);
        TypedDeviceTolerances<TypedDeviceDetailResponse>(area);
        area.Member<TypedDeviceSummaryResponse>(nameof(TypedDeviceSummaryResponse.Capabilities)).Optional(LeanList)
            .Member<TypedDeviceDetailResponse>(nameof(TypedDeviceDetailResponse.FreshnessTtlSecondsOverride)).Optional(MayBeAbsent)
            .Member<TypedDeviceDetailResponse>(nameof(TypedDeviceDetailResponse.FreshnessTtlSecondsEffective)).Optional(MayBeAbsent)
            .Member<DeviceLastEventResponse>(nameof(DeviceLastEventResponse.ButtonIndex)).Default(null, MayBeAbsent)
            .Member<DeviceLastRotationResponse>(nameof(DeviceLastRotationResponse.ButtonIndex)).Default(null, MayBeAbsent)
            .Member<DeviceLastRotationResponse>(nameof(DeviceLastRotationResponse.Steps)).Default(null, MayBeAbsent)
            .Member<BasicTilePreferencesDto>(nameof(BasicTilePreferencesDto.PresentsAs)).Optional(MayBeAbsent)
            .Member<CameraStreamInfoResponse>(nameof(CameraStreamInfoResponse.Socket)).Optional(MayBeAbsent)
            .Member<CameraStreamInfoResponse>(nameof(CameraStreamInfoResponse.WebRtc)).Optional(MayBeAbsent);
    }

    private static void TypedDeviceTolerances<T>(AreaBuilder area)
    {
        foreach (var member in new[] { "RoomId", "RoomName", "CapturedAtUtc", "LastSeenAtUtc" })
        {
            area.Member<T>(member).Default(null, LeanList);
        }

        foreach (var member in new[]
                 {
                     "CategoryId", "CategoryKey", "CategoryName", "AvailabilityDescriptor", "CanonicalState", "PluginTypeId",
                     "PluginDisplayName", "LocationSubject", "RetiredAtUtc", "ReplacedByDeviceId", "ReplacedByFriendlyName",
                     "ReplacementRemoved",
                 })
        {
            area.Member<T>(member).Optional(LeanList);
        }
    }

    private static void DefineEvents(AreaBuilder area)
    {
        area.Response<DeviceEventOccurredEvent>()
            .Response<DeviceEventLogResponse>();
        foreach (var member in new[]
                 {
                     "ButtonIndex", "ClickCount", "SceneId", "Raw", "ObjectClass", "Zone", "Confidence", "ChimeSound", "EventId",
                     "Plate", "PlateScore", "SoundClass", "Steps",
                 })
        {
            area.Member<DeviceEventPayload>(member).Optional(MayBeAbsent)
                .Member<DeviceEventLogResponse>(member).Optional(MayBeAbsent);
        }

        area.Response<DeviceModelEventDto>()
            .Rename(typeof(DeviceModelDeltaKinds), "DeviceModelDeltaKind");
        area.Member<DeviceModelDeltaDto>(nameof(DeviceModelDeltaDto.Kind)).Constants(typeof(DeviceModelDeltaKinds))
            .Member<DeviceModelDeltaDto>(nameof(DeviceModelDeltaDto.Key)).Optional(MayBeAbsent)
            .Member<DeviceModelDeltaDto>(nameof(DeviceModelDeltaDto.OldNumber)).Optional(MayBeAbsent)
            .Member<DeviceModelDeltaDto>(nameof(DeviceModelDeltaDto.NewNumber)).Optional(MayBeAbsent);

        area.Response<RediscoveryJobResponse>()
            .Request<RediscoverRequest>();
        area.Member<RediscoveryJobResponse>(nameof(RediscoveryJobResponse.Reason)).Optional(MayBeAbsent)
            .Member<RediscoveryJobResponse>(nameof(RediscoveryJobResponse.ModelEventId)).Optional(MayBeAbsent)
            .Member<RediscoveryJobResponse>(nameof(RediscoveryJobResponse.Revalidation)).Optional(MayBeAbsent)
            .Member<RediscoveryJobResponse>(nameof(RediscoveryJobResponse.DeadlineUtc)).Optional(MayBeAbsent);
    }

    private static void DefinePhysicalDevices(AreaBuilder area)
    {
        area.Response<PhysicalDeviceSummaryResponse>()
            .Response<PhysicalDeviceDetailResponse>()
            .Response<RemovePhysicalDeviceResponse>()
            .Response<PhysicalDeviceRemovedEvent>()
            .Request<RenamePhysicalDeviceRequest>()
            .Request<RenamePhysicalChannelsRequest>();

        foreach (var member in new[]
                 {
                     "ReportedName", "FriendlyName", "RoomId", "RoomName", "PluginTypeId", "PluginDisplayName", "CapturedAtUtc",
                     "AvailabilityDescriptor", "CanonicalState",
                 })
        {
            area.Member<PhysicalDeviceSummaryResponse>(member).Optional(MayBeAbsent)
                .Member<PhysicalDeviceDetailResponse>(member).Optional(MayBeAbsent);
        }

        area.Member<PhysicalDeviceDetailResponse>(nameof(PhysicalDeviceDetailResponse.FirmwareVersion)).Optional(MayBeAbsent)
            .Member<PhysicalDeviceDetailResponse>(nameof(PhysicalDeviceDetailResponse.State)).Optional(MayBeAbsent)
            .Member<PhysicalDeviceDetailResponse>(nameof(PhysicalDeviceDetailResponse.SupportsRedescribe)).Optional(MayBeAbsent);
    }

    private static void DefineLogicalDevices(AreaBuilder area)
    {
        area.Response<LogicalDeviceDto>()
            .Response<PagedResult<LogicalDeviceDto>>()
            .Response<MergeSuggestionDto>()
            .Response<DetachedLogicalDeviceDto>()
            .Response<SourceRemovalNoticeDto>()
            .Response<DeviceModelFindingDto>()
            .Response<LogicalDeviceChangedEvent>()
            .Response<LogicalDeviceRemovedEvent>()
            .Response<LogicalDeviceActiveSourceChangedEvent>()
            .Request<LogicalDeviceListFilter>()
            .Request<RenameLogicalDeviceRequest>()
            .Request<AssignRoomRequest>()
            .Request<SetFailoverPolicyRequest>()
            .Request<ReorderPrioritiesRequest>()
            .Request<SetAverageTemperatureExclusionRequest>()
            .Rename<PagedResult<LogicalDeviceDto>>("LogicalDevicePagedResult")
            .Rename(typeof(DeviceTypes), "DeviceTypeToken")
            .Rename(typeof(DeviceModelFindingCodes), "DeviceModelFindingCode");

        area.Member<LogicalDeviceDto>(nameof(LogicalDeviceDto.DeviceType)).Constants(typeof(DeviceTypes))
            .LooseEnum("a device whose type is not resolved yet reports Unknown, which the vocabulary leaves out")
            .Member<DeviceModelFindingDto>(nameof(DeviceModelFindingDto.Code)).Constants(typeof(DeviceModelFindingCodes))
            .LooseEnum("a newer backend can report a finding code this build does not know")
            .Member<DeviceModelFindingDto>(nameof(DeviceModelFindingDto.ObjectName)).Optional(MayBeAbsent)
            .Member<DeviceSourceDto>(nameof(DeviceSourceDto.PluginTypeId)).Optional(MayBeAbsent)
            .Member<DeviceSourceDto>(nameof(DeviceSourceDto.PluginDisplayName)).Optional(MayBeAbsent)
            .Member<DeviceSourceDto>(nameof(DeviceSourceDto.ReportedName)).Optional(MayBeAbsent)
            .Member<DeviceSourceDto>(nameof(DeviceSourceDto.FriendlyName)).Optional(MayBeAbsent)
            .Member<DeviceSourceDto>(nameof(DeviceSourceDto.LastHeardAtUtc)).Optional(MayBeAbsent);
        foreach (var member in new[] { "RetiredAtUtc", "ReplacedByDeviceId", "ReplacedByFriendlyName", "ReplacementRemoved" })
        {
            area.Member<LogicalDeviceDto>(member).Optional(MayBeAbsent);
        }
    }

    private static void DefineOnboarding(AreaBuilder area)
    {
        area.Response<DeviceOnboardingOfferDto>()
            .Response<DeviceOnboardingSessionDto>()
            .Request<InitiateDeviceOnboardingRequest>()
            .Request<CompleteDeviceOnboardingRequest>();
    }
}
