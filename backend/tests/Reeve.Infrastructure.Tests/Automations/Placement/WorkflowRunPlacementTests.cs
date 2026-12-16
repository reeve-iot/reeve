using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Placement;
using Reeve.Infrastructure.Cluster;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Placement;

public sealed class WorkflowRunPlacementTests
{
    private static readonly Dictionary<string, string> Owners = new(StringComparer.OrdinalIgnoreCase)
    {
        ["acme.echo"] = "acme",
        ["zeta.count"] = "zeta",
        ["near.read"] = "near",
    };

    private readonly FixedPoolHostRule rule = FixedPoolHostRule.Never()
        .Placing("acme", "pool-b")
        .Placing("zeta", "pool-a")
        .Placing("near", "pool-here")
        .HostedElsewhere("pool-a", "pool-b");

    private readonly HashSet<string> published = new(StringComparer.Ordinal);

    [Fact]
    public void A_run_whose_pooled_blocks_all_sit_in_pools_hosted_elsewhere_goes_to_the_owner_of_the_first_pool_and_names_them_all()
    {
        var placement = Service(clustered: true).Of(["WorkflowInput", "acme.echo", "zeta.count", "Math"]);

        var host = placement.Should().BeOfType<WorkflowRunPlacement.PoolHost>().Subject;
        host.Pools.Should().Equal(["pool-a", "pool-b"]);
        host.Key.Should().Be(PoolHostKey.Of("pool-a"));
    }

    [Fact]
    public void A_run_that_also_uses_a_pool_this_replica_hosts_starts_here()
    {
        Service(clustered: true).Of(["acme.echo", "near.read"]).Should().Be(WorkflowRunPlacement.Here,
            "moving the run would turn the calls of the local pool into forwards");
    }

    [Fact]
    public void A_run_without_pooled_blocks_starts_here()
    {
        Service(clustered: true).Of(["WorkflowInput", "Math", "unknown.block"]).Should().Be(WorkflowRunPlacement.Here);
    }

    [Fact]
    public async Task An_unclustered_backend_starts_every_run_here_without_reading_the_workflow()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();

        var placement = await Service(clustered: false, scopes).ForWorkflowAsync(Guid.NewGuid(), CancellationToken.None);

        placement.Should().Be(WorkflowRunPlacement.Here);
        scopes.DidNotReceive().CreateScope();
    }

    [Fact]
    public void A_replica_hosts_a_run_only_when_it_publishes_a_session_of_every_pool_the_run_names()
    {
        published.Add("pool-a");
        var service = Service(clustered: true);

        service.HostsAll(["pool-a"]).Should().BeTrue();
        service.HostsAll(["pool-a", "pool-b"]).Should().BeFalse();
        service.HostsAll([]).Should().BeFalse("a forward that names no pool has no host");
    }

    private WorkflowRunPlacementService Service(bool clustered, IServiceScopeFactory? scopes = null) =>
        new(scopes ?? Substitute.For<IServiceScopeFactory>(), new Coordination(clustered), Owners.GetValueOrDefault, rule, published.Contains);

    private sealed class Coordination(bool clustered) : IOwnershipCoordinationMode
    {
        public bool IsClustered { get; } = clustered;
    }
}
