using AwesomeAssertions;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;
using Reeve.Workloads.Abstractions.Providers;

using Reeve.Workloads.Domain;
namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class WorkloadEndpointResolverTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    [Fact]
    public async Task Resolves_the_owned_workload_to_its_kubernetes_service_name()
    {
        var pluginInstanceId = Guid.NewGuid();
        var simulator = WorkloadInstance.Create(
            id: Guid.NewGuid(), pluginInstanceId: pluginInstanceId,
            pluginTypeId: "virtual-devices", workloadId: "simulator", createdAtUtc: Now);
        var repo = new FakeRepository((pluginInstanceId, new[] { simulator }));

        var host = await new WorkloadEndpointResolver(pluginInstanceId, repo)
            .TryResolveWorkloadHostAsync("simulator");

        var expected = DefaultWorkloadResourceNamer.Instance.ObjectName(
            new WorkloadNamingSubject { GroupId = "virtual-devices", WorkloadId = "simulator", Inst8 = simulator.Inst8 });
        host.Should().Be(expected, "the resolver returns the SAME Service name the provider materializes");
        host.Should().StartWith("reeve-wl-virtual-devices-simulator-");
    }

    [Fact]
    public async Task Returns_null_for_a_workloadId_the_caller_does_not_own()
    {
        var pluginInstanceId = Guid.NewGuid();
        var simulator = WorkloadInstance.Create(
            id: Guid.NewGuid(), pluginInstanceId: pluginInstanceId,
            pluginTypeId: "virtual-devices", workloadId: "simulator", createdAtUtc: Now);
        var repo = new FakeRepository((pluginInstanceId, new[] { simulator }));

        var host = await new WorkloadEndpointResolver(pluginInstanceId, repo)
            .TryResolveWorkloadHostAsync("some-other-workload");

        host.Should().BeNull("only the caller's own matching workloadId resolves");
    }

    [Fact]
    public async Task Returns_null_when_the_caller_owns_no_workloads()
    {
        var pluginInstanceId = Guid.NewGuid();
        var repo = new FakeRepository((pluginInstanceId, Array.Empty<WorkloadInstance>()));

        var host = await new WorkloadEndpointResolver(pluginInstanceId, repo)
            .TryResolveWorkloadHostAsync("simulator");

        host.Should().BeNull("a not-yet-provisioned / local-dev deploy has no owned simulator instance");
    }

    [Fact]
    public async Task Is_bound_to_the_caller_instance_and_never_lists_another_plugins_workloads()
    {
        var callerInstanceId = Guid.NewGuid();
        var otherInstanceId = Guid.NewGuid();
        var otherSimulator = WorkloadInstance.Create(
            id: Guid.NewGuid(), pluginInstanceId: otherInstanceId,
            pluginTypeId: "some-other-plugin", workloadId: "simulator", createdAtUtc: Now);
        var repo = new FakeRepository(
            (callerInstanceId, Array.Empty<WorkloadInstance>()),
            (otherInstanceId, new[] { otherSimulator }));

        var host = await new WorkloadEndpointResolver(callerInstanceId, repo)
            .TryResolveWorkloadHostAsync("simulator");

        host.Should().BeNull("the facade lists ONLY the caller's own instances — no cross-plugin resolution");
        repo.ListedInstanceIds.Should().NotBeEmpty().And.OnlyContain(id => id == callerInstanceId,
            "the resolver must only ever list the caller's own instance id");
    }

    private sealed class FakeRepository : IWorkloadInstanceRepository
    {
        private readonly Dictionary<Guid, IReadOnlyList<WorkloadInstance>> _byPluginInstance;
        public List<Guid> ListedInstanceIds { get; } = [];

        public FakeRepository(params (Guid pluginInstanceId, WorkloadInstance[] instances)[] seed)
            => _byPluginInstance = seed.ToDictionary(s => s.pluginInstanceId, s => (IReadOnlyList<WorkloadInstance>)s.instances);

        public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default)
        {
            ListedInstanceIds.Add(pluginInstanceId);
            return Task.FromResult(_byPluginInstance.TryGetValue(pluginInstanceId, out var list) ? list : []);
        }

        public Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
