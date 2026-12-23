using Reeve.PluginAbstractions;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed partial class NativePlugin : IReevePlugin
{
    private readonly NativeType type;
    private readonly CallbackGate callbacks = new();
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
        await RunAsync(type.Table.Start).ConfigureAwait(false);
        await RegisterRefreshContextAsync(cancellationToken).ConfigureAwait(false);
        started = true;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Host.GiveUp();
        return RunAsync(type.Table.Stop);
    }

    public async ValueTask DisposeAsync()
    {
        Host.GiveUp();
        await callbacks.CloseAsync().ConfigureAwait(false);
        await PluginThread.Run(() => type.Table.Destroy(Instance)).ConfigureAwait(false);
        Host.End();
    }

    public PluginHealthReport GetHealth()
    {
        if (type.Answers(NativeOperations.HealthGet))
        {
            return Stamped(AskAsync(NativeOperations.HealthGet, Empty.Value, CancellationToken.None).GetAwaiter().GetResult());
        }

        return Volatile.Read(ref reported)
            ?? new PluginHealthReport(started ? PluginHealthStatus.Healthy : PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow);
    }

    public void Report(HealthReport health) => Volatile.Write(ref reported, Stamped(health));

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

    private static PluginHealthReport Stamped(HealthReport health) =>
        new(health.Status, health.Message, health.CheckedAtUtc ?? DateTimeOffset.UtcNow);

    private async Task RunAsync(Action<nint, NativeReply> callback)
    {
        var reply = new NativeReply();
        callbacks.Run(() => callback(Instance, reply));
        if ((await reply.Answer.ConfigureAwait(false)).Error is { } error)
        {
            throw NativeFailures.ToException(error);
        }
    }
}
