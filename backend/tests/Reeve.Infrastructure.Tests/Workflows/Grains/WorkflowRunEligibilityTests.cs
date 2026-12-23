#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Machine.Kernel;
using NSubstitute;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunEligibilityTests
{
    private const string PluginTypeId = "acme.plugin";

    private readonly ReplicaEligibility replica = new();
    private readonly IWorkflowBlockPools pools = Substitute.For<IWorkflowBlockPools>();
    private readonly IHostApplicationLifetime lifetime = Substitute.For<IHostApplicationLifetime>();

    [Fact]
    public async Task A_registered_host_block_is_eligible() =>
        (await CheckAsync("host-block")).Should().BeOfType<MachineEligibility.Eligible>();

    [Fact]
    public async Task A_block_that_is_not_registered_is_unavailable() =>
        (await CheckAsync("unknown")).Should().BeOfType<MachineEligibility.BlockUnavailable>();

    [Fact]
    public async Task A_fenced_replica_is_ineligible_whatever_the_block()
    {
        replica.Fence();

        (await CheckAsync("unknown")).Should().BeOfType<MachineEligibility.HostIneligible>();
    }

    [Fact]
    public async Task A_stopping_replica_is_ineligible_whatever_the_block()
    {
        using var stopping = new CancellationTokenSource();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        await stopping.CancelAsync();

        (await CheckAsync("host-block")).Should().BeOfType<MachineEligibility.HostIneligible>();
    }

    [Theory]
    [InlineData(false, typeof(MachineEligibility.BlockUnavailable))]
    [InlineData(true, typeof(MachineEligibility.Eligible))]
    public async Task A_pooled_block_is_eligible_only_while_its_pool_serves_the_plugin_type(bool served, Type expected)
    {
        pools.Serves(PluginTypeId).Returns(served);

        (await CheckAsync("pooled-block")).Should().BeOfType(expected);
    }

    private async Task<MachineEligibility> CheckAsync(string blockTypeId)
    {
        var host = SubstituteBlockFactory.Create();
        host.BlockTypeId.Returns("host-block");
        var owner = new PooledPartsOwner(PluginTypeId, new Reeve.Infrastructure.Plugins.Builds.PluginBuildRef.InDirectory("/unused/plugin.dll"), "1.0.0", PluginManifestPermissions.Empty, PooledPartsRig.NoParts);
        var pooled = new PooledWorkflowBlockFactory(owner, new BlockTypeDescriptor(
            "pooled-block", "Pooled", "", "test", [], [], [], false, false, null, false, false, false, [], [], false, false, false, null));
        var registry = new WorkflowBlockRegistry([host, pooled], [], scriptingOn: true);
        return await new WorkflowRunEligibility(replica, registry, pools, lifetime).CheckAsync(blockTypeId, CancellationToken.None);
    }
}
