namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed class AppliedSnapshotVersionEntity
{
    public string Feature { get; set; } = string.Empty;

    public int Version { get; set; }

    public string Sha { get; set; } = string.Empty;

    public string Document { get; set; } = "{}";

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset? SupersededAtUtc { get; set; }
}

internal sealed class AppliedSnapshotHeadEntity
{
    public string Feature { get; set; } = string.Empty;

    public int? ActiveVersion { get; set; }

    public int LastVersion { get; set; }

    public string? PendingSha { get; set; }

    public string? PendingCode { get; set; }

    public string? PendingReason { get; set; }

    public DateTimeOffset? PendingSinceUtc { get; set; }

    public int? EffectsDoneVersion { get; set; }

    public string? EffectsError { get; set; }

    public DateTimeOffset? EffectsFailingSinceUtc { get; set; }

    public string? ReleasedBy { get; set; }

    public DateTimeOffset? ReleasedAtUtc { get; set; }
}
