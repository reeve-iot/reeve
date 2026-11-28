namespace Reeve.PluginAbstractions.ObjectStorage;

/// <summary>The ACTIVE backend's hard caps — prefer this over the static constant, which reflects only
/// the DB backend. <c>MaxObjectSizeBytes</c> is a payload cap in bytes; a larger write throws.</summary>
public sealed record ObjectStorageLimits(long MaxObjectSizeBytes);
