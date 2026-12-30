using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Reeve.Api.IntegrationTests.ClusterHost.MatterBridge;

internal sealed class MarkedStatements : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly AsyncLocal<ConcurrentQueue<string>?> current = new();
    private readonly ConcurrentBag<IDisposable> subscriptions = [];

    public MarkedStatements() => subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

    public Task<IReadOnlyCollection<string>> OfAsync(Func<Task> work) => Task.Run<IReadOnlyCollection<string>>(async () =>
    {
        var sent = new ConcurrentQueue<string>();
        current.Value = sent;
        await work();
        return sent;
    });

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name == DbLoggerCategory.Name)
        {
            subscriptions.Add(value.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name));
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Value is CommandEventData data)
        {
            current.Value?.Enqueue(data.Command.CommandText);
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        foreach (var subscription in subscriptions)
        {
            subscription.Dispose();
        }
    }
}
