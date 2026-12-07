using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Bootstrap;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Api.Http;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.Controllers;

/// <summary>Boot-recovery endpoints; admin-only, and operational even in safe mode. Every answer is
/// fleet-aware — state comes from the DB and names the replica, since per-replica memory made the banner and logs flicker.</summary>
[ApiController]
[Route("api/admin/recovery")]
[AllowWhenFenced]
[SkipReadIndex]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[Authorize(Policy = PermissionCodes.HomeManage)]
[NoResponseCompression]
public sealed class RecoveryController : ReeveControllerBase
{
    private static readonly TimeSpan ReportReadBudget = TimeSpan.FromSeconds(1);

    private readonly ISafeModeState safeModeState;
    private readonly IBootStateStore bootStateStore;
    private readonly IReplicaBootStateStore replicaBootStateStore;
    private readonly IRecoveryReplicaIdentity replicaIdentity;
    private readonly RecoveryRestartCoordinator restartCoordinator;
    private readonly IReplicaRosterReader rosterReader;
    private readonly ReeveDbContext dbContext;
    private readonly IPluginInstanceLifecycleWriter lifecycleWriter;
    private readonly IAuditWriter auditWriter;
    private readonly BootstrapOptions bootstrapOptions;
    private readonly IDeploymentCapabilities deploymentCapabilities;
    private readonly ILogger<RecoveryController> logger;

    public RecoveryController(
        ISafeModeState safeModeState,
        IBootStateStore bootStateStore,
        IReplicaBootStateStore replicaBootStateStore,
        IRecoveryReplicaIdentity replicaIdentity,
        RecoveryRestartCoordinator restartCoordinator,
        IReplicaRosterReader rosterReader,
        ReeveDbContext dbContext,
        IPluginInstanceLifecycleWriter lifecycleWriter,
        IAuditWriter auditWriter,
        IOptions<BootstrapOptions> bootstrapOptions,
        IDeploymentCapabilities deploymentCapabilities,
        ILogger<RecoveryController> logger)
    {
        this.safeModeState = safeModeState;
        this.bootStateStore = bootStateStore;
        this.replicaBootStateStore = replicaBootStateStore;
        this.replicaIdentity = replicaIdentity;
        this.restartCoordinator = restartCoordinator;
        this.rosterReader = rosterReader;
        this.dbContext = dbContext;
        this.lifecycleWriter = lifecycleWriter;
        this.auditWriter = auditWriter;
        this.bootstrapOptions = bootstrapOptions.Value;
        this.deploymentCapabilities = deploymentCapabilities;
        this.logger = logger;
    }

    /// <summary>Reports safe-mode state for the frontend banner. <c>safeMode</c>/<c>reason</c> describe only
    /// the replica named by <c>replicaId</c>; <c>replicas[]</c> is DB-authoritative across every replica.</summary>
    [HttpGet("status")]
    [ProducesResponseType<RecoveryStatusResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<RecoveryStatusResponse>> GetStatusAsync(CancellationToken cancellationToken)
    {
        var fleetGlobal = await bootStateStore.ReadAsync(cancellationToken);
        var replicaRows = await replicaBootStateStore.ReadAllAsync(cancellationToken);
        var runningSafeMode = await ReadRunningSafeModeAsync(cancellationToken);

        return Ok(RecoveryStatusAssembler.Build(
            replicaIdentity.ReplicaId,
            safeModeState.IsActive,
            safeModeState.Reason,
            fleetGlobal,
            replicaRows,
            bootstrapOptions.AutoEngageThreshold,
            runningSafeMode));
    }

    private async Task<IReadOnlyDictionary<string, bool>?> ReadRunningSafeModeAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(ReportReadBudget);
            var roster = await rosterReader.ReadAsync(budget.Token);
            return roster.Reports.ToDictionary(p => p.Key, p => p.Value.SafeMode, StringComparer.Ordinal);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Recovery status: the replica reports could not be read.");
            return null;
        }
    }

    /// <summary>Lists plugin instances and their current enabled-state.</summary>
    [HttpGet("plugins")]
    [ProducesResponseType<IReadOnlyCollection<RecoveryPluginRow>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<RecoveryPluginRow>>> GetPluginsAsync(CancellationToken cancellationToken)
    {
        var rows = await dbContext.PluginInstances
            .AsNoTracking()
            .OrderBy(p => p.DisplayName)
            .Select(p => new RecoveryPluginRow(p.Id, p.PluginTypeId, p.DisplayName, p.IsEnabled))
            .ToListAsync(cancellationToken);
        return Ok(rows);
    }

    /// <summary>Toggles <c>PluginInstance.IsEnabled</c>. Takes effect on next boot.</summary>
    [HttpPost("plugins/{id:guid}/toggle")]
    [ProducesResponseType<RecoveryPluginToggleResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<RecoveryPluginToggleResponse>> TogglePluginAsync(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, CapabilityCaller.Actor, "Enabling or disabling a plugin instance is refused.");
        var instance = await dbContext.PluginInstances.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (instance is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, $"Plugin instance {id} not found."));
        }

        var next = !instance.IsEnabled;
        try
        {
            if (next)
                await lifecycleWriter.EnableAsync(id, DateTimeOffset.UtcNow, cancellationToken);
            else
                await lifecycleWriter.DisableAsync(id, DateTimeOffset.UtcNow, cancellationToken);
        }
        catch (PluginInstanceDeletingException)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, $"Plugin instance {id} is being deleted; finish the delete first."));
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, $"Plugin instance {id} not found."));
        }

        await WriteAuditAsync("safemode.plugin_toggled", new { instance.Id, instance.PluginTypeId, IsEnabled = next }, cancellationToken);
        return Ok(new RecoveryPluginToggleResponse(instance.Id, next));
    }

    /// <summary>Restarts the named replica; requires <c>{ "confirm": true }</c>, and <c>replicaId</c> above one replica. A 202
    /// means the target itself confirmed it reset its streak and is stopping; every refusal carries a <see cref="RecoveryErrorCodes"/> code.</summary>
    [HttpPost("restart")]
    [ProducesResponseType<RecoveryRestartResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> RestartAsync([FromBody] RestartConfirmRequest? request, CancellationToken cancellationToken)
    {
        if (request is null || !request.Confirm)
        {
            return BadRequest(CreateProblemWithCode(
                StatusCodes.Status400BadRequest,
                RecoveryErrorCodes.RestartConfirmRequired,
                "Restart requires explicit confirmation. Send { \"confirm\": true } in the request body."));
        }

        var outcome = await restartCoordinator.RequestRestartAsync(request.ReplicaId, cancellationToken: cancellationToken);
        var target = outcome.TargetReplicaId;
        switch (outcome.Kind)
        {
            case RecoveryRestartOutcomeKind.TargetRequired:
                return Refused(StatusCodes.Status400BadRequest, RecoveryErrorCodes.RestartTargetRequired,
                    "An unnamed restart is allowed only when live membership confirms this is the only replica. Membership may be unavailable or another live replica may exist; send \"replicaId\" with an id reported by GET /api/admin/recovery/status.");
            case RecoveryRestartOutcomeKind.ReplicaNotRunning:
                return Refused(StatusCodes.Status404NotFound, RecoveryErrorCodes.ReplicaNotRunning,
                    $"No running replica is named '{target}'. Usually it never ran, but it may have stopped or been replaced right after taking the request and restarting; reload the replica list and check its status before trying again.");
            case RecoveryRestartOutcomeKind.TargetUnreachable:
                Response.Headers.RetryAfter = "1";
                return Refused(StatusCodes.Status503ServiceUnavailable, RecoveryErrorCodes.ReplicaUnreachable,
                    $"Replica '{target}' could not be reached, or did not take the request in time. Nothing was restarted; try again.");
            case RecoveryRestartOutcomeKind.TargetNoAnswer:
                return Refused(StatusCodes.Status504GatewayTimeout, RecoveryErrorCodes.ReplicaNoAnswer,
                    $"Replica '{target}' took the request and did not answer in time. It may be restarting; reload the replica list before trying again.");
            case RecoveryRestartOutcomeKind.TargetFailed:
                return Refused(StatusCodes.Status502BadGateway, RecoveryErrorCodes.ReplicaRestartFailed,
                    $"Replica '{target}' took the request but did not confirm it. Usually it could not reset its failure count and did not restart, but the outcome may be unknown; check its status before trying again.");
        }

        var isLocal = outcome.Kind == RecoveryRestartOutcomeKind.LocalRestartScheduled;

        if (isLocal)
        {
            try
            {
                var current = await bootStateStore.ReadAsync(cancellationToken);
                await bootStateStore.WriteAsync(
                    new BootState(
                        ConsecutiveFailures: 0,
                        LastSuccessfulBootUtc: current.LastSuccessfulBootUtc,
                        LastFailureUtc: current.LastFailureUtc,
                        LastFailureReason: current.LastFailureReason),
                    cancellationToken);
            }
            catch
            {
            }
        }

        await WriteAuditAsync(
            "safemode.restart_requested",
            new
            {
                SafeMode = safeModeState.IsActive,
                RequestedByReplica = replicaIdentity.ReplicaId,
                TargetReplica = outcome.TargetReplicaId,
                Targeting = isLocal ? "local" : "replica-relay",
            },
            cancellationToken);

        return Accepted(new RecoveryRestartResponse(outcome.TargetReplicaId, isLocal));
    }

    private ObjectResult Refused(int status, string errorCode, string detail) =>
        StatusCode(status, CreateProblemWithCode(status, errorCode, detail));

    private async Task WriteAuditAsync(string action, object metadata, CancellationToken cancellationToken)
    {
        try
        {
            Guid? actorId = TryGetCurrentUserId(out var userId) ? userId : null;
            await auditWriter.WriteAsync(new AuditEntry(actorId, action, "SafeMode", null, metadata), cancellationToken);
        }
        catch
        {
        }
    }
}
