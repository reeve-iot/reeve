using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class DotnetPoolProcessLauncherTests
{
    private const int HeartbeatSeconds = 5;
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PoolReplicaId replicaId = PoolReplicaId.New();

    [Fact]
    public async Task A_launched_host_completes_the_handshake_and_answers_ping()
    {
        await using var process = Launch();

        var result = await AcceptAsync(process, _ => null);
        await using var session = StartSession(process, out var run, out var stop);
        var response = await session.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse);
        await stop.CancelAsync();
        await run;

        result.Accepted.Should().BeTrue();
        result.Hello!.PoolId.Should().Be("default");
        result.Hello.PoolReplicaId.Should().Be(replicaId.Value);
        response.ProcessId.Should().Be(process.ProcessId);
        response.Build.Should().Be(PoolBuild.Current);
    }

    [Fact]
    public async Task Child_exits_when_the_parent_closes_its_pipes()
    {
        await using var process = Launch();
        await AcceptAsync(process, _ => null);

        await process.ToPool.DisposeAsync();
        await process.FromPool.DisposeAsync();

        (await process.Exited.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task A_refused_host_exits_with_three_and_its_log_reaches_the_callback()
    {
        var logged = new TaskCompletionSource();
        await using var process = Launch(line =>
        {
            if (line.Contains("pool_unknown", StringComparison.Ordinal))
            {
                logged.TrySetResult();
            }
        });

        await AcceptAsync(process, _ => "pool_unknown");

        (await process.Exited.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.HandshakeRefused);
        await logged.Task.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_launched_host_that_is_asked_to_shut_down_exits_with_zero()
    {
        await using var process = Launch();
        await AcceptAsync(process, _ => null);
        await using var session = StartSession(process, out var run, out var stop);

        var response = await session.CallAsync(PoolTargets.Shutdown, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty);
        await stop.CancelAsync();
        await run;
        await process.ToPool.DisposeAsync();
        await process.FromPool.DisposeAsync();

        response.Should().NotBeNull();
        (await process.Exited.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
    }

    [Fact]
    public async Task Kill_ends_the_process()
    {
        await using var process = Launch();
        await AcceptAsync(process, _ => null);

        process.Kill();

        (await process.Exited.WaitAsync(HangGuard)).Should().NotBe(PoolHostExitCodes.Ok);
    }

    private IPoolProcess Launch(Action<string>? onLine = null) =>
        new DotnetPoolProcessLauncher().Launch(
            new PoolLaunchRequest("default", replicaId, Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll")),
            line =>
            {
                onLine?.Invoke(line);
            });

    private static Task<PoolHandshakeResult> AcceptAsync(IPoolProcess process, Func<PoolHello, string?> admit) =>
        PoolHandshake.AcceptAsync(process.FromPool, process.ToPool, PoolBuild.Current, HeartbeatSeconds, admit, TimeProvider.System, CancellationToken.None);

    private static PoolSession StartSession(IPoolProcess process, out Task<PoolSessionEnd> run, out CancellationTokenSource stop)
    {
        var session = new PoolSession(process.FromPool, process.ToPool, new PoolSessionOptions(), TimeProvider.System, NullLogger.Instance);
        stop = new CancellationTokenSource();
        run = session.RunAsync(stop.Token);
        return session;
    }
}
