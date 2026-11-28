namespace Reeve.PluginAbstractions.ObjectStorage;

/// <summary>Thrown when object storage is temporarily unavailable; plugins should retry the operation.</summary>
public sealed class ObjectStorageUnavailableException(string message, Exception innerException)
    : Exception(message, innerException);
