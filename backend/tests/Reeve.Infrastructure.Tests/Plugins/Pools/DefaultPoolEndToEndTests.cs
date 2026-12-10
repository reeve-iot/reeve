using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class DefaultPoolEndToEndTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task The_backend_supervises_a_real_pool_process()
    {
        var pool = new DefaultPoolOptions
        {
            HostPath = Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"),
            RestartDelay = TimeSpan.FromMilliseconds(100),
        };
        var directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
        using var metrics = new PoolMetrics();
        using var supervisor = new DefaultPoolSupervisor(
            new DotnetPoolProcessLauncher(),
            Options.Create(new PluginPoolsOptions { Default = pool }),
            TestPoolLaunches.Child(),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            new TestHostApplicationLifetime(),
            directory,
            new PoolSessionHost(directory, [], TimeProvider.System, NullLoggerFactory.Instance),
            metrics);
        await supervisor.StartAsync(CancellationToken.None);
        try
        {
            var first = await directory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
            var ping = await Ping(first);
            var lost = new TaskCompletionSource();
            await using var registration = first.Lost.Register(() => lost.TrySetResult());

            using (var child = Process.GetProcessById(ping.ProcessId))
            {
                child.Kill();
            }

            await lost.Task.WaitAsync(HangGuard);
            var second = await directory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
            var secondPing = await Ping(second);

            ping.ProcessId.Should().NotBe(Environment.ProcessId);
            ping.ProcessId.Should().Be(first.ProcessId);
            second.ReplicaId.Should().NotBe(first.ReplicaId);
            secondPing.ProcessId.Should().Be(second.ProcessId).And.NotBe(ping.ProcessId);
        }
        finally
        {
            await supervisor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_relative_host_path_launches_the_pool()
    {
        var hostDirectory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"pool-host-{Guid.NewGuid():N}"));
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory))
        {
            File.Copy(file, Path.Combine(hostDirectory.FullName, Path.GetFileName(file)));
        }

        var pool = new DefaultPoolOptions
        {
            HostPath = Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(hostDirectory.FullName, "Reeve.PluginHost.dll")),
            RestartDelay = TimeSpan.FromMilliseconds(100),
        };
        var directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
        using var metrics = new PoolMetrics();
        using var supervisor = new DefaultPoolSupervisor(
            new DotnetPoolProcessLauncher(),
            Options.Create(new PluginPoolsOptions { Default = pool }),
            TestPoolLaunches.Child(),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            new TestHostApplicationLifetime(),
            directory,
            new PoolSessionHost(directory, [], TimeProvider.System, NullLoggerFactory.Instance),
            metrics);
        await supervisor.StartAsync(CancellationToken.None);
        try
        {
            var replica = await directory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);

            var ping = await Ping(replica);

            ping.ProcessId.Should().Be(replica.ProcessId);
        }
        finally
        {
            await supervisor.StopAsync(CancellationToken.None);
            hostDirectory.Delete(recursive: true);
        }
    }

    private static Task<PoolPingResponse> Ping(PoolReplica replica) =>
        replica.Caller.CallAsync(
            PoolTargets.Ping,
            new PoolEmpty(),
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolPingResponse,
            new PoolCallOptions(),
            CancellationToken.None).WaitAsync(HangGuard);
}
