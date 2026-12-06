using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledHandlesTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider clock = new();
    private readonly PoolReplicaId replica = PoolReplicaId.New();

    [Fact]
    public void A_handle_is_found_by_its_binding_and_id_only()
    {
        var handles = Handles();
        var instanceId = Guid.NewGuid();
        var binding = Bind(instanceId);
        var sameInstance = Bind(instanceId);
        var otherInstance = Bind();
        var id = handles.Open(binding, new Tracked(), closeWhenIdle: false);

        using (handles.Use<Tracked>(binding, id))
        {
        }

        CodeOf(() => handles.Use<Tracked>(sameInstance, id)).Should().Be(HandleCodes.Unknown);
        CodeOf(() => handles.Use<Tracked>(otherInstance, id)).Should().Be(HandleCodes.Unknown);
        CodeOf(() => handles.Use<Tracked>(binding, Guid.NewGuid())).Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public void A_handle_of_another_type_is_unknown()
    {
        var handles = Handles();
        var binding = Bind();
        var id = handles.Open(binding, new Tracked(), closeWhenIdle: false);

        CodeOf(() => handles.Use<OtherTracked>(binding, id)).Should().Be(HandleCodes.Unknown);
        handles.Count<Tracked>(binding).Should().Be(1);
        handles.Count<OtherTracked>(binding).Should().Be(0);
    }

    [Fact]
    public async Task A_cap_counts_the_handles_of_the_same_type_and_refuses_naming_its_resource_and_limit()
    {
        var handles = Handles();
        var binding = Bind();
        var cap = new PooledHandleCap(HostLimitResources.Uploads, 2);
        handles.Open(binding, new Tracked(), closeWhenIdle: false, cap);
        handles.Open(binding, new OtherTracked(), closeWhenIdle: false, cap);
        handles.Open(binding, new OtherTracked(), closeWhenIdle: false, cap);
        handles.Open(binding, new Tracked(), closeWhenIdle: false, cap);
        var surplus = new Tracked();

        var refusal = Record.Exception(() => handles.Open(binding, surplus, closeWhenIdle: false, cap));

        var limit = refusal.Should().BeOfType<PoolCallException>().Which;
        limit.Code.Should().Be(HostFaultCodes.LimitReached);
        limit.Data[HostFaultData.Resource].Should().Be(HostLimitResources.Uploads);
        limit.Data[HostFaultData.Limit].Should().Be("2");
        await surplus.Disposed.WaitAsync(Guard);
        handles.Count<Tracked>(binding).Should().Be(2);
        handles.Count<OtherTracked>(binding).Should().Be(2);
    }

    [Fact]
    public async Task The_handle_after_the_limit_is_refused_and_its_resource_disposed()
    {
        var handles = Handles();
        var binding = Bind();
        for (var index = 0; index < PooledHandleLimits.MaxPerInstance; index++)
        {
            handles.Open(binding, new Tracked(), closeWhenIdle: false);
        }

        var surplus = new Tracked();

        CodeOf(() => handles.Open(binding, surplus, closeWhenIdle: false)).Should().Be(HostFaultCodes.LimitReached);
        await surplus.Disposed.WaitAsync(Guard);
        handles.Count<Tracked>(binding).Should().Be(PooledHandleLimits.MaxPerInstance);
    }

    [Fact]
    public async Task An_id_the_binding_already_holds_is_refused_and_its_resource_disposed()
    {
        var handles = Handles();
        var binding = Bind();
        var id = Guid.NewGuid();
        var first = new Tracked();
        handles.Open(binding, id, first, closeWhenIdle: false);
        var second = new Tracked();

        CodeOf(() => handles.Open(binding, id, second, closeWhenIdle: false)).Should().Be(HostFaultCodes.ArgumentInvalid);

        await second.Disposed.WaitAsync(Guard);
        first.DisposeCount.Should().Be(0);
        using var use = handles.Use<Tracked>(binding, id);
        use.Resource.Should().BeSameAs(first);
    }

    [Fact]
    public void A_second_use_at_the_same_time_is_refused_busy()
    {
        var handles = Handles();
        var binding = Bind();
        var id = handles.Open(binding, new Tracked(), closeWhenIdle: false);

        var first = handles.Use<Tracked>(binding, id);
        CodeOf(() => handles.Use<Tracked>(binding, id)).Should().Be(HandleCodes.Busy);
        first.Dispose();

        using var again = handles.Use<Tracked>(binding, id);
        again.Resource.Should().NotBeNull();
    }

    [Fact]
    public async Task A_handle_left_unused_is_closed_at_the_idle_timeout()
    {
        var handles = Handles();
        var binding = Bind();
        var resource = new Tracked();
        var id = handles.Open(binding, resource, closeWhenIdle: true);

        clock.Advance(PooledHandleLimits.IdleTimeout);

        await resource.Disposed.WaitAsync(Guard);
        CodeOf(() => handles.Use<Tracked>(binding, id)).Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public async Task A_use_restarts_the_idle_time_and_a_handle_in_use_is_not_closed()
    {
        var handles = Handles();
        var binding = Bind();
        var resource = new Tracked();
        var id = handles.Open(binding, resource, closeWhenIdle: true);
        var half = PooledHandleLimits.IdleTimeout * 0.75;

        clock.Advance(half);
        handles.Use<Tracked>(binding, id).Dispose();
        clock.Advance(half);
        resource.DisposeCount.Should().Be(0);

        var use = handles.Use<Tracked>(binding, id);
        clock.Advance(PooledHandleLimits.IdleTimeout * 3);
        resource.DisposeCount.Should().Be(0);
        use.Dispose();
        resource.DisposeCount.Should().Be(0);

        clock.Advance(half);
        resource.DisposeCount.Should().Be(0);
        clock.Advance(half);
        await resource.Disposed.WaitAsync(Guard);
        CodeOf(() => handles.Use<Tracked>(binding, id)).Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public void A_handle_that_does_not_close_when_idle_stays_open()
    {
        var handles = Handles();
        var binding = Bind();
        var resource = new Tracked();
        var id = handles.Open(binding, resource, closeWhenIdle: false);

        clock.Advance(PooledHandleLimits.IdleTimeout * 10);

        resource.DisposeCount.Should().Be(0);
        using var use = handles.Use<Tracked>(binding, id);
        use.Resource.Should().BeSameAs(resource);
    }

    [Fact]
    public async Task Closing_removes_the_handle_and_waits_for_the_disposal()
    {
        var handles = Handles();
        var binding = Bind();
        var resource = new Tracked();
        var id = handles.Open(binding, resource, closeWhenIdle: false);

        await handles.CloseAsync(binding, id);

        resource.DisposeCount.Should().Be(1);
        CodeOf(() => handles.Use<Tracked>(binding, id)).Should().Be(HandleCodes.Unknown);
        await handles.CloseAsync(binding, id);
        await handles.CloseAsync(binding, Guid.NewGuid());
        resource.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task Closing_while_in_use_disposes_when_the_use_ends()
    {
        var handles = Handles();
        var binding = Bind();
        var resource = new Tracked();
        var id = handles.Open(binding, resource, closeWhenIdle: false);
        var use = handles.Use<Tracked>(binding, id);

        await handles.CloseAsync(binding, id);

        resource.DisposeCount.Should().Be(0);
        CodeOf(() => handles.Use<Tracked>(binding, id)).Should().Be(HandleCodes.Unknown);
        use.Dispose();
        await resource.Disposed.WaitAsync(Guard);
        resource.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task Unbinding_an_instance_closes_everything_it_opened()
    {
        var handles = Handles();
        var binding = Bind();
        var other = Bind();
        var first = new Tracked();
        var second = new Tracked();
        var third = new Tracked();
        var firstId = handles.Open(binding, first, closeWhenIdle: true);
        var secondId = handles.Open(binding, second, closeWhenIdle: false);
        var thirdId = handles.Open(other, third, closeWhenIdle: false);

        handles.Unbound(binding);

        CodeOf(() => handles.Use<Tracked>(binding, firstId)).Should().Be(HandleCodes.Unknown);
        CodeOf(() => handles.Use<Tracked>(binding, secondId)).Should().Be(HandleCodes.Unknown);
        await Task.WhenAll(first.Disposed, second.Disposed).WaitAsync(Guard);
        third.DisposeCount.Should().Be(0);
        using var use = handles.Use<Tracked>(other, thirdId);
        use.Resource.Should().BeSameAs(third);
    }

    [Fact]
    public async Task Unbinding_releases_a_releasable_handle_before_it_returns()
    {
        var handles = Handles();
        var binding = Bind();
        var releasable = new Releasable();
        handles.Open(binding, releasable, closeWhenIdle: false);

        handles.Unbound(binding);

        releasable.ReleaseCount.Should().Be(1);
        await releasable.Disposed.WaitAsync(Guard);
        releasable.ReleaseCount.Should().Be(1);
    }

    [Fact]
    public async Task Disposing_the_registry_releases_a_releasable_handle_before_it_returns()
    {
        var handles = Handles();
        var binding = Bind();
        var releasable = new Releasable();
        handles.Open(binding, releasable, closeWhenIdle: false);

        handles.Dispose();

        releasable.ReleaseCount.Should().Be(1);
        await releasable.Disposed.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_release_that_fails_is_logged_and_does_not_stop_the_other_releases()
    {
        var logs = new WarningSignal();
        var handles = new PooledHandles(clock, logs);
        var binding = Bind();
        var failing = new Releasable { Fails = true };
        var healthy = new Releasable();
        var failingId = handles.Open(binding, failing, closeWhenIdle: false);
        handles.Open(binding, healthy, closeWhenIdle: false);

        handles.Unbound(binding);

        var warning = await logs.FirstWarning.WaitAsync(Guard);
        healthy.ReleaseCount.Should().Be(1);
        warning.Message.Should().Contain(failingId.ToString("N"));
        warning.Exception.Should().BeOfType<InvalidOperationException>();
        await Task.WhenAll(failing.Disposed, healthy.Disposed).WaitAsync(Guard);
    }

    [Fact]
    public async Task A_releasable_handle_in_use_is_not_released_until_its_use_ends()
    {
        var handles = Handles();
        var binding = Bind();
        var releasable = new Releasable();
        var id = handles.Open(binding, releasable, closeWhenIdle: false);
        var use = handles.Use<Releasable>(binding, id);

        handles.Unbound(binding);

        releasable.ReleaseCount.Should().Be(0);
        use.Dispose();
        await releasable.Disposed.WaitAsync(Guard);
    }

    [Fact]
    public async Task Unbinding_returns_without_waiting_for_a_disposal_that_does_not_finish()
    {
        var handles = Handles();
        var binding = Bind();
        var stuck = new Tracked { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var id = handles.Open(binding, stuck, closeWhenIdle: false);

        try
        {
            handles.Unbound(binding);

            CodeOf(() => handles.Use<Tracked>(binding, id)).Should().Be(HandleCodes.Unknown);
            await stuck.Started.WaitAsync(Guard);
            stuck.DisposeCount.Should().Be(0);
        }
        finally
        {
            stuck.Gate.SetResult();
        }

        await stuck.Disposed.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_resource_that_fails_to_close_does_not_keep_the_others_open()
    {
        var logs = new WarningSignal();
        var handles = new PooledHandles(clock, logs);
        var binding = Bind();
        var failing = new Tracked { Fails = true };
        var healthy = new Tracked();
        var failingId = handles.Open(binding, failing, closeWhenIdle: false);
        handles.Open(binding, healthy, closeWhenIdle: false);

        handles.Unbound(binding);

        var warning = await logs.FirstWarning.WaitAsync(Guard);
        await healthy.Disposed.WaitAsync(Guard);
        warning.Message.Should().Contain(failingId.ToString("N"));
        warning.Exception.Should().BeOfType<InvalidOperationException>();
        handles.Count<Tracked>(binding).Should().Be(0);
    }

    [Fact]
    public async Task A_resource_that_fails_to_close_at_the_idle_timeout_is_logged()
    {
        var logs = new WarningSignal();
        var handles = new PooledHandles(clock, logs);
        var binding = Bind();
        var failing = new Tracked { Fails = true };
        var id = handles.Open(binding, failing, closeWhenIdle: true);

        clock.Advance(PooledHandleLimits.IdleTimeout);

        var warning = await logs.FirstWarning.WaitAsync(Guard);
        warning.Message.Should().Contain(id.ToString("N"));
        warning.Exception.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task Unbinding_while_a_handle_is_in_use_disposes_it_when_the_use_ends()
    {
        var handles = Handles();
        var binding = Bind();
        var resource = new Tracked();
        var id = handles.Open(binding, resource, closeWhenIdle: false);
        var use = handles.Use<Tracked>(binding, id);

        handles.Unbound(binding);

        CodeOf(() => handles.Use<Tracked>(binding, id)).Should().Be(HandleCodes.Unknown);
        resource.DisposeCount.Should().Be(0);
        use.Dispose();
        await resource.Disposed.WaitAsync(Guard);
    }

    [Fact]
    public async Task Opening_on_an_unbound_binding_is_refused_and_its_resource_disposed()
    {
        var handles = Handles();
        var binding = Bind();
        handles.Unbound(binding);
        var late = new Tracked();
        var lateWithId = new Tracked();

        CodeOf(() => handles.Open(binding, late, closeWhenIdle: false)).Should().Be(PluginCallCodes.InstanceUnknown);
        CodeOf(() => handles.Open(binding, Guid.NewGuid(), lateWithId, closeWhenIdle: false)).Should().Be(PluginCallCodes.InstanceUnknown);

        await Task.WhenAll(late.Disposed, lateWithId.Disposed).WaitAsync(Guard);
        handles.Count<Tracked>(binding).Should().Be(0);
    }

    [Fact]
    public async Task Disposing_the_registry_closes_everything_it_holds()
    {
        var handles = Handles();
        var first = Bind();
        var second = Bind();
        var idle = new Tracked();
        var kept = new Tracked();
        var inUse = new Tracked();
        handles.Open(first, idle, closeWhenIdle: true);
        handles.Open(second, kept, closeWhenIdle: false);
        var inUseId = handles.Open(second, inUse, closeWhenIdle: false);
        var use = handles.Use<Tracked>(second, inUseId);

        await handles.DisposeAsync();

        idle.DisposeCount.Should().Be(1);
        kept.DisposeCount.Should().Be(1);
        inUse.DisposeCount.Should().Be(0);
        use.Dispose();
        await inUse.Disposed.WaitAsync(Guard);
        var late = new Tracked();
        CodeOf(() => handles.Open(first, late, closeWhenIdle: false)).Should().Be(PluginCallCodes.InstanceUnknown);
        await late.Disposed.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_synchronous_dispose_of_the_registry_closes_what_it_holds()
    {
        var handles = Handles();
        var binding = Bind();
        var idle = new Tracked();
        var kept = new Tracked();
        handles.Open(binding, idle, closeWhenIdle: true);
        var keptId = handles.Open(binding, kept, closeWhenIdle: false);

        handles.Dispose();

        CodeOf(() => handles.Use<Tracked>(binding, keptId)).Should().Be(HandleCodes.Unknown);
        await Task.WhenAll(idle.Disposed, kept.Disposed).WaitAsync(Guard);
    }

    private static string CodeOf(Action action)
    {
        var thrown = action.Should().Throw<PoolCallException>().Which;
        return thrown.Code;
    }

    private static string CodeOf<T>(Func<T> action)
    {
        var thrown = ((Action)(() => action())).Should().Throw<PoolCallException>().Which;
        return thrown.Code;
    }

    [Fact]
    public async Task A_place_is_free_only_after_the_closed_upload_released_its_storage_hold()
    {
        var handles = Handles();
        var binding = Bind();
        var replicaCap = new PooledHandleCap(HostLimitResources.ReplicaUploads, 1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new Tracked { Gate = gate };
        var id = handles.Open(binding, closing, closeWhenIdle: false, replicaCap: replicaCap);

        var close = handles.CloseAsync(binding, id).AsTask();
        await closing.Started.WaitAsync(Guard);

        CodeOf(() => handles.Open(Bind(), new Tracked(), closeWhenIdle: false, replicaCap: replicaCap)).Should().Be(HostFaultCodes.LimitReached);

        gate.TrySetResult();
        await close.WaitAsync(Guard);
        handles.Open(Bind(), new Tracked(), closeWhenIdle: false, replicaCap: replicaCap);
    }

    private PooledHandles Handles() => new(clock, NullLogger<PooledHandles>.Instance);

    private PooledBinding Bind(Guid? instanceId = null) =>
        new(PooledBindingKind.Instance, "fixture.plugin", instanceId ?? Guid.NewGuid(), replica, Substitute.For<IPluginHostServices>());

    private sealed class WarningSignal : ILogger<PooledHandles>
    {
        private readonly TaskCompletionSource<(string Message, Exception? Exception)> firstWarning = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<(string Message, Exception? Exception)> FirstWarning => firstWarning.Task;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                firstWarning.TrySetResult((formatter(state, exception), exception));
            }
        }
    }

    private sealed class Releasable : IAsyncDisposable, IPooledHandleRelease
    {
        private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int releaseCount;

        public Task Disposed => disposed.Task;

        public int ReleaseCount => Volatile.Read(ref releaseCount);

        public bool Fails { get; init; }

        public void ReleaseNow()
        {
            Interlocked.Increment(ref releaseCount);
            if (Fails)
            {
                throw new InvalidOperationException("The resource failed to release.");
            }
        }

        public ValueTask DisposeAsync()
        {
            disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OtherTracked : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Tracked : IAsyncDisposable
    {
        private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int disposeCount;

        public Task Disposed => disposed.Task;

        public Task Started => started.Task;

        public int DisposeCount => Volatile.Read(ref disposeCount);

        public bool Fails { get; init; }

        public TaskCompletionSource? Gate { get; init; }

        public async ValueTask DisposeAsync()
        {
            started.TrySetResult();
            if (Gate is not null)
            {
                await Gate.Task;
            }

            Interlocked.Increment(ref disposeCount);
            disposed.TrySetResult();
            if (Fails)
            {
                throw new InvalidOperationException("The resource failed to close.");
            }
        }
    }
}
