using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RecordingReleases : IPoolTypeReleases
{
    private readonly TaskCompletionSource<string> released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<string> Released => released.Task;

    public Func<Exception>? ReleaseFault { get; set; }

    public Task ReleaseEverywhereAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        released.TrySetResult(pluginTypeId);
        return ReleaseFault is { } fault ? Task.FromException(fault()) : Task.CompletedTask;
    }

    public Task ReleaseOutsideAssignedPoolAsync(IEnumerable<string> pluginTypeIds, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class PooledTypeReleaseTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PooledPartsRig rig = new();
    private readonly RecordingReleases scopes = new();
    private readonly RecordingLog<PooledTypeRelease> log = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public async Task A_native_type_is_released_in_the_pool()
    {
        rig.Release(scopes, rig.Registrar(), log).Release("pool-fixture");

        (await scopes.Released.WaitAsync(HangGuard)).Should().Be("pool-fixture");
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
}
