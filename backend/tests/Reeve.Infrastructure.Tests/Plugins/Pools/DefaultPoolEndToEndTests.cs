using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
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
        using var supervisor = new DefaultPoolSupervisor(
            new DotnetPoolProcessLauncher(),
            Options.Create(new PluginPoolsOptions { Default = pool }),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            [],
            new TestHostApplicationLifetime());
        await supervisor.StartAsync(CancellationToken.None);
        try
        {
            var first = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
            var ping = await Ping(first);
            var lost = new TaskCompletionSource();
            await using var registration = first.Lost.Register(() => lost.TrySetResult());

            using (var child = Process.GetProcessById(ping.ProcessId))
            {
                child.Kill();
            }

            await lost.Task.WaitAsync(HangGuard);
            var second = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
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
        string[] hostFiles =
        [
            "Reeve.PluginHost.dll",
            "Reeve.PluginHost.deps.json",
            "Reeve.PluginHost.runtimeconfig.json",
            "Reeve.PluginHost.Protocol.dll",
            "Reeve.PluginAbstractions.dll",
            "Reeve.Contracts.dll",
            "Reeve.Adapters.Protocol.dll",
            "Reeve.Pipeline.dll",
            "Reeve.Workloads.Abstractions.dll",
            "ReeveWorkflow.Abstractions.dll",
            "Geralt.dll",
        ];
        foreach (var file in hostFiles)
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(hostDirectory.FullName, file));
        }

        var pool = new DefaultPoolOptions
        {
            HostPath = Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(hostDirectory.FullName, "Reeve.PluginHost.dll")),
            RestartDelay = TimeSpan.FromMilliseconds(100),
        };
        using var supervisor = new DefaultPoolSupervisor(
            new DotnetPoolProcessLauncher(),
            Options.Create(new PluginPoolsOptions { Default = pool }),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            [],
            new TestHostApplicationLifetime());
        await supervisor.StartAsync(CancellationToken.None);
        try
        {
            var replica = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);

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
