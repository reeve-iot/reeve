using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public sealed record IntegrationSummaryResponse(
    string Kind,
    string HealthStatus,
    DateTimeOffset? LastSuccessfulCheckAtUtc,
    string? Message);

public sealed record OidcProviderConfigurationResponse(
    Guid Id,
    string Name,
    string Issuer,
    string MetadataAddress,
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string ClientId,
    string Scope,
    string CallbackPath,
    bool AutoProvisionUsers,
    bool HasClientSecret,
    bool UseIdpRoles,
    string? RolesClaimName)
{
    /// <summary>Opt-in: treat the provider's <c>email</c> claim as authoritative when linking an OIDC identity to an
    /// existing account.</summary>
    public bool TrustEmailForLinking { get; init; }

    /// <summary>Opt-in: a sign-in through this provider skips every second factor (TOTP and passkeys alike), for
    /// an IdP that already enforces MFA itself.</summary>
    public bool SkipTwoFactor { get; init; }

    public bool ClientSecretManagedByDeployment { get; init; }
}

public sealed record OidcProviderConfigurationRequest(
    Guid? Id,
    [StringLength(200)] [NoControlCharacters] string Name,
    [StringLength(2048)] [NoControlCharacters] string Issuer,
    [StringLength(2048)] [NoControlCharacters] string? MetadataAddress,
    [StringLength(2048)] [NoControlCharacters] string AuthorizationEndpoint,
    [StringLength(2048)] [NoControlCharacters] string TokenEndpoint,
    [StringLength(256)] [NoControlCharacters] string ClientId,
    [StringLength(512)] string? ClientSecret,
    [StringLength(256)] [NoControlCharacters] string Scope,
    [StringLength(2048)] [NoControlCharacters] string? CallbackPath,
    bool AutoProvisionUsers,
    bool UseIdpRoles,
    [StringLength(256)] [NoControlCharacters] string? RolesClaimName)
{
    /// <summary>Opt-in: trust this provider's <c>email</c> claim for account linking (see
    /// <see cref="OidcProviderConfigurationResponse.TrustEmailForLinking"/>); omitted from a request body leaves it off.</summary>
    public bool TrustEmailForLinking { get; init; }

    /// <summary>Opt-in: skip Reeve's own second-factor challenge for sign-ins through this provider; omitted
    /// from a request body leaves second-factor enforcement on.</summary>
    public bool SkipTwoFactor { get; init; }
}

public sealed record OidcSettingsResponse(
    bool Enabled,
    bool DisableLocalLogin,
    IReadOnlyCollection<OidcProviderConfigurationResponse> Providers)
{
    /// <summary>Whether an administrator has an identity linked to a stored provider's issuer, the condition
    /// under which standard login may be disabled.</summary>
    public bool AdministratorHasLinkedIdentity { get; init; }
}

public sealed record UpdateOidcSettingsRequest(
    bool Enabled,
    bool DisableLocalLogin,
    IReadOnlyCollection<OidcProviderConfigurationRequest> Providers);

public sealed record IntegrationsResponse(
    IReadOnlyCollection<IntegrationSummaryResponse> Statuses,
    OidcSettingsResponse Oidc);

public sealed record IntegrationHealthResponse(IReadOnlyCollection<IntegrationSummaryResponse> Statuses);

public sealed record IntegrationResyncResponse(DateTimeOffset AcceptedAtUtc, string Status);

public sealed record OidcProviderDescriptorResponse(Guid Id, string Name, string Issuer, string AuthorizationEndpoint, string Scope);

/// <summary>Leaner OIDC provider descriptor for the anonymous login-options/providers endpoints — exposes only
/// <c>Id</c> and <c>Name</c> so the issuer URL and authorization endpoint stay undisclosed to unauthenticated callers.</summary>
public sealed record OidcProviderSummaryResponse(Guid Id, string Name);

public sealed record OidcCallbackQuery(
    string State,
    string? Code,
    string? Error,
    string? ErrorDescription);

public sealed record TestNotificationRequest(
    [StringLength(200)] [NoControlCharacters] string Title,
    [StringLength(2000)] [NoControlCharacters(AllowLineBreaks = true)] string Message,
    [StringLength(256)] [NoControlCharacters] string? Level = "info");

public sealed record TestNotificationChannelResult(
    string ChannelName,
    bool Success,
    string? ErrorMessage);

public sealed record TestNotificationResponse(
    IReadOnlyCollection<TestNotificationChannelResult> Results);

/// <summary>The bridge's stored host config + master enable flag. No broker config — the bridge speaks a
/// single WS session plane, and its transport (gateway URL + token) is sidecar env, not host settings.</summary>
public sealed record MatterBridgeConfigResponse(
    bool Enabled,
    string InstanceId,
    Guid? BridgeIdentityId,
    int VendorId,
    int ProductId,
    string? FabricLabel,
    bool ExposeCoordinators,
    int CommandTimeoutMs);

/// <summary>The last-seen commissioning snapshot. QR and manual code are present only while a window is open; null/false otherwise.</summary>
public sealed record MatterBridgeCommissioningStateResponse(
    bool Commissioned,
    bool WindowOpen,
    int VendorId,
    int ProductId,
    string? WindowKind,
    string? QrCodePayload,
    string? ManualPairingCode,
    string? WindowExpiresAtUtc);

/// <summary>One joined Matter fabric with a best-effort ecosystem label derived from the root VID.</summary>
public sealed record MatterBridgeFabricResponse(
    int FabricIndex,
    int RootVendorId,
    string? EcosystemName,
    string NodeId,
    string? Label);

/// <summary>One pre-flight item. <paramref name="Status"/> is pass/fail/manual; <paramref name="Category"/> is
/// "check" (backend-evaluated, can fail) or "deployment" (operator/sidecar-owned, guidance only, never a backend fail).</summary>
public sealed record MatterBridgePreflightItem(
    string Key,
    string Title,
    string Status,
    string? Detail,
    string Category);

/// <summary>The Overview-panel status payload: aggregates config, enable state, commissioning, bridge
/// health and the networking pre-flight.</summary>
public sealed record MatterBridgeStatusResponse(
    MatterBridgeConfigResponse Config,
    string HealthStatus,
    string? HealthMessage,
    DateTimeOffset? LastSuccessfulCheckAtUtc,
    MatterBridgeCommissioningStateResponse? Commissioning,
    IReadOnlyCollection<MatterBridgeFabricResponse> Fabrics,
    IReadOnlyCollection<MatterBridgePreflightItem> Preflight);

/// <summary>PUT body for enable/disable + host config. No broker fields — the bridge speaks a single WS session plane.</summary>
public sealed record UpdateMatterBridgeConfigRequest(
    bool Enabled,
    [StringLength(128)] [NoControlCharacters] string? InstanceId,
    Guid? BridgeIdentityId,
    [Range(0, 0xFFFF)] int? VendorId,
    [Range(0, 0xFFFF)] int? ProductId,
    [StringLength(64)] [NoControlCharacters] string? FabricLabel,
    bool ExposeCoordinators,
    [Range(100, 60000)] int? CommandTimeoutMs);

/// <summary>One household user that may be selected as the bridge identity.</summary>
public sealed record MatterBridgeIdentityCandidate(
    Guid UserId,
    string UserName,
    string DisplayName,
    bool IsBuiltInAdministrator);

/// <summary>GET of the BridgeIdentityId selection screen: candidate identities, the currently selected id
/// (default = primary admin when unset), and the accepted-security-consequence text that must be displayed.</summary>
public sealed record MatterBridgeIdentityResponse(
    Guid? SelectedBridgeIdentityId,
    Guid DefaultBridgeIdentityId,
    string SecurityConsequence,
    IReadOnlyCollection<MatterBridgeIdentityCandidate> Candidates);

/// <summary>PUT body to change the BridgeIdentityId.</summary>
public sealed record UpdateMatterBridgeIdentityRequest(Guid BridgeIdentityId);

/// <summary>One eligible device on the bridge Devices screen: visible to BridgeIdentityId and an eligible
/// type, carrying its current global <c>isExposed</c> flag.</summary>
public sealed record MatterBridgeExposableDevice(
    Guid LogicalDeviceId,
    string FriendlyName,
    string DeviceType,
    string? RoomName,
    bool IsExposed,
    bool IsCoordinator,
    string? ExportedName = null,
    string? OnOffKind = null)
{
    public string? AutoOnOffKind { get; init; }

    public bool AutoFollowsShowsAs { get; init; }

    public string? PendingAutoOnOffKind { get; init; }
}

/// <summary>GET of the Devices screen.</summary>
public sealed record MatterBridgeDevicesResponse(
    bool ExposeAllCoordinators,
    IReadOnlyCollection<MatterBridgeExposableDevice> Devices);

/// <summary>PUT body to toggle one device's <c>isExposed</c> flag (the shared per-device jsonb key).
/// For a Coordinator this is the per-device opt-in.</summary>
public sealed record UpdateMatterBridgeDeviceExposureRequest(bool IsExposed);

/// <summary>One scene on the bridge Scenes screen with its export flag; a scene with no stored choice is not exported.</summary>
public sealed record MatterBridgeExposableScene(
    Guid SceneId,
    string Name,
    bool IsEnabled,
    bool IsExposed);

/// <summary>GET of scenes on the Scenes screen.</summary>
public sealed record MatterBridgeScenesResponse(
    IReadOnlyCollection<MatterBridgeExposableScene> Scenes);

public sealed record UpdateMatterBridgeSceneExposureRequest(bool IsExposed);

/// <summary>PUT body to set a device's exported name (what the paired ecosystem calls it); null/blank clears it.
/// Its own endpoint, not a field on the exposure PUT, so a toggle can never silently wipe a name the operator set.</summary>
public sealed record UpdateMatterBridgeDeviceNameRequest(
    [StringLength(200)] [NoControlCharacters] string? ExportedName);

/// <summary>PUT body to set a Switch's or Outlet's Matter device type: "light", "plug" or "switch"; null/blank restores the
/// type's default. Its own endpoint so an exposure toggle or a rename can never wipe it.</summary>
public sealed record UpdateMatterBridgeDeviceOnOffKindRequest(
    [StringLength(16)] string? OnOffKind);

/// <summary>POST body to open a commissioning window. No args today — the sidecar opens a fresh ECM and
/// replies with the QR/manual code on commissioning/state.</summary>
public sealed record OpenMatterBridgeCommissioningRequest();

/// <summary>The errorCode an unconfirmed or refused Matter-bridge commissioning command carries.</summary>
public static class MatterBridgeErrorCodes
{
    public const string LinkBusy = "MATTER_BRIDGE_LINK_BUSY";
    public const string Unconfirmed = "MATTER_BRIDGE_UNCONFIRMED";
}
