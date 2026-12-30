using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;

namespace Reeve.Application.Alerts;

public sealed record AlertRaiseRequest(AlertFingerprint Fingerprint, IssueSeverity Severity, AlertPayload Payload, DateTimeOffset RaisedAtUtc,
    bool PluginAuthored = false, IReadOnlyCollection<string>? Continues = null, bool OnlyWhileOpen = false);

public interface IAlertRegistry
{
    Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default);

    Task<bool> ClearAsync(string fingerprint, DateTimeOffset now, DateTimeOffset? unlessSeenAfter = null,
        CancellationToken cancellationToken = default);
    Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default);
    Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default);
    Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default);
    Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now, CancellationToken cancellationToken = default);
}

public sealed record OpenAlertRef(
    string Fingerprint, string Kind, IReadOnlyDictionary<string, string> Parameters, string? MetadataJson, string? Message = null)
{
    public bool Says(string message, string? metadataJson) =>
        string.Equals(Message, message, StringComparison.Ordinal) && AlertRules.SameDocument(MetadataJson, metadataJson);
}

public interface IOpenAlertReader
{
    Task<IReadOnlyList<OpenAlertRef>> ListOpenAsync(IReadOnlyCollection<string> kinds, CancellationToken cancellationToken = default);
}
