using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

public sealed class HolderHostEndpointsTests
{
    private const string Resource = "bridge-1";
    private const string Source = "dev-1";

    private static readonly DeviceCommand Command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.on", true));

    [Fact]
    public async Task Each_target_calls_the_instances_own_ownership_facade_with_the_same_arguments()
    {
        var ownership = new RecordingOwnership();
        await using var rig = await EndpointRig.StartAsync(ownership);
        var id = rig.Binding.SubjectId;

        await rig.CallAsync(LeaseTargets.HolderTypedCommand, new HolderTypedCommandRequest(id, Resource, Source, Command), PoolLeaseJson.Default.HolderTypedCommandRequest);
        await rig.CallAsync(LeaseTargets.HolderCommand, new HolderRawCommandRequest(id, Resource, Source, "toggle", "{\"on\":true}"), PoolLeaseJson.Default.HolderRawCommandRequest);
        await rig.CallAsync(LeaseTargets.HolderResync, new HolderResyncRequest(id, Resource), PoolLeaseJson.Default.HolderResyncRequest);

        ownership.Typed.Should().ContainSingle().Which.Should().BeEquivalentTo((Resource, Source, Command));
        ownership.Raw.Should().Equal((Resource, Source, "toggle", "{\"on\":true}"));
        ownership.Resyncs.Should().Equal(Resource);
    }

    public static TheoryData<Exception, string, string?, string?> Failures() => new()
    {
        { new PluginHolderUnavailableException(Resource, PluginHolderUnavailableReason.NoHolder), LeaseFaultCodes.HolderUnavailable, LeaseFaultData.Reason, "NoHolder" },
        { new PluginHolderUnavailableException(Resource, PluginHolderUnavailableReason.NotTaken), LeaseFaultCodes.HolderUnavailable, LeaseFaultData.Reason, "NotTaken" },
        { new PluginHolderUnavailableException(Resource, PluginHolderUnavailableReason.HolderMoved), LeaseFaultCodes.HolderUnavailable, LeaseFaultData.Reason, "HolderMoved" },
        { new PluginHolderUnavailableException(Resource, PluginHolderUnavailableReason.AlreadyForwarded), LeaseFaultCodes.HolderUnavailable, LeaseFaultData.Reason, "AlreadyForwarded" },
        { new PluginHolderCallUnconfirmedException(Resource), LeaseFaultCodes.HolderUnconfirmed, null, null },
        { new PluginHolderCallFailedException(Resource, "invalid-argument"), LeaseFaultCodes.HolderFailed, LeaseFaultData.ReasonCode, "invalid-argument" },
        { new PluginHolderCallFailedException(Resource, "forwarded-again"), LeaseFaultCodes.HolderFailed, LeaseFaultData.ReasonCode, "forwarded-again" },
        { new ArgumentException("the resource is empty"), HostFaultCodes.ArgumentInvalid, null, null },
        { new IOException("the database is gone"), HostFaultCodes.HostFailed, null, null },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Each_holder_exception_crosses_with_its_code_and_data(Exception failure, string code, string? dataKey, string? dataValue)
    {
        var ownership = new RecordingOwnership { Failure = failure };
        await using var rig = await EndpointRig.StartAsync(ownership);
        var id = rig.Binding.SubjectId;

        var calls = new Func<Task>[]
        {
            () => rig.CallAsync(LeaseTargets.HolderTypedCommand, new HolderTypedCommandRequest(id, Resource, Source, Command), PoolLeaseJson.Default.HolderTypedCommandRequest),
            () => rig.CallAsync(LeaseTargets.HolderCommand, new HolderRawCommandRequest(id, Resource, Source, "toggle", "{}"), PoolLeaseJson.Default.HolderRawCommandRequest),
            () => rig.CallAsync(LeaseTargets.HolderResync, new HolderResyncRequest(id, Resource), PoolLeaseJson.Default.HolderResyncRequest),
        };
        foreach (var call in calls)
        {
            var thrown = (await call.Should().ThrowAsync<PoolCallException>()).Which;
            thrown.Code.Should().Be(code);
            if (dataKey is null)
            {
                thrown.Data.Should().NotContainKey(LeaseFaultData.Reason).And.NotContainKey(LeaseFaultData.ReasonCode);
            }
            else
            {
                thrown.Data.Should().Contain(dataKey, dataValue!);
            }
        }
    }

    [Fact]
    public async Task A_holder_call_for_an_instance_bound_to_another_replica_is_refused_instance_unknown()
    {
        var ownership = new RecordingOwnership();
        await using var rig = await EndpointRig.StartAsync(ownership, bindToAnotherReplica: true);

        var call = () => rig.CallAsync(LeaseTargets.HolderResync, new HolderResyncRequest(rig.Binding.SubjectId, Resource), PoolLeaseJson.Default.HolderResyncRequest);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        ownership.Resyncs.Should().BeEmpty();
    }

    private sealed class RecordingOwnership : IPluginConnectionOwnership
    {
        private readonly object gate = new();
        private readonly List<(string, string, DeviceCommand)> typed = [];
        private readonly List<(string, string, string, string)> raw = [];
        private readonly List<string> resyncs = [];

        public Exception? Failure { get; init; }

        public IReadOnlyList<(string, string, DeviceCommand)> Typed => Snapshot(typed);

        public IReadOnlyList<(string, string, string, string)> Raw => Snapshot(raw);

        public IReadOnlyList<string> Resyncs => Snapshot(resyncs);

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            Record(typed, (resourceId, deviceSourceId, command));
            return Outcome();
        }

        public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
        {
            Record(raw, (resourceId, deviceSourceId, commandName, payloadJson));
            return Outcome();
        }

        public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken)
        {
            Record(resyncs, resourceId);
            return Outcome();
        }

        private Task Outcome() => Failure is { } failure ? Task.FromException(failure) : Task.CompletedTask;

        private void Record<T>(List<T> list, T value)
        {
            lock (gate)
            {
                list.Add(value);
            }
        }

        private IReadOnlyList<T> Snapshot<T>(List<T> list)
        {
            lock (gate)
            {
                return list.ToList();
            }
        }
    }

    private sealed class EndpointRig : IAsyncDisposable
    {
        private readonly SessionPair pair = new();
        private readonly PoolReplica replica;
        private readonly PooledBindings instances;

        private EndpointRig(IPluginConnectionOwnership ownership, bool bindToAnotherReplica)
        {
            replica = new PoolReplica(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);
            var host = Substitute.For<IPluginHostServices>();
            host.TryGet<IPluginConnectionOwnership>().Returns(ownership);
            Binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), bindToAnotherReplica ? PoolReplicaId.New() : replica.ReplicaId, host);
            instances = new PooledBindings();
            instances.Bind(Binding);
            new HolderHostEndpoints(new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance)).Register(pair.A, replica.ReplicaId);
        }

        public PooledBinding Binding { get; }

        public static async Task<EndpointRig> StartAsync(IPluginConnectionOwnership ownership, bool bindToAnotherReplica = false)
        {
            var rig = new EndpointRig(ownership, bindToAnotherReplica);
            await rig.pair.StartAsync();
            return rig;
        }

        public Task CallAsync<TRequest>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo) =>
            pair.B.CallAsync(target, request, requestInfo, PoolProtocolJson.Default.PoolEmpty, null, BindingMeta.For(instances, replica.ReplicaId, request, requestInfo), CancellationToken.None).WaitAsync(LeaseRig.Guard);

        public ValueTask DisposeAsync() => pair.DisposeAsync();
    }
}
