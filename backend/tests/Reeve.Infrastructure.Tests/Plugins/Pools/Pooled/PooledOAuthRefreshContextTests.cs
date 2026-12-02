using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledOAuthRefreshContextTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly OAuthRefreshContext Context = new("https://provider.example/token", "client-id", "client-secret");

    [Fact]
    public async Task A_context_registered_in_start_is_found_by_the_backend_registry()
    {
        await using var rig = await PooledRig.StartAsync(cleanup: new OAuthRefreshContextCleanup());
        var probe = rig.NewProbe();
        var instanceId = Guid.NewGuid();
        var instance = rig.NewInstance(instanceId, ("probe", probe.Path), ("facade", "oauth.register"), ("facade-arg", Registration(instanceId)));

        await instance.Plugin.StartAsync(CancellationToken.None);

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Failed.Should().BeFalse();
        PluginOAuthRefreshContexts.TryGet(instanceId, out var found).Should().BeTrue();
        found.Should().Be(Context);
        ExpectCrossing(rig, instanceId, sets: 1, clears: 0);
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_context_registered_after_start_is_found_too()
    {
        await using var rig = await PooledRig.StartAsync(cleanup: new OAuthRefreshContextCleanup());
        var probe = rig.NewProbe();
        using var gates = new TemporaryGates();
        var gate = gates.Path("late");
        var instanceId = Guid.NewGuid();
        var instance = rig.NewInstance(
            instanceId,
            ("probe", probe.Path),
            ("facade", "oauth.register-late"),
            ("facade-gate", gate),
            ("facade-arg", Registration(instanceId)));

        try
        {
            await instance.Plugin.StartAsync(CancellationToken.None);
            PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse();
            File.WriteAllText(gate, "go");
            await AwaitLineAsync(probe, "late-done");
        }
        finally
        {
            File.WriteAllText(gate, "go");
        }

        probe.Lines().Should().Contain("late-registered").And.NotContain(line => line.StartsWith("late-failed", StringComparison.Ordinal));
        PluginOAuthRefreshContexts.TryGet(instanceId, out var found).Should().BeTrue();
        found.Should().Be(Context);
        ExpectCrossing(rig, instanceId, sets: 1, clears: 0);
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task Registering_for_another_instance_is_refused_in_the_pool_and_never_reaches_the_backend()
    {
        await using var rig = await PooledRig.StartAsync(cleanup: new OAuthRefreshContextCleanup());
        var probe = rig.NewProbe();
        var instanceId = Guid.NewGuid();
        var other = Guid.NewGuid();
        var instance = rig.NewInstance(instanceId, ("probe", probe.Path), ("facade", "oauth.register"), ("facade-arg", Registration(other)));

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(InvalidOperationException));
        PluginOAuthRefreshContexts.TryGet(other, out _).Should().BeFalse();
        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse();
        ExpectCrossing(rig, instanceId, sets: 0, clears: 0);
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task Remove_clears_the_backend_registry()
    {
        await using var rig = await PooledRig.StartAsync(cleanup: new OAuthRefreshContextCleanup());
        var probe = rig.NewProbe();
        var instanceId = Guid.NewGuid();
        PooledOAuthRefreshContexts.Set(instanceId, Context);
        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeTrue();
        var instance = rig.NewInstance(instanceId, ("probe", probe.Path), ("facade", "oauth.remove"), ("facade-arg", instanceId.ToString()));

        await instance.Plugin.StartAsync(CancellationToken.None);

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Failed.Should().BeFalse();
        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse();
        ExpectCrossing(rig, instanceId, sets: 0, clears: 1);
        await instance.Plugin.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refresh_context_is_removed_when_the_instance_is_disposed_or_its_pool_is_lost(bool poolLost)
    {
        var cleanup = new SignallingCleanup(new OAuthRefreshContextCleanup());
        await using var rig = await PooledRig.StartAsync(cleanup: cleanup);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<CallResult>(new CallResult.Ok("1.0.0")));
        var recovery = new PoolLossRecovery(new ServesOnce(rig.Replicas), rig.Instances, manager, NullLogger<PoolLossRecovery>.Instance);
        await recovery.StartAsync(CancellationToken.None);
        try
        {
            var probe = rig.NewProbe();
            var instanceId = Guid.NewGuid();
            var instance = rig.NewInstance(instanceId, ("probe", probe.Path), ("facade", "oauth.register"), ("facade-arg", Registration(instanceId)));
            await instance.Plugin.StartAsync(CancellationToken.None);
            PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeTrue();
            ExpectCrossing(rig, instanceId, sets: 1, clears: 0);

            if (poolLost)
            {
                await rig.LoseReplica();
                await AwaitAsync(cleanup.Called, "the cleanup of the lost pool's binding");
                PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse();
                await instance.Plugin.DisposeAsync();
            }
            else
            {
                await instance.Plugin.DisposeAsync();
            }

            PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse();
        }
        finally
        {
            await recovery.StopAsync(CancellationToken.None);
            recovery.Dispose();
        }
    }

    private static void ExpectCrossing(PooledRig rig, Guid instanceId, int sets, int clears)
    {
        rig.PoolCalls.CountOf(HostTargets.OAuthRefreshContextSet).Should().Be(sets);
        rig.PoolCalls.CountOf(HostTargets.OAuthRefreshContextClear).Should().Be(clears);
        var owner = instanceId.ToString("N");
        rig.PoolCalls.OwnersOf(HostTargets.OAuthRefreshContextSet).Should().OnlyContain(candidate => candidate == owner);
        rig.PoolCalls.OwnersOf(HostTargets.OAuthRefreshContextClear).Should().OnlyContain(candidate => candidate == owner);
        rig.PoolCalls.UrgencyOf(HostTargets.OAuthRefreshContextSet).Should().OnlyContain(urgent => urgent);
    }

    private static string Registration(Guid instanceId) =>
        JsonSerializer.Serialize(new { instanceId, context = Context }, JsonSerializerOptions.Web);

    private static async Task AwaitAsync(Task task, string what)
    {
        try
        {
            await task.WaitAsync(Guard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Nothing signalled {what} within {Guard.TotalSeconds:0} s.");
        }
    }

    private static async Task AwaitLineAsync(ProbeFile probe, string line)
    {
        try
        {
            await probe.WaitForLineAsync(line);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The fixture plugin never wrote '{line}' to its probe within {Guard.TotalSeconds:0} s; it wrote: {string.Join(" | ", probe.Lines())}");
        }
    }

    private sealed class SignallingCleanup(IPooledInstanceCleanup inner) : IPooledInstanceCleanup
    {
        private readonly TaskCompletionSource called = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Called => called.Task;

        public void Unbound(PooledBinding binding)
        {
            inner.Unbound(binding);
            called.TrySetResult();
        }
    }

    private sealed class ServesOnce(IPoolReplicas inner) : IPoolReplicas
    {
        private int served;

        public PoolReplica? TryGetLocal(string poolId) => inner.TryGetLocal(poolId);

        public PoolReplica? Find(PoolReplicaId replicaId) => inner.Find(replicaId);

        public void Abandon(PoolReplicaId replicaId, string reason) => inner.Abandon(replicaId, reason);

        public async Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref served, 1) == 0)
            {
                return await inner.WaitForLocalAsync(poolId, cancellationToken);
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private sealed class TemporaryGates : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory("pool-gate-").FullName;

        public string Path(string name) => System.IO.Path.Combine(directory, name);

        public void Dispose() => Directory.Delete(directory, true);
    }
}
