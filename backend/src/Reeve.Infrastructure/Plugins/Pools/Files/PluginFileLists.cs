using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal sealed partial class PluginFileLists : IPluginFileLists
{
    private readonly ILogger<PluginFileLists> logger;
    private readonly Func<string, CancellationToken, Task<string>> compute;
    [SingleNodeState("The hashes this process computed of the files on its own disk, keyed by path. Nothing coordinates on them: a peer replica hashes the files it reads, and a restarted process hashes each file again when it next lists a build.")]
    private readonly ConcurrentDictionary<string, Hashed> hashed = new(PathComparer());

    public PluginFileLists(ILogger<PluginFileLists> logger)
        : this(logger, PluginAssemblyShaHasher.ComputeAsync)
    {
    }

    internal PluginFileLists(ILogger<PluginFileLists> logger, Func<string, CancellationToken, Task<string>> compute)
    {
        this.logger = logger;
        this.compute = compute;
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
                throw PluginFileFailures.PathTooLong(file.RelativePath);
            if (string.Equals(file.FullPath, entryFullPath, comparison))
                entryPath = file.RelativePath;
        }

        if (entryPath is null)
            throw PluginFileFailures.NoEntry(Path.GetFileName(entryFullPath));

        var listed = new List<PluginListedFile>(build.Count);
        foreach (var file in build)
        {
            var (size, sha256) = await HashAsync(file, cancellationToken).ConfigureAwait(false);
            listed.Add(new PluginListedFile(file.RelativePath, size, sha256, file.FullPath));
        }

        var response = new PluginFilesListResponse(listed.Select(file => new PluginFileEntry(file.Path, file.Size, file.Sha256)).ToList());
        if (JsonSerializer.SerializeToUtf8Bytes(response, PoolPluginJson.Default.PluginFilesListResponse).Length > PluginFilesLimits.MaxListBytes)
            throw PluginFileFailures.ListTooLarge();

        var digest = PluginBuildDigest.DigestOf(listed.Select(file => (file.Sha256, file.Path)));
        return new PluginFileList(digest, entryPath, listed);
    }

    private async ValueTask<(long Size, string Sha256)> HashAsync(PluginBuildFile build, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(build.FullPath);
            var length = info.Length;
            var written = info.LastWriteTimeUtc;
            if (hashed.TryGetValue(build.FullPath, out var known) && known.Length == length && known.Written == written)
                return (length, known.Sha256);

            var sha256 = await compute(build.FullPath, cancellationToken).ConfigureAwait(false);
            hashed[build.FullPath] = new Hashed(length, written, sha256);
            return (length, sha256);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogFileUnreadable(logger, build.FullPath, exception);
            throw PluginFileFailures.FileCannotBeRead(build.RelativePath);
        }
    }

    private static StringComparer PathComparer() =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    [LoggerMessage(Level = LogLevel.Warning, Message = "The file '{FilePath}' of a plugin build cannot be read.")]
    private static partial void LogFileUnreadable(ILogger logger, string filePath, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The files of the plugin build in '{BuildDirectory}' cannot be listed.")]
    private static partial void LogDirectoryUnreadable(ILogger logger, string buildDirectory, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin build in '{BuildDirectory}' is refused for listing.")]
    private static partial void LogRefused(ILogger logger, string buildDirectory, Exception exception);

    private sealed record Hashed(long Length, DateTime Written, string Sha256);
}
