using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Egress;

internal sealed class EgressBackend : IPoolCaller
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private readonly List<RecordedCall> calls = [];
    private readonly List<(string Target, int Count, TaskCompletionSource Signal)> waiting = [];

    public Func<EgressAdmitRequest, bool> Admit { get; set; } = _ => true;

    public string RootsPem { get; set; } = string.Empty;

    public Func<string, object, CancellationToken, Task>? Before { get; set; }

    public IReadOnlyList<RecordedCall> Calls
    {
        get
        {
            lock (gate)
            {
                return calls.ToList();
            }
        }
    }

    public IReadOnlyList<T> Requests<T>(string target) =>
        Calls.Where(call => call.Target == target).Select(call => (T)call.Request).ToList();

    public async Task WaitForCallsAsync(string target, int count)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (calls.Count(call => call.Target == target) >= count)
            {
                return;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((target, count, signal));
        }

        try
        {
            await signal.Task.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The fake backend waited {HangGuard.TotalSeconds:0} s for {count} calls of {target} and saw {Requests<object>(target).Count}.");
        }
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            calls.Add(new RecordedCall(target, request!, options));
            foreach (var wait in waiting.Where(wait => wait.Target == target && calls.Count(call => call.Target == target) >= wait.Count).ToList())
            {
                waiting.Remove(wait);
                wait.Signal.TrySetResult();
            }
        }

        if (Before is { } before)
        {
            await before(target, request!, cancellationToken);
        }

        return target switch
        {
            EgressTargets.Admit => (TResponse)(object)new EgressAdmitResponse(Admit((EgressAdmitRequest)(object)request!)),
            EgressTargets.TlsRoots => (TResponse)(object)new TlsRootsResponse(RootsPem),
            EgressTargets.TlsRejected or EgressTargets.TlsAccepted => (TResponse)(object)new PoolEmpty(),
            _ when typeof(TResponse) == typeof(PoolEmpty) => (TResponse)(object)new PoolEmpty(),
            _ => throw new InvalidOperationException($"The test made the unexpected host call {target}."),
        };
    }

    internal sealed record RecordedCall(string Target, object Request, PoolCallOptions Options);
}
