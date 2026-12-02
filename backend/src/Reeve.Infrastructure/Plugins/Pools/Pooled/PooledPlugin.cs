using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal class PooledPlugin : IReevePlugin, IPluginCapabilitySource
{
    public static readonly TimeSpan HealthDeadline = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan CallDeadline = TimeSpan.FromSeconds(30);
    public const string PoolNotRunningMessage = "The pool process that ran this plugin is not running.";

    private readonly string pluginTypeId;
    private readonly string assemblyPath;
    private readonly IReadOnlyDictionary<string, string> config;
    private readonly IPluginHostServices host;
    private readonly IPoolReplicas replicas;
    private readonly PooledInstances instances;
    private readonly TimeProvider timeProvider;
    private readonly PoolEgressAccess egress;
    private readonly PooledHealth health;
    private volatile PoolReplica? replica;
    private volatile PooledBinding? binding;
    private volatile Exposed? exposed;

    public PooledPlugin(
        Guid instanceId,
        string pluginTypeId,
        string assemblyPath,
        IReadOnlyDictionary<string, string> config,
        IPluginHostServices host,
        IPoolReplicas replicas,
        PooledInstances instances,
        TimeProvider timeProvider,
        PoolEgressAccess egress)
    {
        InstanceId = instanceId;
        this.pluginTypeId = pluginTypeId;
        this.assemblyPath = assemblyPath;
        this.config = config;
        this.host = host;
        this.replicas = replicas;
        this.instances = instances;
        this.timeProvider = timeProvider;
        this.egress = egress;
        health = new PooledHealth(ReadHealthAsync, timeProvider);
    }

    public Guid InstanceId { get; }

    internal Task HealthSettled => health.Settled;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var running = await replicas.WaitForLocalAsync(PoolIds.Default, cancellationToken).ConfigureAwait(false);
        var bound = new PooledBinding(InstanceId, running.ReplicaId, host);
        binding = bound;
        bound.BeginStart(cancellationToken);
        var settings = egress.Open(bound);
        instances.Bind(bound);
        try
        {
            var created = await InvokeAsync(
                running,
                PluginTargets.Create,
                CreateRequest(settings),
                PoolPluginJson.Default.CreateInstanceRequest,
                PoolPluginJson.Default.CreateInstanceResponse,
                PluginLifecycleCall.Budget,
                cancellationToken,
                urgent: true).ConfigureAwait(false);
            replica = running;
            var report = await InvokeAsync(
                running,
                PluginTargets.Start,
                new InstanceRef(InstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolPluginJson.Default.PluginHealthReport,
                PluginLifecycleCall.Budget,
                cancellationToken,
                urgent: true).ConfigureAwait(false);
            bound.EndStart();
            health.Prime(report);
            exposed = Expose(created.Capabilities);
        }
        catch
        {
            replica = null;
            exposed = null;
            if (cancellationToken.IsCancellationRequested)
            {
                instances.Unbind(bound);
                await TryDisposeRemoteAsync(running).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    await TryDisposeRemoteAsync(running).ConfigureAwait(false);
                }
                finally
                {
                    instances.Unbind(bound);
                }
            }

            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (RunningReplica() is not { } running)
        {
            return;
        }

        try
        {
            await InvokeAsync(
                running,
                PluginTargets.Stop,
                new InstanceRef(InstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolProtocolJson.Default.PoolEmpty,
                PluginLifecycleCall.Budget,
                cancellationToken,
                urgent: true).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        var running = RunningReplica();
        replica = null;
        exposed = null;
        try
        {
            if (running is not null)
            {
                await DisposeRemoteAsync(running).ConfigureAwait(false);
            }
        }
        finally
        {
            if (binding is { } current)
            {
                instances.Unbind(current);
            }
        }
    }

    public PluginHealthReport GetHealth()
    {
        if (replica is not { } running)
        {
            return health.Current;
        }

        return running.Lost.IsCancellationRequested
            ? new PluginHealthReport(PluginHealthStatus.Faulted, PoolNotRunningMessage, timeProvider.GetUtcNow())
            : health.Read();
    }

    public T? TryGetCapability<T>()
        where T : class
    {
        if (exposed is not { } current)
        {
            return null;
        }

        object? capability = null;
        if (typeof(T) == typeof(IReevePlugin))
        {
            capability = this;
        }
        else if (typeof(T) == typeof(IInputPlugin))
        {
            capability = current.Input;
        }
        else if (typeof(T) == typeof(INotificationSink))
        {
            capability = current.Sink;
        }
        else if (typeof(T) == typeof(IOutputPlugin))
        {
            capability = current.Sink ?? (object?)current.Output;
        }
        else if (typeof(T) == typeof(IPeerCallHandler))
        {
            capability = current.Peer;
        }

        return capability as T;
    }

    internal async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken) =>
        await InvokeAsync(
            RunningReplica() ?? throw PooledCallFailures.PoolNotRunning(),
            target,
            request,
            requestInfo,
            responseInfo,
            deadline,
            cancellationToken,
            InstanceId.ToString("N")).ConfigureAwait(false);

    private static async Task<TResponse> InvokeAsync<TRequest, TResponse>(
        PoolReplica running,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken,
        string? owner = null,
        bool urgent = false)
    {
        if (running.Lost.IsCancellationRequested)
        {
            throw PooledCallFailures.PoolNotRunning();
        }

        try
        {
            return await running.Caller.CallAsync(target, request, requestInfo, responseInfo, new PoolCallOptions(deadline, Owner: owner, Urgent: urgent), cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw PooledCallFailures.Map(exception);
        }
    }

    private PoolReplica? RunningReplica() =>
        replica is { } running && !running.Lost.IsCancellationRequested ? running : null;

    private async Task TryDisposeRemoteAsync(PoolReplica running)
    {
        try
        {
            await DisposeRemoteAsync(running).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is PooledPluginCallException or TimeoutException)
        {
        }
    }

    private async Task DisposeRemoteAsync(PoolReplica running)
    {
        try
        {
            await InvokeAsync(
                running,
                PluginTargets.Dispose,
                new InstanceRef(InstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolProtocolJson.Default.PoolEmpty,
                PluginLifecycleCall.Budget,
                CancellationToken.None,
                urgent: true).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
        }
    }

    private async Task<PluginHealthReport> ReadHealthAsync() =>
        await (replica ?? throw new PoolCallException(PoolCallCodes.SessionEnded, PoolNotRunningMessage)).Caller.CallAsync(
            PluginTargets.Health,
            new InstanceRef(InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.PluginHealthReport,
            new PoolCallOptions(HealthDeadline, Urgent: true),
            CancellationToken.None).ConfigureAwait(false);

    private CreateInstanceRequest CreateRequest(PoolEgressSettings? settings) =>
        new(
            InstanceId,
            pluginTypeId,
            assemblyPath,
            config,
            host.ReplicaId,
            host.GrantedPermissions.ToList(),
            host.GrantedDeviceTypes.IsAllTypes,
            host.GrantedDeviceTypes.ToNames().ToList(),
            (int)LowestEnabledLevel(),
            Facades: PooledFacades.NamesHeldBy(host),
            Egress: settings);

    private LogLevel LowestEnabledLevel()
    {
        foreach (var level in Enum.GetValues<LogLevel>().Where(level => level != LogLevel.None).Order())
        {
            if (host.Logger.IsEnabled(level))
            {
                return level;
            }
        }

        return LogLevel.None;
    }

    private Exposed Expose(InstanceCapabilities capabilities)
    {
        PooledNotificationSink? sink = capabilities.NotificationSink ? new PooledNotificationSink(this) : null;
        PooledOutputPlugin? output = capabilities.Output && sink is null ? new PooledOutputPlugin(this) : null;
        PooledInputPlugin? input = capabilities.Input ? new PooledInputPlugin(this, capabilities) : null;
        PooledPeerCallHandler? peer = capabilities.PeerCalls ? new PooledPeerCallHandler(this) : null;
        return new Exposed(input, sink, output, peer);
    }

    private sealed record Exposed(PooledInputPlugin? Input, PooledNotificationSink? Sink, PooledOutputPlugin? Output, PooledPeerCallHandler? Peer);
}
