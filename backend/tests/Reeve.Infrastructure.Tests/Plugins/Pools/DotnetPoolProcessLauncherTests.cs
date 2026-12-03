using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class DotnetPoolProcessLauncherTests
{
    private const int HeartbeatSeconds = 5;
    private const int PairsLaunchedAtOnce = 5;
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
        await run.WaitAsync(HangGuard);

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
        await run.WaitAsync(HangGuard);
        await process.ToPool.DisposeAsync();
        await process.FromPool.DisposeAsync();

        response.Should().NotBeNull();
        (await process.Exited.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
    }

    [Fact]
    public async Task A_host_whose_session_is_lost_exits_although_a_plugin_thread_never_ends()
    {
        await using var process = Launch();
        await AcceptAsync(process, _ => null);
        await using var session = StartSession(process, out var run, out var stop);
        await StartForegroundThreadPluginAsync(session);
        await stop.CancelAsync();
        await run.WaitAsync(HangGuard);

        await process.ToPool.DisposeAsync();
        await process.FromPool.DisposeAsync();

        (await process.Exited.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task A_host_asked_to_shut_down_exits_with_zero_although_a_plugin_thread_never_ends()
    {
        await using var process = Launch();
        await AcceptAsync(process, _ => null);
        await using var session = StartSession(process, out var run, out var stop);
        await StartForegroundThreadPluginAsync(session);

        await session.CallAsync(PoolTargets.Shutdown, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty);
        await stop.CancelAsync();
        await run.WaitAsync(HangGuard);
        await process.ToPool.DisposeAsync();
        await process.FromPool.DisposeAsync();

        (await process.Exited.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
    }

    [Fact]
    public async Task A_descendant_that_holds_the_output_does_not_keep_the_pool_from_being_released()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The test host is a POSIX shell script.");
        var directory = Directory.CreateTempSubdirectory("pool-descendant-");
        var pidFile = Path.Combine(directory.FullName, "descendant.pid");
        var script = Path.Combine(directory.FullName, "host.sh");
        await File.WriteAllTextAsync(script, $"/bin/sleep 600 &\necho $! > '{pidFile}'\nexit 0\n");
        var process = new DotnetPoolProcessLauncher("/bin/sh").Launch(new PoolLaunchRequest("default", replicaId, script), _ => { });
        try
        {
            (await WithinGuardAsync(process.Exited, "The pool process")).Should().Be(0);

            await WithinGuardAsync(process.DisposeAsync().AsTask(), "The release of the pool process while a descendant holds its output");

            await WithinGuardAsync(((DotnetPoolProcessLauncher.DotnetPoolProcess)process).OutputEnded, "The output readers of the pool process");
        }
        finally
        {
            EndDescendant(pidFile);
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Kill_ends_the_process()
    {
        await using var process = Launch();
        await AcceptAsync(process, _ => null);

        process.Kill();

        (await process.Exited.WaitAsync(HangGuard)).Should().NotBe(PoolHostExitCodes.Ok);
    }

    [Fact]
    public async Task Two_hosts_launched_at_once_do_not_share_their_pipes()
    {
        for (var pair = 0; pair < PairsLaunchedAtOnce; pair++)
        {
            var start = new TaskCompletionSource();
            var launches = Enumerable.Range(0, 2)
                .Select(_ => Task.Run(async () =>
                {
                    await start.Task;
                    return Launch();
                }))
                .ToArray();
            start.SetResult();
            var processes = await Task.WhenAll(launches);
            var first = processes[0];
            var second = processes[1];
            await using var firstOwner = first;
            await using var secondOwner = second;
            await Task.WhenAll(AcceptAsync(first, _ => null), AcceptAsync(second, _ => null));
            await using var secondSession = StartSession(second, out var secondRun, out var secondStop);

            first.Kill();
            await first.Exited.WaitAsync(HangGuard);
            await ReadToEndAsync(first.FromPool).WaitAsync(HangGuard);

            var response = await secondSession.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse);
            response.ProcessId.Should().Be(second.ProcessId);
            await secondStop.CancelAsync();
            await secondRun.WaitAsync(HangGuard);
        }
    }

    [Fact]
    public void The_start_info_carries_only_allowlisted_variables()
    {
        var parent = new Dictionary<string, string>
        {
            ["PATH"] = "/usr/bin",
            ["DOTNET_ROOT"] = "/usr/share/dotnet",
            ["ConnectionStrings__PrimaryDatabase"] = "secret",
            ["Jwt__SigningKey"] = "secret",
        };

        var startInfo = DotnetPoolProcessLauncher.CreateStartInfo(Request(), "7", "8", parent);

        startInfo.Environment.Keys.Should().BeEquivalentTo(["PATH", "DOTNET_ROOT"]);
    }

    [Fact]
    public void The_start_info_runs_the_host_without_a_shell_and_redirects_its_output()
    {
        var startInfo = DotnetPoolProcessLauncher.CreateStartInfo(Request(), "7", "8", new Dictionary<string, string>());

        startInfo.UseShellExecute.Should().BeFalse();
        startInfo.RedirectStandardOutput.Should().BeTrue();
        startInfo.RedirectStandardError.Should().BeTrue();
        startInfo.ArgumentList.Should().Equal(
            Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"),
            "--pool", "default",
            "--replica", replicaId.Value.ToString("D"),
            "--in", "7",
            "--out", "8");
    }

    private async Task StartForegroundThreadPluginAsync(PoolSession session)
    {
        var instanceId = Guid.NewGuid();
        var create = new CreateInstanceRequest(
            instanceId, Guid.NewGuid(),
            "pool-fixture",
            PoolFixtureAssemblies.PathOf("PluginForPool"),
            new Dictionary<string, string> { ["thread"] = "foreground" },
            replicaId.Value.ToString("D"),
            [],
            true,
            [],
            0,
            Facades: [], Egress: null);
        await session.CallAsync(LifecycleTargets.Create, create, PoolPluginJson.Default.CreateInstanceRequest, PoolPluginJson.Default.CreateInstanceResponse);
        await session.CallAsync(LifecycleTargets.Start, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.PluginHealthReport);
    }

    private static async Task<T> WithinGuardAsync<T>(Task<T> task, string what)
    {
        await WithinGuardAsync((Task)task, what);
        return task.Result;
    }

    private static async Task WithinGuardAsync(Task task, string what)
    {
        try
        {
            await task.WaitAsync(HangGuard);
        }
        catch (TimeoutException) when (!task.IsCompleted)
        {
            throw new TimeoutException($"{what} did not end within {HangGuard}.");
        }
    }

    private static void EndDescendant(string pidFile)
    {
        if (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid))
        {
            return;
        }

        try
        {
            using var descendant = System.Diagnostics.Process.GetProcessById(pid);
            descendant.Kill();
            descendant.WaitForExit();
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static async Task ReadToEndAsync(Stream stream)
    {
        var buffer = new byte[16];
        while (await stream.ReadAsync(buffer) > 0)
        {
        }
    }

    private PoolLaunchRequest Request() =>
        new("default", replicaId, Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"));

    private IPoolProcess Launch(Action<string>? onLine = null) =>
        new DotnetPoolProcessLauncher().Launch(
            Request(),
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
