namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class ObjectStorageMigrationEntity
{
    public Guid Id { get; set; }

    public long Sequence { get; set; }

    public string SourceBackend { get; set; } = string.Empty;

    public string TargetBackend { get; set; } = string.Empty;

    public string TargetConfig { get; set; } = "{}";

    public string Status { get; set; } = ObjectStorageMigrationStatus.Pending;

    public Guid? RunId { get; set; }

    public long? TotalObjects { get; set; }

    public long CopiedObjects { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset StartedUtc { get; set; }

    public DateTimeOffset? CompletedUtc { get; set; }
}
