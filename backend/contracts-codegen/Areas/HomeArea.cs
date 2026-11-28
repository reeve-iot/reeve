using Reeve.Contracts;
using Reeve.ContractsCodegen.Zod;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class HomeArea : ContractArea
{
    private const string MayBeAbsent = "the backend does not always write it";

    public override string Name => "home";

    public override void Define(AreaBuilder area)
    {
        DefineHousehold(area);
        DefineLocation(area);
        DefineGeofences(area);
        DefineBabyMonitor(area);
    }

    private static void DefineHousehold(AreaBuilder area)
    {
        area.Response<HomeResponse>()
            .Request<UpdateHomeSettingsRequest>()
            .Response<RoomResponse>()
            .Response<CategoryResponse>()
            .Response<DeviceAssignmentResponse>()
            .Response<DeviceMetadataResponse>()
            .Response<DeviceAreaLabelsResponse>()
            .Request<SetDeviceAreaLabelRequest>()
            .Rename<RoomResponse>("Room")
            .Rename<CategoryResponse>("Category")
            .Rename<DeviceAssignmentResponse>("DeviceAssignment")
            .Rename<DeviceMetadataResponse>("DeviceMetadata")
            .Rename<DeviceAreaLabelsResponse>("DeviceAreaLabels");

        area.Member<HomeResponse>(nameof(HomeResponse.Locale)).Optional(MayBeAbsent)
            .Member<HomeResponse>(nameof(HomeResponse.Currency)).Optional(MayBeAbsent)
            .Member<HomeResponse>(nameof(HomeResponse.BabyMonitorEnabled)).Optional(MayBeAbsent)
            .Member<HomeResponse>(nameof(HomeResponse.HasLocation)).Optional(MayBeAbsent)
            .Member<DeviceMetadataResponse>(nameof(DeviceMetadataResponse.CapabilityFriendlyNames)).Optional(MayBeAbsent)
            .Member<DeviceMetadataResponse>(nameof(DeviceMetadataResponse.CriticalCapabilities)).DefaultEmpty(MayBeAbsent)
            .Member<DeviceMetadataResponse>(nameof(DeviceMetadataResponse.FreshnessTtlSecondsOverride)).Optional(MayBeAbsent)
            .Member<RoomResponse>(nameof(RoomResponse.UtilityMeterCount)).Default(0, MayBeAbsent);
    }

    private static void DefineLocation(AreaBuilder area)
    {
        area.Response<UserLocationResponse>()
            .Response<DeviceLocationSubject>()
            .Request<UpdateUserLocationRequest>()
            .HandWritten<DeviceKind>("../locationContracts", "deviceKindSchema");

        area.Member<UserLocationResponse>(nameof(UserLocationResponse.LogicalDeviceId)).Default(null, MayBeAbsent)
            .Member<UserLocationResponse>(nameof(UserLocationResponse.DeviceLabel)).Default(null, MayBeAbsent)
            .Member<DeviceLocationSubject>(nameof(DeviceLocationSubject.ReporterLabel)).Default(null, MayBeAbsent);
    }

    private static void DefineGeofences(AreaBuilder area)
    {
        area.Response<GeofenceResponse>()
            .Request<CreateGeofenceRequest>()
            .Request<UpdateGeofenceRequest>();
    }

    private static void DefineBabyMonitor(AreaBuilder area)
    {
        area.Response<BabyMonitorProfileResponse>()
            .Response<BabyMonitorCandidateResponse>()
            .Response<BabyMonitorLiveSessionResponse>()
            .Request<BabyMonitorProfileRequest>()
            .Rename<BabyMonitorProfileResponse>("BabyMonitorProfile")
            .Rename<BabyMonitorProfileMemberResponse>("BabyMonitorProfileMember")
            .Rename<BabyMonitorCandidateResponse>("BabyMonitorCandidate")
            .Rename<BabyMonitorLiveSessionResponse>("BabyMonitorLiveSession")
            .Rename(typeof(BabyMonitorSoundSensitivities), "BabyMonitorSensitivity");

        area.Member<BabyMonitorProfileRequest>(nameof(BabyMonitorProfileRequest.SoundSensitivity)).Constants(typeof(BabyMonitorSoundSensitivities))
            .Member<BabyMonitorProfileResponse>(nameof(BabyMonitorProfileResponse.SoundSensitivity)).Constants(typeof(BabyMonitorSoundSensitivities))
            .Member<BabyMonitorCandidateResponse>(nameof(BabyMonitorCandidateResponse.CameraAccess)).Constants(typeof(BabyMonitorCameraAccess))
            .Member<BabyMonitorProfileResponse>(nameof(BabyMonitorProfileResponse.ModelFindingCount)).Default(0, MayBeAbsent);
    }
}
