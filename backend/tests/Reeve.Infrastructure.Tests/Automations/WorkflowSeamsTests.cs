using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.Core.Hosting;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowSeamsTests
{
    private readonly IAuditWriter _auditWriter = Substitute.For<IAuditWriter>();

    private ReeveWorkflowAuditSink Sink() => new(_auditWriter, NullLogger<ReeveWorkflowAuditSink>.Instance);

    [Theory]
    [InlineData(WorkflowAuditEventKinds.RunCancelledByDelete, "automation.run.cancelled_by_delete", "Workflow")]
    [InlineData(ReeveWorkflowAuditSink.RefusedAtStart, "automation.run.refused_at_start", "Workflow")]
    [InlineData(WorkflowAuditEventKinds.RunCancelledByUpgrade, "automation.run.cancelled_by_upgrade", "WorkflowExecution")]
    [InlineData(WorkflowAuditEventKinds.ScriptingDenied, "workflow.scripting.denied", "Workflow")]
    [InlineData(WorkflowAuditEventKinds.ExecutionTransitioned, "workflow.execution.transitioned", "WorkflowExecution")]
    [InlineData(WorkflowAuditEventKinds.EndedByRecovery, "workflow.execution.ended_by_recovery", "WorkflowExecution")]
    public async Task EveryKindWritesTheActionNameItAlwaysWrote(string kind, string action, string entityType)
    {
        var actor = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var data = new { Reason = "execution-time" };

        await Sink().WriteAsync(new WorkflowAuditEvent(kind, actor, subject, data));

        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == action
                                    && e.EntityType == entityType
                                    && e.ActorUserId == actor
                                    && e.EntityId == subject
                                    && ReferenceEquals(e.Metadata, data)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnrecordedKindWritesNothing()
    {
        ReeveWorkflowAuditSink.UnrecordedKinds.Should().NotBeEmpty();
        foreach (var kind in ReeveWorkflowAuditSink.UnrecordedKinds)
            await Sink().WriteAsync(new WorkflowAuditEvent(kind, null, Guid.NewGuid(), null));

        await _auditWriter.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public void EveryKindTheLibraryDeclaresIsNamedByTheHost()
    {
        var declared = typeof(WorkflowAuditEventKinds)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToArray();

        declared.Should().NotBeEmpty();
        declared.Should().BeSubsetOf(ReeveWorkflowAuditSink.KnownKinds.Keys.Concat(ReeveWorkflowAuditSink.UnrecordedKinds));
    }

    [Fact]
    public async Task AnUnmappedKindIsStillWritten()
    {
        await Sink().WriteAsync(new WorkflowAuditEvent("run.invented_later", null, Guid.NewGuid(), null));

        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "run.invented_later"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnmappedCapabilityIsDenied()
    {
        var authorizationService = Substitute.For<IAuthorizationService>();
        var principal = Guid.NewGuid();
        authorizationService.GetPermissionCodesAsync(principal, Arg.Any<CancellationToken>())
            .Returns(new[] { PermissionCodes.WorkflowsScripting });

        var authorization = new ReeveWorkflowAuthorization(authorizationService);

        (await authorization.HasCapabilityAsync(principal, WorkflowCapabilities.Scripting)).Should().BeTrue();
        (await authorization.HasCapabilityAsync(principal, "workflow.invented_later")).Should().BeFalse();
    }

    [Fact]
    public async Task ASuspendedGateStopsTheRunBeforeAnythingIsResolved()
    {
        var runScopes = Substitute.For<IWorkflowRunScopeFactory>();
        runScopes.CreateScope().Returns(_ => TestWorkflowEngine.CompileOnlyScopes.CreateScope());
        var gate = Substitute.For<IWorkflowExecutionGate>();
        gate.IsExecutionSuspended.Returns(true);

        using var engine = TestWorkflowEngine.Create(
            Substitute.For<IServiceScopeFactory>(),
            new WorkflowBlockRegistry([], [], true),
            NullLoggerFactory.Instance,
            Substitute.For<IWorkflowMetrics>(),
            Substitute.For<IWorkflowNodeObserver>(),
            Options.Create(new WorkflowOptions()),
            executionGate: gate,
            runScopes: runScopes);
        runScopes.ClearReceivedCalls();

        var outputs = await engine.ExecuteAsync(Guid.NewGuid(), null, null);

        outputs.Should().BeEmpty();
        runScopes.DidNotReceive().CreateScope();
    }
}
