namespace Reeve.Infrastructure.Secrets;

public sealed class SecretDiagnosticsSnapshot
{
    private sealed record Scan(int? Count, DateTimeOffset? At);

    private Scan scan = new(null, null);

    public int? UnresolvedReferenceCount => Volatile.Read(ref scan).Count;
    public DateTimeOffset? UnresolvedReferencesAsOf => Volatile.Read(ref scan).At;

    public void RecordScan(int count, DateTimeOffset completedAt) => Volatile.Write(ref scan, new Scan(count, completedAt));
}
