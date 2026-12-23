using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.NativePlugins;

internal sealed class NativeGuard : IPoolCaller, IInstanceCalls, IPoolOutputs
{
    private static readonly string[] SubjectNames = ["instanceId", "subjectId"];

    private readonly Lock gate = new();
    private readonly List<Guid> subjects = [];
    private readonly string pluginTypeId;
    private readonly LinkedServices pool;

    public NativeGuard(string pluginTypeId, LinkedServices pool)
    {
        this.pluginTypeId = pluginTypeId;
        this.pool = pool;
        Services = pool with { Host = this, Instances = this, Outputs = this };
    }

    public LinkedServices Services { get; }

    public void Admit(Guid subjectId)
    {
        lock (gate)
        {
            subjects.Add(subjectId);
        }
    }

    public void Dismiss(Guid subjectId)
    {
        lock (gate)
        {
            subjects.Remove(subjectId);
        }
    }

    public Task<TResponse> CallAsync<TRequest, TResponse>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions options, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToElement(request, requestInfo);
        var named = payload.ValueKind == JsonValueKind.Object
            ? payload.EnumerateObject().Where(static property => SubjectNames.Contains(property.Name, StringComparer.OrdinalIgnoreCase)).ToList()
            : [];
        return named.Count > 0 && named.TrueForAll(property => property.Value.ValueKind == JsonValueKind.String && property.Value.TryGetGuid(out var subjectId) && IsOwn(subjectId))
            ? pool.Host.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken)
            : throw Refused(target);
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(Guid instanceId, string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, TimeSpan? deadline, CancellationToken cancellationToken) =>
        IsOwn(instanceId) || (target is SinkTargets.Notify or SinkTargets.TestNotify && await IsOutputOfTypeAsync(instanceId, cancellationToken).ConfigureAwait(false))
            ? await pool.Instances.CallAsync(instanceId, target, request, requestInfo, responseInfo, deadline, cancellationToken).ConfigureAwait(false)
            : throw Refused(target);

    public Task<IReadOnlyList<PoolOutput>> ListAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        string.Equals(pluginTypeId, this.pluginTypeId, StringComparison.OrdinalIgnoreCase)
            ? pool.Outputs.ListAsync(pluginTypeId, cancellationToken)
            : throw Refused(LinkTargets.Outputs);

    private static PoolCallException Refused(string target) =>
        new(PoolCallCodes.HandlerFailed, $"The plugin called {target} for an instance or a scope that does not run in its process.");

    private bool IsOwn(Guid subjectId)
    {
        lock (gate)
        {
            return subjects.Contains(subjectId);
        }
    }

    private async Task<bool> IsOutputOfTypeAsync(Guid instanceId, CancellationToken cancellationToken) =>
        (await pool.Outputs.ListAsync(pluginTypeId, cancellationToken).ConfigureAwait(false)).Any(output => output.InstanceId == instanceId);
}
