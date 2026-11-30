using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class WorkloadSessionOwnershipTests
{
    private static readonly Guid CallerPluginInstance = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const string PluginTypeId = "matter";
    private const string WorkloadId = "matter-adapter";

    private static WorkloadInstance Instance(Guid id, string workloadId = WorkloadId) =>
        WorkloadInstance.Create(id, CallerPluginInstance, PluginTypeId, workloadId, DateTimeOffset.UtcNow);

    private static (WorkloadCommandSender Sender, IWorkloadSessionRegistry Registry) Build(
        params WorkloadInstance[] ownedInstances)
    {
        var repo = Substitute.For<IWorkloadInstanceRepository>();
        repo.ListByPluginInstanceAsync(CallerPluginInstance, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(ownedInstances));
        var registry = Substitute.For<IWorkloadSessionRegistry>();
        return (new WorkloadCommandSender(CallerPluginInstance, repo, registry), registry);
    }

    [Fact]
    public async Task Reports_Local_when_this_replica_holds_the_socket()
    {
        var instance = Instance(Guid.NewGuid());
        var (sender, registry) = Build(instance);
        registry.GetLocalityAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionLocality>(WorkloadSessionLocality.Local));

        var ownership = await sender.GetSessionOwnershipAsync(WorkloadId);

        ownership.Should().Be(WorkloadSessionOwnership.Local);
    }

    [Fact]
    public async Task Reports_Remote_when_a_peer_replica_holds_the_socket()
    {
        var instance = Instance(Guid.NewGuid());
        var (sender, registry) = Build(instance);
        registry.GetLocalityAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionLocality>(WorkloadSessionLocality.Remote));

        var ownership = await sender.GetSessionOwnershipAsync(WorkloadId);

        ownership.Should().Be(WorkloadSessionOwnership.Remote);
    }

    [Fact]
    public async Task Reports_NoTarget_when_the_caller_owns_no_such_workload()
    {
        var (sender, registry) = Build(Instance(Guid.NewGuid(), workloadId: "some-other-adapter"));

        var ownership = await sender.GetSessionOwnershipAsync(WorkloadId);

        ownership.Should().Be(WorkloadSessionOwnership.NoTarget);
        await registry.DidNotReceiveWithAnyArgs().GetLocalityAsync(default, default);
    }

    [Fact]
    public async Task Reports_NoSession_when_the_workload_is_offline_everywhere()
    {
        var instance = Instance(Guid.NewGuid());
        var (sender, registry) = Build(instance);
        registry.GetLocalityAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionLocality>(WorkloadSessionLocality.NoSession));

        var ownership = await sender.GetSessionOwnershipAsync(WorkloadId);

        ownership.Should().Be(WorkloadSessionOwnership.NoSession);
    }

    [Fact]
    public async Task Reports_Unknown_when_the_registry_cannot_determine_ownership()
    {
        var instance = Instance(Guid.NewGuid());
        var (sender, registry) = Build(instance);
        registry.GetLocalityAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionLocality>(WorkloadSessionLocality.Unknown));

        var ownership = await sender.GetSessionOwnershipAsync(WorkloadId);

        ownership.Should().Be(WorkloadSessionOwnership.Unknown);
    }

    [Fact]
    public async Task A_locally_owned_instance_wins_over_a_peer_owned_sibling()
    {
        var mine = Instance(Guid.NewGuid());
        var theirs = Instance(Guid.NewGuid());
        var (sender, registry) = Build(theirs, mine);
        registry.GetLocalityAsync(theirs.Id, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionLocality>(WorkloadSessionLocality.Remote));
        registry.GetLocalityAsync(mine.Id, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionLocality>(WorkloadSessionLocality.Local));

        var ownership = await sender.GetSessionOwnershipAsync(WorkloadId);

        ownership.Should().Be(WorkloadSessionOwnership.Local);
    }

    [Fact]
    public async Task Rejects_a_blank_workload_id()
    {
        var (sender, _) = Build(Instance(Guid.NewGuid()));

        var act = async () => await sender.GetSessionOwnershipAsync("  ");

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
