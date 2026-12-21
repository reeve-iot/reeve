using System.Text.Json;
using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowVersionPinningTests
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    public WorkflowVersionPinningTests()
    {
        _scopeFactory.CreateScope().Returns(_scope);
        _scope.ServiceProvider.Returns(_serviceProvider);
    }

    private static string DefWithBlock(string blockTypeId) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
            new { id = "node1", blockTypeId = blockTypeId }
        },
        edges = new[]
        {
            new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "node1", mappings = Array.Empty<object>() }
        }
    });

    private static readonly Guid WaitTriggerId = Guid.NewGuid();

    private static readonly object WaitNode = new
    {
        id = "wait",
        blockTypeId = "WaitForTrigger",
        configuration = new Dictionary<string, object> { ["TriggerIds"] = WaitTriggerId.ToString(), ["TimeoutSeconds"] = 600 }
    };

    private static string WaitThenBlockDef(string downstreamBlockTypeId) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
            WaitNode,
            new { id = "node1", blockTypeId = downstreamBlockTypeId }
        },
        edges = new[]
        {
            new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "wait", mappings = Array.Empty<object>() },
            new { id = "c1", sourceNodeId = "wait", targetNodeId = "node1", mappings = Array.Empty<object>() }
        }
    });

    [Fact]
    public async Task ResumeFromSuspension_runs_pinned_version_not_current()
    {
        var db = TestDbContextFactory.Create(nameof(ResumeFromSuspension_runs_pinned_version_not_current));
        RegisterScopedServices(db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "PinResume", null, WaitThenBlockDef("alpha"), null, null, true, userId, now);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.SaveBothAsync();
        await db.SeedWaitableTriggerAsync(workflow.Id, userId, WaitTriggerId);
        var v1 = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, SeededWorkflow.WellFormed(WaitThenBlockDef("alpha")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        var v2 = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, SeededWorkflow.WellFormed(WaitThenBlockDef("beta")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().WorkflowVersions.AddRange(v1, v2);
        workflow.SetCurrentVersion(v2, now);
        await db.SaveBothAsync();

        var execId = Guid.NewGuid();
        db.WorkflowStore().WorkflowExecutionLogs.Add(new WorkflowExecutionLog(execId, null, workflow.Id, v1.Id, null, WorkflowExecutionStatus.Running, now, 1));
        await db.SaveBothAsync();

        var manifestJson = JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [workflow.Id] = v1.Id });
        var payload = new WorkflowSuspensionStatePayload
        {
            VariablesJson = "{}",
            PreviousOutputsJson = "{}",
            TriggerEnvelopeJson = "{}",
            ExecutionStateId = null,
            PinnedVersionsJson = manifestJson
        };
        var payloadJson = JsonSerializer.Serialize(payload);

        var auditWriter = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        _serviceProvider.GetService(typeof(Reeve.Application.Auditing.IAuditWriter)).Returns(auditWriter);

        var alpha = Substitute.For<IWorkflowBlockPlugin>();
        alpha.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["ran"] = "alpha" });
        var beta = Substitute.For<IWorkflowBlockPlugin>();
        beta.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["ran"] = "beta" });
        var alphaF = Substitute.For<IWorkflowBlockFactory>(); alphaF.BlockTypeId.Returns("alpha"); alphaF.Create().Returns(alpha);
        var betaF = Substitute.For<IWorkflowBlockFactory>(); betaF.BlockTypeId.Returns("beta"); betaF.Create().Returns(beta);

        var registry = new WorkflowBlockRegistry([new WaitForTriggerBlockFactory(TimeProvider.System), alphaF, betaF], [], true);
        var resumer = TestWorkflowEngine.Resumer(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        var ctx = new ResumeContext
        {
            SuspensionId = Guid.NewGuid(),
            ExecutionLogId = execId,
            WorkflowId = workflow.Id,
            BlockId = "wait",
            Kind = WorkflowSuspensionKind.WaitForTrigger,
            OutcomeJson = "{\"outcome\":\"satisfied\"}",
            StatePayloadJson = payloadJson,
            SuspendedAtUtc = now
        };

        await resumer.ResumeFromSuspensionAsync(ctx, CancellationToken.None);

        await alpha.Received(1).ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
        await beta.DidNotReceive().ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());

        var completed = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().FirstAsync(e => e.Id == execId);
        completed.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task ResumeAsync_uses_pinned_version_from_state_row()
    {
        var db = TestDbContextFactory.Create(nameof(ResumeAsync_uses_pinned_version_from_state_row));
        RegisterScopedServices(db);
        var stateStore = new Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore(
            _scopeFactory, Substitute.For<ILogger<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>>());

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "PinnedResumeAsync", null, DefWithBlock("alpha"), null, null, true, userId, now);
        db.WorkflowStore().Workflows.Add(workflow); await db.SaveBothAsync();
        var v1 = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, SeededWorkflow.WellFormed(DefWithBlock("alpha")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        var v2 = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, SeededWorkflow.WellFormed(DefWithBlock("beta")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().WorkflowVersions.AddRange(v1, v2);
        workflow.SetCurrentVersion(v2, now); await db.SaveBothAsync();

        var manifest = JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [workflow.Id] = v1.Id });
        var stateExecId = await stateStore.BeginAsync(workflow.Id, 1, "{}", "manual", "replica-1", manifest);

        var alpha = Substitute.For<IWorkflowBlockPlugin>();
        alpha.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["ran"] = "alpha" });
        var beta = Substitute.For<IWorkflowBlockPlugin>();
        beta.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["ran"] = "beta" });
        var alphaF = Substitute.For<IWorkflowBlockFactory>(); alphaF.BlockTypeId.Returns("alpha"); alphaF.Create().Returns(alpha);
        var betaF = Substitute.For<IWorkflowBlockFactory>(); betaF.BlockTypeId.Returns("beta"); betaF.Create().Returns(beta);
        var registry = new WorkflowBlockRegistry([alphaF, betaF], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()),
            runState: stateStore);

        await engine.ResumeAsync(stateExecId, workflow.Id);

        await alpha.Received(1).ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
        await beta.DidNotReceive().ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_with_pinnedVersionId_runs_that_version_not_current()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_with_pinnedVersionId_runs_that_version_not_current));
        RegisterScopedServices(db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Pinned", null, DefWithBlock("alpha"), null, null, true, userId, now);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.SaveBothAsync();

        var v1 = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, SeededWorkflow.WellFormed(DefWithBlock("alpha")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        var v2 = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, SeededWorkflow.WellFormed(DefWithBlock("beta")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().WorkflowVersions.AddRange(v1, v2);
        workflow.SetCurrentVersion(v2, now);
        await db.SaveBothAsync();

        var alpha = Substitute.For<IWorkflowBlockPlugin>();
        alpha.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["ran"] = "alpha" });
        var beta = Substitute.For<IWorkflowBlockPlugin>();
        beta.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["ran"] = "beta" });

        var alphaF = Substitute.For<IWorkflowBlockFactory>();
        alphaF.BlockTypeId.Returns("alpha");
        alphaF.Create().Returns(alpha);

        var betaF = Substitute.For<IWorkflowBlockFactory>();
        betaF.BlockTypeId.Returns("beta");
        betaF.Create().Returns(beta);

        var registry = new WorkflowBlockRegistry([alphaF, betaF], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        using (ReeveWorkflow.Abstractions.WorkflowRunPinScope.Push(new ReeveWorkflow.Abstractions.WorkflowRunPin { VersionId = v1.Id }))
            await engine.ExecuteAsync(workflow.Id, null, null);

        await alpha.Received(1).ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
        await beta.DidNotReceive().ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());

        var log = db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.WorkflowVersionId.Should().Be(v1.Id);
    }

    [Fact]
    public async Task IsBlockIdempotentAsync_uses_pinned_version()
    {
        var db = TestDbContextFactory.Create(nameof(IsBlockIdempotentAsync_uses_pinned_version));
        RegisterScopedServices(db);
        var userId = Guid.NewGuid(); db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Idem", null, DefWithBlock("idem"), null, null, true, userId, now);
        db.WorkflowStore().Workflows.Add(workflow); await db.SaveBothAsync();
        var v1 = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, SeededWorkflow.WellFormed(DefWithBlock("idem")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        var v2 = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, SeededWorkflow.WellFormed(DefWithBlock("nonidem")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().WorkflowVersions.AddRange(v1, v2); workflow.SetCurrentVersion(v2, now); await db.SaveBothAsync();

        var idemF = Substitute.For<IWorkflowBlockFactory>(); idemF.BlockTypeId.Returns("idem"); idemF.IsIdempotent.Returns(true);
        var nonF = Substitute.For<IWorkflowBlockFactory>(); nonF.BlockTypeId.Returns("nonidem"); nonF.IsIdempotent.Returns(false);
        var registry = new WorkflowBlockRegistry([idemF, nonF], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        (await engine.IsBlockIdempotentAsync(workflow.Id, "node1", v1.Id)).Should().BeTrue();
        (await engine.IsBlockIdempotentAsync(workflow.Id, "node1", null)).Should().BeFalse();
    }

    [Fact]
    public async Task ResumeFromSuspension_fails_when_pinned_version_missing()
    {
        var db = TestDbContextFactory.Create(nameof(ResumeFromSuspension_fails_when_pinned_version_missing));
        RegisterScopedServices(db);
        var userId = Guid.NewGuid(); db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "MissingPin", null, DefWithBlock("alpha"), null, null, true, userId, now);
        db.WorkflowStore().Workflows.Add(workflow); await db.SaveBothAsync();

        var v2 = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, SeededWorkflow.WellFormed(DefWithBlock("alpha")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().WorkflowVersions.Add(v2);
        workflow.SetCurrentVersion(v2, now);
        await db.SaveBothAsync();

        var execId = Guid.NewGuid();
        var missingVersionId = Guid.NewGuid();
        await db.Database.OpenConnectionAsync();
        var conn = db.Database.GetDbConnection();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "ALTER TABLE automation.workflow_execution_logs DISABLE TRIGGER ALL; " +
                $"INSERT INTO automation.workflow_execution_logs " +
                $"(id, workflow_id, workflow_version_id, status, started_at_utc, attempt_number) " +
                $"VALUES ('{execId}', '{workflow.Id}', '{missingVersionId}', 0, '{now:O}', 1); " +
                "ALTER TABLE automation.workflow_execution_logs ENABLE TRIGGER ALL";
            await cmd.ExecuteNonQueryAsync();
        }
        db.ClearBoth();

        var auditWriter = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        _serviceProvider.GetService(typeof(Reeve.Application.Auditing.IAuditWriter)).Returns(auditWriter);

        var payload = new WorkflowSuspensionStatePayload
        {
            VariablesJson = "{}",
            PreviousOutputsJson = "{}",
            TriggerEnvelopeJson = "{}",
            ExecutionStateId = null,
            PinnedVersionsJson = null
        };
        var payloadJson = JsonSerializer.Serialize(payload);

        var registry = new WorkflowBlockRegistry([], [], true);
        var resumer = TestWorkflowEngine.Resumer(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        var ctx = new ResumeContext
        {
            SuspensionId = Guid.NewGuid(),
            ExecutionLogId = execId,
            WorkflowId = workflow.Id,
            BlockId = "wait",
            Kind = WorkflowSuspensionKind.WaitForTrigger,
            OutcomeJson = "{\"outcome\":\"satisfied\"}",
            StatePayloadJson = payloadJson,
            SuspendedAtUtc = now
        };

        await resumer.ResumeFromSuspensionAsync(ctx, CancellationToken.None);

        var log = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().FirstAsync(e => e.Id == execId);
        log.Status.Should().Be(WorkflowExecutionStatus.Failed);
        (log.ErrorMessage ?? "").Should().Contain("pinned_version_unavailable");
    }

    [Fact]
    public async Task ResumeFromSuspension_refuses_a_run_that_has_already_ended()
    {
        var db = TestDbContextFactory.Create(nameof(ResumeFromSuspension_refuses_a_run_that_has_already_ended));
        RegisterScopedServices(db);
        var userId = Guid.NewGuid(); db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "AlreadyOver", null, DefWithBlock("alpha"), null, null, true, userId, now);
        db.WorkflowStore().Workflows.Add(workflow); await db.SaveBothAsync();

        var version = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, SeededWorkflow.WellFormed(DefWithBlock("alpha")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().WorkflowVersions.Add(version);
        workflow.SetCurrentVersion(version, now);
        await db.SaveBothAsync();

        var execId = Guid.NewGuid();
        await db.Database.OpenConnectionAsync();
        var conn = db.Database.GetDbConnection();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                $"INSERT INTO automation.workflow_execution_logs " +
                $"(id, workflow_id, workflow_version_id, status, started_at_utc, attempt_number) " +
                $"VALUES ('{execId}', '{workflow.Id}', '{version.Id}', 3, '{now:O}', 1)";
            await cmd.ExecuteNonQueryAsync();
        }
        db.ClearBoth();

        var auditWriter = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        _serviceProvider.GetService(typeof(Reeve.Application.Auditing.IAuditWriter)).Returns(auditWriter);

        var payloadJson = JsonSerializer.Serialize(new WorkflowSuspensionStatePayload
        {
            VariablesJson = "{}",
            PreviousOutputsJson = "{}",
            TriggerEnvelopeJson = "{}",
            ExecutionStateId = null,
            PinnedVersionsJson = null
        });

        var resumer = TestWorkflowEngine.Resumer(
            _scopeFactory, new WorkflowBlockRegistry([], [], true), _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        var outcome = await resumer.ResumeFromSuspensionAsync(new ResumeContext
        {
            SuspensionId = Guid.NewGuid(),
            ExecutionLogId = execId,
            WorkflowId = workflow.Id,
            BlockId = "wait",
            Kind = WorkflowSuspensionKind.WaitForTrigger,
            OutcomeJson = "{\"outcome\":\"satisfied\"}",
            StatePayloadJson = payloadJson,
            SuspendedAtUtc = now
        }, CancellationToken.None);

        outcome.Should().Be(WorkflowResumeOutcome.Abandoned,
            "putting the wait back would take this run again on every pass for ever");

        var log = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().FirstAsync(e => e.Id == execId);
        log.Status.Should().Be(WorkflowExecutionStatus.Cancelled, "the ending it already had stands");
    }

    [Fact]
    public async Task ResumeFromSuspension_whole_tree_pin_survives_child_republish()
    {
        var db = TestDbContextFactory.Create(nameof(ResumeFromSuspension_whole_tree_pin_survives_child_republish));
        RegisterScopedServices(db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var childId = Guid.NewGuid();
#pragma warning disable CS0618
        var childWorkflow = SeededWorkflow.New(childId, "PinChild", null, DefWithBlock("childalpha"), null, null, true, userId, now);
#pragma warning restore CS0618
        db.WorkflowStore().Workflows.Add(childWorkflow);
        await db.SaveBothAsync();

        var childV1 = new WorkflowVersion(Guid.NewGuid(), childId, 1, SeededWorkflow.WellFormed(DefWithBlock("childalpha")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        var childV2 = new WorkflowVersion(Guid.NewGuid(), childId, 2, SeededWorkflow.WellFormed(DefWithBlock("childbeta")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().WorkflowVersions.AddRange(childV1, childV2);
        childWorkflow.SetCurrentVersion(childV2, now);
        await db.SaveBothAsync();

        var parentDef = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                WaitNode,
                new
                {
                    id = "sub",
                    blockTypeId = "SubWorkflow",
                    configuration = new Dictionary<string, string> { ["WorkflowId"] = childId.ToString() }
                }
            },
            edges = new[]
            {
                new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "wait", mappings = Array.Empty<object>() },
                new { id = "c1", sourceNodeId = "wait", targetNodeId = "sub", mappings = Array.Empty<object>() }
            }
        });

#pragma warning disable CS0618
        var parentWorkflow = SeededWorkflow.New(Guid.NewGuid(), "PinParent", null, parentDef, null, null, true, userId, now);
#pragma warning restore CS0618
        db.WorkflowStore().Workflows.Add(parentWorkflow);
        await db.SaveBothAsync();
        await db.SeedWaitableTriggerAsync(parentWorkflow.Id, userId, WaitTriggerId);

        var parentV1 = new WorkflowVersion(Guid.NewGuid(), parentWorkflow.Id, 1, SeededWorkflow.WellFormed(parentDef), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().WorkflowVersions.Add(parentV1);
        parentWorkflow.SetCurrentVersion(parentV1, now);
        await db.SaveBothAsync();

        var execId = Guid.NewGuid();
        db.WorkflowStore().WorkflowExecutionLogs.Add(new WorkflowExecutionLog(execId, null, parentWorkflow.Id, parentV1.Id, null, WorkflowExecutionStatus.Running, now, 1));
        await db.SaveBothAsync();

        var manifestJson = JsonSerializer.Serialize(new Dictionary<Guid, Guid>
        {
            [parentWorkflow.Id] = parentV1.Id,
            [childId] = childV1.Id
        });
        var payload = new WorkflowSuspensionStatePayload
        {
            VariablesJson = "{}",
            PreviousOutputsJson = "{}",
            TriggerEnvelopeJson = "{}",
            ExecutionStateId = null,
            PinnedVersionsJson = manifestJson
        };
        var payloadJson = JsonSerializer.Serialize(payload);

        var auditWriter = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        _serviceProvider.GetService(typeof(Reeve.Application.Auditing.IAuditWriter)).Returns(auditWriter);

        ReeveWorkflow.Abstractions.WorkflowRunPin? capturedPin = null;
        var innerEngine = Substitute.For<IWorkflowEngine>();
        innerEngine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {{
                capturedPin = ReeveWorkflow.Abstractions.WorkflowRunPinScope.Consume();
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            }});
        _serviceProvider.GetService(typeof(IWorkflowEngine)).Returns(innerEngine);
        _serviceProvider.GetService(typeof(Reeve.Infrastructure.Automations.IWorkflowEnabledGate)).Returns(TestWorkflowEnabledGate.AllEnabled);

        var childalphaF = Substitute.For<IWorkflowBlockFactory>(); childalphaF.BlockTypeId.Returns("childalpha");
        var childalphaBlock = Substitute.For<IWorkflowBlockPlugin>();
        childalphaF.Create().Returns(childalphaBlock);
        var childbetaF = Substitute.For<IWorkflowBlockFactory>(); childbetaF.BlockTypeId.Returns("childbeta");
        var childbetaBlock = Substitute.For<IWorkflowBlockPlugin>();
        childbetaF.Create().Returns(childbetaBlock);

        var registry = new WorkflowBlockRegistry(
            [new WaitForTriggerBlockFactory(TimeProvider.System), new AuthorizingSubWorkflowBlockFactory(), childalphaF, childbetaF], [], true);
        var resumer = TestWorkflowEngine.Resumer(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        var ctx = new ResumeContext
        {
            SuspensionId = Guid.NewGuid(),
            ExecutionLogId = execId,
            WorkflowId = parentWorkflow.Id,
            BlockId = "wait",
            Kind = WorkflowSuspensionKind.WaitForTrigger,
            OutcomeJson = "{\"outcome\":\"satisfied\"}",
            StatePayloadJson = payloadJson,
            SuspendedAtUtc = now
        };

        await resumer.ResumeFromSuspensionAsync(ctx, CancellationToken.None);

        await innerEngine.Received(1).ExecuteAsync(
            childId,
            Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(),
            Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());

        capturedPin.Should().NotBeNull("without a pin the child silently runs its current version");
        capturedPin!.VersionId.Should().Be(childV1.Id, "restored from the manifest");
        capturedPin.VersionId.Should().NotBe(childV2.Id, "the republished version must not become the pin");

        var log = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().FirstAsync(e => e.Id == execId);
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task The_librarys_read_of_a_run_carries_the_manifest_that_was_stored_with_it()
    {
        var db = TestDbContextFactory.Create(
            nameof(The_librarys_read_of_a_run_carries_the_manifest_that_was_stored_with_it));
        RegisterScopedServices(db);

        var stateStore = new Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore(
            _scopeFactory, Substitute.For<ILogger<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>>());

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

#pragma warning disable CS0618
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "ClaimPin", null, DefWithBlock("alpha"), null, null, true, userId, now);
#pragma warning restore CS0618
        db.WorkflowStore().Workflows.Add(workflow);
        await db.SaveBothAsync();

        var wfId = workflow.Id;
        var verId = Guid.NewGuid();

        var manifestJson = JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [wfId] = verId });
        var execId = await stateStore.BeginAsync(wfId, 1, "{}", "manual", "replica-A", manifestJson);
        db.ClearBoth();

        var row = await ((ReeveWorkflow.Core.Hosting.IWorkflowRunStateStore)stateStore)
            .GetAsync(execId, CancellationToken.None);

        row.Should().NotBeNull();
        row!.PinnedVersionsJson.Should().NotBeNullOrWhiteSpace(
            "a read that drops the column leaves the resume pinning nothing");

        var deserialized = JsonSerializer.Deserialize<Dictionary<Guid, Guid>>(row.PinnedVersionsJson!);
        deserialized.Should().NotBeNull("stored manifest must deserialize");
        deserialized.Should().ContainKey(wfId).WhoseValue.Should().Be(verId,
            "the deserialized manifest must round-trip to the same {wfId → verId} map");
    }

    [Fact]
    public async Task ResumeAsync_row_without_manifest_hard_fails_at_sub_workflow_not_runs_current_child()
    {
        var db = TestDbContextFactory.Create(
            nameof(ResumeAsync_row_without_manifest_hard_fails_at_sub_workflow_not_runs_current_child));
        RegisterScopedServices(db);

        var stateStore = new Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore(
            _scopeFactory, Substitute.For<ILogger<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>>());

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var childId = Guid.NewGuid();
#pragma warning disable CS0618
        var childWorkflow = SeededWorkflow.New(childId, "Child", null, DefWithBlock("childcurrent"), null, null, true, userId, now);
#pragma warning restore CS0618
        db.WorkflowStore().Workflows.Add(childWorkflow);
        await db.SaveBothAsync();

        var childV1 = new WorkflowVersion(Guid.NewGuid(), childId, 1, SeededWorkflow.WellFormed(DefWithBlock("childcurrent")), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().WorkflowVersions.Add(childV1);
        childWorkflow.SetCurrentVersion(childV1, now);
        await db.SaveBothAsync();

        var parentDef = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new
                {
                    id = "sw1",
                    blockTypeId = "SubWorkflow",
                    configuration = new Dictionary<string, string> { ["WorkflowId"] = childId.ToString() }
                }
            },
            edges = new[]
            {
                new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "sw1", mappings = Array.Empty<object>() }
            }
        });

#pragma warning disable CS0618
        var parentWorkflow = SeededWorkflow.New(Guid.NewGuid(), "ParentWithSubWF", null, parentDef, null, null, true, userId, now);
#pragma warning restore CS0618
        db.WorkflowStore().Workflows.Add(parentWorkflow);
        await db.SaveBothAsync();

        var parentV1 = new WorkflowVersion(Guid.NewGuid(), parentWorkflow.Id, 1, SeededWorkflow.WellFormed(parentDef), null, null, userId, now,
            changeMessage: null, isPublished: true, publishedAtUtc: now);
        db.WorkflowStore().WorkflowVersions.Add(parentV1);
        parentWorkflow.SetCurrentVersion(parentV1, now);
        await db.SaveBothAsync();

        var stateExecId = await stateStore.BeginAsync(
            parentWorkflow.Id, 1, "{}", "manual", "replica-1", pinnedVersionsJson: null);

        var childCurrentBlock = Substitute.For<IWorkflowBlockPlugin>();
        childCurrentBlock.ExecuteAsync(
                Arg.Any<IReadOnlyDictionary<string, object?>>(),
                Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?>());

        var childCurrentF = Substitute.For<IWorkflowBlockFactory>();
        childCurrentF.BlockTypeId.Returns("childcurrent");
        childCurrentF.Create().Returns(childCurrentBlock);

        var innerEngine = Substitute.For<IWorkflowEngine>();
        _serviceProvider.GetService(typeof(IWorkflowEngine)).Returns(innerEngine);
        _serviceProvider.GetService(typeof(Reeve.Infrastructure.Automations.IWorkflowEnabledGate)).Returns(TestWorkflowEnabledGate.AllEnabled);

        var registry = new WorkflowBlockRegistry([new AuthorizingSubWorkflowBlockFactory(), childCurrentF], [], true);

        var engine = TestWorkflowEngine.Create(
            _scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()),
            runState: stateStore);

        try
        {
            await engine.ResumeAsync(stateExecId, parentWorkflow.Id);
        }
        catch
        {
        }

        await innerEngine.DidNotReceive().ExecuteAsync(
            Arg.Any<Guid>(), Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(),
            Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());

        var logs = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .Where(e => e.WorkflowId == parentWorkflow.Id)
            .ToListAsync();
        logs.Should().NotBeEmpty("ResumeAsync must have started a new execution");
        logs.Should().NotBeEmpty().And.OnlyContain(e => e.Status == WorkflowExecutionStatus.Failed,
            "the run must have failed at the SubWorkflow block (child absent from manifest), not succeeded silently");
    }

    private void RegisterScopedServices(Reeve.Infrastructure.Persistence.ReeveDbContext db)
    {
        WorkflowContextForTests.ServedBy(_serviceProvider, db);
        var blocks = new WorkflowBlockRegistry([], [], true);
        _serviceProvider.GetService(typeof(IWorkflowService)).Returns(new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks), WorkflowContextForTests.CatalogOver(db, blocks), new TestClock(DateTimeOffset.UtcNow), blocks, new TriggerPluginRegistry([], []), Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All));
    }

}
