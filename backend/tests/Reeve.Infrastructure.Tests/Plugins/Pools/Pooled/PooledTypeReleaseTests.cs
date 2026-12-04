using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RecordingScopes : IPooledScopes
{
    private readonly TaskCompletionSource<string> released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<string> Released => released.Task;

    public Func<Exception>? ReleaseFault { get; set; }

    public Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task ReleaseTypeAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        released.TrySetResult(pluginTypeId);
        return ReleaseFault is { } fault ? Task.FromException(fault()) : Task.CompletedTask;
    }
}

public sealed class PooledTypeReleaseTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PooledPartsRig rig = new("pool-fixture");
    private readonly RecordingScopes scopes = new();
    private readonly RecordingLog<PooledTypeRelease> log = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task A_type_that_runs_in_a_pool_is_released_in_the_pool()
    {
        rig.Release(new FakePooledTypes("pool-fixture"), scopes, rig.Registrar(), log).Release("pool-fixture");

        (await scopes.Released.WaitAsync(HangGuard)).Should().Be("pool-fixture");
    }

    [Fact]
    public async Task A_release_unregisters_the_owner_s_trigger_types_before_it_releases_the_context()
    {
        var factory = new PooledTriggerFactory(
            rig.Owner(), PooledTriggerFactoryTests.Descriptor("pool-fixture.one"), InertTriggerServices.Create());
        rig.TriggerTypes.TryRegisterOwned("pool-fixture", factory, out _);
        rig.TriggerTypes.Register(new PlainTriggerFactory("plain.one"));
        using var sync = rig.Reloader.SubscribeSyncRequests();
        ITriggerPluginFactory? heldWhenReleased = factory;
        var syncRequestedBeforeRelease = false;
        var checking = new CheckingScopes(() =>
        {
            heldWhenReleased = rig.TriggerTypes.Find("pool-fixture.one");
            syncRequestedBeforeRelease = sync.TryTake();
        });

        rig.Release(new FakePooledTypes("pool-fixture"), checking, rig.Registrar(), log).Release("pool-fixture");

        await checking.Released.WaitAsync(HangGuard);
        heldWhenReleased.Should().BeNull("the arms of the type must stop before its context is released");
        rig.TriggerTypes.Find("plain.one").Should().NotBeNull();
        syncRequestedBeforeRelease.Should().BeTrue("the lanes must be asked to sync before the context is released");
    }

    [Fact]
    public void A_release_of_a_type_that_does_not_run_in_a_pool_leaves_the_trigger_registry_alone()
    {
        rig.TriggerTypes.TryRegisterOwned(
            "elsewhere", new PlainTriggerFactory("elsewhere.one"), out _);
        using var sync = rig.Reloader.SubscribeSyncRequests();

        rig.Release(new FakePooledTypes("pool-fixture"), scopes, rig.Registrar(), log).Release("elsewhere");

        rig.TriggerTypes.Find("elsewhere.one").Should().NotBeNull();
        sync.TryTake().Should().BeFalse();
    }

    [Fact]
    public async Task The_release_of_an_uninstalled_type_reaches_the_pool_the_type_runs_in()
    {
        await using var pool = await ScopeRig.StartAsync();
        var release = rig.Release(new FakePooledTypes(ScopeRig.TypeId), pool.Scopes, rig.Registrar(), log);

        release.Release(ScopeRig.TypeId);

        (await pool.FirstRelease.WaitAsync(HangGuard)).PluginTypeId.Should().Be(ScopeRig.TypeId);
    }

    [Fact]
    public async Task An_uninstall_of_a_type_that_does_not_run_in_a_pool_releases_nothing()
    {
        var release = rig.Release(new FakePooledTypes("pool-fixture"), scopes, rig.Registrar(), log);
        release.Release("elsewhere");
        release.Release("pool-fixture");

        (await scopes.Released.WaitAsync(HangGuard)).Should().Be("pool-fixture", "only the listed type reached the pool");
    }

    [Fact]
    public async Task A_release_that_fails_is_logged_and_does_not_fail_the_uninstall()
    {
        scopes.ReleaseFault = () => new InvalidOperationException("the pool is gone");
        var release = rig.Release(new FakePooledTypes("pool-fixture"), scopes, rig.Registrar(), log);

        var act = () => release.Release("pool-fixture");

        act.Should().NotThrow();
        await scopes.Released.WaitAsync(HangGuard);
        await log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(HangGuard);

        log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("pool-fixture");
    }

    private sealed class CheckingScopes(Action onRelease) : IPooledScopes
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Released => released.Task;

        public Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ReleaseTypeAsync(string pluginTypeId, CancellationToken cancellationToken)
        {
            onRelease();
            released.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class PlainTriggerFactory(string id) : ITriggerPluginFactory
    {
        public string TriggerTypeId { get; } = id;

        public string DisplayName => TriggerTypeId;

        public string Description => string.Empty;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => throw new NotSupportedException();
    }
}
