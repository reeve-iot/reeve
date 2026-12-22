using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

internal sealed class FixedObservers(IPoolHostObserver? observer) : IHostObservers
{
    private readonly List<string?> homes = [];

    public IReadOnlyList<string>? Live { get; set; } = [];

    public bool Unreadable { get; set; }

    public IReadOnlyDictionary<string, string> Incarnations { get; set; } = new Dictionary<string, string>();

    public SemaphoreSlim Passes { get; } = new(0);

    public Task<IReadOnlyDictionary<string, string>?> IncarnationsAsync(CancellationToken cancellationToken)
    {
        var answer = Unreadable
            ? throw new InvalidOperationException("The registry cannot be read.")
            : Task.FromResult<IReadOnlyDictionary<string, string>?>(Live?.ToDictionary(id => id, id => Incarnations.GetValueOrDefault(id, ""), StringComparer.Ordinal));
        Passes.Release();
        return answer;
    }

    public Task<LiveReplicas> LiveAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new LiveReplicas(true, []));

    public IReadOnlyList<string?> Homes
    {
        get
        {
            lock (homes)
            {
                return [.. homes];
            }
        }
    }

    public Task<IPoolHostObserver?> FindAsync(string? home, CancellationToken cancellationToken)
    {
        lock (homes)
        {
            homes.Add(home);
        }

        return Task.FromResult(observer);
    }
}

internal sealed class ScriptedObserver(Func<HostCall, CancellationToken, Task<CallResult>> script) : IPoolHostObserver
{
    private readonly List<HostCall> calls = [];

    public IReadOnlyList<HostCall> Calls
    {
        get
        {
            lock (calls)
            {
                return [.. calls];
            }
        }
    }

    public Task<CallResult> HostCall(HostCall call, CancellationToken cancellationToken = default)
    {
        lock (calls)
        {
            calls.Add(call);
        }

        return script(call, cancellationToken);
    }
}

internal sealed class UnusedInstanceCalls : IInstanceCalls
{
    public Task<TResponse> CallAsync<TRequest, TResponse>(
        Guid instanceId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException($"The call {target} was routed to an instance although the test makes none.");
}

internal sealed class LocalOnlyObservations : IPoolObservations
{
    public Task<PoolObserved> ObserveAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new PoolObserved(1, "build-1", [], new ObservationStamp(Guid.Empty, 1, 1)));
}
