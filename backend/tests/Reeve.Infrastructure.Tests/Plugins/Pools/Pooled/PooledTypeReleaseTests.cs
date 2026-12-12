using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools;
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

    private readonly PooledPartsRig rig = new();
    private readonly RecordingScopes scopes = new();
    private readonly RecordingLog<PooledTypeRelease> log = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task A_native_type_is_released_in_the_pool()
    {
        rig.Release(scopes, rig.Registrar(), log).Release("pool-fixture");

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

        rig.Release(checking, rig.Registrar(), log).Release("pool-fixture");

        await checking.Released.WaitAsync(HangGuard);
        heldWhenReleased.Should().BeNull("the arms of the type must stop before its context is released");
        rig.TriggerTypes.Find("plain.one").Should().NotBeNull();
        syncRequestedBeforeRelease.Should().BeTrue("the lanes must be asked to sync before the context is released");
    }

    [Fact]
    public void A_release_unregisters_the_owned_trigger_types_of_any_native_type()
    {
        rig.TriggerTypes.TryRegisterOwned(
            "elsewhere", new PlainTriggerFactory("elsewhere.one"), out _);
        using var sync = rig.Reloader.SubscribeSyncRequests();

        rig.Release(scopes, rig.Registrar(), log).Release("elsewhere");

        rig.TriggerTypes.Find("elsewhere.one").Should().BeNull();
        sync.TryTake().Should().BeTrue();
    }

    [Fact]
    public async Task The_release_of_an_uninstalled_type_reaches_the_pool_the_type_runs_in()
    {
        await using var pool = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var release = rig.Release(pool.Scopes, rig.Registrar(), log);

        release.Release(ScopeRig.TypeId);

        (await pool.FirstRelease.WaitAsync(HangGuard)).PluginTypeId.Should().Be(ScopeRig.TypeId);
    }

    [Fact]
    public async Task An_uninstall_of_any_native_type_releases_it_in_the_pool()
    {
        var release = rig.Release(scopes, rig.Registrar(), log);
        release.Release("elsewhere");

        (await scopes.Released.WaitAsync(HangGuard)).Should().Be("elsewhere");
    }

    [Fact]
    public async Task A_release_that_fails_is_logged_and_does_not_fail_the_uninstall()
    {
        scopes.ReleaseFault = () => new InvalidOperationException("the pool is gone");
        var release = rig.Release(scopes, rig.Registrar(), log);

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

    [Fact]
    public async Task The_release_of_an_uninstalled_type_reaches_every_published_pool()
    {
        await using var pool = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = pool.AddPool("second");
        await second.PublishAsync();
        pool.Assignments.Assign(ScopeRig.TypeId, "second");

        await pool.Scopes.ReleaseTypeAsync(ScopeRig.TypeId, CancellationToken.None).WaitAsync(HangGuard);

        pool.ReleasedIn.Select(release => release.PoolId).Should().BeEquivalentTo([PoolIds.Default, "second"]);
        pool.ReleasedIn.Should().OnlyContain(release => release.Request.PluginTypeId == ScopeRig.TypeId);
    }

    [Fact]
    public async Task The_release_of_an_uninstalled_type_reaches_only_the_published_pool_when_the_other_has_no_replica()
    {
        await using var pool = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = pool.AddPool("second");
        await second.PublishAsync();
        await second.LoseAsync();

        await pool.Scopes.ReleaseTypeAsync(ScopeRig.TypeId, CancellationToken.None).WaitAsync(HangGuard);

        pool.ReleasedIn.Should().ContainSingle().Which.PoolId.Should().Be(PoolIds.Default);
    }
}
