using Reeve.Contracts;
using Reeve.ContractsCodegen.Zod;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class IdentityArea : ContractArea
{
    private const string MayBeAbsent = "the backend does not always write it";
    private const string OmittedFromBodies = "bodies and fixtures may omit it; the value is then the C# default";

    public override string Name => "identity";

    public override void Define(AreaBuilder area)
    {
        DefineAuth(area);
        DefineTwoFactor(area);
        DefineClientConfig(area);
        DefinePersonalAccessTokens(area);
        DefineSecrets(area);
        DefineAdministration(area);
        DefineObjectStorage(area);
    }

    private static void DefineAuth(AreaBuilder area)
    {
        area.Response<CurrentUserResponse>()
            .Response<LoginClientResponse>()
            .Response<LoginOptionsResponse>()
            .Response<OidcProviderSummaryResponse>()
            .Response<OidcChallengeClientResponse>()
            .Response<OidcNativeRedirectResponse>()
            .Response<OidcCallbackResponse>()
            .Response<EffectiveDeviceAccessResponse>()
            .Rename<CurrentUserResponse>("CurrentUser")
            .Rename<LoginClientResponse>("LoginResponse")
            .Rename<LoginOptionsResponse>("LoginOptions")
            .Rename<OidcChallengeClientResponse>("OidcChallengeResponse")
            .Rename<OidcCallbackResponse>("OidcCallbackSession")
            .Rename<EffectiveDeviceAccessResponse>("EffectiveDeviceAccess");

        area.Member<CurrentUserResponse>(nameof(CurrentUserResponse.Features)).Optional(MayBeAbsent)
            .Member<LoginClientResponse>(nameof(LoginClientResponse.Requires2Fa)).Default(false, MayBeAbsent)
            .Member<LoginClientResponse>(nameof(LoginClientResponse.ChallengeToken)).Optional(MayBeAbsent)
            .Member<LoginClientResponse>(nameof(LoginClientResponse.AvailableMethods)).Optional(MayBeAbsent)
            .Member<LoginClientResponse>(nameof(LoginClientResponse.LowBackupCodes)).Default(false, MayBeAbsent)
            .Member<EffectiveDeviceAccessResponse>(nameof(EffectiveDeviceAccessResponse.OverrideMode)).Default(null, MayBeAbsent)
            .Member<EffectiveDeviceAccessResponse>(nameof(EffectiveDeviceAccessResponse.IsTimeRestricted)).Default(false, OmittedFromBodies)
            .Member<EffectiveDeviceAccessResponse>(nameof(EffectiveDeviceAccessResponse.IsWithinAllowedWindow)).Default(true, OmittedFromBodies);
    }

    private static void DefineTwoFactor(AreaBuilder area)
    {
        area.Response<StepUpBeginResponse>()
            .Response<StepUpVerifyResponse>()
            .Response<StepUpProviderBeginResponse>()
            .Response<BackupCodeRegenerateResponse>()
            .Response<TotpEnrollClientResponse>()
            .Response<TotpStatusClientResponse>()
            .Response<WebAuthnCredentialResponse>()
            .Response<WebAuthnBeginEnrollmentResponse>()
            .Response<WebAuthnFinishEnrollmentResponse>()
            .Response<WebAuthnBeginAssertionResponse>()
            .Response<AdminClearWebAuthnResponse>()
            .Rename<TotpEnrollClientResponse>("TotpEnrollResponse")
            .Rename<TotpStatusClientResponse>("TotpStatusResponse");

        area.Member<StepUpBeginResponse>(nameof(StepUpBeginResponse.NoMethodsReason)).Optional(MayBeAbsent)
            .Member<TotpStatusClientResponse>(nameof(TotpStatusClientResponse.ConfirmedAt)).Optional(MayBeAbsent)
            .Member<TotpStatusClientResponse>(nameof(TotpStatusClientResponse.LastUsedAt)).Optional(MayBeAbsent)
            .Member<TotpStatusClientResponse>(nameof(TotpStatusClientResponse.TwoFactorEnabled)).Default(false, MayBeAbsent)
            .Member<TotpStatusClientResponse>(nameof(TotpStatusClientResponse.ActivePasskeys)).Default(0, MayBeAbsent)
            .Member<TotpStatusClientResponse>(nameof(TotpStatusClientResponse.HasPassword)).Default(true, MayBeAbsent)
            .Member<WebAuthnCredentialResponse>(nameof(WebAuthnCredentialResponse.LastUsedAt)).Optional(MayBeAbsent)
            .Member<WebAuthnCredentialResponse>(nameof(WebAuthnCredentialResponse.AaGuid)).Optional(MayBeAbsent)
            .Member<WebAuthnFinishEnrollmentResponse>(nameof(WebAuthnFinishEnrollmentResponse.LastUsedAt)).Optional(MayBeAbsent)
            .Member<WebAuthnFinishEnrollmentResponse>(nameof(WebAuthnFinishEnrollmentResponse.AaGuid)).Optional(MayBeAbsent)
            .Member<WebAuthnFinishEnrollmentResponse>(nameof(WebAuthnFinishEnrollmentResponse.BackupCodes)).DefaultEmpty(MayBeAbsent);
    }

    private static void DefineClientConfig(AreaBuilder area)
    {
        area.Response<ClientConfigResponse>()
            .Response<ClientFeatureFlags>()
            .Rename<FrontendErrorReportingResponse>("FrontendErrorReporting");

        area.Member<ClientConfigResponse>(nameof(ClientConfigResponse.ErrorReporting)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.MatterBridge)).Default(false, MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.BabyMonitor)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.ManagedFeatures)).DefaultEmpty(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.CSharpScripting)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.PluginInstall)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.PrivilegedInstall)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.CustomRepositories)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.WorkloadOperations)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.HostOperations)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.AccountSelfService)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.PersonalAccessTokens)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.UserManagement)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.SecretReveal)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.DiagnosticLogs)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.MatterPairing)).Optional(MayBeAbsent)
            .Member<ClientFeatureFlags>(nameof(ClientFeatureFlags.AuditLog)).Optional(MayBeAbsent);
    }

    private static void DefinePersonalAccessTokens(AreaBuilder area)
    {
        area.Response<PersonalAccessTokenResponse>()
            .Response<CreatePersonalAccessTokenResponse>()
            .Response<AdminRevokeAllTokensResponse>()
            .Request<CreatePersonalAccessTokenRequest>()
            .Rename<PersonalAccessTokenResponse>("PersonalAccessToken")
            .Rename<PatScopePayload>("PatScope")
            .Rename<PatDeviceFilterPayload>("PatDeviceFilter")
            .Rename(typeof(PatDeviceFilterModes), "PatDeviceFilterMode");

        area.Member<PatDeviceFilterPayload>(nameof(PatDeviceFilterPayload.Mode)).Constants(typeof(PatDeviceFilterModes))
            .Member<PatDeviceFilterPayload>(nameof(PatDeviceFilterPayload.GroupIds)).Optional(MayBeAbsent)
            .Member<PatDeviceFilterPayload>(nameof(PatDeviceFilterPayload.DeviceIds)).Optional(MayBeAbsent)
            .Member<PersonalAccessTokenResponse>(nameof(PersonalAccessTokenResponse.Scopes)).Optional(MayBeAbsent)
            .Member<PersonalAccessTokenResponse>(nameof(PersonalAccessTokenResponse.IpAllowlist)).Optional(MayBeAbsent)
            .Member<PersonalAccessTokenResponse>(nameof(PersonalAccessTokenResponse.Notes)).Optional(MayBeAbsent)
            .Member<CreatePersonalAccessTokenResponse>(nameof(CreatePersonalAccessTokenResponse.Scopes)).Optional(MayBeAbsent)
            .Member<CreatePersonalAccessTokenResponse>(nameof(CreatePersonalAccessTokenResponse.IpAllowlist)).Optional(MayBeAbsent)
            .Member<CreatePersonalAccessTokenResponse>(nameof(CreatePersonalAccessTokenResponse.Notes)).Optional(MayBeAbsent)
            .Member<CreatePersonalAccessTokenResponse>(nameof(CreatePersonalAccessTokenResponse.Warnings)).Optional(MayBeAbsent);
    }

    private static void DefineSecrets(AreaBuilder area)
    {
        area.Response<SecretProvidersResponseDto>()
            .Response<SecretProviderPolicyDto>()
            .Request<SecretProviderTestRequestDto>()
            .Response<SecretProviderTestResponseDto>()
            .Response<StoredSecretInventoryItemDto>()
            .Request<StoredSecretRevealRequestDto>()
            .Response<StoredSecretRevealResponseDto>()
            .Request<StoredSecretBindRequestDto>()
            .Response<StoredSecretBindResponseDto>()
            .Rename(typeof(SecretProviderHealthStatuses), "SecretProviderHealthStatus")
            .Rename(typeof(StoredSecretLocationKinds), "StoredSecretLocationKind")
            .Rename(typeof(StoredSecretStatuses), "StoredSecretStatus")
            .Rename(typeof(StoredSecretBindOutcomes), "StoredSecretBindOutcome");

        area.Member<SecretProviderDto>(nameof(SecretProviderDto.HealthStatus)).Constants(typeof(SecretProviderHealthStatuses))
            .Member<StoredSecretLocationDto>(nameof(StoredSecretLocationDto.Kind)).Constants(typeof(StoredSecretLocationKinds))
            .Member<StoredSecretInventoryItemDto>(nameof(StoredSecretInventoryItemDto.Status)).Constants(typeof(StoredSecretStatuses))
            .Member<StoredSecretBindResponseDto>(nameof(StoredSecretBindResponseDto.Outcome)).Constants(typeof(StoredSecretBindOutcomes));

        area.Member<SecretProviderDto>(nameof(SecretProviderDto.Address)).Optional(MayBeAbsent)
            .Member<SecretProviderDto>(nameof(SecretProviderDto.KvMount)).Optional(MayBeAbsent)
            .Member<SecretProviderDto>(nameof(SecretProviderDto.AuthMethod)).Optional(MayBeAbsent)
            .Member<SecretProviderDto>(nameof(SecretProviderDto.AuthRole)).Optional(MayBeAbsent)
            .Member<SecretProviderDto>(nameof(SecretProviderDto.AuthMountPath)).Optional(MayBeAbsent)
            .Member<SecretProviderDto>(nameof(SecretProviderDto.CaSource)).Optional(MayBeAbsent)
            .Member<SecretProviderDto>(nameof(SecretProviderDto.LastCheckedAt)).Optional(MayBeAbsent)
            .Member<SecretProviderDto>(nameof(SecretProviderDto.HealthStatus)).Optional(MayBeAbsent)
            .Member<SecretProviderDto>(nameof(SecretProviderDto.HealthReason)).Optional(MayBeAbsent)
            .Member<SecretProviderDto>(nameof(SecretProviderDto.NextRenewalAt)).Optional(MayBeAbsent)
            .Member<SecretProvidersResponseDto>(nameof(SecretProvidersResponseDto.UnresolvedReferenceCount)).Optional(MayBeAbsent)
            .Member<SecretProvidersResponseDto>(nameof(SecretProvidersResponseDto.UnresolvedReferencesAsOf)).Optional(MayBeAbsent)
            .Member<StoredSecretInventoryItemDto>(nameof(StoredSecretInventoryItemDto.PluginTypeId)).Optional(MayBeAbsent)
            .Member<StoredSecretInventoryItemDto>(nameof(StoredSecretInventoryItemDto.WorkloadId)).Optional(MayBeAbsent);
    }

    private static void DefineAdministration(AreaBuilder area)
    {
        area.Response<AdminUserResponse>()
            .Response<AdminSignInMethodsResponse>()
            .Response<AdminRoleResponse>()
            .Response<PermissionResponse>()
            .Response<UserDeviceAccessResponse>()
            .Response<UserSceneAccessResponse>()
            .Response<PaginatedAuditEntriesResponse>()
            .Response<AuditFacetsResponse>()
            .Request<AuditLogFilter>()
            .Request<AuditFacetsFilter>()
            .Request<PaginationOptions>()
            .Rename<AdminUserResponse>("AdminUser")
            .Rename<ExternalIdentityLinkResponse>("ExternalIdentityLink")
            .Rename<AdminSignInMethodsResponse>("AdminSignInMethods")
            .Rename<UsableSignInLinkResponse>("UsableSignInLink")
            .Rename<AdminRoleResponse>("AdminRole")
            .Rename<PermissionResponse>("Permission")
            .Rename<UserDeviceAccessResponse>("UserDeviceAccess")
            .Rename<DeviceAccessTimeWindowResponse>("DeviceAccessTimeWindow")
            .Rename<UserSceneAccessResponse>("UserSceneAccess")
            .Rename<SceneAccessTimeWindowResponse>("SceneAccessTimeWindow")
            .Rename<PaginatedAuditEntriesResponse>("PaginatedAuditEntries")
            .Rename<AuditEntryResponse>("AuditEntry")
            .Rename<AuditFacetsResponse>("AuditFacets");

        area.Member<UserDeviceAccessResponse>(nameof(UserDeviceAccessResponse.TimeWindows)).Optional(MayBeAbsent)
            .Member<UserSceneAccessResponse>(nameof(UserSceneAccessResponse.TimeWindows)).Optional(MayBeAbsent)
            .Member<AuditEntryResponse>(nameof(AuditEntryResponse.UserDisplayName)).Optional(MayBeAbsent);
    }

    private static void DefineObjectStorage(AreaBuilder area)
    {
        area.Response<ObjectStorageBackendStateDto>()
            .Response<ObjectStorageMigrationStateDto>()
            .Response<SwitchBackendResult>()
            .Response<PurgeResult>()
            .Request<SwitchBackendRequest>()
            .Request<ObjectStorageProviderRequest>()
            .Rename<ObjectStorageProviderRequest>("SaveObjectStorageProviderRequest")
            .Rename(typeof(ObjectStorageProviderKinds), "ObjectStorageProviderKind")
            .Rename(typeof(ObjectStorageProviderOrigins), "ObjectStorageProviderOrigin");

        area.Member<ObjectStorageProviderDto>(nameof(ObjectStorageProviderDto.Kind)).Constants(typeof(ObjectStorageProviderKinds))
            .Member<ObjectStorageProviderDto>(nameof(ObjectStorageProviderDto.Origin)).Constants(typeof(ObjectStorageProviderOrigins));
    }
}
