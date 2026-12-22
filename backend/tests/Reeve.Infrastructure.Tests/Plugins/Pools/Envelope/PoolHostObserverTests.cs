using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class PoolHostObserverTests
{
    private const string Probe = "test.observer.probe";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly PooledBindings bindings = new();
    private readonly PoolReplicaId replica = PoolReplicaId.New();
    private readonly List<PooledBinding> probed = [];
    private readonly FakeTimeProvider clock = new();

    [Fact]
    public async Task A_host_call_runs_the_endpoint_of_its_target_for_the_binding_it_names()
    {
        var observer = Observer();
        var binding = Bind(PooledBindingKind.Instance, Guid.NewGuid());

        var result = await observer.HostCall(new HostCall(binding.BindingId, Probe, Payload(binding.SubjectId), null, null));

        result.Should().BeOfType<CallResult.Ok>();
        probed.Should().ContainSingle().Which.Should().BeSameAs(binding);
    }

    [Fact]
    public async Task A_host_call_for_a_binding_of_another_replica_is_refused_as_an_unknown_instance()
    {
        var observer = Observer();
        var foreign = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), PoolReplicaId.New(), NSubstitute.Substitute.For<Reeve.PluginAbstractions.IPluginHostServices>());
        bindings.Bind(foreign);

        var result = await observer.HostCall(new HostCall(foreign.BindingId, Probe, Payload(foreign.SubjectId), null, null));

        result.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        probed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_call_for_another_subject_than_its_binding_or_without_a_binding_is_refused()
    {
        var observer = Observer();
        var binding = Bind(PooledBindingKind.Instance, Guid.NewGuid());

        var wrongSubject = await observer.HostCall(new HostCall(binding.BindingId, Probe, Payload(Guid.NewGuid()), null, null));
        var noBinding = await observer.HostCall(new HostCall(null, Probe, Payload(binding.SubjectId), null, null));

        wrongSubject.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        noBinding.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        probed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_target_that_serves_instances_only_refuses_a_type_binding_as_today()
    {
        var observer = Observer();
        var binding = Bind(PooledBindingKind.Type, Guid.NewGuid());

        var result = await observer.HostCall(new HostCall(binding.BindingId, Probe + ".instances", Payload(binding.SubjectId), null, null));

        result.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
    }

    [Fact]
    public async Task An_unknown_target_is_a_failure_with_the_code_the_session_used()
    {
        var observer = Observer();

        var result = await observer.HostCall(new HostCall(Guid.NewGuid(), "host.nothing", Payload(Guid.NewGuid()), null, null));

        result.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.TargetUnknown);
    }

    [Fact]
    public async Task A_host_call_that_outlives_its_deadline_fails_with_the_deadline_code_and_its_handler_is_cancelled()
    {
        var seen = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = Observer(async (_, token) =>
        {
            seen.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var binding = Bind(PooledBindingKind.Instance, Guid.NewGuid());
        var pending = observer.HostCall(new HostCall(binding.BindingId, Probe, Payload(binding.SubjectId), TimeSpan.FromSeconds(40), null));

        await seen.Task;
        clock.Advance(TimeSpan.FromSeconds(41));

        (await pending).Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        (await seen.Task).IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_caller_that_cancels_cancels_the_handler_and_gets_no_result()
    {
        var seen = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = Observer(async (_, token) =>
        {
            seen.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var binding = Bind(PooledBindingKind.Instance, Guid.NewGuid());
        using var cancel = new CancellationTokenSource();
        var pending = observer.HostCall(new HostCall(binding.BindingId, Probe, Payload(binding.SubjectId), null, null), cancel.Token);

        await seen.Task;
        await cancel.CancelAsync();

        await ((Func<Task>)(() => pending)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_host_call_beyond_the_inbound_limit_of_a_session_is_answered_busy()
    {
        var limit = PoolCallLimits.MaxConcurrentInbound;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new SemaphoreSlim(0);
        var observer = Observer(async (_, _) =>
        {
            entered.Release();
            await release.Task;
        });
        var binding = Bind(PooledBindingKind.Instance, Guid.NewGuid());
        var pending = Enumerable.Range(0, limit).Select(_ => observer.HostCall(new HostCall(binding.BindingId, Probe, Payload(binding.SubjectId), null, null))).ToList();
        for (var index = 0; index < limit; index++)
        {
            (await entered.WaitAsync(Guard)).Should().BeTrue();
        }

        var over = await observer.HostCall(new HostCall(binding.BindingId, Probe, Payload(binding.SubjectId), null, null));
        release.SetResult();
        await Task.WhenAll(pending);

        over.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.Busy);
        pending.Select(task => task.Result).Should().AllBeOfType<CallResult.Ok>();
    }

    [Fact]
    public async Task Every_calling_pool_process_has_the_inbound_limit_to_itself_and_a_process_beyond_its_limit_is_the_only_one_answered_busy()
    {
        var limit = PoolCallLimits.MaxConcurrentInbound;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new SemaphoreSlim(0);
        var observer = Observer(async (_, _) =>
        {
            entered.Release();
            await release.Task;
        });
        var binding = Bind(PooledBindingKind.Instance, Guid.NewGuid());
        HostCall From(string? process) => new(binding.BindingId, Probe, Payload(binding.SubjectId), null, null, process);
        var pending = new[] { "silo-a", "silo-b", "silo-c" }
            .SelectMany(process => Enumerable.Range(0, limit).Select(_ => observer.HostCall(From(process))))
            .ToList();
        for (var index = 0; index < 3 * limit; index++)
        {
            (await entered.WaitAsync(Guard)).Should().BeTrue();
        }

        var over = await observer.HostCall(From("silo-b"));
        var unnamed = observer.HostCall(From(null));
        (await entered.WaitAsync(Guard)).Should().BeTrue();
        release.SetResult();
        await Task.WhenAll(pending);
        await unnamed;

        over.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.Busy);
        pending.Select(task => task.Result).Should().AllBeOfType<CallResult.Ok>();
        observer.TrackedCallers.Should().Be(0);
    }

    [Fact]
    public async Task A_calling_process_that_is_gone_leaves_no_entry_once_its_calls_have_been_cancelled()
    {
        var observer = Observer(async (_, token) => await Task.Delay(Timeout.InfiniteTimeSpan, token));
        using var gone = new CancellationTokenSource();
        var pending = StartFrom(observer, "silo-gone", gone.Token);
        observer.InFlightOf("silo-gone").Should().Be(pending.Count);

        await gone.CancelAsync();
        foreach (var call in pending)
        {
            await ((Func<Task>)(() => call)).Should().ThrowAsync<OperationCanceledException>();
        }

        observer.InFlightOf("silo-gone").Should().Be(0);
        observer.TrackedCallers.Should().Be(0);
    }

    [Fact]
    public async Task A_calling_process_that_is_gone_leaves_no_entry_once_its_calls_have_ended()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = Observer(async (_, _) => await release.Task);
        var pending = StartFrom(observer, "silo-gone", CancellationToken.None);
        observer.InFlightOf("silo-gone").Should().Be(pending.Count);

        release.SetResult();
        var results = await Task.WhenAll(pending).WaitAsync(Guard);

        results.Should().AllBeOfType<CallResult.Ok>();
        observer.InFlightOf("silo-gone").Should().Be(0);
        observer.TrackedCallers.Should().Be(0);
    }

    [Fact]
    public async Task A_calling_process_that_is_gone_leaves_no_entry_once_its_calls_have_failed()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = Observer(async (_, _) =>
        {
            await release.Task;
            throw new InvalidOperationException("The endpoint failed.");
        });
        var pending = StartFrom(observer, "silo-gone", CancellationToken.None);
        observer.InFlightOf("silo-gone").Should().Be(pending.Count);

        release.SetResult();
        var results = await Task.WhenAll(pending).WaitAsync(Guard);

        results.Should().AllBeOfType<CallResult.Failed>();
        observer.InFlightOf("silo-gone").Should().Be(0);
        observer.TrackedCallers.Should().Be(0);
    }

    private List<Task<CallResult>> StartFrom(PoolHostObserver observer, string process, CancellationToken cancellationToken)
    {
        var binding = Bind(PooledBindingKind.Instance, Guid.NewGuid());
        return [.. Enumerable.Range(0, 5).Select(_ => observer.HostCall(new HostCall(binding.BindingId, Probe, Payload(binding.SubjectId), null, null, process), cancellationToken))];
    }

    [Fact]
    public async Task A_host_call_whose_payload_is_larger_than_one_call_is_refused_before_any_endpoint_runs()
    {
        var observer = Observer();
        var binding = Bind(PooledBindingKind.Instance, Guid.NewGuid());

        var result = await observer.HostCall(new HostCall(binding.BindingId, Probe, new byte[PoolPayloadLimits.MaxEnvelopeBytes + 1], null, null));

        result.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.RequestTooLarge);
        probed.Should().BeEmpty();
    }

    private static ReadOnlyMemory<byte> Payload(Guid subject) =>
        JsonSerializer.SerializeToUtf8Bytes(new InstanceRef(subject), PoolPluginJson.Default.InstanceRef);

    private PooledBinding Bind(PooledBindingKind kind, Guid subject)
    {
        var binding = new PooledBinding(kind, "fixture.plugin", subject, replica, NSubstitute.Substitute.For<Reeve.PluginAbstractions.IPluginHostServices>());
        bindings.Bind(binding);
        return binding;
    }

    private PoolHostObserver Observer(Func<PooledBinding, CancellationToken, Task>? onProbe = null) =>
        new(replica, [new ProbeEndpoints(NamedBindings.Only(bindings), probed, onProbe)], clock, NullLogger.Instance);

    private sealed class ProbeEndpoints(HostEndpoints endpoints, List<PooledBinding> probed, Func<PooledBinding, CancellationToken, Task>? onProbe) : IPoolHostEndpoints
    {
        public void Register(IPoolHandlers handlers, PoolReplicaId replica)
        {
            endpoints.Handle(handlers, replica, Probe, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, request => request.InstanceId, async (binding, _, token) =>
            {
                if (onProbe is not null)
                {
                    await onProbe(binding, token);
                }

                lock (probed)
                {
                    probed.Add(binding);
                }

                return new PoolEmpty();
            });
            endpoints.Handle(handlers, replica, Probe + ".instances", PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, request => request.InstanceId, (_, _, _) => Task.FromResult(new PoolEmpty()), BindingKinds.Instance);
        }
    }
}
