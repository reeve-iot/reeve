using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed partial class NativePlugin : IReevePlugin
{
    private readonly NativeType type;
    private static readonly TimeSpan LateStopPatience = PoolDeadlines.ShutdownTeardown;

    private readonly AskedOnce health = new();
    private readonly AskedOnce menu = new();
    private readonly AskedOnce states = new();
    private readonly AskedOnce typedStates = new();
    private readonly CallbackGate callbacks = new();
    private readonly ConcurrentDictionary<NativeHost, bool> open = new();
    private Task<NativeAnswer>? start;
    private bool stopped;
    private PluginHealthReport? reported;
    private volatile bool started;

    public NativePlugin(NativeType type, Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices services)
    {
        this.type = type;
        InstanceId = instanceId;
        Host = NativeHost.ForInstance(type, services, this);
        var json = NativeJson.Write(config);
        var (status, instance, error) = PluginThread.Run(() =>
        {
            var (code, made) = type.Table.Create(Host, json);
            return (code, made, LastError.Current);
        }).GetAwaiter().GetResult();
        if (status != NativeStatus.Ok || instance == 0)
        {
            Host.End();
            var reason = status == NativeStatus.Ok ? "it stored no instance" : $"it returned {status}";
            throw new InvalidOperationException($"The plugin made no instance: {reason}.{(error is null ? string.Empty : $" {error.Message}")}");
        }

        Instance = instance;
    }

    public Guid InstanceId { get; }

    public nint Instance { get; }

    public NativeHost Host { get; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var givingUp = cancellationToken.UnsafeRegister(static host => ((NativeHost)host!).GiveUp(), Host);
        var reply = new NativeReply();
        start = reply.Answer;
        await RunAsync(callbacks, type.Table.Start, reply, cancellationToken).ConfigureAwait(false);
        try
        {
            await RegisterRefreshContextAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await StopStartedAsync(callbacks).ConfigureAwait(false);
            throw;
        }

        started = true;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Host.GiveUp();
        if (start is null || (await start.WaitAsync(cancellationToken).ConfigureAwait(false)).Error is not null || stopped)
        {
            return;
        }

        stopped = true;
        await RunAsync(callbacks, type.Table.Stop, new NativeReply(), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Host.GiveUp();
        var returned = callbacks.CloseAsync();
        foreach (var call in open.Keys)
        {
            call.GiveUp();
        }

        await returned.ConfigureAwait(false);
        var last = new CallbackGate();
        await StopStartedAsync(last).ConfigureAwait(false);
        await last.CloseAsync().ConfigureAwait(false);
        await PluginThread.Run(() => type.Table.Destroy(Instance)).ConfigureAwait(false);
        foreach (var call in open.Keys)
        {
            call.End();
        }

        Host.End();
    }

    public PluginHealthReport GetHealth()
    {
        if (type.Answers(NativeOperations.HealthGet))
        {
            return Stamped(AskShared(health, NativeOperations.HealthGet, PoolDeadlines.Health));
        }

        return Volatile.Read(ref reported)
            ?? new PluginHealthReport(started ? PluginHealthStatus.Healthy : PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow);
    }

    public void Report(HealthReport health)
    {
        if (type.Answers(NativeOperations.HealthGet))
        {
            throw new InvalidOperationException($"The plugin answers '{NativeOperations.HealthGet.Name}', so Reeve asks it for its health and takes no report.");
        }

        Volatile.Write(ref reported, Stamped(health));
    }

    public void Opened(NativeHost call) => open[call] = true;

    public void Ended(NativeHost call) => open.TryRemove(call, out _);

    public void RunCallback(Action callback) => callbacks.Run(callback);

    public Task<TResponse> AskAsync<TRequest, TResponse>(
        NativeOperation<TRequest, TResponse> operation,
        TRequest request,
        CancellationToken cancellationToken,
        Func<NativeError, Exception>? failed = null,
        Action<TResponse>? late = null,
        IPluginHostServices? services = null)
        where TRequest : class
        where TResponse : class =>
        NativeHost.ForCall(type, this, services, cancellationToken).AskAsync(operation, request, failed, late, cancellationToken);

    public TResponse Ask<TRequest, TResponse>(NativeOperation<TRequest, TResponse> operation, TRequest request, TimeSpan patience)
        where TRequest : class
        where TResponse : class =>
        AskWithinAsync(operation, request, patience).GetAwaiter().GetResult();

    public Task<TResponse> AskWithinAsync<TRequest, TResponse>(NativeOperation<TRequest, TResponse> operation, TRequest request, TimeSpan patience)
        where TRequest : class
        where TResponse : class =>
        type.WithinAsync(operation, patience, token => AskAsync(operation, request, token));

    private TResponse AskShared<TResponse>(AskedOnce asked, NativeOperation<Empty, TResponse> operation, TimeSpan patience)
        where TResponse : class =>
        type.WithinAsync(operation, patience, token => asked.Share(() => AskToTheEndAsync(operation, Empty.Value, token), token)).GetAwaiter().GetResult();

    private Task<TResponse> AskToTheEndAsync<TRequest, TResponse>(NativeOperation<TRequest, TResponse> operation, TRequest request, CancellationToken givingUp)
        where TRequest : class
        where TResponse : class =>
        NativeHost.ForCall(type, this, null, givingUp).AskAsync(operation, request, null, null, CancellationToken.None);

    private static PluginHealthReport Stamped(HealthReport health) =>
        new(health.Status, health.Message, health.CheckedAtUtc ?? DateTimeOffset.UtcNow);

    private async Task StopStartedAsync(CallbackGate gate)
    {
        if (stopped || start is not { IsCompletedSuccessfully: true, Result.Error: null })
        {
            return;
        }

        stopped = true;
        Host.GiveUp();
        using var patience = new CancellationTokenSource(LateStopPatience, type.Clock);
        try
        {
            await RunAsync(gate, type.Table.Stop, new NativeReply(), patience.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogLateStopFailed(Host.Logger, exception, InstanceId);
        }
    }

    private async Task RunAsync(CallbackGate gate, Action<nint, NativeReply> callback, NativeReply reply, CancellationToken cancellationToken)
    {
        gate.Run(() => callback(Instance, reply));
        var answer = await reply.Answer.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (answer.Error is { } error)
        {
            throw NativeFailures.ToException(error);
        }

        NativeFailure.Reading<Empty>(answer.Json, "to its start or stop");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stopping the instance {InstanceId}, whose start failed after the plugin had started it, failed.")]
    private static partial void LogLateStopFailed(ILogger logger, Exception exception, Guid instanceId);
}
