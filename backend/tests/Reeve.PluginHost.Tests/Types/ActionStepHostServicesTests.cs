using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;
using Xunit;

namespace Reeve.PluginHost.Tests.Types;

public sealed class ActionStepHostServicesTests
{
    [Fact]
    public async Task An_action_step_writes_audit_issues_events_and_logs_as_the_instance_and_reads_grants_and_facades_of_the_step()
    {
        var caller = new RecordingCaller();
        var stepGrant = TestIdentity.GrantOf([HostFacades.DevicesRead]) with { ReplicaId = "step-replica", GrantedPermissions = ["devices.read"], AllDeviceTypesGranted = false, GrantedDeviceTypes = ["light"] };
        var instanceGrant = TestIdentity.GrantOf([]) with { ReplicaId = "instance-replica", GrantedPermissions = [] };
        await using var step = new PoolHostServices(TestIdentity.OfType("Vendor.Thing"), stepGrant, caller, NoHostReplicas.Instance, TimeProvider.System, NullLoggerFactory.Instance);
        await using var instance = new PoolHostServices(TestIdentity.Of(Guid.NewGuid()), instanceGrant, caller, NoHostReplicas.Instance, TimeProvider.System, NullLoggerFactory.Instance);

        var services = new ActionStepHostServices(step, instance);

        services.AuditSink.Should().BeSameAs(instance.AuditSink);
        services.DeviceEvents.Should().BeSameAs(instance.DeviceEvents);
        services.Logger.Should().BeSameAs(instance.Logger);
        services.IssueRegistry.Should().BeSameAs(instance.IssueRegistry);
        services.DataProtector.Should().BeSameAs(instance.DataProtector);
        services.Cache.Should().BeSameAs(step.Cache);
        services.ReplicaId.Should().Be("step-replica");
        services.GrantedPermissions.Should().Equal("devices.read");
        services.GrantedDeviceTypes.Should().Be(step.GrantedDeviceTypes);
        services.TryGet<IDeviceReadAccess>().Should().NotBeNull();
        instance.TryGet<IDeviceReadAccess>().Should().BeNull();
    }

    [Fact]
    public async Task An_audit_write_through_an_action_step_s_services_reaches_the_host_after_the_step_s_own_services_closed()
    {
        var caller = new RecordingCaller();
        var step = new PoolHostServices(TestIdentity.OfType("Vendor.Thing"), TestIdentity.GrantOf([]), caller, NoHostReplicas.Instance, TimeProvider.System, NullLoggerFactory.Instance);
        await using var instance = new PoolHostServices(TestIdentity.Of(Guid.NewGuid()), TestIdentity.GrantOf([]), caller, NoHostReplicas.Instance, TimeProvider.System, NullLoggerFactory.Instance);
        var services = new ActionStepHostServices(step, instance);
        await step.DisposeAsync();

        await services.AuditSink.WriteAsync("late", "detail");

        caller.Calls.Should().Be(1);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => step.AuditSink.WriteAsync("late", "detail"));
    }

    private sealed class RecordingCaller : IPoolCaller
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult((TResponse)(object)new PoolEmpty());
        }
    }
}
