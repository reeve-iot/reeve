namespace Reeve.PluginAbstractions.ObjectStorage;

/// <summary>Compile-time fallbacks for <see cref="IObjectStorage"/>, used only when
/// <c>runtime_settings(object_storage, backend_caps)</c> configures no override.</summary>
public static class ObjectStorageLimitDefaults
{
    /// <summary>Maximum object-key length in UTF-16 code units. Not per-backend overridable.</summary>
    public const int MaxKeyLength = 512;

    /// <summary>Anchored key-validation pattern; slashes are allowed and represent logical paths.</summary>
    public const string KeyPattern = "^[A-Za-z0-9._/\\-]+$";

    /// <summary>Default cap for the database backend. Raising it above ~100 MB is discouraged: row-write
    /// latency and replication lag both grow with it.</summary>
    public const long DefaultDbMaxObjectSizeBytes = 50L * 1024L * 1024L;

    /// <summary>Default cap for the filesystem backend, which is practically bounded only by the filesystem.</summary>
    public const long DefaultFsMaxObjectSizeBytes = 5L * 1024L * 1024L * 1024L;

    /// <summary>Default cap for the S3-compatible backend: the threshold above which multipart upload
    /// becomes mandatory.</summary>
    public const long DefaultS3MaxObjectSizeBytes = 5L * 1024L * 1024L * 1024L;
}
