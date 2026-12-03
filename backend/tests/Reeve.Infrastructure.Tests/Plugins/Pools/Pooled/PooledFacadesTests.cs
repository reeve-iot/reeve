using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.Infrastructure.Tests.Plugins;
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

        var names = PooledFacades.NamesHeldBy(host, PooledBindingKind.Instance);

        names.Should().Equal(HostFacades.DevicesRead, HostFacades.Peers);
    }

    [Fact]
    public void Host_services_that_hold_the_connection_ownership_name_it()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Has<IPluginConnectionOwnership>().Returns(true);

        PooledFacades.NamesHeldBy(host, PooledBindingKind.Instance).Should().Equal(HostFacades.ConnectionOwnership);
    }

    [Fact]
    public void A_type_binding_never_names_the_connection_ownership_and_keeps_the_other_facades()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Has<IPluginConnectionOwnership>().Returns(true);
        host.Has<IDeviceReadAccess>().Returns(true);

        PooledFacades.NamesHeldBy(host, PooledBindingKind.Type).Should().Equal(HostFacades.DevicesRead);
    }

    [Fact]
    public void Object_storage_is_named_storage()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Has<IObjectStorageAccess>().Returns(true);

        PooledFacades.NamesHeldBy(host, PooledBindingKind.Instance).Should().Equal(HostFacades.Storage);
    }

    [Fact]
    public void Host_services_that_hold_no_facade_have_no_names()
    {
        PooledFacades.NamesHeldBy(Substitute.For<IPluginHostServices>(), PooledBindingKind.Instance).Should().BeEmpty();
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
        refused.Which.Message.Should().Be("The binding's host services hold no IDeviceReadAccess.");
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
            BaselineTargets.DeviceEvent,
            DeviceEventRequest.Create(instance.InstanceId, DeviceEventRequest.RawState, Source, stateJson: "{}"),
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
            BaselineTargets.DeviceEvent,
            DeviceEventRequest.Create(instance.InstanceId, DeviceEventRequest.RawState, Source, stateJson: "{}"),
            PoolPluginJson.Default.DeviceEventRequest);

        var failed = await call.Should().ThrowAsync<PoolCallException>();
        failed.Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        failed.Which.Message.Should().Be("The state is wrong.");
    }

    [Fact]
    public async Task A_facade_that_cancels_itself_while_the_call_is_live_answers_host_cancelled_with_its_message()
    {
        var fakes = PoolHostFakes.Create();
        await using var endpoint = await FacadeEndpoint.StartAsync<IDeviceReadAccess>(
            fakes.Host,
            (_, _) => throw new OperationCanceledException("the facade gave up waiting"));

        var call = () => endpoint.CallAsync();

        var cancelled = await call.Should().ThrowAsync<PoolCallException>();
        cancelled.Which.Code.Should().Be(HostFaultCodes.HostCancelled);
        cancelled.Which.Message.Should().Be("the facade gave up waiting");
        cancelled.Which.Data.Should().BeEmpty();
        endpoint.Logger.Logged.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task A_facade_that_fails_because_the_call_was_cancelled_is_neither_mapped_nor_logged()
    {
        var fakes = PoolHostFakes.Create();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var endpoint = await FacadeEndpoint.StartAsync<IDeviceReadAccess>(
            fakes.Host,
            async (_, cancellationToken) =>
            {
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw new IOException("the stream was closed by the cancellation");
                }
            });
        using var cancellation = new CancellationTokenSource();
        var call = endpoint.CallAsync(cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await cancellation.CancelAsync();
        var awaiting = async () => await call.WaitAsync(TimeSpan.FromSeconds(60));
        await awaiting.Should().ThrowAsync<OperationCanceledException>();

        await endpoint.EndBackendCallsAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));

        endpoint.Logger.Logged.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task A_facade_that_fails_unexpectedly_answers_host_failed_and_the_failure_is_logged_once_at_error()
    {
        var fakes = PoolHostFakes.Create();
        var failure = new IOException("disk gone");
        await using var endpoint = await FacadeEndpoint.StartAsync<IDeviceReadAccess>(fakes.Host, (_, _) => throw failure);

        var call = () => endpoint.CallAsync();

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.HostFailed);
        var entry = endpoint.Logger.Logged.Should().ContainSingle(logged => logged.Level == LogLevel.Error).Subject;
        entry.Exception.Should().BeSameAs(failure);
        entry.Message.Should().Contain(Target).And.Contain(endpoint.InstanceId.ToString("N"));
    }

    [Fact]
    public async Task A_facade_that_fails_with_a_mapped_fault_answers_it_and_logs_nothing_at_error()
    {
        var fakes = PoolHostFakes.Create();
        await using var endpoint = await FacadeEndpoint.StartAsync<IDeviceReadAccess>(
            fakes.Host,
            (_, _) => throw new PluginPermissionDeniedException("devices.read"));

        var call = () => endpoint.CallAsync();

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.PermissionDenied);
        endpoint.Logger.Logged.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task A_call_for_an_instance_that_is_not_bound_is_refused_instance_unknown()
    {
        await using var endpoint = await FacadeEndpoint.StartAsync<IDeviceReadAccess>(null);

        var call = () => endpoint.CallAsync();

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task An_unknown_instance_is_refused_and_noted_at_debug()
    {
        await using var endpoint = await FacadeEndpoint.StartAsync<IDeviceReadAccess>(null);

        var call = () => endpoint.CallAsync();

        await call.Should().ThrowAsync<PoolCallException>();
        var entry = endpoint.Logger.Logged.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Debug);
        entry.Message.Should().Contain(Target).And.Contain(endpoint.InstanceId.ToString("N"));
    }

    [Fact]
    public async Task An_unprotect_that_fails_is_answered_cryptography_failed_with_its_message_and_not_logged_at_error()
    {
        var fakes = PoolHostFakes.Create();
        await using var endpoint = await FacadeEndpoint.StartAsync<IDeviceReadAccess>(
            fakes.Host,
            (_, _) => throw new System.Security.Cryptography.CryptographicException("The payload was protected with another key ring."));

        var call = () => endpoint.CallAsync();

        var failed = await call.Should().ThrowAsync<PoolCallException>();
        failed.Which.Code.Should().Be(HostFaultCodes.CryptographyFailed);
        failed.Which.Message.Should().Be("The payload was protected with another key ring.");
        failed.Which.Data.Should().BeEmpty();
        endpoint.Logger.Logged.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    private sealed class FacadeEndpoint<T> : IAsyncDisposable
        where T : class
    {
        private readonly SessionPair pair = new();
        private PooledBindings? instances;
        private PoolReplicaId replicaId;

        public Guid InstanceId { get; } = Guid.NewGuid();

        public RecordingLogger<HostEndpoints> Logger { get; } = new();

        public T? Received { get; private set; }

        public static async Task<FacadeEndpoint<T>> StartAsync(IPluginHostServices? host, Func<PooledBinding, CancellationToken, Task>? behaviour = null)
        {
            var endpoint = new FacadeEndpoint<T>();
            var instances = new PooledBindings();
            var replicaId = PoolReplicaId.New();
            endpoint.instances = instances;
            endpoint.replicaId = replicaId;
            if (host is not null)
            {
                instances.Bind(new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", endpoint.InstanceId, replicaId, host));
            }

            new HostEndpoints(instances, endpoint.Logger).Handle(
                endpoint.pair.A,
                replicaId,
                Target,
                PoolPluginJson.Default.ProtectRequest,
                PoolPluginJson.Default.ProtectResponse,
                request => request.InstanceId,
                async (binding, request, cancellationToken) =>
                {
                    endpoint.Received = HostEndpoints.Facade<T>(binding);
                    if (behaviour is not null)
                    {
                        await behaviour(binding, cancellationToken);
                    }

                    return new ProtectResponse(request.Data);
                });
            await endpoint.pair.StartAsync();
            return endpoint;
        }

        public Task<ProtectResponse> CallAsync(CancellationToken cancellationToken = default) =>
            pair.B.CallAsync(Target, new ProtectRequest(InstanceId, [7]), PoolPluginJson.Default.ProtectRequest, PoolPluginJson.Default.ProtectResponse, null, BindingMeta.For(instances!, replicaId, new ProtectRequest(InstanceId, [7]), PoolPluginJson.Default.ProtectRequest), cancellationToken);

        public ValueTask EndBackendCallsAsync() => pair.A.DisposeAsync();

        public ValueTask DisposeAsync() => pair.DisposeAsync();
    }

    private static class FacadeEndpoint
    {
        public static Task<FacadeEndpoint<T>> StartAsync<T>(IPluginHostServices? host, Func<PooledBinding, CancellationToken, Task>? behaviour = null)
            where T : class =>
            FacadeEndpoint<T>.StartAsync(host, behaviour);
    }
}
