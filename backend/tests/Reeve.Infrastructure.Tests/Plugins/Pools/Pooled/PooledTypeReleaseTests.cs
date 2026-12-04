using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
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
        new PooledTypeRelease(new FakePooledTypes("pool-fixture"), scopes, rig.Registrar(), log).Release("pool-fixture");

        (await scopes.Released.WaitAsync(HangGuard)).Should().Be("pool-fixture");
    }

    [Fact]
    public async Task The_release_of_an_uninstalled_type_reaches_the_pool_the_type_runs_in()
    {
        await using var pool = await ScopeRig.StartAsync();
        var release = new PooledTypeRelease(new FakePooledTypes(ScopeRig.TypeId), pool.Scopes, rig.Registrar(), log);

        release.Release(ScopeRig.TypeId);

        (await pool.FirstRelease.WaitAsync(HangGuard)).PluginTypeId.Should().Be(ScopeRig.TypeId);
    }

    [Fact]
    public async Task An_uninstall_of_a_type_that_does_not_run_in_a_pool_releases_nothing()
    {
        var release = new PooledTypeRelease(new FakePooledTypes("pool-fixture"), scopes, rig.Registrar(), log);
        release.Release("elsewhere");
        release.Release("pool-fixture");

        (await scopes.Released.WaitAsync(HangGuard)).Should().Be("pool-fixture", "only the listed type reached the pool");
    }

    [Fact]
    public async Task A_release_that_fails_is_logged_and_does_not_fail_the_uninstall()
    {
        scopes.ReleaseFault = () => new InvalidOperationException("the pool is gone");
        var release = new PooledTypeRelease(new FakePooledTypes("pool-fixture"), scopes, rig.Registrar(), log);

        var act = () => release.Release("pool-fixture");

        act.Should().NotThrow();
        await scopes.Released.WaitAsync(HangGuard);
        await log.WhenLoggedAsync(LogLevel.Warning).WaitAsync(HangGuard);

        log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("pool-fixture");
    }
}
