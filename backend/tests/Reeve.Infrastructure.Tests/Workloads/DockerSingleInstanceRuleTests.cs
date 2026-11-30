using AwesomeAssertions;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class DockerSingleInstanceRuleTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private static WorkloadInstance Row(WorkloadProviderId? provider, params (WorkloadInstanceState State, WorkloadStateReason Reason)[] path)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "bridge", Now);
        if (provider is { } bound)
        {
            row.SetProvider(bound, Now);
        }

        foreach (var (state, reason) in path)
        {
            row.TransitionTo(state, reason, null, Now);
        }

        return row;
    }

    private static (WorkloadInstanceState, WorkloadStateReason) Deploying => (WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning);
    private static (WorkloadInstanceState, WorkloadStateReason) Healthy => (WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved);

    private static WorkloadInstance Docker(params (WorkloadInstanceState, WorkloadStateReason)[] path) => Row(DockerProvider.Id, path);

    [Fact]
    public void A_single_backend_is_never_refused()
    {
        var rows = new[] { Docker(Deploying, Healthy) };

        DockerSingleInstanceRule.Evaluate(clustered: false, DockerProvider.Id, rows).Should().BeNull();
    }

    [Fact]
    public void A_clustered_host_with_docker_stored_as_the_selection_is_refused()
    {
        var refusal = DockerSingleInstanceRule.Evaluate(clustered: true, DockerProvider.Id, []);

        refusal.Should().NotBeNull();
        refusal!.SelectionIsDocker.Should().BeTrue();
        refusal.DockerRowCount.Should().Be(0);
    }

    [Fact]
    public void A_clustered_host_with_a_live_docker_row_is_refused_whatever_the_selection()
    {
        var rows = new[]
        {
            Docker(Deploying),
            Docker(Deploying, Healthy),
            Docker(Deploying, (WorkloadInstanceState.Failed, WorkloadStateReason.HealthLost)),
        };

        var refusal = DockerSingleInstanceRule.Evaluate(clustered: true, selected: null, rows);

        refusal.Should().NotBeNull();
        refusal!.SelectionIsDocker.Should().BeFalse();
        refusal.DockerRowCount.Should().Be(3);
    }

    [Fact]
    public void Rows_the_host_froze_do_not_count()
    {
        var externallyManaged = Docker(Deploying, (WorkloadInstanceState.ExternallyManaged, WorkloadStateReason.ExternalHealthObserved));
        var heldExternallyManaged = Docker(
            Deploying,
            (WorkloadInstanceState.ExternallyManaged, WorkloadStateReason.ExternalHealthObserved),
            (WorkloadInstanceState.Suspended, WorkloadStateReason.SuspendedByHostExternallyManaged));

        DockerSingleInstanceRule.Evaluate(clustered: true, selected: null, [externallyManaged, heldExternallyManaged])
            .Should().BeNull();
    }

    [Fact]
    public void A_row_mid_switch_still_counts()
    {
        var switching = Docker(Deploying, Healthy, (WorkloadInstanceState.Switching, WorkloadStateReason.SuspendedByHost));

        DockerSingleInstanceRule.Evaluate(clustered: true, selected: null, [switching])!.DockerRowCount.Should().Be(1);
    }

    [Theory]
    [InlineData(WorkloadInstanceState.Suspended, WorkloadStateReason.OperatorPaused)]
    [InlineData(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling)]
    [InlineData(WorkloadInstanceState.Unknown, WorkloadStateReason.ProviderUnreachable)]
    public void A_row_the_engine_still_acts_on_counts(WorkloadInstanceState state, WorkloadStateReason reason)
    {
        var row = Docker(Deploying, Healthy, (state, reason));

        DockerSingleInstanceRule.Evaluate(clustered: true, selected: null, [row])!.DockerRowCount.Should().Be(1);
    }

    [Fact]
    public void Other_providers_and_rows_that_never_deployed_pass()
    {
        var rows = new[]
        {
            Row(KubernetesProvider.Id, Deploying, Healthy),
            Row(ManualProvider.Id, Deploying, Healthy),
            Row(provider: null),
        };

        DockerSingleInstanceRule.Evaluate(clustered: true, KubernetesProvider.Id, rows).Should().BeNull();
        DockerSingleInstanceRule.Evaluate(clustered: true, ManualProvider.Id, rows).Should().BeNull();
        DockerSingleInstanceRule.Evaluate(clustered: true, selected: null, rows).Should().BeNull();
    }

    [Fact]
    public void The_row_count_covers_only_the_rows_that_are_refused()
    {
        var live = Docker(Deploying, Healthy);
        var frozen = Docker(Deploying, (WorkloadInstanceState.ExternallyManaged, WorkloadStateReason.ExternalHealthObserved));
        var other = Row(ManualProvider.Id, Deploying, Healthy);

        DockerSingleInstanceRule.Evaluate(clustered: true, selected: null, [live, frozen, other])!
            .DockerRowCount.Should().Be(1);
    }

    private const string Head = "The Docker workload provider runs on a single backend instance, and this backend is clustered (Coordination:Clustered=true). ";

    private const string Tail = "Run one backend with Coordination:Clustered unset or false and the Docker socket mounted; that works whatever "
        + "state the workloads are in. To cluster, first switch each Healthy or Degraded Docker workload to Manual, "
        + "uninstall the others, and set the workload provider to Automatic. See docs/operations/troubleshooting.md.";

    [Fact]
    public void The_refusal_message_names_a_docker_selection_alone()
    {
        new DockerSingleInstanceRefusal(true, 0).Message.Should().Be(
            Head + "The orchestrator settings select Docker, or automatic detection resolves to it. " + Tail);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void The_refusal_message_counts_the_docker_rows_alone(int rows)
    {
        new DockerSingleInstanceRefusal(false, rows).Message.Should().Be(Head + $"{rows} workload(s) are still managed on Docker. " + Tail);
    }

    [Fact]
    public void The_refusal_message_names_the_selection_and_the_rows_together()
    {
        new DockerSingleInstanceRefusal(true, 2).Message.Should().Be(
            Head + "The orchestrator settings select Docker, or automatic detection resolves to it. 2 workload(s) are still managed on Docker. " + Tail);
    }

    [Fact]
    public void The_message_of_a_clustered_refusal_comes_from_the_rule_s_own_counts()
    {
        var refusal = DockerSingleInstanceRule.Evaluate(clustered: true, DockerProvider.Id, [Docker(Deploying, Healthy), Docker(Deploying, Healthy)])!;

        refusal.Message.Should().Be(new DockerSingleInstanceRefusal(true, 2).Message);
    }
}
