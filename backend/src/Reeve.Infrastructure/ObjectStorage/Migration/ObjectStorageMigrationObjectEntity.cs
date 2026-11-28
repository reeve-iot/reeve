namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class ObjectStorageMigrationObjectEntity
{
    public Guid MigrationId { get; set; }

    public string Namespace { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    public bool Sensitive { get; set; }

    public long Size { get; set; }

    public bool Copied { get; set; }
}
