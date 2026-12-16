using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowEngineClusterSeamsTests
{
    [Fact]
    public void An_engine_told_it_has_peers_without_the_cluster_seams_refuses_and_names_them()
    {
        var refusal = () => Build(isMultiReplica: true, withClusterSeams: false);

        refusal.Should().Throw<InvalidOperationException>(
                "in-process gating across replicas admits more runs than the workflow is configured for")
            .Which.Message.Should()
            .Contain("RunSlotGate").And
            .Contain("FireDedup").And
            .Contain("RunLockProvider").And
            .Contain("RestartGenerations");
    }

    [Fact]
    public void The_same_deployment_with_those_seams_filled_starts()
    {
        WorkflowEngine? engine = null;
        var build = () => engine = Build(isMultiReplica: true, withClusterSeams: true);

        build.Should().NotThrow(
            "the refusal above is about the cluster seams being unanswered, not about declaring peers at all");
        engine!.Dispose();
    }

    [Fact]
    public void One_process_needs_none_of_them()
    {
        WorkflowEngine? engine = null;
        var build = () => engine = Build(isMultiReplica: false, withClusterSeams: false);

        build.Should().NotThrow("in one process each of those seams is what its in-process fallback already is");
        engine!.Dispose();
    }

    private static WorkflowEngine Build(
        bool isMultiReplica, bool withClusterSeams) =>
        TestWorkflowEngine.Create(
            Substitute.For<IServiceScopeFactory>(),
            new WorkflowBlockRegistry([], [], true),
            NullLoggerFactory.Instance,
            TestDomainMetrics.Create(),
            Substitute.For<IWorkflowExecutionNotifier>(),
            Options.Create(new WorkflowOptions()),
            isMultiReplica: isMultiReplica,
            slotGate: withClusterSeams ? Substitute.For<IWorkflowRunSlotGate>() : null,
            fireDedup: withClusterSeams ? Substitute.For<IWorkflowFireDedup>() : null,
            runLock: withClusterSeams ? Substitute.For<IWorkflowRunLockProvider>() : null,
            restartGenerations: withClusterSeams ? new InProcessRestartGenerations() : null,
            answerUnnamedClusterSeams: false,
            runScopes: TestWorkflowEngine.CompileOnlyScopes);
}
