using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;

namespace Reeve.Infrastructure.Tests.Plugins.Repairs;

internal sealed class InMemoryAlertStore : IAlertRegistry, IAlertLookup, IOpenAlertReader
{
    private readonly object gate = new();
    private readonly Dictionary<string, AlertRecord> rows = new(StringComparer.Ordinal);

    public Action? AfterOpenRead { get; set; }

    public List<AlertRaiseRequest> Requests { get; } = [];

    public IReadOnlyCollection<AlertRecord> Rows
    {
        get { lock (gate) return rows.Values.ToArray(); }
    }

    public Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            Requests.Add(request);
            rows.TryGetValue(request.Fingerprint.Hash, out var current);
            if (!AlertTransition.RaiseApplies(current, request.OnlyWhileOpen)) return Task.CompletedTask;
            rows[request.Fingerprint.Hash] = AlertTransition.Raise(AlertKindCatalog.All[request.Fingerprint.Kind], request.Fingerprint,
                current, Guid.NewGuid(), request.Severity, request.Payload, countDelta, request.RaisedAtUtc, []);
        }

        return Task.CompletedTask;
    }

    public Task<bool> ClearAsync(string fingerprint, DateTimeOffset now, CancellationToken cancellationToken = default,
        DateTimeOffset? unlessSeenAfter = null)
    {
        lock (gate)
        {
            if (!rows.TryGetValue(fingerprint, out var current)) return Task.FromResult(false);
            if (AlertTransition.WasSeenAfter(current, unlessSeenAfter)) return Task.FromResult(false);
            rows[fingerprint] = AlertTransition.Clear(current, now, unlessSeenAfter);
            return Task.FromResult(true);
        }
    }

    public Task<bool> ClearRollAsync(string fingerprint, Guid intentId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (!rows.TryGetValue(fingerprint, out var current) || current.Kind != "plugin.roll_incomplete") return Task.FromResult(false);
            if (!RollAlertMetadata.Matches(current.Payload.MetadataJson, intentId)) return Task.FromResult(false);
            rows[fingerprint] = AlertTransition.Clear(current, now);
            return Task.FromResult(true);
        }
    }

    public Task<AlertRecord?> FindAsync(string fingerprint, CancellationToken cancellationToken = default)
    {
        lock (gate) return Task.FromResult(rows.GetValueOrDefault(fingerprint));
    }

    public Task<AlertRecord?> FindAsync(Guid alertId, CancellationToken cancellationToken = default)
    {
        lock (gate) return Task.FromResult(rows.Values.FirstOrDefault(row => row.Id == alertId));
    }

    public Task<IReadOnlyList<OpenAlertRef>> ListOpenAsync(IReadOnlyCollection<string> kinds, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            IReadOnlyList<OpenAlertRef> result = rows.Values
                .Where(row => row.State == AlertState.Open && kinds.Contains(row.Kind, StringComparer.Ordinal))
                .Select(row => new OpenAlertRef(row.Fingerprint, row.Kind, row.Parameters, row.Payload.MetadataJson))
                .ToArray();
            AfterOpenRead?.Invoke();
            return Task.FromResult(result);
        }
    }

    public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
