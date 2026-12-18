using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

internal sealed class FixedObservers(IPoolHostObserver? observer) : IHostObservers
{
    private readonly List<string?> homes = [];

    public IReadOnlyList<string>? Live { get; set; } = [];

    public bool Unreadable { get; set; }

    public Task<IReadOnlyList<string>?> LiveAsync(CancellationToken cancellationToken) =>
        Unreadable ? throw new InvalidOperationException("The registry cannot be read.") : Task.FromResult(Live);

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
