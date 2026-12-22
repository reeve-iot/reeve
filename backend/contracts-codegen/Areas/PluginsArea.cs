using Reeve.Contracts;
using Reeve.ContractsCodegen.Zod;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class PluginsArea : ContractArea
{
    private const string MayBeAbsent = "the backend does not always write it";

    public override string Name => "plugins";

    public override void Define(AreaBuilder area)
    {
        DefinePlugins(area);
        DefineRepositories(area);
        DefineMarketplace(area);
        DefineIntegrations(area);
        DefineMatterBridge(area);
        DefineMediaPlane(area);
        DefineEgress(area);
        DefineDiscovery(area);
    }

    private static void DefinePlugins(AreaBuilder area)
    {
        area.Response<PluginTypeResponse>()
            .Response<PluginConfigFieldResponse>()
            .Response<PluginConfigFieldOptionResponse>()
            .Response<PluginInstanceResponse>()
            .Response<PluginViewResponse>()
            .Response<PluginNavEntryResponse>()
            .Response<PluginReloadPreviewResponse>()
            .Response<PluginReloadResponse>()
            .Response<PluginDiagnosticsIframeAllowlistResponse>()
            .Response<PluginUninstallResponse>()
            .Response<PluginReplicaOutcomesResponse>()
            .Response<PluginPoolResponse>()
            .Request<PluginPoolDeployRequest>()
            .Request<PluginPoolUpdateRequest>()
            .Response<PluginPoolSpreadResponse>()
            .Response<PluginPoolDetailsResponse>()
            .Response<PluginPoolReplicaResponse>()
            .Response<PluginPoolDetailInstanceResponse>()
            .Request<CreatePluginInstanceRequest>()
            .Request<UpdatePluginInstanceRequest>()
            .Request<SetPluginInstanceEnabledRequest>();

        area.Member<PluginConfigFieldResponse>(nameof(PluginConfigFieldResponse.Options)).Optional(MayBeAbsent)
            .Member<PluginTypeResponse>(nameof(PluginTypeResponse.SupportsConfigFlow)).Default(false, MayBeAbsent)
            .Member<PluginTypeResponse>(nameof(PluginTypeResponse.Verified)).Default(false, MayBeAbsent)
            .Member<PluginTypeResponse>(nameof(PluginTypeResponse.RequestedPermissions)).DefaultEmpty(MayBeAbsent)
            .Member<PluginTypeResponse>(nameof(PluginTypeResponse.RequestedDeviceTypes)).DefaultEmpty(MayBeAbsent)
            .Member<PluginTypeResponse>(nameof(PluginTypeResponse.RequestedHosts)).DefaultEmpty(MayBeAbsent)
            .Member<PluginTypeResponse>(nameof(PluginTypeResponse.PoolId)).Default(null, MayBeAbsent)
            .Member<PluginTypeResponse>(nameof(PluginTypeResponse.RunsInPool)).Default(false, MayBeAbsent)
            .Member<PluginTypeResponse>(nameof(PluginTypeResponse.RequiresConsent))
                .Default(true, "a backend that does not write it still gets the consent screen; skipping it is the unsafe reading");

        area.Member<PluginReloadPreviewResponse>(nameof(PluginReloadPreviewResponse.BuildKnown))
                .Default(true, "a backend that does not write it reads the runtime of the replica that served the request, as before");

        area.Member<PluginPoolResponse>(nameof(PluginPoolResponse.Types)).DefaultEmpty(MayBeAbsent)
            .Member<PluginPoolResponse>(nameof(PluginPoolResponse.RequiredProcesses)).Default(1, MayBeAbsent)
            .Member<PluginPoolResponse>(nameof(PluginPoolResponse.IsDefault)).Default(false, MayBeAbsent)
            .Member<PluginPoolResponse>(nameof(PluginPoolResponse.ApplicationId)).Default(null, MayBeAbsent)
            .Member<PluginPoolResponse>(nameof(PluginPoolResponse.Replicas)).Default(1, MayBeAbsent)
            .Member<PluginPoolResponse>(nameof(PluginPoolResponse.ActiveReplicas)).Default(null, MayBeAbsent);

        area.Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.SignatureStatus)).Default(0, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.LoadedAssemblySha256)).Optional(MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.PendingAssemblySha256)).Optional(MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.UpdateAvailable)).Default(false, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.InstanceActions)).DefaultEmpty(MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.RequiresRestart)).Default(false, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.RestartReason)).Optional(MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.Views)).DefaultEmpty(MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.ManifestJson)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.InstalledVersion)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.HealthReplicaId)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.HostUpgradeReason)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.ArtifactRejectedReason)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.ReplicaId)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.WaitingForSecret)).Default(false, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.SecretWaitReason)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.ReplicaHealthStatus)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.ReplicaHealthMessage)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.ReportedAtUtc)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.DeletingSinceUtc)).Default(null, MayBeAbsent)
            .Member<PluginInstanceResponse>(nameof(PluginInstanceResponse.DeletionCause)).Default(null, MayBeAbsent)
            .Member<PluginReloadResponse>(nameof(PluginReloadResponse.ReloadCompletedAtUtc)).Default(null, MayBeAbsent)
            .Member<PluginInstanceActionDescriptor>(nameof(PluginInstanceActionDescriptor.SupportedDeviceTypes)).DefaultEmpty(MayBeAbsent)
            .Member<PluginInstanceActionDescriptor>(nameof(PluginInstanceActionDescriptor.ActionId)).Optional(MayBeAbsent)
            .Member<PluginInstanceActionDescriptor>(nameof(PluginInstanceActionDescriptor.RequiredClientCapability)).Optional(MayBeAbsent)
            .Member<PluginInstanceConfigHostDto>(nameof(PluginInstanceConfigHostDto.Port)).Optional(MayBeAbsent)
            .Member<PluginNavEntryResponse>(nameof(PluginNavEntryResponse.Icon)).Optional(MayBeAbsent)
            .Member<PluginViewResponse>(nameof(PluginViewResponse.Label)).Optional(MayBeAbsent)
            .Member<PluginViewResponse>(nameof(PluginViewResponse.Content)).Optional(MayBeAbsent)
            .Member<PluginDiagnosticsIframeAllowlistResponse>(nameof(PluginDiagnosticsIframeAllowlistResponse.InstanceIds)).DefaultEmpty(MayBeAbsent)
            .Member<PluginUninstallResponse>(nameof(PluginUninstallResponse.Reason)).Optional(MayBeAbsent)
            .Member<PluginReplicaOutcomeResponse>(nameof(PluginReplicaOutcomeResponse.Update)).Default(null, MayBeAbsent)
            .Member<PluginReplicaOutcomeResponse>(nameof(PluginReplicaOutcomeResponse.Uninstall)).Default(null, MayBeAbsent)
            .Member<PluginReplicaOutcomesResponse>(nameof(PluginReplicaOutcomesResponse.CensusFault)).Default(null, MayBeAbsent);
    }

    private static void DefineRepositories(AreaBuilder area)
    {
        area.Response<PluginRepositoryDto>()
            .Response<TrustedSigningKeyDto>()
            .Response<PluginRepositoryReleaseDto>()
            .Response<InstallPluginFromRepositoryResponse>()
            .Response<PluginPermissionsResponse>()
            .Response<RepositoryCredentialDto>()
            .Request<SetPluginRepositorySigningKeyRequest>()
            .Request<TrustSigningKeyRequest>()
            .Request<AddPluginRepositoryRequest>()
            .Request<InstallPluginFromRepositoryRequest>()
            .Request<UpdatePluginPermissionsRequest>()
            .Request<CreateRepositoryCredentialRequest>();

        area.Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.PublicKeyMlDsa65)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.SignedByIdentifier)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.CredentialId)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.OwnerIndexId)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.ProposedPublicKeyMlDsa65)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.ProposedSignedByIdentifier)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.ProposedByIndexId)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.ProposedAtUtc)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.SigningKeyState)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.PublicKeyFingerprint)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.ProposedPublicKeyFingerprint)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.ProposedPublicKeyIsTrusted)).Optional(MayBeAbsent)
            .Member<PluginRepositoryDto>(nameof(PluginRepositoryDto.ActiveTrustedKeyCount)).Optional(MayBeAbsent)
            .Member<TrustedSigningKeyDto>(nameof(TrustedSigningKeyDto.RevokedAtUtc)).Optional(MayBeAbsent)
            .Member<TrustedSigningKeyDto>(nameof(TrustedSigningKeyDto.RevokedByUserId)).Optional(MayBeAbsent)
            .Member<InstallPluginFromRepositoryResponse>(nameof(InstallPluginFromRepositoryResponse.RequiresRestart)).Optional(MayBeAbsent)
            .Member<InstallPluginFromRepositoryResponse>(nameof(InstallPluginFromRepositoryResponse.WorkloadUpdateIntentId)).Optional(MayBeAbsent)
            .Member<InstallPluginFromRepositoryResponse>(nameof(InstallPluginFromRepositoryResponse.HostUpgradeReason)).Optional(MayBeAbsent)
            .Member<InstallPluginFromRepositoryResponse>(nameof(InstallPluginFromRepositoryResponse.ArtifactRejectedReason)).Optional(MayBeAbsent)
            .Member<PluginUpdateAnomalyDto>(nameof(PluginUpdateAnomalyDto.Previous)).Optional(MayBeAbsent)
            .Member<PluginUpdateAnomalyDto>(nameof(PluginUpdateAnomalyDto.Candidate)).Optional(MayBeAbsent);
    }

    private static void DefineMarketplace(AreaBuilder area)
    {
        area.Response<PluginMarketplaceSearchResponse>()
            .Response<PluginMarketplaceDetailDto>()
            .Response<AutoUpdateSubscriptionDto>()
            .Request<SetAutoUpdateModeRequest>()
            .Request<ResolveParkedAutoUpdateRequest>();

        area.Member<PluginMarketplaceItemDto>(nameof(PluginMarketplaceItemDto.Origin)).Optional(MayBeAbsent)
            .Member<PluginMarketplaceItemDto>(nameof(PluginMarketplaceItemDto.Yanked)).Optional(MayBeAbsent)
            .Member<PluginMarketplaceItemDto>(nameof(PluginMarketplaceItemDto.Deployment)).Optional(MayBeAbsent)
            .Member<PluginMarketplaceItemDto>(nameof(PluginMarketplaceItemDto.InstalledVersion)).Optional(MayBeAbsent)
            .Member<PluginMarketplaceDetailDto>(nameof(PluginMarketplaceDetailDto.InstalledVersion)).Optional(MayBeAbsent)
            .Member<PluginMarketplaceDetailDto>(nameof(PluginMarketplaceDetailDto.Deployment)).Optional(MayBeAbsent)
            .Member<PluginMarketplaceItemDto>(nameof(PluginMarketplaceItemDto.InstalledFromRepositoryId)).Optional(MayBeAbsent)
            .Member<PluginMarketplaceDetailDto>(nameof(PluginMarketplaceDetailDto.InstalledFrom)).Optional(MayBeAbsent)
            .Member<AutoUpdateSubscriptionDto>(nameof(AutoUpdateSubscriptionDto.PendingApprovalVersion)).Optional(MayBeAbsent)
            .Member<AutoUpdateSubscriptionDto>(nameof(AutoUpdateSubscriptionDto.PendingApprovalAnomalies)).Optional(MayBeAbsent)
            .Member<AutoUpdateSubscriptionDto>(nameof(AutoUpdateSubscriptionDto.PendingApprovalDetectedUtc)).Optional(MayBeAbsent);
    }

    private static void DefineIntegrations(AreaBuilder area)
    {
        area.Response<IntegrationsResponse>()
            .Response<IntegrationHealthResponse>()
            .Response<IntegrationResyncResponse>()
            .Response<TestNotificationResponse>()
            .Request<UpdateOidcSettingsRequest>()
            .Request<TestNotificationRequest>();

        area.Member<OidcProviderConfigurationResponse>(nameof(OidcProviderConfigurationResponse.ClientSecretManagedByDeployment)).Default(false, MayBeAbsent)
            .Member<OidcProviderConfigurationResponse>(nameof(OidcProviderConfigurationResponse.TrustEmailForLinking)).Default(false, MayBeAbsent)
            .Member<OidcProviderConfigurationResponse>(nameof(OidcProviderConfigurationResponse.SkipTwoFactor)).Default(false, MayBeAbsent);
    }

    private static void DefineMatterBridge(AreaBuilder area)
    {
        area.Response<MatterBridgeStatusResponse>()
            .Response<MatterBridgeIdentityResponse>()
            .Response<MatterBridgeDevicesResponse>()
            .Response<MatterBridgeScenesResponse>()
            .Request<UpdateMatterBridgeConfigRequest>()
            .Request<UpdateMatterBridgeIdentityRequest>()
            .Request<UpdateMatterBridgeDeviceExposureRequest>()
            .Request<UpdateMatterBridgeSceneExposureRequest>()
            .Request<UpdateMatterBridgeDeviceNameRequest>()
            .Request<UpdateMatterBridgeDeviceOnOffKindRequest>();

        area.Member<MatterBridgeExposableDevice>(nameof(MatterBridgeExposableDevice.ExportedName)).Default(null, MayBeAbsent)
            .Member<MatterBridgeExposableDevice>(nameof(MatterBridgeExposableDevice.OnOffKind)).Default(null, MayBeAbsent)
            .Member<MatterBridgeExposableDevice>(nameof(MatterBridgeExposableDevice.AutoOnOffKind)).Default(null, MayBeAbsent)
            .Member<MatterBridgeExposableDevice>(nameof(MatterBridgeExposableDevice.AutoFollowsShowsAs)).Default(false, MayBeAbsent)
            .Member<MatterBridgeExposableDevice>(nameof(MatterBridgeExposableDevice.PendingAutoOnOffKind)).Default(null, MayBeAbsent);
    }

    private static void DefineMediaPlane(AreaBuilder area)
    {
        area.Response<MediaPlaneStatusResponse>()
            .Response<MediaPlaneViewerStatsResponse>()
            .Response<MediaPlaneCamerasResponse>()
            .Response<MediaPlaneHardwareResponse>()
            .Request<UpdateMediaPlaneSwitchesRequest>();
    }

    private static void DefineEgress(AreaBuilder area)
    {
        area.Response<EgressAllowlistEntryResponse>()
            .Response<PaginatedBlockedEgressResponse>()
            .Request<CreateEgressAllowlistRequest>()
            .Request<UpdateEgressAllowlistEntryRequest>()
            .Request<UnblockEgressRequest>()
            .Request<BlockedEgressFilter>();
    }

    private static void DefineDiscovery(AreaBuilder area)
    {
        area.Response<DiscoveryCandidateResponse>()
            .Response<DiscoveryScanResponse>();

        area.Member<DiscoveryCandidateResponse>(nameof(DiscoveryCandidateResponse.PrefillConfig)).Optional(MayBeAbsent);
    }
}
