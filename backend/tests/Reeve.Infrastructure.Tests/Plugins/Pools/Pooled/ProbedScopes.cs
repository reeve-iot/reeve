using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class ProbedTransport : IScopeTransport
{
    private readonly object gate = new();
    private readonly List<(string Target, object Request)> calls = [];
    private readonly List<(Func<bool> Condition, TaskCompletionSource Signal)> waiting = [];
    private int probes;

    public bool Open { get; set; } = true;

    public bool Answers { get; set; } = true;

    public Func<string, object, Exception?>? Fails { get; set; }

    public bool IsRunning => true;

    public int ProbeCount => Volatile.Read(ref probes);

    public Task WhenAsync(Func<ProbedTransport, bool> condition)
    {
        lock (gate)
        {
            if (condition(this))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((() => condition(this), signal));
            return signal.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    public int CountOf(string target)
    {
        lock (gate)
        {
            return calls.Count(call => call.Target == target);
        }
    }

    private void Changed()
    {
        foreach (var entry in waiting.Where(entry => entry.Condition()).ToList())
        {
            waiting.Remove(entry);
            entry.Signal.TrySetResult();
        }
    }

    public IReadOnlyList<(string Target, object Request)> Calls
    {
        get
        {
            lock (gate)
            {
                return [.. calls];
            }
        }
    }

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            calls.Add((target, request!));
            Changed();
        }

        return Fails?.Invoke(target, request!) is { } failure
            ? Task.FromException<TResponse>(failure)
            : Task.FromResult((TResponse)(object)new PoolEmpty());
    }

    public Task<ScopeState> ProbeAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref probes);
        lock (gate)
        {
            Changed();
        }

        return Task.FromResult(!Answers ? ScopeState.Unreachable : Open ? ScopeState.Open : ScopeState.Gone);
    }

    public Task CloseAsync() => Task.CompletedTask;
}

internal sealed class ProbedScopes(PooledBindings bindings, string poolId = ProbedScopes.DefaultPoolId) : ITypeScopes
{
    public const string DefaultPoolId = "probed-pool";

    private readonly object gate = new();
    private readonly List<ProbedTransport> transports = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

    public IReadOnlyList<ProbedTransport> Transports
    {
        get
        {
            lock (gate)
            {
                return [.. transports];
            }
        }
    }

    public ProbedTransport Latest => Transports[^1];

    public Task WhenOpenedAsync(int count)
    {
        lock (gate)
        {
            if (transports.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
            return signal.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    public List<PooledScopeRequest> Requests { get; } = [];

    public int FailOpens { get; set; }

    public Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            Requests.Add(request);
            if (FailOpens > 0)
            {
                FailOpens--;
                return Task.FromException<PooledScope>(new PoolFailures().PoolNotRunningForOpen(poolId));
            }
        }

        var binding = new PooledBinding(PooledBindingKind.Type, request.PluginTypeId, request.SubjectId, PoolReplicaId.New(), request.HostServices, request.Run);
        bindings.Bind(binding);
        var transport = new ProbedTransport();
        lock (gate)
        {
            transports.Add(transport);
            foreach (var entry in waiting.Where(entry => transports.Count >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }

        return Task.FromResult(new PooledScope(binding, poolId, "sha", transport, new PoolFailures(), bindings, new PooledWorkPlaces(), NullLogger.Instance));
    }
}
