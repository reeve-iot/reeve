using System.Collections.Concurrent;
using Reeve.Application.Authentication;

namespace Reeve.Api.Hubs;

public sealed class CredentialConnectionRegistry(ILogger<CredentialConnectionRegistry>? logger = null)
{
    private sealed record Entry(HubCredential Credential, Action Abort, bool Revalidated = true);
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public int ConnectionCount => entries.Count;

    public void Add(string connectionId, HubCredential credential, Action abort) =>
        entries[connectionId] = new Entry(credential, abort);

    public void AddUserOnly(string connectionId, Guid userId, Action abort) =>
        entries[connectionId] = new Entry(new HubCredential(userId, HubCredentialKind.Session, connectionId), abort, Revalidated: false);

    public void Remove(string connectionId) => entries.TryRemove(connectionId, out _);

    public void AbortCredential(HubCredentialKind kind, string id) =>
        AbortAll(entries.Where(e => e.Value.Credential.Kind == kind && e.Value.Credential.Id == id));

    public void AbortUser(Guid userId) =>
        AbortAll(entries.Where(e => e.Value.Credential.UserId == userId));

    public void AbortConnection(string connectionId)
    {
        if (entries.TryGetValue(connectionId, out var entry)) AbortOne(connectionId, entry);
    }

    public void Apply(HubRevocationHint hint)
    {
        if (hint.UserId is { } userId) AbortUser(userId);
        else if (hint.Kind is { } kind && hint.CredentialId is { } id) AbortCredential(kind, id);
        else if (hint.Kind is { } batchKind && hint.CredentialIds is { } ids)
        {
            var idSet = ids.ToHashSet(StringComparer.Ordinal);
            AbortAll(entries.Where(e => e.Value.Credential.Kind == batchKind && idSet.Contains(e.Value.Credential.Id)));
        }
    }

    private void AbortAll(IEnumerable<KeyValuePair<string, Entry>> matching)
    {
        foreach (var (connectionId, entry) in matching)
            AbortOne(connectionId, entry);
    }

    private void AbortOne(string connectionId, Entry entry)
    {
        try
        {
            entry.Abort();
        }
        catch (Exception exception)
        {
            logger?.LogWarning("Aborting connection {ConnectionId} failed ({ExceptionType}).", connectionId, exception.GetType().Name);
        }
    }

    public IReadOnlyCollection<Guid> UserIds() => entries.Values.Select(entry => entry.Credential.UserId).ToHashSet();

    public IReadOnlyList<(string ConnectionId, HubCredential Credential)> Snapshot() =>
        entries.Where(pair => pair.Value.Revalidated).Select(pair => (pair.Key, pair.Value.Credential)).ToArray();
}
