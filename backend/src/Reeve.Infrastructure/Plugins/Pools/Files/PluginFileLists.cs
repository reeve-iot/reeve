using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal sealed partial class PluginFileLists : IPluginFileLists
{
    private readonly ILogger<PluginFileLists> logger;
    private readonly PluginFileHashCache hashes;

    public PluginFileLists(ILogger<PluginFileLists> logger, PluginFileHashCache hashes)
    {
        this.logger = logger;
        this.hashes = hashes;
    }

    internal PluginFileLists(ILogger<PluginFileLists> logger, Func<string, CancellationToken, Task<string>> compute)
        : this(logger, new PluginFileHashCache(compute))
    {
    }

    public async ValueTask<PluginFileList> OfAsync(string assemblyPath, CancellationToken cancellationToken)
    {
        var entryFullPath = Path.GetFullPath(assemblyPath);
        var buildDirectory = Path.GetDirectoryName(entryFullPath)!;

        IReadOnlyList<PluginBuildFile> build;
        try
        {
            build = PluginBuildDigest.Files(buildDirectory);
        }
        catch (PluginBuildDigestException refusal)
        {
            LogRefused(logger, buildDirectory, refusal);
            throw PluginFileFailures.BuildRefused(refusal.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogDirectoryUnreadable(logger, buildDirectory, exception);
            throw PluginFileFailures.BuildCannotBeListed();
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string? entryPath = null;
        foreach (var file in build)
        {
            if (file.RelativePath.Length > PluginFilesLimits.MaxPathChars)
            {
                LogPathTooLong(logger, buildDirectory);
                throw PluginFileFailures.PathTooLong(file.RelativePath);
            }
            if (string.Equals(file.FullPath, entryFullPath, comparison))
                entryPath = file.RelativePath;
        }

        if (entryPath is null)
        {
            LogNoEntry(logger, buildDirectory);
            throw PluginFileFailures.NoEntry(Path.GetFileName(entryFullPath));
        }

        var listed = new List<PluginListedFile>(build.Count);
        foreach (var file in build)
        {
            var (size, sha256) = await HashAsync(file, cancellationToken).ConfigureAwait(false);
            listed.Add(new PluginListedFile(file.RelativePath, size, sha256, file.FullPath));
        }

        var response = new PluginFilesListResponse(listed.Select(file => new PluginFileEntry(file.Path, file.Size, file.Sha256)).ToList());
        if (JsonSerializer.SerializeToUtf8Bytes(response, PoolPluginJson.Default.PluginFilesListResponse).Length > PluginFilesLimits.MaxListBytes)
        {
            LogListTooLarge(logger, buildDirectory);
            throw PluginFileFailures.ListTooLarge();
        }

        var digest = PluginBuildDigest.DigestOf(listed.Select(file => (file.Sha256, file.Path)));
        return new PluginFileList(digest, entryPath, listed);
    }

    private async ValueTask<(long Size, string Sha256)> HashAsync(PluginBuildFile build, CancellationToken cancellationToken)
    {
        try
        {
            return await hashes.OfAsync(build.FullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogFileUnreadable(logger, build.FullPath, exception);
            throw PluginFileFailures.FileCannotBeRead(build.RelativePath);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The file '{FilePath}' of a plugin build cannot be read.")]
    private static partial void LogFileUnreadable(ILogger logger, string filePath, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The files of the plugin build in '{BuildDirectory}' cannot be listed.")]
    private static partial void LogDirectoryUnreadable(ILogger logger, string buildDirectory, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin build in '{BuildDirectory}' is refused for listing.")]
    private static partial void LogRefused(ILogger logger, string buildDirectory, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin build in '{BuildDirectory}' holds a file whose path is too long to be offered.")]
    private static partial void LogPathTooLong(ILogger logger, string buildDirectory);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The entry assembly is not among the files of the plugin build in '{BuildDirectory}'.")]
    private static partial void LogNoEntry(ILogger logger, string buildDirectory);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The list of the files of the plugin build in '{BuildDirectory}' is too large to be offered.")]
    private static partial void LogListTooLarge(ILogger logger, string buildDirectory);
}
