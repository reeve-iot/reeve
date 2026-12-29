using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Builds;

internal sealed partial class PluginBuilds(
    IServiceScopeFactory scopes,
    IPluginAssemblyHashes hashes,
    IPluginFileLists lists,
    IOptions<PluginsOptions> options,
    TimeProvider timeProvider,
    ILogger<PluginBuilds> logger) : IPluginBuilds, IDisposable
{
    public const string RootPrefix = "reeve-plugin-builds-";

    public static readonly TimeSpan KeptUnopened = TimeSpan.FromDays(1);

    private static readonly TimeSpan UnpackBudget = TimeSpan.FromMinutes(5);

    private readonly Lock sync = new();
    private readonly Dictionary<PluginBuildRef.Artifact, Unpacked> unpacked = [];
    private string? root;

    public async ValueTask<PluginBuild> OpenAsync(PluginBuildRef reference, CancellationToken cancellationToken)
    {
        if (reference is PluginBuildRef.Artifact artifact)
        {
            return await UnpackedAsync(artifact).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var entry = Path.GetFullPath(((PluginBuildRef.InDirectory)reference).EntryPath);
        return new PluginBuild(Path.GetDirectoryName(entry)!, entry, await lists.OfAsync(entry, cancellationToken).ConfigureAwait(false));
    }

    public ValueTask<string> AssemblySha256Async(PluginBuildRef reference, CancellationToken cancellationToken) => reference switch
    {
        PluginBuildRef.InDirectory build => hashes.OfAsync(build.EntryPath, cancellationToken),
        PluginBuildRef.Artifact build => ValueTask.FromResult(build.AssemblySha256),
        _ => throw new InvalidOperationException("A plugin build is a directory or an artifact."),
    };

    public void Dispose()
    {
        if (root is not null)
        {
            Delete(root);
        }
    }

    private Task<PluginBuild> UnpackedAsync(PluginBuildRef.Artifact artifact)
    {
        lock (sync)
        {
            var now = timeProvider.GetUtcNow();
            if (unpacked.TryGetValue(artifact, out var known) && known.IsUsable)
            {
                known.OpenedAt = now;
                return known.Build;
            }

            var dropped = unpacked
                .Where(pair => pair.Key == artifact || (pair.Value.Build.IsCompleted && now - pair.Value.OpenedAt > KeptUnopened))
                .ToList();
            foreach (var (key, _) in dropped)
            {
                unpacked.Remove(key);
            }

            var directories = dropped.Where(pair => pair.Value.Build.IsCompletedSuccessfully).Select(pair => pair.Value.Build.Result.Directory).ToList();
            var fresh = Task.Run(() =>
            {
                directories.ForEach(Delete);
                return UnpackAsync(artifact);
            });
            unpacked[artifact] = new Unpacked(fresh) { OpenedAt = now };
            return fresh;
        }
    }

    private async Task<PluginBuild> UnpackAsync(PluginBuildRef.Artifact artifact)
    {
        string? directory = null;
        try
        {
            directory = Path.Combine(Root(), Guid.NewGuid().ToString("N"));
            using var budget = new CancellationTokenSource(UnpackBudget, timeProvider);
            var entry = EntryIn(directory, artifact);
            await WriteFilesAsync(artifact, directory, entry, budget.Token).ConfigureAwait(false);
            PluginBuildVerifier.RefuseNestedManifests(directory);
            var build = new PluginBuild(directory, entry, await lists.OfAsync(entry, budget.Token).ConfigureAwait(false));
            if (!string.Equals(build.AssemblySha256, artifact.AssemblySha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new PluginFilesUnreadableException($"Its entry assembly hashes to {build.AssemblySha256}, not to the {artifact.AssemblySha256} its manifest declares.");
            }

            LogUnpacked(logger, artifact.PluginTypeId, artifact.Version, artifact.ArtifactSha256, directory);
            return build;
        }
        catch (Exception exception)
        {
            if (directory is not null)
            {
                Delete(directory);
            }

            LogNotUnpacked(logger, artifact.PluginTypeId, artifact.Version, artifact.ArtifactSha256, exception);
            throw new PluginFilesUnreadableException(
                $"The files of the plugin '{artifact.PluginTypeId}' {artifact.Version} are not available: {ReasonOf(exception)} Install the plugin again if this stays.");
        }
    }

    private async Task WriteFilesAsync(PluginBuildRef.Artifact artifact, string directory, string entry, CancellationToken cancellationToken)
    {
        await using var content = new FileStream(directory + ".artifact", new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
            BufferSize = 0,
        });
        await FetchAsync(artifact, content, cancellationToken).ConfigureAwait(false);
        content.Position = 0;

        Directory.CreateDirectory(Path.GetDirectoryName(entry)!);
        if (IsEntryAssembly(artifact))
        {
            await using var assembly = new FileStream(entry, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Options = FileOptions.Asynchronous });
            await content.CopyToAsync(assembly, cancellationToken).ConfigureAwait(false);
            return;
        }

        await OciTarExtractor.ExtractAsync(content, directory, entry, options.Value.MaxAssetSizeBytes, cancellationToken).ConfigureAwait(false);
    }

    private async Task FetchAsync(PluginBuildRef.Artifact artifact, FileStream destination, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IPluginArtifactStore>();
        if (await CopiedFromStoreAsync(store, artifact, destination, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var downloaded = await scope.ServiceProvider.GetRequiredService<IRecordedRelease>().DownloadAsync(artifact, cancellationToken).ConfigureAwait(false);
        if (!HashesTo(SHA256.HashData(downloaded), artifact.ArtifactSha256))
        {
            throw new PluginFilesUnreadableException($"The repository served bytes that do not hash to the installed artifact {artifact.ArtifactSha256}.");
        }

        try
        {
            await store.PutAsync(artifact.ArtifactSha256, downloaded, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotStored(logger, artifact.ArtifactSha256, exception);
        }

        destination.SetLength(0);
        destination.Position = 0;
        await new ArtifactFileWriter(destination).WriteAsync(downloaded, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> CopiedFromStoreAsync(
        IPluginArtifactStore store, PluginBuildRef.Artifact artifact, FileStream destination, CancellationToken cancellationToken)
    {
        try
        {
            if (await store.CopyToAsync(artifact.ArtifactSha256, new ArtifactFileWriter(destination), cancellationToken).ConfigureAwait(false))
            {
                destination.Position = 0;
                if (HashesTo(await SHA256.HashDataAsync(destination, cancellationToken).ConfigureAwait(false), artifact.ArtifactSha256))
                {
                    return true;
                }

                LogStoredDiffers(logger, artifact.PluginTypeId, artifact.Version, artifact.ArtifactSha256);
            }
        }
        catch (Exception exception) when (exception is not PluginFilesUnreadableException && !cancellationToken.IsCancellationRequested)
        {
            LogStoreUnreadable(logger, artifact.ArtifactSha256, exception);
        }

        return false;
    }

    private static string EntryIn(string directory, PluginBuildRef.Artifact artifact)
    {
        var entry = Path.GetFullPath(Path.Combine(directory, artifact.EntryRelativePath));
        return entry.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? entry
            : throw new PluginFilesUnreadableException("Its manifest names an entry assembly outside the build.");
    }

    private static bool HashesTo(byte[] hash, string sha256) =>
        PluginArtifactStore.TryNormalizeDigest(sha256, out var expected)
        && string.Equals(Convert.ToHexStringLower(hash), expected, StringComparison.Ordinal);

    private static bool IsEntryAssembly(PluginBuildRef.Artifact artifact) =>
        PluginArtifactStore.TryNormalizeDigest(artifact.ArtifactSha256, out var whole)
        && PluginArtifactStore.TryNormalizeDigest(artifact.AssemblySha256, out var assembly)
        && string.Equals(whole, assembly, StringComparison.Ordinal);

    private static string ReasonOf(Exception exception) => exception switch
    {
        PluginFilesUnreadableException or PluginInstallFailedException or OciTarExtractionException => exception.Message,
        OperationCanceledException => $"Fetching them took longer than {UnpackBudget.TotalMinutes:0} minutes.",
        _ => "The backend's log names the cause.",
    };

    private string Root()
    {
        lock (sync)
        {
            if (root is null)
            {
                DeleteAbandonedRoots();
                root = Directory.CreateTempSubdirectory(RootPrefix).FullName;
            }

            return root;
        }
    }

    private void DeleteAbandonedRoots()
    {
        foreach (var other in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(RootPrefix + "*"))
        {
            if (timeProvider.GetUtcNow() - other.LastWriteTimeUtc > KeptUnopened)
            {
                Delete(other.FullName);
            }
        }
    }

    private void Delete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(logger, directory, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Unpacked the plugin '{PluginTypeId}' {Version} (artifact {Digest}) into '{BuildDirectory}'.")]
    private static partial void LogUnpacked(ILogger logger, string pluginTypeId, string version, string digest, string buildDirectory);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin '{PluginTypeId}' {Version} (artifact {Digest}) could not be fetched and unpacked.")]
    private static partial void LogNotUnpacked(ILogger logger, string pluginTypeId, string version, string digest, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The stored object of the plugin '{PluginTypeId}' {Version} does not hash to its digest {Digest}; the release is downloaded again.")]
    private static partial void LogStoredDiffers(ILogger logger, string pluginTypeId, string version, string digest);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The stored plugin artifact {Digest} could not be read; the release is downloaded again.")]
    private static partial void LogStoreUnreadable(ILogger logger, string digest, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin artifact {Digest} was downloaded again but could not be put back into object storage.")]
    private static partial void LogNotStored(ILogger logger, string digest, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The unpacked plugin build in '{BuildDirectory}' could not be deleted.")]
    private static partial void LogNotDeleted(ILogger logger, string buildDirectory, Exception exception);

    private sealed class Unpacked(Task<PluginBuild> build)
    {
        public Task<PluginBuild> Build => build;

        public DateTimeOffset OpenedAt { get; set; }

        public bool IsUsable =>
            !build.IsCompleted || (build.IsCompletedSuccessfully && build.Result.Files.Files.All(file => File.Exists(file.FullPath)));
    }
}
