using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Tests.Shared;

namespace Reeve.Api.Tests.Controllers;

public sealed class ReplicasControllerTests
{
    private static readonly Guid UserId = Guid.Parse("5fc2b5cf-cbda-44ae-8b7d-e23b57b169c0");

    private readonly FakeReplicaRequests requests = new();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();

    [Theory]
    [InlineData("self")]
    [InlineData("peer")]
    public async Task Logs_are_the_answer_of_the_named_replica_and_this_one_is_asked_like_any_other(string replicaId)
    {
        requests.Answer<ReadReplicaLogs, SystemReplicaLogsResponse>((asked, _) =>
            new ReplicaAnswer<SystemReplicaLogsResponse>.Answered(new SystemReplicaLogsResponse(asked, [], false)));

        var result = await Controller().Logs(replicaId, 10, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SystemReplicaLogsResponse>()
            .Which.ReplicaId.Should().Be(replicaId);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(200, 200)]
    [InlineData(5000, 500)]
    public async Task The_number_of_log_lines_asked_for_stays_within_its_limits(int count, int asked)
    {
        requests.Answer<ReadReplicaLogs, SystemReplicaLogsResponse>((_, _) => new ReplicaAnswer<SystemReplicaLogsResponse>.NoAnswer());

        await Controller().Logs("peer", count, CancellationToken.None);

        requests.Asked.Should().Equal(("peer", new ReadReplicaLogs(asked)));
    }

    [Fact]
    public async Task Logs_of_a_replica_that_is_gone_answer_404()
    {
        requests.Answer<ReadReplicaLogs, SystemReplicaLogsResponse>((_, _) => new ReplicaAnswer<SystemReplicaLogsResponse>.Gone());

        var result = await Controller().Logs("left", 10, CancellationToken.None);

        ShouldBeRefused(result.Result, StatusCodes.Status404NotFound, SystemReplicaErrorCodes.NotRunning);
    }

    [Fact]
    public async Task Logs_a_replica_does_not_return_in_time_answer_503()
    {
        requests.Answer<ReadReplicaLogs, SystemReplicaLogsResponse>((_, _) => new ReplicaAnswer<SystemReplicaLogsResponse>.NoAnswer());

        var result = await Controller().Logs("peer", 10, CancellationToken.None);

        ShouldBeRefused(result.Result, StatusCodes.Status503ServiceUnavailable, SystemReplicaErrorCodes.NoAnswer);
    }

    [Fact]
    public async Task Logs_are_refused_without_asking_while_diagnostic_logs_is_off()
    {
        var read = () => Controller(DeploymentCapabilities.Off(CapabilitySwitches.DiagnosticLogs)).Logs("peer", 10, CancellationToken.None);

        (await read.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be(CapabilitySwitches.DiagnosticLogs.Capability);
        requests.Asked.Should().BeEmpty();
    }

    [Theory]
    [InlineData("self", true)]
    [InlineData("peer", false)]
    public async Task A_restart_the_replica_accepted_answers_202_and_says_whether_it_is_this_one(string replicaId, bool isCurrent)
    {
        requests.Answer<StopReplica, StopAccepted>((_, _) => new ReplicaAnswer<StopAccepted>.Answered(new StopAccepted()));

        var result = await Controller().Restart(replicaId, new SystemReplicaRestartRequest(true), CancellationToken.None);

        result.Result.Should().BeOfType<AcceptedResult>().Which.Value.Should().Be(new SystemReplicaRestartResponse(replicaId, isCurrent));
        requests.Asked.Should().Equal((replicaId, new StopReplica(UserId.ToString())));
    }

    [Fact]
    public async Task The_audit_entry_of_a_restart_is_written_before_the_replica_is_asked()
    {
        var auditedBeforeTheRequest = false;
        requests.Answer<StopReplica, StopAccepted>((_, _) =>
        {
            auditedBeforeTheRequest = audit.ReceivedCalls().Any();
            return new ReplicaAnswer<StopAccepted>.NoAnswer();
        });

        await Controller().Restart("peer", new SystemReplicaRestartRequest(true), CancellationToken.None);

        auditedBeforeTheRequest.Should().BeTrue();
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.ActorUserId == UserId && entry.Action == "system.replica.restart_requested"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_restart_of_a_replica_that_is_gone_answers_404()
    {
        requests.Answer<StopReplica, StopAccepted>((_, _) => new ReplicaAnswer<StopAccepted>.Gone());

        var result = await Controller().Restart("left", new SystemReplicaRestartRequest(true), CancellationToken.None);

        ShouldBeRefused(result.Result, StatusCodes.Status404NotFound, SystemReplicaErrorCodes.NotRunning);
    }

    [Fact]
    public async Task A_restart_a_replica_does_not_answer_in_time_answers_503()
    {
        requests.Answer<StopReplica, StopAccepted>((_, _) => new ReplicaAnswer<StopAccepted>.NoAnswer());

        var result = await Controller().Restart("peer", new SystemReplicaRestartRequest(true), CancellationToken.None);

        ShouldBeRefused(result.Result, StatusCodes.Status503ServiceUnavailable, SystemReplicaErrorCodes.NoAnswer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_restart_without_a_confirmation_is_refused_and_neither_audited_nor_sent(bool withBody)
    {
        var result = await Controller().Restart("peer", withBody ? new SystemReplicaRestartRequest(false) : null, CancellationToken.None);

        ShouldBeRefused(result.Result, StatusCodes.Status400BadRequest, SystemReplicaErrorCodes.RestartConfirmRequired);
        audit.ReceivedCalls().Should().BeEmpty();
        requests.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_restart_is_refused_and_neither_audited_nor_sent_while_host_operations_is_off()
    {
        var restart = () => Controller(DeploymentCapabilities.Off(CapabilitySwitches.HostOperations))
            .Restart("peer", new SystemReplicaRestartRequest(true), CancellationToken.None);

        (await restart.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be(CapabilitySwitches.HostOperations.Capability);
        audit.ReceivedCalls().Should().BeEmpty();
        requests.Asked.Should().BeEmpty();
    }

    private static void ShouldBeRefused(IActionResult? result, int status, string errorCode)
    {
        var refused = result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(status);
        refused.Value.Should().BeOfType<ProblemDetails>().Which.Extensions["errorCode"].Should().Be(errorCode);
    }

    private ReplicasController Controller(IDeploymentCapabilities? capabilities = null) =>
        new(requests, new FakeBackendReplicas("self"), capabilities ?? DeploymentCapabilities.All, audit)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
                },
            },
        };
}
