namespace Reeve.Infrastructure.Repositories.Sync;

internal sealed record CatalogueRow
{
    public required RepositorySyncKind Kind { get; init; }

    public required Guid Id { get; init; }

    public Guid? OwnerIndexId { get; init; }

    public DateTimeOffset? LastSyncedAtUtc { get; init; }

    public string? LastSyncError { get; init; }

    public RepositorySyncTarget Target => new(Kind, Id);
}
