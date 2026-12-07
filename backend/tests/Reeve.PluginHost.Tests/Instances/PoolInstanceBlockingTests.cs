using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class PoolInstanceBlockingTests
{
    private const string Source = "device-1";

    internal static readonly TimeSpan AnswerGuard = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task A_command_that_blocks_before_its_first_await_is_abandoned_at_cancellation()
    {
        await using var rig = await PoolRig.StartAsync(sessionOptions: new PoolSessionOptions { MaxConcurrentInbound = 1 });
        var probe = rig.NewProbe();
        var id = await CreatedAndStartedAsync(rig, probe);
        var release = ReleaseFileOf(probe);
        try
        {
            using var cancellation = new CancellationTokenSource();
            var command = rig.CommandAsync(id, Source, "block:" + release, "{}", cancellation.Token);
            await probe.WaitForLineAsync("blocking");

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command);
            var health = await AnsweredAsync(() => rig.HealthAsync(id));

            health.Status.Should().Be(PluginHealthStatus.Healthy);
        }
        finally
        {
            await File.WriteAllTextAsync(release, "go");
        }
    }

    [Fact]
    public async Task Sixty_five_blocked_commands_do_not_make_the_pool_answer_busy()
    {
        ThreadPool.GetMinThreads(out var workers, out var completions);
        ThreadPool.SetMinThreads(Math.Max(workers, 160), completions);
        try
        {
            await using var rig = await PoolRig.StartAsync();
            var probe = rig.NewProbe();
            var id = await CreatedAndStartedAsync(rig, probe);
            var release = ReleaseFileOf(probe);
            try
            {
                for (var index = 0; index < 65; index++)
                {
                    using var cancellation = new CancellationTokenSource();
                    var command = rig.CommandAsync(id, Source, "block:" + release, "{}", cancellation.Token);
                    var entered = probe.WaitForLineAsync("blocking", index + 1);
                    if (await Task.WhenAny(entered, command) == command)
                    {
                        await command;
                        Assert.Fail($"Command {index + 1} ended before it reached the plugin.");
                    }

                    await cancellation.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command);
                }

                var health = await AnsweredAsync(() => rig.HealthAsync(id));
                await AnsweredAsync(() => rig.StopInstanceAsync(id));

                health.Status.Should().Be(PluginHealthStatus.Healthy);
            }
            finally
            {
                await File.WriteAllTextAsync(release, "go");
            }
        }
        finally
        {
            ThreadPool.SetMinThreads(workers, completions);
        }
    }

    [Fact]
    public async Task A_create_whose_factory_blocks_answers_its_cancellation_and_frees_the_slot()
    {
        await using var rig = await PoolRig.StartAsync(sessionOptions: new PoolSessionOptions { MaxConcurrentInbound = 1 });
        var probe = rig.NewProbe();
        var release = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-create");
        var bystander = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(bystander));
        try
        {
            using var cancellation = new CancellationTokenSource();
            var create = rig.CreateAsync(rig.CreateRequest(Guid.NewGuid(), probe, ("create", "wait:" + release)), cancellation.Token);
            await probe.WaitForLineAsync("creating");

            await cancellation.CancelAsync();
            await Guarded.For(Assert.ThrowsAnyAsync<OperationCanceledException>(() => create), "the cancelled create to end");

            await AnsweredWithoutBusyAsync(rig, bystander);
        }
        finally
        {
            await File.WriteAllTextAsync(release, "go");
        }
    }

    [Fact]
    public async Task A_create_whose_capability_getter_blocks_answers_its_cancellation()
    {
        await using var rig = await PoolRig.StartAsync(sessionOptions: new PoolSessionOptions { MaxConcurrentInbound = 1 });
        var probe = rig.NewProbe();
        var release = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-capability");
        var bystander = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(bystander));
        try
        {
            using var cancellation = new CancellationTokenSource();
            var create = rig.CreateAsync(rig.CreateRequest(Guid.NewGuid(), probe, ("capability", "wait:" + release)), cancellation.Token);
            await probe.WaitForLineAsync("capability");

            await cancellation.CancelAsync();
            await Guarded.For(Assert.ThrowsAnyAsync<OperationCanceledException>(() => create), "the cancelled create to end");

            await AnsweredWithoutBusyAsync(rig, bystander);
        }
        finally
        {
            await File.WriteAllTextAsync(release, "go");
        }
    }

    [Fact]
    public async Task Plugin_code_invoked_through_the_host_is_abandoned_at_cancellation_and_its_later_failure_is_observed()
    {
        const string Failure = "abandoned plugin call failed late";
        var gate = new object();
        var unobserved = new List<string>();
        void Collect(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            lock (gate)
            {
                unobserved.AddRange(args.Exception.InnerExceptions.Select(inner => inner.Message));
            }
        }

        TaskScheduler.UnobservedTaskException += Collect;
        try
        {
            await using var rig = await PoolRig.StartAsync();
            var id = Guid.NewGuid();
            await rig.CreateAsync(rig.CreateRequest(id));

            await AbandonedAndFailedAsync(rig, id, Failure);
            for (var attempt = 0; attempt < 20 && !Seen(); attempt++)
            {
                await Task.Yield();
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Seen().Should().BeFalse();

            bool Seen()
            {
                lock (gate)
                {
                    return unobserved.Contains(Failure);
                }
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Collect;
        }
    }

    [Fact]
    public async Task A_dispose_abandoned_at_cancellation_logs_the_later_failure_of_the_plugins_dispose_and_leaves_it_observed()
    {
        const string Failure = "dispose refused after waiting";
        var gate = new object();
        var unobserved = new List<string>();
        void Collect(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            lock (gate)
            {
                unobserved.AddRange(args.Exception.InnerExceptions.Select(inner => inner.Message));
            }
        }

        TaskScheduler.UnobservedTaskException += Collect;
        try
        {
            await using var rig = await PoolRig.StartAsync(sessionOptions: new PoolSessionOptions { MaxConcurrentInbound = 1 });
            var probe = rig.NewProbe();
            var id = Guid.NewGuid();
            var bystander = Guid.NewGuid();
            var release = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-abandoned-dispose");
            await rig.CreateAsync(rig.CreateRequest(id, probe, ("dispose", "waitthrow:" + release)));
            await rig.CreateAsync(rig.CreateRequest(bystander));
            await rig.StartInstanceAsync(bystander);

            await DisposeAbandonedAsync(rig, probe, id, bystander, release);
            await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(id.ToString()));
            for (var attempt = 0; attempt < 20 && !Seen(); attempt++)
            {
                await Task.Yield();
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Seen().Should().BeFalse();
            rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(id.ToString())).Should().Be(1);
            rig.Logs.Entries.Single(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(id.ToString())).Exception!.Message.Should().Contain(Failure);

            bool Seen()
            {
                lock (gate)
                {
                    return unobserved.Any(message => message.Contains(Failure));
                }
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Collect;
        }
    }

    [Fact]
    public async Task Plugin_code_invoked_through_the_host_for_an_unknown_instance_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();

        Action invoke = () => rig.Host.InvokePluginAsync(Guid.NewGuid(), _ => Task.CompletedTask, CancellationToken.None).Wait();

        invoke.Should().Throw<PoolCallException>().Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task Plugin_code_invoked_through_the_host_fails_as_plugin_failed()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id));

        var failure = await Assert.ThrowsAsync<PoolCallException>(
            () => rig.Host.InvokePluginAsync<int>(id, _ => throw new InvalidOperationException("refused"), CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Be("InvalidOperationException: refused");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task DisposeAbandonedAsync(PoolRig rig, Reeve.Tests.Shared.ProbeFile probe, Guid id, Guid bystander, string release)
    {
        using var cancellation = new CancellationTokenSource();
        var dispose = rig.DisposeInstanceAsync(id, cancellation.Token);
        await probe.WaitForLineAsync("disposing");
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispose);
        await AnsweredAsync(() => rig.HealthAsync(bystander));
        await File.WriteAllTextAsync(release, "go");
        await probe.WaitForLineAsync("dispose-failing");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task AbandonedAndFailedAsync(PoolRig rig, Guid id, string failure)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var invocation = rig.Host.InvokePluginAsync(
            id,
            _ =>
            {
                try
                {
                    entered.Set();
                    release.Wait(TestContext.Current.CancellationToken);
                    throw new InvalidOperationException(failure);
                }
                finally
                {
                    finished.Set();
                }
            },
            cancellation.Token);
        await Task.Run(() => entered.Wait(AnswerGuard)).WaitAsync(AnswerGuard);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation);
        release.Set();
        await Task.Run(() => finished.Wait(AnswerGuard)).WaitAsync(AnswerGuard);
    }

    internal static async Task AnsweredWithoutBusyAsync(PoolRig rig, Guid instanceId)
    {
        await AnsweredAsync(() => rig.HealthAsync(instanceId));
        for (var call = 0; call < 64; call++)
        {
            var health = await Guarded.For(rig.HealthAsync(instanceId), $"further call {call + 1} to be answered");
            health.Status.Should().Be(PluginHealthStatus.Healthy);
        }
    }

    private static async Task<T> AnsweredAsync<T>(Func<Task<T>> call)
    {
        using var guard = new CancellationTokenSource(AnswerGuard);
        while (true)
        {
            try
            {
                return await call();
            }
            catch (PoolCallException exception) when (exception.Code == PoolCallCodes.Busy)
            {
                if (guard.IsCancellationRequested)
                {
                    Assert.Fail($"The pool still answered busy {AnswerGuard.TotalSeconds:0} s after the blocked calls were cancelled.");
                }

                await Task.Yield();
            }
        }
    }

    private static string ReleaseFileOf(Reeve.Tests.Shared.ProbeFile probe) =>
        Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-command");

    private static async Task<Guid> CreatedAndStartedAsync(PoolRig rig, Reeve.Tests.Shared.ProbeFile probe)
    {
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, probe));
        await rig.StartInstanceAsync(id);
        return id;
    }
}
