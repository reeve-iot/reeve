using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledFacadesTests
{
    private const string Source = "dev-1";
    private const string Target = "host.test-facade";

    [Fact]
    public void The_names_are_those_of_the_facades_the_host_services_hold()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Has<IDeviceReadAccess>().Returns(true);
        host.Has<IPeerPluginInvoke>().Returns(true);

        var names = PooledFacades.NamesHeldBy(host);

        names.Should().Equal(HostFacades.DevicesRead, HostFacades.Peers);
    }

    [Fact]
    public void Host_services_that_hold_no_facade_have_no_names()
    {
        PooledFacades.NamesHeldBy(Substitute.For<IPluginHostServices>()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_call_for_a_facade_the_instance_does_not_hold_is_refused_facade_not_granted()
    {
        var fakes = PoolHostFakes.Create();
        fakes.Host.TryGet<IDeviceReadAccess>().Returns((IDeviceReadAccess?)null);
        await using var endpoint = await FacadeEndpoint.StartAsync<IDeviceReadAccess>(fakes.Host);

        var call = () => endpoint.CallAsync();

        var refused = await call.Should().ThrowAsync<PoolCallException>();
        refused.Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        refused.Which.Message.Should().Be("The instance's host services hold no IDeviceReadAccess.");
    }

    [Fact]
    public async Task A_facade_the_instance_holds_reaches_the_handler()
    {
        var fakes = PoolHostFakes.Create();
        var read = Substitute.For<IDeviceReadAccess>();
        fakes.Host.TryGet<IDeviceReadAccess>().Returns(read);
        await using var endpoint = await FacadeEndpoint.StartAsync<IDeviceReadAccess>(fakes.Host);

        var answer = await endpoint.CallAsync();

        endpoint.Received.Should().BeSameAs(read);
        answer.Data.Should().Equal(7);
    }

    [Fact]
    public async Task A_baseline_facade_that_throws_answers_host_failed_with_the_type_and_message()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        instance.Events.DeviceStateChangedAsync(Source, "{}", Arg.Any<CancellationToken>()).Throws(new IOException("boom"));

        var call = () => rig.FromPoolAsync(
            HostTargets.DeviceEvent,
            new DeviceEventRequest(instance.InstanceId, DeviceEventRequest.RawState, Source) { StateJson = "{}" },
            PoolPluginJson.Default.DeviceEventRequest);

        var failed = await call.Should().ThrowAsync<PoolCallException>();
        failed.Which.Code.Should().Be(HostFaultCodes.HostFailed);
        failed.Which.Message.Should().Be("IOException: boom");
    }

    [Fact]
    public async Task A_baseline_facade_that_throws_an_argument_exception_answers_argument_invalid()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        instance.Events.DeviceStateChangedAsync(Source, "{}", Arg.Any<CancellationToken>()).Throws(new ArgumentException("The state is wrong."));

        var call = () => rig.FromPoolAsync(
            HostTargets.DeviceEvent,
            new DeviceEventRequest(instance.InstanceId, DeviceEventRequest.RawState, Source) { StateJson = "{}" },
            PoolPluginJson.Default.DeviceEventRequest);

        var failed = await call.Should().ThrowAsync<PoolCallException>();
        failed.Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        failed.Which.Message.Should().Be("The state is wrong.");
    }

    [Fact]
    public async Task A_call_for_an_instance_that_is_not_bound_is_refused_instance_unknown()
    {
        await using var endpoint = await FacadeEndpoint.StartAsync<IDeviceReadAccess>(null);

        var call = () => endpoint.CallAsync();

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    private sealed class FacadeEndpoint<T> : IAsyncDisposable
        where T : class
    {
        private readonly SessionPair pair = new();
        private readonly Guid instanceId = Guid.NewGuid();

        public T? Received { get; private set; }

        public static async Task<FacadeEndpoint<T>> StartAsync(IPluginHostServices? host)
        {
            var endpoint = new FacadeEndpoint<T>();
            var instances = new PooledInstances();
            var replicaId = PoolReplicaId.New();
            if (host is not null)
            {
                instances.Bind(new PooledBinding(endpoint.instanceId, replicaId, host));
            }

            new HostEndpoints(instances).Handle(
                endpoint.pair.A,
                replicaId,
                Target,
                PoolPluginJson.Default.ProtectRequest,
                PoolPluginJson.Default.ProtectResponse,
                request => request.InstanceId,
                (binding, request, _) =>
                {
                    endpoint.Received = HostEndpoints.Facade<T>(binding);
                    return Task.FromResult(new ProtectResponse(request.Data));
                });
            await endpoint.pair.StartAsync();
            return endpoint;
        }

        public Task<ProtectResponse> CallAsync() =>
            pair.B.CallAsync(Target, new ProtectRequest(instanceId, [7]), PoolPluginJson.Default.ProtectRequest, PoolPluginJson.Default.ProtectResponse, null, null, CancellationToken.None);

        public ValueTask DisposeAsync() => pair.DisposeAsync();
    }

    private static class FacadeEndpoint
    {
        public static Task<FacadeEndpoint<T>> StartAsync<T>(IPluginHostServices? host)
            where T : class =>
            FacadeEndpoint<T>.StartAsync(host);
    }
}
