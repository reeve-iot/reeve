using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster.AspNetCore;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/system/replicas/{replicaId}")]
[AllowWhenFenced]
[SkipReadIndex]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[Authorize(Policy = PermissionCodes.HomeManage)]
public sealed class ReplicasController(
    IReplicaRequests requests,
    IBackendReplicas replicas,
    IDeploymentCapabilities capabilities,
    IAuditWriter auditWriter) : ReeveControllerBase
{
    private const int MaxLogLines = 500;

    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(5);

    [HttpGet("logs")]
    [ProducesResponseType<SystemReplicaLogsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<SystemReplicaLogsResponse>> Logs(
        string replicaId, [FromQuery] int count = 200, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.DiagnosticLogs, CapabilityCaller.Actor, "Reading the host log is refused.");
        var answer = await requests.AskAsync<ReadReplicaLogs, SystemReplicaLogsResponse>(
            replicaId, new ReadReplicaLogs(Math.Clamp(count, 0, MaxLogLines)), AnswerLimit, cancellationToken);
        return ResultOf(answer, Ok);
    }

    [HttpPost("restart")]
    [ProducesResponseType<SystemReplicaRestartResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<SystemReplicaRestartResponse>> Restart(
        string replicaId, [FromBody] SystemReplicaRestartRequest? request, CancellationToken cancellationToken)
    {
        if (request is not { Confirm: true })
        {
            return Refused(StatusCodes.Status400BadRequest, SystemReplicaErrorCodes.RestartConfirmRequired,
                "A restart needs { \"confirm\": true } in the request body.");
        }

        capabilities.Ensure(CapabilitySwitches.HostOperations, CapabilityCaller.Actor, "Restarting a replica is refused.");
        await auditWriter.WriteAsync(
            new AuditEntry(CurrentUserId, "system.replica.restart_requested", "Replica", Metadata: new { ReplicaId = replicaId }),
            cancellationToken);
        var answer = await requests.AskAsync<StopReplica, StopAccepted>(
            replicaId, new StopReplica(CurrentUserId.ToString()), AnswerLimit, cancellationToken);
        return ResultOf(answer, _ => Accepted(new SystemReplicaRestartResponse(
            replicaId, string.Equals(replicaId, replicas.Self.ReplicaId, StringComparison.Ordinal))));
    }

    private ObjectResult ResultOf<T>(ReplicaAnswer<T> answer, Func<T, ObjectResult> answered) => answer switch
    {
        ReplicaAnswer<T>.Answered { Value: var value } => answered(value),
        ReplicaAnswer<T>.Gone => Refused(StatusCodes.Status404NotFound, SystemReplicaErrorCodes.NotRunning,
            "No running replica has that id."),
        _ => Refused(StatusCodes.Status503ServiceUnavailable, SystemReplicaErrorCodes.NoAnswer,
            "The replica did not answer in time. It may be restarting."),
    };

    private ObjectResult Refused(int status, string errorCode, string detail) =>
        StatusCode(status, CreateProblemWithCode(status, errorCode, detail));
}
