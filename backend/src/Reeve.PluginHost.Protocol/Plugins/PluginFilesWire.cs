namespace Reeve.PluginHost.Protocol.Plugins;

public static class PluginFilesTargets
{
    public const string List = "plugin.files.list";
    public const string Read = "plugin.files.read";
}

public static class PluginFilesLimits
{
    public const int MaxListBytes = 768 * 1024;
    public const int MaxPathChars = 512;
    public const int ChunkBytes = StorageWireLimits.ChunkBytes;
}

public static class PluginFilesCodes
{
    public const string NotOffered = "plugin_files_not_offered";
    public const string Unreadable = "plugin_files_unreadable";
}

public sealed record PluginFilesListRequest(string PluginTypeId, string Digest);

public sealed record PluginFileEntry(string Path, long Size, string Sha256);

public sealed record PluginFilesListResponse(IReadOnlyList<PluginFileEntry> Files);

public sealed record PluginFileReadRequest(string PluginTypeId, string Digest, string Path, long Offset);

public sealed record PluginFileChunk(byte[] Data, bool End);
