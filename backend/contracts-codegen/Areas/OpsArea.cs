using Reeve.Contracts;
using Reeve.ContractsCodegen.Zod;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class OpsArea : ContractArea
{
    private const string MayBeAbsent = "the backend does not always write it";

    public override string Name => "ops";

    public override void Define(AreaBuilder area)
    {
        area.Response<SystemStatusResponse>()
            .Response<SystemClusterDetail>()
            .Response<SystemReplicasDetail>()
            .Response<SystemPluginsDetail>()
            .Response<SystemSecretsDetail>()
            .Response<SystemWorkloadsDetail>()
            .Response<SystemCertificatesDetail>()
            .Response<SystemGatewayDetail>()
            .Response<SystemKeyRingDto>()
            .Response<SystemReplicaLogsResponse>()
            .Response<SystemBackgroundWorkResponse>()
            .Response<SystemReplicaRestartResponse>()
            .Request<SystemReplicaRestartRequest>();
        area.Member<SystemWorkloadState>(nameof(SystemWorkloadState.StateMessage)).Optional(MayBeAbsent)
            .Member<SystemStatusReplica>(nameof(SystemStatusReplica.ExpectedToReport)).Optional(MayBeAbsent)
            .Member<SystemStatusReplica>(nameof(SystemStatusReplica.LastSeenLiveUtc)).Optional(MayBeAbsent)
            .Member<SystemStatusReplica>(nameof(SystemStatusReplica.HeldUnitKinds)).Optional(MayBeAbsent)
            .Member<SystemStatusReplica>(nameof(SystemStatusReplica.RefusalReason)).Optional(MayBeAbsent)
            .Member<WorkloadVolumeStatus>(nameof(WorkloadVolumeStatus.RequestedSize)).Optional(MayBeAbsent)
            .Member<WorkloadVolumeStatus>(nameof(WorkloadVolumeStatus.ActualCapacity)).Optional(MayBeAbsent)
            .Member<WorkloadVolumeStatus>(nameof(WorkloadVolumeStatus.StorageClassName)).Optional(MayBeAbsent)
            .Member<WorkloadVolumeStatus>(nameof(WorkloadVolumeStatus.ResizeMessage)).Optional(MayBeAbsent)
            .Member<SystemCapabilities>(nameof(SystemCapabilities.PluginInstall)).Optional(MayBeAbsent)
            .Member<SystemCapabilities>(nameof(SystemCapabilities.PrivilegedInstall)).Optional(MayBeAbsent)
            .Member<SystemCapabilities>(nameof(SystemCapabilities.CustomRepositories)).Optional(MayBeAbsent)
            .Member<SystemCapabilities>(nameof(SystemCapabilities.WorkloadOperations)).Optional(MayBeAbsent)
            .Member<SystemCapabilities>(nameof(SystemCapabilities.HostOperations)).Optional(MayBeAbsent)
            .Member<SystemCapabilities>(nameof(SystemCapabilities.AccountSelfService)).Optional(MayBeAbsent)
            .Member<SystemCapabilities>(nameof(SystemCapabilities.PersonalAccessTokens)).Optional(MayBeAbsent)
            .Member<SystemCapabilities>(nameof(SystemCapabilities.UserManagement)).Optional(MayBeAbsent)
            .Member<SystemCapabilities>(nameof(SystemCapabilities.SecretReveal)).Optional(MayBeAbsent)
            .Member<SystemCapabilities>(nameof(SystemCapabilities.DiagnosticLogs)).Optional(MayBeAbsent);

        area.Response<AlertListResponse>()
            .Response<AlertDeliveryResponse>()
            .Response<AlertsChangedEvent>()
            .Request<AlertSnoozeRequest>()
            .Request<AlertSilenceRequest>();

        area.Response<DiagnosticsLogResponse>();

        area.Response<RecoveryStatusResponse>()
            .Response<RecoveryPluginRow>()
            .Response<RecoveryPluginToggleResponse>()
            .Response<RecoveryLogEntry>()
            .Response<RecoveryRestartResponse>()
            .Request<RestartConfirmRequest>();
        area.Member<RecoveryReplicaStatus>(nameof(RecoveryReplicaStatus.SafeMode)).Optional(MayBeAbsent);

        area.Response<RepairFlowStartResponse>()
            .Response<RepairFlowSubmitResponse>()
            .Request<RepairFlowSubmitRequest>();

        area.Response<OnboardingStatusResponse>()
            .Response<CompleteOnboardingResponse>()
            .Response<DemoContentPreflightResponse>()
            .Request<CompleteOnboardingRequest>()
            .Rename(typeof(DemoContentSeedStates), "DemoContentSeedState");
        area.Member<DemoContentSeedStatusResponse>(nameof(DemoContentSeedStatusResponse.State)).Constants(typeof(DemoContentSeedStates))
            .Member<OnboardingStatusResponse>(nameof(OnboardingStatusResponse.HomeAlreadyConfigured)).Default(false, MayBeAbsent)
            .Member<DemoContentSeedStatusResponse>(nameof(DemoContentSeedStatusResponse.Outcome)).Optional(MayBeAbsent)
            .Member<DemoContentSeedStatusResponse>(nameof(DemoContentSeedStatusResponse.Detail)).Optional(MayBeAbsent)
            .Member<DemoContentSeedStatusResponse>(nameof(DemoContentSeedStatusResponse.DeviceCount)).Default(0, MayBeAbsent)
            .Member<DemoContentPreflightResponse>(nameof(DemoContentPreflightResponse.Reason)).Optional(MayBeAbsent)
            .Member<CompleteOnboardingResponse>(nameof(CompleteOnboardingResponse.DemoSeed)).Optional(MayBeAbsent);
    }
}
