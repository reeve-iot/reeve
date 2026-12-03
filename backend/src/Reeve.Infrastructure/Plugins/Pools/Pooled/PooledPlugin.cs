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
    private readonly PoolCalls calls;
    private readonly PooledInstances instances;
    private readonly TimeProvider timeProvider;
    private readonly PoolEgressAccess egress;
    private readonly PooledHealth health;
    private volatile bool started;
    private volatile PooledBinding? binding;
    private volatile Exposed? exposed;

    public PooledPlugin(
        Guid instanceId,
        string pluginTypeId,
        string assemblyPath,
        IReadOnlyDictionary<string, string> config,
        IPluginHostServices host,
        IPoolReplicas replicas,
        PoolCalls calls,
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
        this.calls = calls;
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
        var replicaId = running.ReplicaId;
        var bound = new PooledBinding(InstanceId, replicaId, host);
        binding = bound;
        bound.BeginStart(cancellationToken);
        var settings = egress.Open(bound);
        try
        {
            instances.Bind(bound);
        }
        catch
        {
            try
            {
                egress.Close(bound);
            }
            finally
            {
                instances.Unbind(bound);
            }

            throw;
        }

        try
        {
            var created = await InvokeAsync(
                replicaId,
                PluginTargets.Create,
                CreateRequest(bound, settings),
                PoolPluginJson.Default.CreateInstanceRequest,
                PoolPluginJson.Default.CreateInstanceResponse,
                PluginLifecycleCall.Budget,
                cancellationToken,
                callClass: PoolCallClass.Urgent).ConfigureAwait(false);
            started = true;
            var report = await InvokeAsync(
                replicaId,
                PluginTargets.Start,
                new InstanceRef(InstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolPluginJson.Default.PluginHealthReport,
                PluginLifecycleCall.Budget,
                cancellationToken,
                callClass: PoolCallClass.Urgent).ConfigureAwait(false);
            bound.EndStart();
            health.Prime(report);
            exposed = Expose(created.Capabilities);
        }
        catch
        {
            started = false;
            exposed = null;
            if (cancellationToken.IsCancellationRequested)
            {
                instances.Unbind(bound);
                await TryDisposeRemoteAsync(replicaId).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    await TryDisposeRemoteAsync(replicaId).ConfigureAwait(false);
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
        if (RunningOn() is not { } running)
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
                callClass: PoolCallClass.Urgent).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        var running = RunningOn();
        started = false;
        exposed = null;
        try
        {
            if (running is not null)
            {
                await DisposeRemoteAsync(running.Value).ConfigureAwait(false);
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
        if (!started || binding is not { } current)
        {
            return health.Current;
        }

        return calls.IsPublished(current.ReplicaId)
            ? health.Read()
            : new PluginHealthReport(PluginHealthStatus.Faulted, PoolNotRunningMessage, timeProvider.GetUtcNow());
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
            RunningOn() ?? throw PooledCallFailures.PoolNotRunning(),
            target,
            request,
            requestInfo,
            responseInfo,
            deadline,
            cancellationToken,
            InstanceId.ToString("N")).ConfigureAwait(false);

    private async Task<TResponse> InvokeAsync<TRequest, TResponse>(
        PoolReplicaId replicaId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken,
        string? owner = null,
        PoolCallClass callClass = PoolCallClass.Normal)
    {
        try
        {
            return await calls.CallAsync(replicaId, target, request, requestInfo, responseInfo, new PoolCallOptions(deadline, Owner: owner, Class: callClass), cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw PooledCallFailures.Map(exception);
        }
    }

    private PoolReplicaId? RunningOn() =>
        started && binding is { } current && calls.IsPublished(current.ReplicaId) ? current.ReplicaId : null;

    private async Task TryDisposeRemoteAsync(PoolReplicaId replicaId)
    {
        try
        {
            await DisposeRemoteAsync(replicaId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is PooledPluginCallException or TimeoutException)
        {
        }
    }

    private async Task DisposeRemoteAsync(PoolReplicaId replicaId)
    {
        try
        {
            await InvokeAsync(
                replicaId,
                PluginTargets.Dispose,
                new InstanceRef(InstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolProtocolJson.Default.PoolEmpty,
                PluginLifecycleCall.Budget,
                CancellationToken.None,
                callClass: PoolCallClass.Urgent).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
        }
    }

    private async Task<PluginHealthReport> ReadHealthAsync() =>
        await calls.CallAsync(
            ((started ? binding : null) ?? throw new PoolCallException(PoolCallCodes.SessionEnded, PoolNotRunningMessage)).ReplicaId,
            PluginTargets.Health,
            new InstanceRef(InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.PluginHealthReport,
            new PoolCallOptions(HealthDeadline, Class: PoolCallClass.Urgent),
            CancellationToken.None).ConfigureAwait(false);

    private CreateInstanceRequest CreateRequest(PooledBinding bound, PoolEgressSettings? settings) =>
        new(
            InstanceId,
            bound.BindingId,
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
