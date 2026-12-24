using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging;

namespace Reeve.PluginHost.NativePlugins;

internal sealed record NativeSurroundings(NativePluginSettings Settings, string Homes, NativeStarter Starter, LandlockCheck Landlock, LinkedServices Services, TimeProvider Clock);

internal sealed record NativeSession(NativePluginFile File, FrameLink Link, NativeGuard Guard);

internal sealed partial class NativePlugin
{
    public static readonly TimeSpan StartPatience = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan ShutdownPatience = PoolDeadlines.ShutdownTeardown / 2;

    private static readonly TimeSpan ExitPatience = TimeSpan.FromSeconds(1);

    private readonly NativeSurroundings surroundings;
    private readonly FetchedBuild build;
    private readonly TaskCompletionSource<NativeSession> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationTokenSource crash = new();
    private readonly TaskCompletionSource<string> unanswered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource hurrying = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public NativePlugin(NativeSurroundings surroundings, FetchedBuild build)
    {
        this.surroundings = surroundings;
        this.build = build;
        Ended = InstanceLoops.Unflowed(() => Task.Run(RunAsync, CancellationToken.None));
    }

    public Task<NativeSession> Ready => ready.Task;

    public Task<NativeExit> Ended { get; }

    public CancellationToken Crash => crash.Token;

    public bool IsGone => Ended.IsCompleted || unanswered.Task.IsCompleted || ready.Task.IsFaulted || (ready.Task.IsCompletedSuccessfully && ready.Task.Result.Link.HasEnded);

    public void EndUnanswered(string target) => unanswered.TrySetResult(target);

    public Task StopAsync()
    {
        stopping.Cancel();
        return Ended;
    }

    public Task ShutDownAsync()
    {
        hurrying.TrySetResult();
        return StopAsync();
    }

    private async Task<NativeExit> RunAsync()
    {
        try
        {
            return await LiveAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var failure = FailureOf(exception);
            ready.TrySetException(failure);
            return new NativeExit(failure.Message);
        }
    }

    private PoolCallException FailureOf(Exception exception) => exception switch
    {
        PoolCallException known => known,
        OperationCanceledException when stopping.IsCancellationRequested => new PoolCallException(PoolCallCodes.SessionEnded, "The plugin's process was stopped before it was ready."),
        OperationCanceledException => new PoolCallException(PoolCallCodes.DeadlineExceeded, $"The plugin's process was not ready within {StartPatience.TotalSeconds:0} s."),
        PluginManifestException => new PoolCallException(PluginCallCodes.AssemblyNotLoadable, exception.Message, innerException: exception),
        _ => new PoolCallException(PoolCallCodes.HandlerFailed, $"The plugin's process could not be started: {exception.Message}", innerException: exception),
    };

    private async Task<NativeExit> LiveAsync()
    {
        build.Check();
        var file = NativePluginFile.ReadFrom(build.Location);
        var clock = surroundings.Clock;
        var logger = surroundings.Services.Loggers.CreateLogger<NativePlugin>();
        using var patience = new CancellationTokenSource(StartPatience, clock);
        using var starting = CancellationTokenSource.CreateLinkedTokenSource(patience.Token, stopping.Token);
        await surroundings.Landlock.WarnOnceAsync().ConfigureAwait(false);
        await using var launch = await NativeLaunch.StartAsync(surroundings.Settings, surroundings.Homes, surroundings.Starter, file.PluginTypeId, build.Location, file.Executable, clock, logger, starting.Token).ConfigureAwait(false);
        var guard = new NativeGuard(file.PluginTypeId, surroundings.Services);
        using var receiver = new PoolLinkReceiver(guard.Services, file.PluginTypeId, clock);
        using var link = new FrameLink(launch.Stream, receiver, clock, logger, LinkLimits.OfPlugin);
        var over = Task.WhenAny(link.RunAsync(CancellationToken.None), launch.Process.Exited);
        await Task.WhenAny(receiver.Hello, over).WaitAsync(starting.Token).ConfigureAwait(false);
        if (!receiver.Hello.IsCompleted)
        {
            await launch.Process.StopAsync(ExitPatience).ConfigureAwait(false);
            throw new PoolCallException(PluginCallCodes.AssemblyNotLoadable, (await launch.Process.Exited.ConfigureAwait(false)).Text);
        }

        await receiver.Hello.ConfigureAwait(false);
        ready.SetResult(new NativeSession(file, link, guard));
        await Task.WhenAny(over, unanswered.Task, Task.Delay(Timeout.Infinite, stopping.Token)).ConfigureAwait(false);
        if (stopping.IsCancellationRequested)
        {
            await StopAsync(link, launch.Process).ConfigureAwait(false);
            return await launch.Process.Exited.ConfigureAwait(false);
        }

        var exit = unanswered.Task.IsCompleted
            ? await KillAsync(launch.Process, file.PluginTypeId, await unanswered.Task.ConfigureAwait(false), logger).ConfigureAwait(false)
            : await EndAsync(launch.Process).ConfigureAwait(false);
        await crash.CancelAsync().ConfigureAwait(false);
        return exit;
    }

    private static async Task<NativeExit> EndAsync(NativeProcess process)
    {
        await process.StopAsync(ExitPatience).ConfigureAwait(false);
        return await process.Exited.ConfigureAwait(false);
    }

    private static async Task<NativeExit> KillAsync(NativeProcess process, string pluginTypeId, string target, ILogger logger)
    {
        LogUnanswered(logger, pluginTypeId, target);
        await process.KillAsync().ConfigureAwait(false);
        var exit = await process.Exited.ConfigureAwait(false);
        return new NativeExit($"The plugin's process did not answer {target} in time and was ended. {exit.Text}");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Plugin}: the process did not answer {Target} in time and is ended with everything that runs in it.")]
    private static partial void LogUnanswered(ILogger logger, string plugin, string target);

    private async Task StopAsync(FrameLink link, NativeProcess process)
    {
        link.Post(LinkTargets.Stop, "{}"u8.ToArray());
        await Task.WhenAny(process.StopAsync(StopPatience), hurrying.Task).ConfigureAwait(false);
        await process.StopAsync(ShutdownPatience).ConfigureAwait(false);
    }
}
