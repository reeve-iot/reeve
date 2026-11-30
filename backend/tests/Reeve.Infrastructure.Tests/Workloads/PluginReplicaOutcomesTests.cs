using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Tests.Shared;
using Xunit;
using static Reeve.Tests.Shared.TestBlockRetirements;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class PluginReplicaOutcomesTests
{
    private const string TypeId = "acme.notify";
    private const string Self = "replica-a";

    private readonly PluginRuntimeRecords _records = TestPluginRuntimeRecords.Create();
    private readonly IPluginRollCensus _census = Substitute.For<IPluginRollCensus>();
    private readonly IModuleSwapCoordinator _coordinator = Substitute.For<IModuleSwapCoordinator>();
    private readonly ReplicaProcessIdentity _process;

    public PluginReplicaOutcomesTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(Self);
        _process = new ReplicaProcessIdentity(identity);
    }

    [Fact]
    public async Task Each_counted_replica_is_listed_with_its_own_update_and_uninstall_outcome()
    {
        var peerB = new RollCensusMember("replica-b", Guid.NewGuid());
        var peerC = new RollCensusMember("replica-c", Guid.NewGuid());
        _census.ReadAsync(Arg.Any<CancellationToken>()).Returns([new RollCensusMember(Self, _process.Local.ProcessId), peerC, peerB]);
        _records.RecordBlocks(TypeId, BlockSwapOutcome.AfterRestart("2.0.0", "block `acme.notify.send` changed shape"));
        _records.RecordRetirement(TypeId, BlockRetirementOutcome.Kept([new LiveBlockRun(Guid.NewGuid(), Guid.NewGuid(), "Morning", WorkflowExecutionStateStatus.Running)]));
        _coordinator.ReadReport("replica-b", TypeId, peerB.Incarnation).Returns(Report("replica-b") with
        {
            Blocks = BlockSwapOutcome.Live("2.0.0", ["other.block"]),
            Retirement = new BlockRetirementReport(BlockRetirementResult.Removed, 0, null),
        });

        var outcomes = await Reader().ReadOutcomesAsync(TypeId, CancellationToken.None);

        outcomes.CensusFault.Should().BeNull();
        outcomes.Replicas.Select(row => row.ReplicaId).Should().Equal(Self, "replica-b", "replica-c");
        var own = outcomes.Replicas[0];
        own.IsServing.Should().BeTrue();
        own.Update.Should().Be(new PluginReplicaBlockUpdateResponse("2.0.0", "afterRestart", "block `acme.notify.send` changed shape", []));
        own.Uninstall.Should().Be(new PluginReplicaBlockUninstallResponse("kept", 1, null));
        var peer = outcomes.Replicas[1];
        peer.Should().Match<PluginReplicaOutcomeResponse>(row => row.Reported && !row.IsServing);
        peer.Update!.Result.Should().Be("swapped");
        peer.Update.Refused.Should().Equal("other.block");
        peer.Uninstall!.Result.Should().Be("removed");
        outcomes.Replicas[2].Should().Match<PluginReplicaOutcomeResponse>(row => !row.Reported && row.Update == null && row.Uninstall == null,
            "a peer that published nothing for the type, or does not report one, has no outcome to show");
    }

    [Fact]
    public async Task A_census_that_cannot_be_read_lists_only_the_serving_replica_and_says_why()
    {
        _census.ReadAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("the cluster members omit this replica"));
        _records.RecordRetirement(TypeId, BlockRetirementOutcome.Removed);

        var outcomes = await Reader().ReadOutcomesAsync(TypeId, CancellationToken.None);

        outcomes.CensusFault.Should().NotBeNullOrWhiteSpace();
        outcomes.Replicas.Should().ContainSingle().Which.Uninstall!.Result.Should().Be("removed");
    }

    [Fact]
    public async Task The_plugin_s_block_ids_include_those_a_peer_kept_after_this_replica_removed_its_own()
    {
        var peer = new RollCensusMember("replica-b", Guid.NewGuid());
        _census.ReadAsync(Arg.Any<CancellationToken>()).Returns([new RollCensusMember(Self, _process.Local.ProcessId), peer]);
        _records.RecordRetirement(TypeId, BlockRetirementOutcome.Removed with { BlockTypeIds = ["acme.notify.send"] });
        _coordinator.ReadReport("replica-b", TypeId, peer.Incarnation).Returns(Report("replica-b") with
        {
            Retirement = new BlockRetirementReport(BlockRetirementResult.Kept, 1, null) { BlockTypeIds = ["acme.notify.send", "acme.notify.ring"] },
        });

        var ids = await Reader().ReadAsync(TypeId, CancellationToken.None);

        ids.Should().BeEquivalentTo(["acme.notify.send", "acme.notify.ring"],
            "this replica's registry no longer has the blocks, the peer's runs still use them");
    }

    [Fact]
    public async Task A_replica_that_never_held_the_blocks_reads_them_from_the_peer_that_keeps_them()
    {
        var peer = new RollCensusMember("replica-b", Guid.NewGuid());
        _census.ReadAsync(Arg.Any<CancellationToken>()).Returns([peer]);
        _coordinator.ReadReport("replica-b", TypeId, peer.Incarnation).Returns(Report("replica-b") with
        {
            Retirement = new BlockRetirementReport(BlockRetirementResult.Kept, 1, null) { BlockTypeIds = ["acme.notify.send"] },
        });

        (await Reader().ReadAsync(TypeId, CancellationToken.None)).Should().BeEquivalentTo(["acme.notify.send"]);
    }

    [Fact]
    public async Task A_census_that_cannot_be_read_leaves_the_block_ids_this_replica_knows()
    {
        _census.ReadAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("a counted peer has no fresh section"));
        _records.RecordRetirement(TypeId, BlockRetirementOutcome.Removed with { BlockTypeIds = ["acme.notify.send"] });

        var ids = await Reader(RegistryOwning(TypeId, "acme.notify.ring")).ReadAsync(TypeId, CancellationToken.None);

        ids.Should().BeEquivalentTo(["acme.notify.send", "acme.notify.ring"], "an unhealthy peer must not fail the plugin's run list");
    }

    [Fact]
    public async Task An_installed_plugin_s_block_ids_come_from_this_replica_s_registry()
    {
        _census.ReadAsync(Arg.Any<CancellationToken>()).Returns([new RollCensusMember(Self, _process.Local.ProcessId)]);

        (await Reader(RegistryOwning(TypeId, "acme.notify.send")).ReadAsync(TypeId, CancellationToken.None)).Should().BeEquivalentTo(["acme.notify.send"]);
    }

    private PluginReplicaOutcomes Reader(WorkflowBlockRegistry? registry = null) =>
        new(_census, _coordinator, _records, _process, registry ?? new WorkflowBlockRegistry([], []));

    private static ReplicaTypeReport Report(string replicaId) =>
        new(replicaId, TypeId, Guid.NewGuid(), 1, ReplicaTypeState.NotRegistered, null, SafeModeCause.Off, []);
}
