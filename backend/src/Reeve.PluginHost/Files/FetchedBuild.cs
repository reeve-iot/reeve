using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Files;

internal sealed class FetchedBuild
{
    private readonly string pluginTypeId;
    private readonly string directory;
    private readonly IReadOnlyList<PluginFileEntry> files;
    private readonly Dictionary<string, PluginFileEntry> byPath;
    private readonly ILogger logger;

    public FetchedBuild(string pluginTypeId, string directory, IReadOnlyList<PluginFileEntry> files, ILogger logger)
    {
        this.pluginTypeId = pluginTypeId;
        this.directory = directory;
        this.files = files;
        this.logger = logger;
        byPath = files.ToDictionary(file => file.Path, StringComparer.Ordinal);
    }

    public string Location => directory;

    public string PathOf(string entryPath) =>
        byPath.ContainsKey(entryPath) ? FullPathOf(entryPath) : throw Refused(PoolFileFailures.EntryNotListed(pluginTypeId));

    public void Check()
    {
        foreach (var file in files)
        {
            if (!Matches(file))
            {
                throw Refused(PoolFileFailures.CopyDiffers(pluginTypeId, file.Path));
            }
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        try
        {
            foreach (var present in Directory.EnumerateFiles(directory, "*", options))
            {
                var relative = Path.GetRelativePath(directory, present).Replace(Path.DirectorySeparatorChar, '/');
                if (!byPath.ContainsKey(relative))
                {
                    throw Refused(PoolFileFailures.CopyHoldsUnlistedFile(pluginTypeId, relative));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Refused(PoolFileFailures.CopyUnreadable(pluginTypeId));
        }
    }

    private string FullPathOf(string pathInBuild) => Path.Combine(directory, pathInBuild);

    private PoolCallException Refused(PoolCallException failure)
    {
        PoolFileLogs.Failed(logger, null, pluginTypeId, failure.Message);
        return failure;
    }

    private bool Matches(PluginFileEntry file)
    {
        var info = new FileInfo(FullPathOf(file.Path));
        try
        {
            if (!info.Exists || info.Length != file.Size)
            {
                return false;
            }

            using var stream = info.OpenRead();
            return string.Equals(Convert.ToHexStringLower(SHA256.HashData(stream)), file.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
