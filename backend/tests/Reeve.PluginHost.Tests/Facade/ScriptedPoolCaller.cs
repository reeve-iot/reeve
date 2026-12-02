using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Facade;

internal sealed class ScriptedPoolCaller : IPoolCaller
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private readonly List<ScriptedCall> calls = [];
    private readonly Dictionary<string, Func<ScriptedCall, object?>> scripts = [];
    private readonly List<(string Target, int Count, TaskCompletionSource Signal)> waiting = [];

    public IReadOnlyList<ScriptedCall> Calls
    {
        get
        {
            lock (gate)
            {
                return calls.ToList();
            }
        }
    }

    public IReadOnlyList<ScriptedCall> CallsTo(string target) => Calls.Where(call => call.Target == target).ToList();

    public void Script(string target, Func<ScriptedCall, object?> answer)
    {
        lock (gate)
        {
            scripts[target] = answer;
        }
    }

    public Task<ScriptedCall> WaitForCallAsync(string target, int number = 1)
    {
        lock (gate)
        {
            if (calls.Count(call => call.Target == target) >= number)
            {
                return Task.FromResult(calls.Where(call => call.Target == target).ElementAt(number - 1));
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((target, number, signal));
            return Wait(signal.Task, target, number);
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
        var call = new ScriptedCall(target, request!, options);
        Func<ScriptedCall, object?>? script;
        lock (gate)
        {
            calls.Add(call);
            scripts.TryGetValue(target, out script);
            foreach (var entry in waiting.Where(entry => entry.Target == target && calls.Count(c => c.Target == target) >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }

        if (script is not null)
        {
            try
            {
                if (script(call) is { } answer)
                {
                    call.Answer(answer);
                }
            }
            catch (Exception exception)
            {
                call.Fail(exception);
            }
        }

        var registration = cancellationToken.Register(() => call.Cancel(cancellationToken));
        return Complete<TResponse>(call, registration);
    }

    private static async Task<TResponse> Complete<TResponse>(ScriptedCall call, CancellationTokenRegistration registration)
    {
        await using (registration)
        {
            return (TResponse)await call.Completion.Task.ConfigureAwait(false);
        }
    }

    private async Task<ScriptedCall> Wait(Task signal, string target, int number)
    {
        await signal.WaitAsync(Guard).ConfigureAwait(false);
        return CallsTo(target)[number - 1];
    }
}

internal sealed class ScriptedCall(string target, object request, PoolCallOptions options)
{
    public string Target { get; } = target;

    public object Request { get; } = request;

    public PoolCallOptions Options { get; } = options;

    public TaskCompletionSource<object> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public T RequestAs<T>() => (T)Request;

    public void Answer(object response) => Completion.TrySetResult(response);

    public void Fail(Exception exception) => Completion.TrySetException(exception);

    public void Cancel(CancellationToken cancellationToken) => Completion.TrySetCanceled(cancellationToken);
}
