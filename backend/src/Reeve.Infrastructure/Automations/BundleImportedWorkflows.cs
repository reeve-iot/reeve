namespace Reeve.Infrastructure.Automations;

internal static class BundleImportedWorkflows
{
    private static readonly AsyncLocal<(IReadOnlySet<Guid> SourceIds, IReadOnlyCollection<Guid> Copies)?> Held = new();

    internal static bool Holds(string workflowId) =>
        Held.Value is { } held && Guid.TryParse(workflowId, out var id) && (held.SourceIds.Contains(id) || held.Copies.Contains(id));

    internal static IDisposable Begin(IReadOnlySet<Guid> sourceIds, IReadOnlyCollection<Guid> copies)
    {
        var outer = Held.Value;
        Held.Value = (sourceIds, copies);
        return new Restore(outer);
    }

    private sealed class Restore((IReadOnlySet<Guid> SourceIds, IReadOnlyCollection<Guid> Copies)? outer) : IDisposable
    {
        public void Dispose() => Held.Value = outer;
    }
}
