using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolConnectionOwnershipTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task An_empty_resource_id_is_an_argument_exception(string? resourceId)
    {
        await using var ownership = new PoolConnectionOwnership(new RecordingLoggerFactory().CreateLogger("ownership"));

        var acquire = () => ownership.TryAcquireAsync(resourceId!);

        await acquire.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_lease_is_granted_while_the_instance_lives_and_names_its_resource()
    {
        await using var ownership = new PoolConnectionOwnership(new RecordingLoggerFactory().CreateLogger("ownership"));

        var lease = await ownership.TryAcquireAsync("resource-1");

        lease.Should().NotBeNull();
        lease!.ResourceId.Should().Be("resource-1");
        (await lease.IsStillOwnedAsync()).Should().BeTrue();
        lease.Lost.IsCancellationRequested.Should().BeFalse();
        ownership.Owns("resource-1").Should().BeTrue();
        ownership.Owns("resource-2").Should().BeFalse();
        ownership.IsMultiReplica.Should().BeTrue();
    }

    [Fact]
    public async Task A_resource_the_instance_already_holds_answers_null_until_its_lease_is_disposed()
    {
        await using var ownership = new PoolConnectionOwnership(new RecordingLoggerFactory().CreateLogger("ownership"));
        var first = (await ownership.TryAcquireAsync("resource-1"))!;

        var second = await ownership.TryAcquireAsync("resource-1");
        var other = await ownership.TryAcquireAsync("resource-2");
        await first.DisposeAsync();
        var again = await ownership.TryAcquireAsync("resource-1");

        second.Should().BeNull();
        other.Should().NotBeNull();
        again.Should().NotBeNull();
    }

    [Fact]
    public async Task Disposing_a_lease_ends_it_and_its_resource_is_no_longer_owned()
    {
        await using var ownership = new PoolConnectionOwnership(new RecordingLoggerFactory().CreateLogger("ownership"));
        var lease = (await ownership.TryAcquireAsync("resource-1"))!;
        var lost = WhenCancelled(lease.Lost);

        await lease.DisposeAsync();
        await lease.DisposeAsync();

        await lost;
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
        ownership.Owns("resource-1").Should().BeFalse();
    }

    [Fact]
    public async Task The_token_of_an_ended_lease_stays_cancelled_and_runs_a_callback_registered_afterwards()
    {
        await using var ownership = new PoolConnectionOwnership(new RecordingLoggerFactory().CreateLogger("ownership"));
        var lease = (await ownership.TryAcquireAsync("resource-1"))!;

        await lease.DisposeAsync();

        var signalled = false;
        await using var registration = lease.Lost.Register(() => signalled = true);
        lease.Lost.IsCancellationRequested.Should().BeTrue();
        signalled.Should().BeTrue();
    }

    [Fact]
    public async Task Disposing_the_ownership_ends_every_lease_and_refuses_a_new_one()
    {
        var ownership = new PoolConnectionOwnership(new RecordingLoggerFactory().CreateLogger("ownership"));
        var first = (await ownership.TryAcquireAsync("resource-1"))!;
        var second = (await ownership.TryAcquireAsync("resource-2"))!;

        await ownership.DisposeAsync();

        await Task.WhenAll(WhenCancelled(first.Lost), WhenCancelled(second.Lost));
        (await first.IsStillOwnedAsync()).Should().BeFalse();
        (await second.IsStillOwnedAsync()).Should().BeFalse();
        var acquire = () => ownership.TryAcquireAsync("resource-3");
        await acquire.Should().ThrowAsync<ObjectDisposedException>();
        await first.DisposeAsync();
    }

    [Fact]
    public async Task A_callback_on_the_loss_that_throws_is_logged_and_does_not_stop_the_other_leases_from_ending()
    {
        var logs = new RecordingLoggerFactory();
        var ownership = new PoolConnectionOwnership(logs.CreateLogger("ownership"));
        var lease = (await ownership.TryAcquireAsync("resource-1"))!;
        await using var throwing = lease.Lost.Register(() => throw new InvalidOperationException("the callback failed"));
        var other = (await ownership.TryAcquireAsync("resource-2"))!;

        await ownership.DisposeAsync();

        (await lease.IsStillOwnedAsync()).Should().BeFalse();
        (await other.IsStillOwnedAsync()).Should().BeFalse();
        other.Lost.IsCancellationRequested.Should().BeTrue();
        logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("resource-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_loss_of_a_lease_is_signalled_before_its_disposal_returns()
    {
        await using var ownership = new PoolConnectionOwnership(new RecordingLoggerFactory().CreateLogger("ownership"));
        var lease = (await ownership.TryAcquireAsync("resource-1"))!;
        var signalled = false;
        await using var registration = lease.Lost.Register(() => signalled = true);

        await lease.DisposeAsync();

        signalled.Should().BeTrue();
    }

    [Fact]
    public async Task The_facade_answers_in_the_pool_without_a_host_call_and_its_leases_end_with_the_instance()
    {
        var request = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("t", "a.dll", "sha", "r", [], true, [], 0, [HostFacades.ConnectionOwnership], null, 10_000, null));
        var caller = new ScriptedPoolCaller();
        var facades = TestIdentity.Facades(request, new HostCalls(TestIdentity.Of(request), caller), TimeProvider.System, new RecordingLoggerFactory().CreateLogger("facades"));
        var lease = (await facades.TryGet<IPluginConnectionOwnership>()!.TryAcquireAsync("resource-1"))!;
        var lost = WhenCancelled(lease.Lost);

        await facades.DisposeAsync(new TeardownClock(PoolDeadlines.Teardown, TimeProvider.System));

        await lost;
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
        caller.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_facade_is_carried_only_when_the_backend_granted_it()
    {
        var caller = new ScriptedPoolCaller();
        var logs = new RecordingLoggerFactory();
        var granted = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("type", "path", "sha", "replica", [], true, [], 0, [HostFacades.ConnectionOwnership], null, 10_000, null));
        var withheld = granted.With(grant => grant with { Facades = [] });
        await using var granting = TestIdentity.Services(granted, caller, TimeProvider.System, logs);
        await using var without = TestIdentity.Services(withheld, caller, TimeProvider.System, logs);

        var ownership = ((IPluginHostServices)granting).TryGet<IPluginConnectionOwnership>();

        ownership.Should().NotBeNull();
        ownership!.IsMultiReplica.Should().BeTrue();
        ((IPluginHostServices)without).TryGet<IPluginConnectionOwnership>().Should().BeNull();
    }

    private static async Task WhenCancelled(CancellationToken token)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.Register(() => signal.TrySetResult());
        await signal.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
    }
}
