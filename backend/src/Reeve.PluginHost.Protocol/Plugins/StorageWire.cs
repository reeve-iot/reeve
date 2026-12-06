namespace Reeve.PluginHost.Protocol.Plugins;

public static class StorageWireLimits
{
    public const int ChunkBytes = 256 * 1024;
    public const int ListPageKeys = 500;
}

public static class StorageFaultCodes
{
    public const string MigrationInProgress = "storage_migration_in_progress";
    public const string Unavailable = "storage_unavailable";
}

public static class StorageTargets
{
    public const string Exists = "host.storage.exists";
    public const string Metadata = "host.storage.metadata";
    public const string Delete = "host.storage.delete";
    public const string Limits = "host.storage.limits";
    public const string Put = "host.storage.put";
    public const string ReadOpen = "host.storage.read.open";
    public const string ReadNext = "host.storage.read.next";
    public const string WriteOpen = "host.storage.write.open";
    public const string WriteChunk = "host.storage.write.chunk";
    public const string WriteCommit = "host.storage.write.commit";
    public const string ListOpen = "host.storage.list.open";
    public const string ListNext = "host.storage.list.next";
    public const string Close = "host.storage.close";
}

public sealed record StorageKeyRequest(Guid InstanceId, string Key);

public sealed record StorageFlagResponse(bool Value);

public sealed record StorageMetadataWire(string Key, long SizeBytes, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);

public sealed record StorageMetadataResponse(StorageMetadataWire? Metadata);

public sealed record StorageLimitsResponse(long MaxObjectSizeBytes);

public sealed record StoragePutRequest(Guid InstanceId, string Key, byte[] Data, bool Sensitive);

public sealed record StorageHandleRequest(Guid InstanceId, Guid HandleId);

public sealed record StorageReadOpenResponse(bool Found, Guid? HandleId, long? Length, byte[] Data, bool End);

public sealed record StorageChunkResponse(byte[] Data, bool End);

public sealed record StorageWriteOpenRequest(Guid InstanceId, string Key, long? SizeHint, bool Sensitive);

public sealed record StorageWriteOpenResponse(Guid HandleId);

public sealed record StorageWriteChunkRequest(Guid InstanceId, Guid HandleId, byte[] Data);

public sealed record StorageListOpenRequest(Guid InstanceId, string? KeyPrefix);

public sealed record StorageListResponse(Guid? HandleId, IReadOnlyList<string> Keys, bool End);
