using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.NativePlugins;

internal sealed class NativeGuard : IPoolCaller, IInstanceCalls, IPoolOutputs, IBindingHomes
{
    public const int MaxUrgent = 4;

    private static readonly string[] SubjectNames = ["instanceId", "subjectId"];

    private readonly Lock gate = new();
    private readonly List<Guid> subjects = [];
    private readonly List<Guid> bindings = [];
    private readonly string pluginTypeId;
    private readonly LinkedServices pool;
    private int urgent;

    public NativeGuard(string pluginTypeId, LinkedServices pool)
    {
        this.pluginTypeId = pluginTypeId;
        this.pool = pool;
        Services = pool with { Host = this, Instances = this, Outputs = this, Homes = this };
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

    public void AdmitBinding(Guid bindingId)
    {
        lock (gate)
        {
            bindings.Add(bindingId);
        }
    }

    public void DismissBinding(Guid bindingId)
    {
        lock (gate)
        {
            bindings.Remove(bindingId);
        }
    }

    public static Guid? BindingOfStep(string target, JsonElement payload) => target switch
    {
        FlowTargets.InstanceActionSubmit => payload.Deserialize(PoolPluginJson.Default.InstanceActionSubmitRequest)?.Scope.BindingId,
        FlowTargets.InstanceRepairSubmit => payload.Deserialize(PoolPluginJson.Default.InstanceRepairSubmitRequest)?.Scope.BindingId,
        _ => null,
    };

    public async Task<TResponse> CallAsync<TRequest, TResponse>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions options, CancellationToken cancellationToken)
    {
        if (OwnSubjectsOf(JsonSerializer.SerializeToElement(request, requestInfo)) is not { Count: > 0 } named || !IsOwn(options, named))
        {
            throw Refused(target);
        }

        if (options.Class != PoolCallClass.Urgent)
        {
            return await pool.Host.CallAsync(target, request, requestInfo, responseInfo, options with { Class = PoolCallClass.Normal }, cancellationToken).ConfigureAwait(false);
        }

        var place = Interlocked.Increment(ref urgent);
        try
        {
            return await pool.Host.CallAsync(target, request, requestInfo, responseInfo, options with { Class = place > MaxUrgent ? PoolCallClass.Normal : PoolCallClass.Urgent }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref urgent);
        }
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(Guid instanceId, string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, TimeSpan? deadline, CancellationToken cancellationToken) =>
        (IsOwn(instanceId) && IsOwnStep(target, JsonSerializer.SerializeToElement(request, requestInfo)))
        || (target is SinkTargets.Notify or SinkTargets.TestNotify && await IsOutputOfTypeAsync(instanceId, cancellationToken).ConfigureAwait(false))
            ? await pool.Instances.CallAsync(instanceId, target, request, requestInfo, responseInfo, deadline, cancellationToken).ConfigureAwait(false)
            : throw Refused(target);

    public IDisposable Lend(Guid bindingId, string homeReplicaId, string? incarnation) =>
        IsOwnBinding(bindingId) ? pool.Homes.Lend(bindingId, homeReplicaId, incarnation) : new NoLoan();

    public async Task<BindingHome?> HomeAsync(Guid bindingId, CancellationToken cancellationToken) =>
        IsOwnBinding(bindingId) ? await pool.Homes.HomeAsync(bindingId, cancellationToken).ConfigureAwait(false) : throw Refused(LinkTargets.Home);

    public Task<IReadOnlyList<PoolOutput>> ListAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        string.Equals(pluginTypeId, this.pluginTypeId, StringComparison.OrdinalIgnoreCase)
            ? pool.Outputs.ListAsync(pluginTypeId, cancellationToken)
            : throw Refused(LinkTargets.Outputs);

    private static PoolCallException Refused(string target) =>
        new(PoolCallCodes.HandlerFailed, $"The plugin called {target} for an instance or a scope that does not run in its process.");

    private List<Guid> OwnSubjectsOf(JsonElement payload)
    {
        List<Guid> named = [];
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return named;
        }

        foreach (var property in payload.EnumerateObject().Where(static property => SubjectNames.Contains(property.Name, StringComparer.OrdinalIgnoreCase)))
        {
            if (property.Value.ValueKind != JsonValueKind.String || !property.Value.TryGetGuid(out var subjectId) || !IsOwn(subjectId))
            {
                return [];
            }

            named.Add(subjectId);
        }

        return named;
    }

    private bool IsOwn(PoolCallOptions options, List<Guid> named)
    {
        var routed = options.Route switch
        {
            PoolRoute.Instance instance => named.Contains(instance.InstanceId),
            PoolRoute.Binding binding => IsOwnBinding(binding.BindingId),
            _ => true,
        };
        return routed
            && (options.Work is null or PoolWork.ScriptTriggers or PoolWork.WorkloadAnswers)
            && named.Select(PoolOwners.Instance).Append(PoolOwners.Type(pluginTypeId)).Any(owner => options.Owner == (options.Work is { } work ? PoolOwners.Work(owner, work) : owner))
            && (options.Lane is null || named.Append(options.Binding ?? named[0]).Any(lane => options.Lane == PoolOwners.Lane(lane)));
    }

    private bool IsOwnStep(string target, JsonElement payload)
    {
        try
        {
            return BindingOfStep(target, payload) is not { } bindingId || IsOwnBinding(bindingId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool IsOwnBinding(Guid bindingId)
    {
        lock (gate)
        {
            return bindings.Contains(bindingId);
        }
    }

    private bool IsOwn(Guid subjectId)
    {
        lock (gate)
        {
            return subjects.Contains(subjectId);
        }
    }

    private async Task<bool> IsOutputOfTypeAsync(Guid instanceId, CancellationToken cancellationToken) =>
        (await pool.Outputs.ListAsync(pluginTypeId, cancellationToken).ConfigureAwait(false)).Any(output => output.InstanceId == instanceId);

    private sealed class NoLoan : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
