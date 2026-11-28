using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Tests.Shared.Fakes;

public sealed class FakeTargetableTypes(params string[] pluginTypeIds) : ITargetableTypes
{
    private readonly HashSet<string> types = new(pluginTypeIds, StringComparer.OrdinalIgnoreCase);
    private readonly Lock gate = new();
    private int reads;

    public Func<Exception>? Fault { get; set; }

    public int Reads => Volatile.Read(ref reads);

    public static FakeTargetableTypes Unreadable() => new() { Fault = () => new TimeoutException("database unreachable") };

    public static FakeTargetableTypes Cancelling(CancellationTokenSource caller) => new()
    {
        Fault = () =>
        {
            caller.Cancel();
            return new OperationCanceledException(caller.Token);
        },
    };

    public void Add(string pluginTypeId)
    {
        lock (gate)
        {
            types.Add(pluginTypeId);
        }
    }

    public void Remove(string pluginTypeId)
    {
        lock (gate)
        {
            types.Remove(pluginTypeId);
        }
    }

    public Task<IReadOnlySet<string>> ReadAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref reads);
        if (Fault is { } fault)
        {
            return Task.FromException<IReadOnlySet<string>>(fault());
        }

        lock (gate)
        {
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(types, StringComparer.OrdinalIgnoreCase));
        }
    }
}
