using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Tests.Metrics;

internal sealed class ScriptedObservers : IHostObservers
{
    private volatile IReadOnlyDictionary<string, string> live;

    public ScriptedObservers(params (string ReplicaId, string Incarnation)[] registrations) =>
        live = registrations.ToDictionary(pair => pair.ReplicaId, pair => pair.Incarnation, StringComparer.Ordinal);

    public bool Unreadable { get; set; }

    public void Register(params (string ReplicaId, string Incarnation)[] registrations) =>
        live = registrations.ToDictionary(pair => pair.ReplicaId, pair => pair.Incarnation, StringComparer.Ordinal);

    public Task<IPoolHostObserver?> FindAsync(string? home, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyDictionary<string, string>?> IncarnationsAsync(CancellationToken cancellationToken) =>
        Unreadable
            ? throw new InvalidOperationException("The registry cannot be read.")
            : Task.FromResult<IReadOnlyDictionary<string, string>?>(live);
}
