using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.ManagedState;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Manual;
using WorkloadProviderProbeResult = Reeve.Contracts.Workloads.WorkloadProviderProbeResult;

namespace Reeve.Api.Controllers;

/// <summary>Global workload-orchestrator settings. Reading them and the gateway status accepts IntegrationsView or
/// IntegrationsManage, the gateway settings need IntegrationsManage; mutations (including
/// the probe, which can reach live infrastructure) need the more privileged WorkloadsApprove.</summary>
[ApiController]
[Route("api/integrations/workload-orchestrator")]
public sealed partial class WorkloadOrchestratorSettingsController(
    IWorkloadOrchestratorSettingsService settingsService,
    IWorkloadSessionDiagnosticsReader sessionDiagnosticsReader,
    IWorkloadSessionRegistry sessionRegistry,
    Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer consentEnforcer,
    IWorkloadGatewaySettingsReader gatewaySettings,
    IWorkloadOrchestratorSettingsWriter orchestratorSettingsWriter,
    IWorkloadOrchestratorSettingsRules settingsRules,
    IWorkloadManagedStateReader managedState,
    IFeatureConfig<WorkloadProvidersConfig> providersFeature,
    IFeatureConfig<WorkloadOrchestratorConfig> orchestratorFeature,
    GatewayBaseUrlBuilder gatewayBaseUrls,
    ManualGatewayProbe manualGatewayProbe,
    ILogger<WorkloadOrchestratorSettingsController> logger) : ReeveControllerBase
{
    private readonly IWorkloadOrchestratorSettingsService settingsService = settingsService;
    private readonly IWorkloadSessionDiagnosticsReader sessionDiagnosticsReader = sessionDiagnosticsReader;
    private readonly IWorkloadSessionRegistry sessionRegistry = sessionRegistry;

    /// <summary>Returns both records (secrets masked), the effective provider, and the provider catalog.</summary>
    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsView)]
    [ProducesResponseType<WorkloadSettingsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadSettingsResponse>> Get(CancellationToken cancellationToken) =>
        Ok(await ReadAsync(cancellationToken));

    /// <summary>Replaces one provider's entry, gateway URL included. An omitted or masked secret keeps the stored one,
    /// and an entry with no fields means defaults. The provider switch guard and the in-use rules judge the result.</summary>
    [HttpPut("providers/{provider}")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<WorkloadSettingsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<WorkloadSettingsRefusalResponse>(StatusCodes.Status409Conflict)]
    public Task<ActionResult<WorkloadSettingsResponse>> SaveProvider(
        WorkloadProviderId provider,
        [FromBody] JsonElement entry,
        CancellationToken cancellationToken)
    {
        providersFeature.EnsureWritable();
        return WriteAsync(() => orchestratorSettingsWriter.SaveProviderEntryAsync(provider, entry, cancellationToken), enforceConsent: true, cancellationToken);
    }

    /// <summary>Replaces the selected provider and the registry mirrors. The provider switch guard judges a change of provider: it is immediate or refused.</summary>
    [HttpPut("selection")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<WorkloadSettingsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<WorkloadSettingsRefusalResponse>(StatusCodes.Status409Conflict)]
    public Task<ActionResult<WorkloadSettingsResponse>> SaveSelection(
        [FromBody] WorkloadOrchestratorConfig selection,
        CancellationToken cancellationToken)
    {
        orchestratorFeature.EnsureWritable();
        return WriteAsync(() => orchestratorSettingsWriter.SaveSelectionAsync(selection, cancellationToken), enforceConsent: true, cancellationToken);
    }

    [HttpPut("reconciliation-paused")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<WorkloadSettingsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public Task<ActionResult<WorkloadSettingsResponse>> SetReconciliationPaused(
        [FromBody] WorkloadReconciliationPausedRequest request,
        CancellationToken cancellationToken) =>
        WriteAsync(
            async () =>
            {
                await orchestratorSettingsWriter.SetReconciliationPausedAsync(request.Paused, cancellationToken: cancellationToken);
                LogReconciliationPauseChanged(logger, request.Paused ? "paused" : "resumed");
            },
            enforceConsent: false,
            cancellationToken);

    private async Task<ActionResult<WorkloadSettingsResponse>> WriteAsync(
        Func<Task> write, bool enforceConsent, CancellationToken cancellationToken)
    {
        try
        {
            await write();
        }
        catch (WorkloadSettingsBlockedException ex)
        {
            return Conflict(new WorkloadSettingsRefusalResponse
            {
                Code = WorkloadSettingsRefusalResponse.ProviderSwitchBlocked,
                Message = ex.Message,
                CurrentProvider = ex.CurrentProvider.IsEmpty ? null : ex.CurrentProvider,
                RequestedProvider = ex.RequestedProvider.IsEmpty ? null : ex.RequestedProvider,
                BlockingInstances = ex.BlockingInstances,
            });
        }
        catch (WorkloadProviderNotDeclaredException ex)
        {
            return BadRequest(CreateProblemWithCode(StatusCodes.Status400BadRequest, WorkloadProviderNotDeclaredException.ErrorCode, ex.Message));
        }
        catch (WorkloadSettingsRefusedException ex)
        {
            return Conflict(new WorkloadSettingsRefusalResponse { Code = ex.Code, Message = ex.Message });
        }
        catch (WorkloadProviderInUseException ex)
        {
            return Conflict(new WorkloadSettingsRefusalResponse
            {
                Code = WorkloadSettingsRefusalResponse.ProviderInUse,
                Message = ex.Message,
                Entries =
                [
                    .. ex.Blocks.Select(block => new WorkloadProviderInUseEntry
                    {
                        Provider = block.Provider,
                        Reason = block.Reason,
                        Instances = block.Instances,
                        Volumes =
                        [
                            .. block.Volumes.Select(volume => new WorkloadBlockingVolume
                            {
                                Id = volume.Id,
                                PluginTypeId = volume.GroupId,
                                WorkloadId = volume.WorkloadId,
                                VolumeId = volume.VolumeId,
                            }),
                        ],
                    }),
                ],
            });
        }

        if (enforceConsent)
        {
            await EnforceConsentAsync(cancellationToken);
        }

        return Ok(await ReadAsync(cancellationToken));
    }

    private async Task<WorkloadSettingsResponse> ReadAsync(CancellationToken cancellationToken)
    {
        var library = await settingsService.GetAsync(cancellationToken);
        var providers = providersFeature.TryGet() ?? new WorkloadProvidersConfig();
        var orchestrator = orchestratorFeature.TryGet() ?? new WorkloadOrchestratorConfig();

        var response = new WorkloadSettingsResponse
        {
            EffectiveProvider = library.EffectiveProvider,
            AutoDetected = library.AutoDetected,
            Providers = NotOfferedWorkloadSurface.WithoutNotOfferedFeatures(library.Providers),
            WorkloadProviders = new WorkloadProvidersConfig
            {
                Providers = settingsRules.Mask(new WorkloadOrchestratorSettings { Providers = providers.Providers }).Providers,
            },
            WorkloadOrchestrator = orchestrator,
            ReconciliationPaused = library.Settings.ReconciliationPaused,
            Managed = await managedState.ReadAsync(cancellationToken),
        };
        return MayManageIntegrations || User.HasClaim(AuthenticationConstants.PermissionsClaim, PermissionCodes.WorkloadsApprove)
            ? response
            : response with { WorkloadProviders = null, WorkloadOrchestrator = null, Managed = null };
    }

    private async Task EnforceConsentAsync(CancellationToken cancellationToken)
    {
        try
        {
            await consentEnforcer.EnforceAllAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Enforcing workload consent after an orchestrator settings change failed.");
        }
    }

    /// <summary>The three gateway URLs the host resolves, as Reeve's row holds them.</summary>
    [HttpGet("gateway")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadGatewaySettingsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadGatewaySettingsDto>> GetGateway(CancellationToken cancellationToken)
    {
        var gateway = await gatewaySettings.ReadAsync(cancellationToken);
        return Ok(ToDto(gateway));
    }

    private static WorkloadGatewaySettingsDto ToDto(GatewaySettingsRow gateway) => new()
    {
        DockerGatewayUrl = gateway.DockerGatewayUrl,
        KubernetesGatewayUrl = gateway.KubernetesGatewayUrl,
        ManualExternalGatewayUrl = gateway.ManualExternalGatewayUrl,
    };

    /// <summary>Runs the provider capability probe for <paramref name="provider"/> (or the effective
    /// provider); when no probe is registered it returns 200 with <c>ProbeAvailable</c> = false, never 404/500.</summary>
    [HttpPost("test")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<WorkloadProviderProbeResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadProviderProbeResult>> Test(
        [FromQuery(Name = "provider")] WorkloadProviderId? provider,
        CancellationToken cancellationToken)
    {
        var result = await settingsService.TestAsync(provider, cancellationToken);
        var response = ToProbeResponse(result);
        if (result.Provider == ManualProvider.Id)
        {
            var gateway = await gatewaySettings.ReadAsync(cancellationToken);
            var manual = await manualGatewayProbe.ProbeAsync(gateway.ManualExternalGatewayUrl, cancellationToken);
            response = response with
            {
                ProbeAvailable = true,
                GatewayReachable = manual.GatewayReachable,
                WebSocketUpgradeSupported = manual.WebSocketUpgradeSupported,
                Warnings = manual.Warnings,
                Message = manual.Message,
            };
        }
        else if (result.Provider == DockerProvider.Id && result.Warnings is { } warnings)
        {
            var gateway = await gatewaySettings.ReadAsync(cancellationToken);
            var check = DockerGatewayUrlChecks.For(gatewayBaseUrls.BaseUrlFor(DockerProvider.Id, gateway));
            response = response with
            {
                Warnings = check.Passed ? warnings : [$"{check.Id}: {check.Message}", .. warnings],
            };
        }

        return Ok(response);
    }

    private static WorkloadProviderProbeResult ToProbeResponse(
        Reeve.Workloads.Abstractions.Contracts.WorkloadProviderProbeResult probe) => new()
    {
        Provider = probe.Provider,
        ProbeAvailable = probe.ProbeAvailable,
        Message = probe.Message,
        CanListNodes = probe.CanListNodes,
        StorageClasses = probe.StorageClasses,
        PsaEnforcementLabels = probe.PsaEnforcementLabels,
        ApiServerReachable = probe.ApiServerReachable,
        ConnectionFailed = probe.ConnectionFailed,
        DockerApiVersion = probe.DockerApiVersion,
        RegistryPullAuthResult = probe.RegistryPullAuthResult,
        Warnings = probe.Warnings,
    };

    /// <summary>Aggregate gateway-status panel; read-only, so it never returns 404/500 — an idle system
    /// reports empty lists and zero counts instead.</summary>
    [HttpGet("gateway-status")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsView)]
    [ProducesResponseType<WorkloadGatewayStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadGatewayStatusResponse>> GatewayStatus(CancellationToken cancellationToken)
    {
        var liveSessions = await sessionRegistry.GetAllAsync(cancellationToken);
        var aggregate = await sessionDiagnosticsReader.GetGatewayStatusAsync(cancellationToken);

        var liveDtos = liveSessions
            .Select(s => new WorkloadGatewaySessionDto
            {
                InstanceId = s.InstanceId,
                SessionId = s.SessionId,
                AppVersion = s.AppVersion,
                SpecHash = s.SpecHash,
                ConnectedAtUtc = s.ConnectedAtUtc,
                LastActivityUtc = s.LastActivityUtc,
            })
            .ToArray();

        var failureDtos = aggregate.RecentHandshakeFailures
            .Select(f => new WorkloadHandshakeFailureDto
            {
                InstanceId = f.InstanceId,
                LastAttemptState = f.LastAttemptState.ToString(),
                LastAttemptDetail = MayManageIntegrations ? f.LastAttemptDetail : null,
                LastAttemptAtUtc = f.LastAttemptAtUtc,
                LastDisconnectCause = f.LastDisconnectCause.ToString(),
                LastDisconnectAtUtc = f.LastDisconnectAtUtc,
            })
            .ToArray();

        return Ok(new WorkloadGatewayStatusResponse
        {
            LiveSessions = liveDtos,
            LiveSessionCount = liveDtos.Length,
            RecentHandshakeFailures = failureDtos,
            LastSeenConnectedFromDiagnostics = aggregate.LastSeenConnectedCount,
            TotalInstancesWithDiagnostics = aggregate.TotalInstancesWithDiagnostics,
        });
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload reconciliation was {State} through the settings API; instances stay as they are until it is resumed.")]
    private static partial void LogReconciliationPauseChanged(ILogger logger, string state);
}
