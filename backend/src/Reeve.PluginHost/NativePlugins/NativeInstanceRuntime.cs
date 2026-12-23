using System.Collections.Concurrent;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.NativePlugins;

internal sealed class NativeInstanceRuntime(NativePluginHost plugins, IInstanceRuntime pool) : IInstanceRuntime
{
    private static readonly PoolPluginJson Json = PoolPluginJson.Default;

    private readonly ConcurrentDictionary<Guid, Instance> instances = new();

    public NativeUse? Find(PoolRequestContext context) =>
        context.Meta.TryGetValue(PoolRequestMeta.Subject, out var subject) && Guid.TryParseExact(subject, "N", out var instanceId)
            ? Find(instanceId)?.Use
            : null;

    public async Task<PluginTypeDescriptor?> DescribeAsync(InstanceBuild build, string? home, CancellationToken cancellationToken)
    {
        if (build is not { EntryPath: not null, FilesDigest: { } digest })
        {
            return null;
        }

        using var use = await plugins.UseAsync(build.PluginTypeId, digest, home, cancellationToken).ConfigureAwait(false);
        return use is null ? await pool.DescribeAsync(build, home, cancellationToken).ConfigureAwait(false) : use.Describe();
    }

    public async Task<InstanceCapabilities> CreateAsync(CreateInstanceRequest spec, CancellationToken cancellationToken)
    {
        if (await plugins.UseAsync(spec.Grant.PluginTypeId, spec.Grant.FilesDigest, null, cancellationToken).ConfigureAwait(false) is not { } use)
        {
            LeaveEnded(spec.InstanceId);
            return await pool.CreateAsync(spec, cancellationToken).ConfigureAwait(false);
        }

        var instance = new Instance(use);
        if (!instances.TryAdd(spec.InstanceId, instance) && !TryReplaceEnded(spec.InstanceId, instance))
        {
            use.Dispose();
            throw Exists(spec.InstanceId);
        }

        use.ActFor(spec.InstanceId);
        var created = await use.ManageAsync(LifecycleTargets.Create, spec, Json.CreateInstanceRequest, Json.CreateInstanceResponse, cancellationToken).ConfigureAwait(false);
        instance.IsDrainable = created.Capabilities.Contracts.Contains(InstanceContracts.Drain);
        return created.Capabilities;
    }

    public async Task<PluginHealthReport> StartAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Find(instanceId) is { } instance
            ? (await instance.Use.ManageAsync(LifecycleTargets.Start, new InstanceRef(instanceId), Json.InstanceRef, Json.StartInstanceResponse, cancellationToken).ConfigureAwait(false)).Health
            : await pool.StartAsync(instanceId, cancellationToken).ConfigureAwait(false);

    public async Task<byte[]?> CaptureDrainAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Find(instanceId) switch
        {
            null => await pool.CaptureDrainAsync(instanceId, cancellationToken).ConfigureAwait(false),
            { IsDrainable: false } => null,
            var instance => (await instance.Use.ManageAsync(DrainTargets.Capture, new InstanceRef(instanceId), Json.InstanceRef, Json.DrainState, cancellationToken).ConfigureAwait(false)).State,
        };

    public Task RestoreDrainAsync(Guid instanceId, byte[] state, CancellationToken cancellationToken) =>
        Find(instanceId) is { } instance
            ? instance.Use.ManageAsync(DrainTargets.Restore, new DrainRestoreRequest(instanceId, state), Json.DrainRestoreRequest, PoolProtocolJson.Default.PoolEmpty, cancellationToken)
            : pool.RestoreDrainAsync(instanceId, state, cancellationToken);

    public async Task DisposeAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (!instances.TryGetValue(instanceId, out var instance))
        {
            await pool.DisposeAsync(instanceId, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await instance.Use.EndAsync(LifecycleTargets.Dispose, new InstanceRef(instanceId), Json.InstanceRef, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (instances.TryRemove(new KeyValuePair<Guid, Instance>(instanceId, instance)))
            {
                instance.Use.Dispose();
            }
        }
    }

    public Task<Fault>? EndOf(Guid instanceId) =>
        instances.TryGetValue(instanceId, out var instance) ? EndAsync(instance.Use.Plugin) : pool.EndOf(instanceId);

    public Task<PluginHealthReport> HealthAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Find(instanceId) is { } instance
            ? instance.Use.ManageAsync(LifecycleTargets.Health, new InstanceRef(instanceId), Json.InstanceRef, Json.PluginHealthReport, cancellationToken, PoolDeadlines.Health)
            : pool.HealthAsync(instanceId, cancellationToken);

    public void Feed(Guid instanceId, FeedDelivery delivery)
    {
        if (Find(instanceId) is { } instance)
        {
            instance.Use.Session.Link.PostFeed(instanceId, FeedDeliveries.FrameOf(delivery));
        }
        else
        {
            pool.Feed(instanceId, delivery);
        }
    }

    private static async Task<Fault> EndAsync(NativePlugin plugin)
    {
        await Task.Delay(Timeout.Infinite, plugin.Crash).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var exit = await plugin.Ended.ConfigureAwait(false);
        return new Fault(InstanceFaults.ProcessEnded, exit.Text, new Dictionary<string, string>());
    }

    private void LeaveEnded(Guid instanceId)
    {
        if (!instances.TryGetValue(instanceId, out var ended))
        {
            return;
        }

        if (!ended.Use.Plugin.IsGone)
        {
            throw Exists(instanceId);
        }

        if (instances.TryRemove(new KeyValuePair<Guid, Instance>(instanceId, ended)))
        {
            ended.Use.Dispose();
        }
    }

    private static PoolCallException Exists(Guid instanceId) =>
        new(PluginCallCodes.InstanceExists, $"The instance {instanceId:N} already exists in this pool.");

    private bool TryReplaceEnded(Guid instanceId, Instance instance)
    {
        if (!instances.TryGetValue(instanceId, out var ended) || !ended.Use.Plugin.IsGone || !instances.TryUpdate(instanceId, instance, ended))
        {
            return false;
        }

        ended.Use.Dispose();
        return true;
    }

    private Instance? Find(Guid instanceId) =>
        instances.TryGetValue(instanceId, out var instance) && !instance.Use.Plugin.IsGone ? instance : null;

    private sealed class Instance(NativeUse use)
    {
        public NativeUse Use => use;

        public bool IsDrainable { get; set; }
    }
}
