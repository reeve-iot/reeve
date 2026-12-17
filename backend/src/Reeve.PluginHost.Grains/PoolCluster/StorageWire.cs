namespace Reeve.PluginHost.Grains.PoolCluster;

public sealed record GrainStateKey(string GrainType, string GrainId);

public sealed record GrainStateWriteRequest(string GrainType, string GrainId, byte[] State, string? ETag);

public sealed record GrainStateClearRequest(string GrainType, string GrainId, string? ETag);

public sealed record GrainStateRead(bool Exists, byte[]? State, string? ETag);

public sealed record GrainStateWritten(string? ETag);

public sealed record GrainStateConflict(string? StoredETag, string? CurrentETag);
