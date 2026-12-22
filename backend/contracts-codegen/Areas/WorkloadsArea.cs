using Reeve.ContractsCodegen.Zod;
using Reeve.Workloads.Abstractions.Contracts;
using Host = Reeve.Contracts.Workloads;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class WorkloadsArea : ContractArea
{
    private const string NewerVocabulary = "the backend may send a value this build does not know";

    private const string MayBeAbsent = "the backend of an adjacent release does not write it";

    public override string Name => "workloads";

    public override void Define(AreaBuilder area)
    {
        area.HandWritten<WorkloadProviderId>("../workloadProvider", "workloadProviderSchema");

        area.Response<Host.WorkloadSettingsResponse>()
            .Request<Host.WorkloadOrchestratorConfig>()
            .Request<Host.WorkloadReconciliationPausedRequest>()
            .Response<Host.WorkloadSettingsRefusalResponse>()
            .Response<Host.WorkloadProviderProbeResult>()
            .Response<Host.WorkloadGatewaySettingsDto>()
            .Response<Host.WorkloadGatewayStatusResponse>()
            .Response<Host.WorkloadGatewaySessionDto>()
            .Response<Host.WorkloadHandshakeFailureDto>()
            .Response<Host.WorkloadSessionDiagnosticsResponse>()
            .Response<Host.WorkloadArtifactResponse>();

        area.Response<WorkloadNetworkMode>()
            .Response<WorkloadNetworkAttachmentListResponse>()
            .Response<WorkloadNodeInventoryResponse>()
            .Response<WorkloadDeviceDiscoveryResponse>()
            .Rename(typeof(WorkloadNetworkAttachmentUnavailableReasons), "WorkloadNetworkAttachmentUnavailableReason");
        area.Member<WorkloadNetworkAttachmentListResponse>(nameof(WorkloadNetworkAttachmentListResponse.UnavailableReason))
                .Constants(typeof(WorkloadNetworkAttachmentUnavailableReasons)).LooseEnum(NewerVocabulary)
            .Member<WorkloadDisclosure>(nameof(WorkloadDisclosure.Severity)).Constants(typeof(WorkloadDisclosureSeverity));

        area.Response<Host.WorkloadConsentPreviewResponse>()
            .Response<Host.WorkloadConsentRenewalResponse>()
            .Request<Host.WorkloadConsentRenewalRequest>()
            .Response<WorkloadPreflightPreviewResponse>()
            .Response<RetainedVolumeListResponse>()
            .Response<RetainedVolumePurgeResponse>();
        area.Member<Host.ConsentPrivilegeItem>(nameof(Host.ConsentPrivilegeItem.Severity)).Constants(typeof(Host.ConsentSeverity))
            .Member<WorkloadReservedParameterDescriptor>(nameof(WorkloadReservedParameterDescriptor.Type)).LooseEnum(NewerVocabulary);

        area.Member<WorkloadLogsResponse>(nameof(WorkloadLogsResponse.Replica)).Optional(MayBeAbsent);

        area.Response<WorkloadInstanceListResponse>()
            .Response<WorkloadInstanceDetailResponse>()
            .Response<WorkloadStatusChangedEvent>()
            .Response<WorkloadLogsResponse>()
            .Response<WorkloadVolumeStatusResponse>()
            .Response<WorkloadVolumeStatus>()
            .Response<WorkloadVolumeResizeState>()
            .Request<SetWorkloadVolumeSizeRequest>()
            .Response<WorkloadVolumeResizeResponse>()
            .Response<WorkloadResourcesResponse>()
            .Request<SetWorkloadResourcesRequest>()
            .Request<SetWorkloadObserveOnlyRequest>()
            .Response<WorkloadCommandConflictResponse>()
            .Response<WorkloadProviderSwitchBlockedResponse>()
            .Response<Host.WorkloadReferenceRolloutPendingResponse>()
            .Response<Host.WorkloadInstanceCommandResponse>()
            .Response<Host.WorkloadForgetAvailabilityResponse>()
            .Response<Host.WorkloadForgetVolume>()
            .Response<Host.WorkloadForgetResponse>()
            .Request<Host.WorkloadParameterEditRequest>()
            .Request<Host.AdoptWorkloadRequest>();

        area.Response<Host.WorkloadTokenInfo>()
            .Response<Host.WorkloadTokenRotateResponse>();

        area.Request<Host.RelocateRequest>()
            .Request<Host.RelocateExecuteRequest>()
            .Response<Host.RelocatePlanResponse>()
            .Response<Host.RelocateExecuteResponse>();

        area.Response<Host.WorkloadUpdateDiffResponse>()
            .Response<Host.WorkloadUpdateParkedResponse>()
            .Response<WorkloadUpdateStatusResponse>()
            .Response<WorkloadUpdateIntentResponse>()
            .Response<Host.WorkloadUpdateIntentDetailResponse>()
            .Response<WorkloadUpdateEvidenceResponse>()
            .Response<WorkloadUpdateAbandonResponse>();

        area.Response<Host.PluginRollResponse>()
            .Response<Host.PluginRollActionResponse>()
            .Request<Host.PluginRollRetryRequest>();
    }
}
