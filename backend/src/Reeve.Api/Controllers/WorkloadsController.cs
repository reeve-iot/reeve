using System.ComponentModel.DataAnnotations;
using IAspNetAuthorizationService = Microsoft.AspNetCore.Authorization.IAuthorizationService;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Rendering;
using Reeve.Workloads.Core;
using Reeve.Api.Http;
using WorkloadArtifactResponse = Reeve.Contracts.Workloads.WorkloadArtifactResponse;

namespace Reeve.Api.Controllers;

/// <summary>Operator-facing workload status reads and day-2 lifecycle commands. A DIFFERENT concept from
/// the session-plane <c>WorkloadCommand</c> RPC; provider-settings/approve live on <see cref="WorkloadOrchestratorSettingsController"/>.</summary>
[ApiController]
[Route("api/workloads")]
[Authorize(Policy = AuthorizationPolicies.IntegrationsView)]
public sealed class WorkloadsController(
    IWorkloadInstanceRepository repository,
    IWorkloadProviderRegistry providerRegistry,
    IWorkloadOperationsService operationsService,
    Reeve.Infrastructure.Workloads.Consent.IWorkloadParameterEditGate parameterEditGate,
    IWorkloadReferenceRolloutService referenceRolloutService,
    IWorkloadProviderSwitchService providerSwitchService,
    IActiveWorkloadIntentProvider intentProvider,
    IWorkloadTokenService tokenService,
    IWorkloadArtifactService artifactService,
    IWorkloadSessionDiagnosticsReader sessionDiagnosticsReader,
    IWorkloadGatewaySettingsReader gatewaySettings,
    IWorkloadDeploymentContextSource deploymentContextSource,
    IWorkloadVolumeStatusReader volumeStatusReader,
    IWorkloadVolumeResizeService volumeResizeService,
    IWorkloadResourceLimitsService resourceLimitsService,
    IAspNetAuthorizationService authorizationService,
    Reeve.Infrastructure.Workloads.Consent.IPinnedNetworkDriftReader driftReader,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    private const string WorkloadInstanceNotFoundMessage = "Workload instance not found.";

    private const int DefaultLogTailLines = 200;

    private const int MaxLogTailLines = 5000;

    private readonly IWorkloadInstanceRepository repository = repository;
    private readonly IWorkloadProviderRegistry providerRegistry = providerRegistry;
    private readonly IWorkloadOperationsService operationsService = operationsService;
    private readonly Reeve.Infrastructure.Workloads.Consent.IWorkloadParameterEditGate parameterEditGate = parameterEditGate;
    private readonly IWorkloadReferenceRolloutService referenceRolloutService = referenceRolloutService;
    private readonly IWorkloadProviderSwitchService providerSwitchService = providerSwitchService;
    private readonly IActiveWorkloadIntentProvider intentProvider = intentProvider;
    private readonly IWorkloadTokenService tokenService = tokenService;
    private readonly IWorkloadArtifactService artifactService = artifactService;
    private readonly IWorkloadSessionDiagnosticsReader sessionDiagnosticsReader = sessionDiagnosticsReader;
    private readonly IWorkloadGatewaySettingsReader gatewaySettings = gatewaySettings;
    private readonly IWorkloadDeploymentContextSource deploymentContextSource = deploymentContextSource;
    private readonly IWorkloadVolumeStatusReader volumeStatusReader = volumeStatusReader;
    private readonly IWorkloadVolumeResizeService volumeResizeService = volumeResizeService;
    private readonly IWorkloadResourceLimitsService resourceLimitsService = resourceLimitsService;
    private readonly IAspNetAuthorizationService authorizationService = authorizationService;

    private const string HostRefusedFallback = "The host refused this workload's bootstrap.";

    private const string ProviderCannotScanFallback = "This workload's provider cannot scan.";
    private const string ProviderCannotControlRuntimeFallback = "This workload's provider cannot control its runtime.";

    /// <summary>Lists workload instances, optionally filtered by <paramref name="pluginInstanceId"/>, plus a
    /// per-plugin aggregate-health chip; a separate "any suspended" flag so Suspended never masks a Failed.</summary>
    [HttpGet]
    [ProducesResponseType<WorkloadInstanceListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadInstanceListResponse>> List(
        [FromQuery(Name = "pluginInstanceId")] Guid? pluginInstanceId,
        CancellationToken cancellationToken)
    {
        var instances = pluginInstanceId is { } filterId
            ? await repository.ListByPluginInstanceAsync(filterId, cancellationToken)
            : await repository.ListAllAsync(cancellationToken);

        var contextByPlugin = new Dictionary<Guid, WorkloadDeploymentContext?>();
        foreach (var group in instances.GroupBy(i => i.GroupInstanceId))
        {
            contextByPlugin[group.Key] = await TryLoadDeploymentContextAsync(group.First().GroupId, cancellationToken);
        }

        var maskByPlugin = contextByPlugin.ToDictionary(pair => pair.Key, pair => ResolveParamMaskProfiles(pair.Value));
        var summaries = instances
            .Select(i => ToSummary(
                i,
                MaskProfileFor(
                    maskByPlugin.TryGetValue(i.GroupInstanceId, out var resolution)
                        ? resolution
                        : WorkloadParamMaskResolution.MaskAll,
                    i),
                KindOf(contextByPlugin.GetValueOrDefault(i.GroupInstanceId), i)))
            .Select(ShownToCaller)
            .ToArray();

        var pluginHealth = instances
            .GroupBy(i => i.GroupInstanceId)
            .Select(group =>
            {
                var states = group.Select(i => i.State).ToArray();
                var aggregate = WorkloadHealthAggregation.AggregateHealth(states);
                return new WorkloadPluginHealth
                {
                    GroupInstanceId = group.Key,
                    AggregateState = aggregate?.ToString(),
                    AnySuspended = WorkloadHealthAggregation.AnySuspended(states),
                };
            })
            .ToArray();

        return Ok(new WorkloadInstanceListResponse
        {
            Instances = summaries,
            PluginHealth = pluginHealth,
        });
    }

    /// <summary>Returns a single instance's detail: the summary plus a live provider status snapshot when a
    /// provider is resolvable, else <c>status</c> is null and the caller falls back to the DB state. 404 if unknown.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<WorkloadInstanceDetailResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkloadInstanceDetailResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        var instance = await repository.GetByIdAsync(id, cancellationToken);
        if (instance is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage));
        }

        var providerStatus = await TryGetProviderStatusRawAsync(instance, cancellationToken);
        var status = ToStatusSnapshot(providerStatus);

        var context = await TryLoadDeploymentContextAsync(instance.GroupId, cancellationToken);
        var maskResolution = ResolveParamMaskProfiles(context);

        return Ok(new WorkloadInstanceDetailResponse
        {
            Instance = ShownToCaller(ToSummary(instance, MaskProfileFor(maskResolution, instance), KindOf(context, instance))),
            Status = ShownToCaller(status),
            RecentEvents = ShownToCaller(ToRecentEvents(providerStatus)),
            ReservedParameters = ProjectReservedParameters(context, instance),
        });
    }

    /// <summary>Returns pending password-reference rollout statuses for one instance, without resolving or
    /// exposing secret values. Requires the instance-view permission.</summary>
    [HttpGet("{id:guid}/references/pending")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadReferenceRolloutPendingResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkloadReferenceRolloutPendingResponse>> GetPendingReferenceRollouts(
        Guid id, CancellationToken cancellationToken)
    {
        if (await repository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false) is null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage));

        var pending = await referenceRolloutService.GetPendingAsync(id, cancellationToken).ConfigureAwait(false);
        return Ok(new WorkloadReferenceRolloutPendingResponse
        {
            Items = pending.Select(item => new WorkloadReferenceRolloutItem
            {
                ParameterName = item.ParameterName,
                Reference = item.Reference,
                State = item.State.ToString(),
            }).ToArray(),
        });
    }

    /// <summary>Returns recent logs via the instance's runtime provider. When no provider is resolvable, returns
    /// a well-formed empty set with <c>providerAvailable = false</c> (HTTP 200, never 500). 404 if unknown.</summary>
    [NoResponseCompression]
    [HttpGet("{id:guid}/logs")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadLogsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkloadLogsResponse>> GetLogs(
        Guid id,
        [FromQuery(Name = "tailLines")] int? tailLines,
        [FromQuery(Name = "previous")] bool previous,
        [FromQuery(Name = "replica")][StringLength(256)] string? replica,
        CancellationToken cancellationToken)
    {
        var instance = await repository.GetByIdAsync(id, cancellationToken);
        if (instance is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage));
        }

        var tail = Math.Clamp(tailLines ?? DefaultLogTailLines, 1, MaxLogTailLines);

        var provider = instance.Provider is { } p ? providerRegistry.TryResolve(p) : null;
        if (provider is null)
        {
            return Ok(new WorkloadLogsResponse
            {
                ProviderAvailable = false,
                Lines = [],
                Truncated = false,
                Message = "Logs unavailable — no runtime provider is registered for this workload.",
            });
        }

        var requested = string.IsNullOrEmpty(replica) ? null : replica;
        var logs = await provider.GetRecentLogsAsync(WorkloadRef.FromInstance(instance), tail, previous, requested, cancellationToken);
        if (requested is not null && logs.Replica is null)
        {
            return Ok(new WorkloadLogsResponse
            {
                ProviderAvailable = true,
                Lines = [],
                Truncated = false,
                Message = "No log of this replica can be read. It may be gone.",
            });
        }

        return Ok(new WorkloadLogsResponse
        {
            ProviderAvailable = true,
            Lines = logs.Lines.Select(l => new WorkloadLogLineDto
            {
                Text = l.Text,
                AtUtc = l.AtUtc,
                IsRestartMarker = l.IsRestartMarker,
            }).ToArray(),
            Truncated = logs.Truncated,
            Replica = logs.Replica,
        });
    }

    /// <summary>Returns the live volume status: each declared volume mapped to its PVC (capacity + resize state +
    /// StorageClass). Kubernetes-only; a forbidden/unreachable read degrades to "unknown", never a false "no expansion".</summary>
    [HttpGet("{id:guid}/volumes")]
    [ProducesResponseType<WorkloadVolumeStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkloadVolumeStatusResponse>> GetVolumes(Guid id, CancellationToken cancellationToken)
    {
        var result = await volumeStatusReader.ReadVolumeStatusAsync(id, cancellationToken);
        if (result is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage));
        }

        return Ok(ShownToCaller(new WorkloadVolumeStatusResponse
        {
            ProviderAvailable = result.ProviderApplicable,
            Volumes = result.Volumes,
            Message = result.Message,
        }));
    }

    /// <summary>Requests an upward resize of a declared volume. Records the new desired size for the reconciler
    /// to apply — never touches a live PVC directly. A shrink or invalid size is 400; a non-Kubernetes instance is 409.</summary>
    [HttpPut("{id:guid}/volumes/{volumeId}/size")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadVolumeResizeResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<WorkloadCommandConflictResponse>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ResizeVolume(
        Guid id,
        string volumeId,
        [FromBody] SetWorkloadVolumeSizeRequest request,
        CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Resizing a workload volume is refused.");
        if (request is null || string.IsNullOrWhiteSpace(request.Size))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "A non-empty volume size is required."));
        }

        var actorUserId = TryGetCurrentUserId(out var uid) ? uid : (Guid?)null;
        var result = await volumeResizeService.RequestResizeAsync(id, volumeId, request.Size, actorUserId, cancellationToken);

        return result.Outcome switch
        {
            WorkloadVolumeResizeOutcome.Success => Ok(new WorkloadVolumeResizeResponse
            {
                VolumeId = volumeId,
                RequestedSize = result.RequestedSize ?? request.Size,
                Applied = true,
            }),

            WorkloadVolumeResizeOutcome.NoChange => Ok(new WorkloadVolumeResizeResponse
            {
                VolumeId = volumeId,
                RequestedSize = result.RequestedSize ?? request.Size,
                Applied = false,
            }),

            WorkloadVolumeResizeOutcome.NotFound =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage)),

            WorkloadVolumeResizeOutcome.VolumeNotFound =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, result.Error ?? "The declared volume was not found.")),

            WorkloadVolumeResizeOutcome.NotApplicable => Conflict(CreateProblem(
                StatusCodes.Status409Conflict,
                result.Error ?? "Volume resize is only supported for Kubernetes-provider workloads.")),

            WorkloadVolumeResizeOutcome.Conflict => Conflict(new WorkloadCommandConflictResponse
            {
                WorkloadInstanceId = id,
                ActiveIntentId = result.ActiveIntentId ?? Guid.Empty,
                Message = "An update intent is active on this workload instance — the volume resize is rejected until it completes.",
            }),

            WorkloadVolumeResizeOutcome.Rejected => BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest,
                result.Error ?? "The requested volume size was rejected.")),

            WorkloadVolumeResizeOutcome.HostRefused => UnprocessableEntity(CreateProblem(
                StatusCodes.Status422UnprocessableEntity, result.Error ?? HostRefusedFallback)),

            _ => StatusCode(StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected volume-resize outcome.")),
        };
    }

    /// <summary>The workload's declared, overridden and effective resource posture.</summary>
    [HttpGet("{id:guid}/resources")]
    [ProducesResponseType<WorkloadResourcesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetResources(Guid id, CancellationToken cancellationToken)
    {
        var result = await resourceLimitsService.GetAsync(id, cancellationToken);
        return result is null
            ? NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage))
            : Ok(result);
    }

    /// <summary>Sets the operator's resource overrides. A null or blank axis clears it and the manifest's
    /// declaration applies again. Recreates the workload on the next reconcile.</summary>
    [HttpPut("{id:guid}/resources")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadResourcesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<WorkloadCommandConflictResponse>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetResources(
        Guid id,
        [FromBody] SetWorkloadResourcesRequest request,
        CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Changing workload resources is refused.");
        if (request is null)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "A resources body is required."));
        }

        var actorUserId = TryGetCurrentUserId(out var uid) ? uid : (Guid?)null;
        var result = await resourceLimitsService.SetAsync(id, request, actorUserId, cancellationToken);

        return result.Outcome switch
        {
            WorkloadResourceLimitsOutcome.Success or WorkloadResourceLimitsOutcome.NoChange =>
                await GetResources(id, cancellationToken),

            WorkloadResourceLimitsOutcome.NotFound =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage)),

            WorkloadResourceLimitsOutcome.Conflict => Conflict(new WorkloadCommandConflictResponse
            {
                WorkloadInstanceId = id,
                ActiveIntentId = result.ActiveIntentId ?? Guid.Empty,
                Message = "An update intent is active on this workload instance — the resource change is rejected until it completes.",
            }),

            WorkloadResourceLimitsOutcome.HostRefused => UnprocessableEntity(CreateProblem(
                StatusCodes.Status422UnprocessableEntity, result.Error ?? HostRefusedFallback)),

            _ => BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest, result.Error ?? "The requested resource values were rejected.")),
        };
    }

    /// <summary>Restarts the workload (reconciler re-applies): moves to Deploying, then reconciles.</summary>
    [HttpPost("{id:guid}/restart")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadInstanceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Restart(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Restarting a workload is refused.");
        return MapCommandResult(id, await operationsService.RestartAsync(id, cancellationToken));
    }

    /// <summary>Forces a fresh apply even without spec drift: moves to Deploying, then reconciles.</summary>
    [HttpPost("{id:guid}/redeploy")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadInstanceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Redeploy(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Redeploying a workload is refused.");
        if (await repository.GetByIdAsync(id, cancellationToken) is { Provider: { } provider } instance
            && await driftReader.ReadAsync(instance, fallback: null, provider, cancellationToken) is { } drift)
        {
            return UnprocessableEntity(CreateProblem(StatusCodes.Status422UnprocessableEntity, drift.Explanation));
        }

        return MapCommandResult(id, await operationsService.RedeployAsync(id, cancellationToken));
    }

    /// <summary>Triggers an on-demand scan run for a scan-per-node workload: the sole setter of the pending
    /// scan-run marker, refusing when one is already in-flight or pending.</summary>
    [HttpPost("{id:guid}/scan")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadInstanceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Scan(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Scanning with a workload is refused.");
        return MapCommandResult(id, await operationsService.ScanAsync(id, cancellationToken));
    }

    /// <summary>Pauses the workload: moves to Suspended, then reconciles.</summary>
    [HttpPost("{id:guid}/pause")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadInstanceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Pause(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Pausing a workload is refused.");
        return MapCommandResult(id, await operationsService.PauseAsync(id, cancellationToken));
    }

    /// <summary>Resumes a suspended workload: moves from Suspended back to Deploying, then reconciles.</summary>
    [HttpPost("{id:guid}/resume")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadInstanceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Resume(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Resuming a workload is refused.");
        return MapCommandResult(id, await operationsService.ResumeAsync(id, cancellationToken));
    }

    /// <summary>Sets the per-workload observe-only flag: <c>true</c> stops the reconciler correcting drift for
    /// THIS instance (without pausing it or touching siblings); <c>false</c> resumes normal reconciliation.</summary>
    [HttpPost("{id:guid}/observe-only")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadInstanceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<WorkloadCommandConflictResponse>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetObserveOnly(
        Guid id,
        [FromBody] SetWorkloadObserveOnlyRequest request,
        CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Changing the observe-only flag of a workload is refused.");
        return MapCommandResult(id, await operationsService.SetObserveOnlyAsync(id, request?.ObserveOnly ?? false, cancellationToken));
    }

    /// <summary>Edits a live instance's install-time parameters. Widening a resolved host/device path or the
    /// network attachment additionally requires <see cref="PermissionCodes.WorkloadsApprove"/> (403 without it).</summary>
    [HttpPut("{id:guid}/parameters")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<WorkloadCommandConflictResponse>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status412PreconditionFailed)]
    public async Task<IActionResult> UpdateParameters(
        Guid id,
        [FromBody] WorkloadParameterEditRequest request,
        CancellationToken cancellationToken)
    {
        var parameters = request?.Parameters ?? new Dictionary<string, string?>();

        var actorUserId = TryGetCurrentUserId(out var uid) ? uid : (Guid?)null;
        var result = await parameterEditGate.UpdateParametersAsync(
            id,
            parameters,
            actorUserId,
            approveAuthorized: async () =>
            {
                var authz = await authorizationService.AuthorizeAsync(User, resource: null, PermissionCodes.WorkloadsApprove);
                return authz.Succeeded;
            },
            cancellationToken);

        return result.Outcome switch
        {
            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGateOutcome.Success => Ok(),

            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGateOutcome.NotFound =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage)),

            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGateOutcome.Conflict => Conflict(new WorkloadCommandConflictResponse
            {
                WorkloadInstanceId = id,
                ActiveIntentId = result.ActiveIntentId ?? Guid.Empty,
                Message = "An update intent is active on this workload instance — the parameter edit is rejected until it completes.",
            }),

            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGateOutcome.ValidationFailed => BadRequest(
                CreateProblem(StatusCodes.Status400BadRequest, result.Error ?? "The parameter edit failed validation.")),

            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGateOutcome.ApprovalRequired => StatusCode(
                StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden,
                    "This edit changes a resolved host or device path, or the workload's network attachment, and "
                        + "requires the workloads.approve permission.")),

            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGateOutcome.PermissionDenied => StatusCode(
                StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden,
                    result.Error ?? "Binding a workload secret reference requires the secrets.bind permission.")),

            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGateOutcome.PreconditionFailed => StatusCode(
                StatusCodes.Status412PreconditionFailed,
                CreateProblem(StatusCodes.Status412PreconditionFailed,
                    result.Error ?? "The workload's requirements changed while the edit was judged; nothing was written.")),

            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGateOutcome.HostRefused => UnprocessableEntity(CreateProblem(
                StatusCodes.Status422UnprocessableEntity, result.Error ?? HostRefusedFallback)),

            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGateOutcome.ConcurrentWrite => Conflict(CreateProblem(
                StatusCodes.Status409Conflict,
                "The workload was modified by another writer while the edit was applied; nothing was written. Try again.")),

            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGateOutcome.ConsentNotRecorded => StatusCode(
                StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError, result.Error!)),

            _ => StatusCode(StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected parameter-edit outcome.")),
        };
    }

    /// <summary>Approves the provider's current unpinned password references for this instance, then lets the
    /// ordinary reconcile path apply them. Requires the same permission as editing instance parameters.</summary>
    [HttpPost("{id:guid}/references/approve")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ApproveCurrentSecretReferences(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Approving workload secret references is refused.");
        if (await repository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false) is null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage));
        try
        {
            await referenceRolloutService.ApproveCurrentAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkloadParameterReferenceResolutionException exception)
        {
            return UnprocessableEntity(CreateProblem(StatusCodes.Status422UnprocessableEntity, exception.FailureReason));
        }
        catch (InvalidOperationException exception) when (!DatabaseContention.IsDatabaseFault(exception))
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (KeyNotFoundException exception)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, exception.Message));
        }
        return NoContent();
    }

    /// <summary>Atomically revokes the active tokens and mints a new one, returning the raw token EXACTLY ONCE
    /// (never logged). Requires <see cref="PermissionCodes.WorkloadsApprove"/> — a live credential is privileged.</summary>
    [HttpPost("{id:guid}/rotate-token")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadTokenRotateResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<WorkloadCommandConflictResponse>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RotateToken(Guid id, CancellationToken cancellationToken)
    {
        var approveAuthz = await authorizationService.AuthorizeAsync(User, resource: null, PermissionCodes.WorkloadsApprove);
        if (!approveAuthz.Succeeded)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(
                StatusCodes.Status403Forbidden,
                "Rotating a workload gateway token returns a live credential and requires the workloads.approve permission."));
        }

        var instance = await repository.GetByIdAsync(id, cancellationToken);
        if (instance is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage));
        }

        var activeIntentId = await intentProvider.GetActiveIntentIdAsync(instance.GroupInstanceId, cancellationToken);
        if (activeIntentId is { } intentId)
        {
            return Conflict(new WorkloadCommandConflictResponse
            {
                WorkloadInstanceId = id,
                ActiveIntentId = intentId,
                Message = "An update intent is active on this workload instance — token rotation is rejected until it completes.",
            });
        }

        var actorUserId = TryGetCurrentUserId(out var uid) ? uid : (Guid?)null;
        var result = await tokenService.RotateAsync(id, actorUserId, expiresAtUtc: null, cancellationToken: cancellationToken);
        return Ok(new WorkloadTokenRotateResponse(result.RawToken, result.Token));
    }

    /// <summary>Switches the instance from its managed provider to MANUAL — disowning the running workload WITHOUT
    /// deleting its runtime/data. Escalates authority, so it requires <see cref="PermissionCodes.WorkloadsApprove"/>.</summary>
    [HttpPost("{id:guid}/switch-to-manual")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadInstanceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<WorkloadCommandConflictResponse>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> SwitchToManual(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Switching a workload to manual is refused.");
        var approveAuthz = await authorizationService.AuthorizeAsync(User, resource: null, PermissionCodes.WorkloadsApprove);
        if (!approveAuthz.Succeeded)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden,
                    "Switching a workload to the manual provider hands a live runtime to the operator and requires the workloads.approve permission."));
        }

        var actorUserId = TryGetCurrentUserId(out var uid) ? uid : (Guid?)null;
        var result = await providerSwitchService.SwitchToManualAsync(id, actorUserId, cancellationToken);

        return result.Outcome switch
        {
            WorkloadProviderSwitchOutcome.Success => Ok(new WorkloadInstanceCommandResponse
            {
                WorkloadInstanceId = id,
                State = WorkloadInstanceState.ExternallyManaged.ToString(),
            }),

            WorkloadProviderSwitchOutcome.NotFound =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage)),

            WorkloadProviderSwitchOutcome.Conflict => Conflict(new WorkloadCommandConflictResponse
            {
                WorkloadInstanceId = id,
                ActiveIntentId = result.ActiveIntentId ?? Guid.Empty,
                Message = "An update intent is active on this workload instance — the managed→manual switch is rejected until it completes.",
            }),

            WorkloadProviderSwitchOutcome.NotSwitchable => Conflict(CreateProblem(
                StatusCodes.Status409Conflict,
                $"The workload instance cannot be switched to manual in its current state ('{result.BlockingState}'). Only a managed-running (Healthy/Degraded) instance may be switched.")),

            WorkloadProviderSwitchOutcome.NotLeader => Conflict(CreateProblem(
                StatusCodes.Status409Conflict,
                "Another replica is currently coordinating this workload's ownership — retry the switch.")),

            WorkloadProviderSwitchOutcome.Failed => StatusCode(
                StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError,
                    result.Error ?? "The managed→manual switch could not be completed and was rolled back.")),

            _ => StatusCode(StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected provider-switch outcome.")),
        };
    }

    /// <summary>Renders the manual-mode deployment artifact(s) in the requested <paramref name="format"/>, with the
    /// gateway token left out (external-secret mode). Rendering never issues a credential.</summary>
    [NoResponseCompression]
    [HttpGet("{id:guid}/artifacts")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadArtifactResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<IActionResult> GetArtifacts(
        Guid id,
        [FromQuery(Name = "format")] string format,
        CancellationToken cancellationToken) =>
        RenderArtifactsAsync(id, format, revealToken: false, cancellationToken);

    /// <summary>Renders the manual-mode deployment artifact(s) with a live gateway token embedded. Every call issues a
    /// new token for each rendered workload, so it is a POST and requires the stricter
    /// <see cref="PermissionCodes.WorkloadsApprove"/>; tokens issued earlier stay valid until the token is rotated.</summary>
    [NoResponseCompression]
    [HttpPost("{id:guid}/artifacts/reveal")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadArtifactResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<IActionResult> RevealArtifacts(
        Guid id,
        [FromQuery(Name = "format")] string format,
        CancellationToken cancellationToken) =>
        RenderArtifactsAsync(id, format, revealToken: true, cancellationToken);

    private async Task<IActionResult> RenderArtifactsAsync(
        Guid id, string format, bool revealToken, CancellationToken cancellationToken)
    {
        if (!TryParseArtifactFormat(format, out var parsedFormat))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest,
                $"Unknown artifact format '{format}'. Supported formats: compose, kubernetes, helm-values, env."));
        }

        if (revealToken)
        {
            var authz = await authorizationService.AuthorizeAsync(User, resource: null, PermissionCodes.WorkloadsApprove);
            if (!authz.Succeeded)
            {
                return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(
                    StatusCodes.Status403Forbidden,
                    "Revealing a live workload gateway token requires the workloads.approve permission."));
            }

            deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Revealing a live workload gateway token is refused.");
        }

        var actorUserId = TryGetCurrentUserId(out var uid) ? uid : (Guid?)null;
        var result = await artifactService.RenderAsync(id, parsedFormat, revealToken, actorUserId, cancellationToken);

        switch (result.Outcome)
        {
            case WorkloadArtifactRenderOutcome.Success:
                break;

            case WorkloadArtifactRenderOutcome.NotFound:
                return NotFound(CreateProblem(StatusCodes.Status404NotFound, result.Error ?? WorkloadInstanceNotFoundMessage));

            case WorkloadArtifactRenderOutcome.NoHandAppliedProvider:
                return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ArtifactGatewayUrl.NoHandAppliedProvider));

            case WorkloadArtifactRenderOutcome.HostRefused:
                return BadRequest(CreateProblem(StatusCodes.Status400BadRequest,
                    result.Error ?? ReeveWorkloadHostBootstrapSource.ExternalGatewayUrlRequired));

            default:
                return StatusCode(StatusCodes.Status500InternalServerError,
                    CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected artifact-render outcome."));
        }

        var gateway = await gatewaySettings.ReadAsync(cancellationToken);
        var verdict = ExternalGatewayUrlValidation.Validate(gateway.ManualExternalGatewayUrl);
        if (!verdict.Ok && result.Workloads.Count == 0)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest,
                verdict.FirstError ?? ReeveWorkloadHostBootstrapSource.ExternalGatewayUrlRequired));
        }

        return Ok(ToArtifactResponse(id, result, verdict.NormalizedUrl ?? gateway.ManualExternalGatewayUrl, verdict.Warnings));
    }

    /// <summary>Returns the manual-mode gateway session-diagnostics: last connection-attempt outcome, last disconnect
    /// cause, and a copy-paste curl probe with a placeholder token — the real token is never revealed here.</summary>
    [HttpGet("{id:guid}/session-diagnostics")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<WorkloadSessionDiagnosticsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkloadSessionDiagnosticsResponse>> GetSessionDiagnostics(
        Guid id, CancellationToken cancellationToken)
    {
        var instance = await repository.GetByIdAsync(id, cancellationToken);
        if (instance is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage));
        }

        var diagnostics = await sessionDiagnosticsReader.GetAsync(id, cancellationToken);

        var gateway = await gatewaySettings.ReadAsync(cancellationToken);
        var curlProbe = WorkloadSessionDiagnosticsCurlProbe.Build(gateway.ManualExternalGatewayUrl, id);

        return Ok(new WorkloadSessionDiagnosticsResponse
        {
            InstanceId = id,
            LastAttemptState = diagnostics?.LastAttemptState.ToString(),
            LastAttemptAtUtc = diagnostics?.LastAttemptAtUtc,
            LastAttemptDetail = diagnostics?.LastAttemptDetail,
            LastDisconnectCause = diagnostics?.LastDisconnectCause.ToString(),
            LastDisconnectAtUtc = diagnostics?.LastDisconnectAtUtc,
            LastDisconnectDetail = diagnostics?.LastDisconnectDetail,
            UpdatedAtUtc = diagnostics?.UpdatedAtUtc,
            CurlProbe = curlProbe,
        });
    }

    private static readonly string[] ArtifactFormats = ["compose", "kubernetes", "helm-values", "env"];

    private static bool TryParseArtifactFormat(string? format, out WorkloadArtifactFormatId parsed)
    {
        parsed = default;
        var token = format?.Trim();
        return token is not null
            && ArtifactFormats.Contains(token, StringComparer.OrdinalIgnoreCase)
            && WorkloadArtifactFormatId.TryParse(token, out parsed);
    }

    private static string ArtifactFormatToken(WorkloadArtifactFormatId format) => format.Value;

    private static WorkloadArtifactResponse ToArtifactResponse(
        Guid instanceId,
        WorkloadArtifactRenderResult result,
        string? externalGatewayUrl,
        IReadOnlyList<string> externalGatewayUrlWarnings) => new()
    {
        InstanceId = instanceId,
        Format = ArtifactFormatToken(result.Format),
        ExternalGatewayUrl = externalGatewayUrl ?? string.Empty,
        ExternalGatewayUrlWarnings = externalGatewayUrlWarnings,
        TokenRevealed = result.SecretsRevealed,
        Workloads = result.Workloads.Select(w => w.Artifact is { } artifact
            ? new RenderedWorkloadArtifactDto
            {
                WorkloadId = w.WorkloadId,
                Format = ArtifactFormatToken(artifact.Format),
                PrimaryContent = artifact.PrimaryContent,
                SecretOneLiner = artifact.SecretOneLiner,
                Notes = [.. artifact.Notes, ArtifactGatewayUrl.ReverseProxyNote],
                Error = null,
            }
            : new RenderedWorkloadArtifactDto
            {
                WorkloadId = w.WorkloadId,
                Format = ArtifactFormatToken(result.Format),
                PrimaryContent = string.Empty,
                SecretOneLiner = null,
                Notes = [],
                Error = w.Error ?? "This workload's artifact could not be rendered.",
            }).ToArray(),
    };

    private ObjectResult MapCommandResult(Guid id, WorkloadOperationResult result) => result.Outcome switch
    {
        WorkloadOperationOutcome.Success => Ok(new WorkloadInstanceCommandResponse
        {
            WorkloadInstanceId = id,
            State = (result.ResultingState ?? default).ToString(),
        }),

        WorkloadOperationOutcome.NotFound =>
            NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkloadInstanceNotFoundMessage)),

        WorkloadOperationOutcome.Conflict => Conflict(new WorkloadCommandConflictResponse
        {
            WorkloadInstanceId = id,
            ActiveIntentId = result.ActiveIntentId ?? Guid.Empty,
            Message = "An update intent is active on this workload instance — the command is rejected until it completes.",
        }),

        WorkloadOperationOutcome.NotMutable => Conflict(CreateProblem(
            StatusCodes.Status409Conflict,
            $"The workload instance cannot accept this command in its current state ('{result.BlockingState}')." )),

        WorkloadOperationOutcome.ScanAlreadyInProgress => Conflict(CreateProblem(
            StatusCodes.Status409Conflict,
            "A scan run is already in progress on this workload instance — the trigger is idempotent and no new run was started.")),

        WorkloadOperationOutcome.NoTargets => Ok(new WorkloadInstanceCommandResponse
        {
            WorkloadInstanceId = id,
            State = nameof(WorkloadOperationOutcome.NoTargets),
            Message = "no eligible nodes scanned",
        }),

        WorkloadOperationOutcome.NodesUnreadable => UnprocessableEntity(CreateProblem(
            StatusCodes.Status422UnprocessableEntity,
            "The scan could not enumerate eligible cluster nodes — Reeve is not permitted to list nodes. Grant the read-only nodes ClusterRole (reeve-workloads-nodes) to the Reeve service account and retry the scan.")),

        WorkloadOperationOutcome.PreflightFailed => UnprocessableEntity(CreateProblem(
            StatusCodes.Status422UnprocessableEntity,
            $"The scan preflight reported a blocking error: {result.PreflightFailureMessage}"
                + (string.IsNullOrWhiteSpace(result.PreflightFixSnippet) ? string.Empty : $" {result.PreflightFixSnippet}"))),

        WorkloadOperationOutcome.HostRefused => UnprocessableEntity(CreateProblem(
            StatusCodes.Status422UnprocessableEntity, result.Error ?? HostRefusedFallback)),

        WorkloadOperationOutcome.ProviderCannotScan => UnprocessableEntity(CreateProblem(
            StatusCodes.Status422UnprocessableEntity, result.Error ?? ProviderCannotScanFallback)),

        WorkloadOperationOutcome.ProviderCannotControlRuntime => UnprocessableEntity(CreateProblem(
            StatusCodes.Status422UnprocessableEntity, result.Error ?? ProviderCannotControlRuntimeFallback)),

        _ => StatusCode(StatusCodes.Status500InternalServerError,
            CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected workload operation outcome.")),
    };

    private async Task<WorkloadStatus?> TryGetProviderStatusRawAsync(WorkloadInstance instance, CancellationToken cancellationToken)
    {
        var provider = instance.Provider is { } p ? providerRegistry.TryResolve(p) : null;
        if (provider is null)
        {
            return null;
        }

        return await provider.GetStatusAsync(WorkloadRef.FromInstance(instance), cancellationToken);
    }

    private static WorkloadStatusSnapshot? ToStatusSnapshot(WorkloadStatus? status)
        => status is null
            ? null
            : new WorkloadStatusSnapshot
            {
                Phase = status.Phase.ToString(),
                ProviderReady = status.ProviderReady,
                RestartCount = status.RestartCount,
                Message = status.Message,
                ObservedImage = status.ObservedImage,
            };

    private static WorkloadEventDto[] ToRecentEvents(WorkloadStatus? status)
    {
        if (status is null || status.RecentEvents.Count == 0)
        {
            return [];
        }

        return status.RecentEvents
            .TakeLast(MaxRecentEvents)
            .Select(e => new WorkloadEventDto
            {
                TimestampUtc = e.AtUtc,
                Type = e.Severity.ToString(),
                Reason = e.Reason,
                Message = e.Message,
            })
            .ToArray();
    }

    private const int MaxRecentEvents = 20;

    private static WorkloadInstanceSummary ToSummary(
        WorkloadInstance instance, WorkloadParamMaskProfile maskProfile, WorkloadKind? kind) => new()
    {
        Id = instance.Id,
        GroupInstanceId = instance.GroupInstanceId,
        GroupId = instance.GroupId,
        WorkloadId = instance.WorkloadId,
        Kind = kind,
        Provider = instance.Provider,
        State = instance.State.ToString(),
        StateReason = instance.StateReason.ToString(),
        StateMessage = instance.StateMessage,
        ProvisioningPercent = instance.ProvisioningPercent,
        DesiredSpecHash = instance.DesiredSpecHash,
        AppliedSpecHash = instance.AppliedSpecHash,
        Degradations = instance.GetDegradations(),
        ObserveOnly = instance.ObserveOnly,
        RestartCount = instance.RestartCount,
        LastHealthyAtUtc = instance.LastHealthyAtUtc,
        ResolvedParameters = MaskResolvedParameters(instance.GetResolvedParameters(), maskProfile),
    };

    private WorkloadInstanceSummary ShownToCaller(WorkloadInstanceSummary summary) =>
        MayManageIntegrations
            ? summary
            : summary with
            {
                ResolvedParameters = new Dictionary<string, string?>(),
                StateMessage = null,
                Degradations = [.. summary.Degradations.Select(degradation => degradation with { Message = string.Empty })],
            };

    private WorkloadVolumeStatusResponse ShownToCaller(WorkloadVolumeStatusResponse status) =>
        MayManageIntegrations
            ? status
            : status with { Message = null, Volumes = [.. status.Volumes.Select(volume => volume with { ResizeMessage = null })] };

    private WorkloadStatusSnapshot? ShownToCaller(WorkloadStatusSnapshot? status) =>
        MayManageIntegrations || status is null ? status : status with { Message = null, ObservedImage = null };

    private WorkloadEventDto[] ShownToCaller(WorkloadEventDto[] events) =>
        MayManageIntegrations ? events : [.. events.Select(recorded => recorded with { Message = string.Empty })];

    private static IReadOnlyDictionary<string, string?> MaskResolvedParameters(
        IReadOnlyDictionary<string, string?> resolved, WorkloadParamMaskProfile maskProfile)
        => WorkloadParameterMaskPolicy.Mask(
            resolved,
            maskProfile.MaskAll ? EmptyUnmaskedNames : maskProfile.KnownNonSecretNames);

    private static readonly IReadOnlySet<string> EmptyUnmaskedNames = new HashSet<string>(StringComparer.Ordinal);

    private static WorkloadKind? KindOf(WorkloadDeploymentContext? context, WorkloadInstance instance)
        => context?.Deployment.Workloads
            .FirstOrDefault(w => string.Equals(w.Id, instance.WorkloadId, StringComparison.Ordinal))?.Kind;

    private async Task<WorkloadDeploymentContext?> TryLoadDeploymentContextAsync(
        string moduleId, CancellationToken cancellationToken)
    {
        try
        {
            return await deploymentContextSource.GetForGroupAsync(moduleId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private IReadOnlyList<WorkloadReservedParameterDescriptor> ProjectReservedParameters(
        WorkloadDeploymentContext? context, WorkloadInstance instance)
    {
        var workload = context?.Deployment.Workloads
            .FirstOrDefault(w => string.Equals(w.Id, instance.WorkloadId, StringComparison.Ordinal));

        return workload is null
            ? []
            : NotOfferedWorkloadSurface.ProjectReservedParameters(
                workload, instance.Provider is { } provider ? providerRegistry.Describe(provider) : null);
    }

    private static WorkloadParamMaskResolution ResolveParamMaskProfiles(WorkloadDeploymentContext? context)
    {
        if (context is null)
        {
            return WorkloadParamMaskResolution.MaskAll;
        }

        var byWorkload = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var workload in context.Deployment.Workloads)
        {
            byWorkload[workload.Id] = WorkloadParameterMaskPolicy.UnmaskedNames(workload);
        }

        return WorkloadParamMaskResolution.FromWorkloads(byWorkload);
    }

    private static WorkloadParamMaskProfile MaskProfileFor(
        WorkloadParamMaskResolution resolution, WorkloadInstance instance)
        => resolution.ForWorkload(instance.WorkloadId);
}

internal sealed class WorkloadParamMaskResolution
{
    private readonly bool maskAll;
    private readonly IReadOnlyDictionary<string, IReadOnlySet<string>> knownNonSecretByWorkload;

    private WorkloadParamMaskResolution(
        bool maskAll, IReadOnlyDictionary<string, IReadOnlySet<string>> knownNonSecretByWorkload)
    {
        this.maskAll = maskAll;
        this.knownNonSecretByWorkload = knownNonSecretByWorkload;
    }

    public static readonly WorkloadParamMaskResolution MaskAll =
        new(maskAll: true, new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal));

    public static WorkloadParamMaskResolution FromWorkloads(
        IReadOnlyDictionary<string, IReadOnlySet<string>> knownNonSecretByWorkload)
        => new(maskAll: false, knownNonSecretByWorkload);

    public WorkloadParamMaskProfile ForWorkload(string workloadId)
        => maskAll || !knownNonSecretByWorkload.TryGetValue(workloadId, out var names)
            ? WorkloadParamMaskProfile.MaskAllProfile
            : new WorkloadParamMaskProfile(maskAll: false, names);
}

internal readonly struct WorkloadParamMaskProfile(bool maskAll, IReadOnlySet<string> knownNonSecretNames)
{
    public bool MaskAll { get; } = maskAll;

    public IReadOnlySet<string> KnownNonSecretNames { get; } = knownNonSecretNames;

    public static readonly WorkloadParamMaskProfile MaskAllProfile = new(maskAll: true, new HashSet<string>());
}
