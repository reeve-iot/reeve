using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal sealed partial class PluginFilesHostEndpoints(IPluginBuilds builds, Func<IServedPluginBuilds> served, ILogger<PluginFilesHostEndpoints> logger) : IPoolHostEndpoints
{
    private const int MaxTypeIdChars = 512;
    private const int DigestChars = 64;

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<PluginBuildRef, PluginFileList>> computed = new(StringComparer.OrdinalIgnoreCase);

    public void Register(IPoolHandlers handlers, PoolReplicaId replicaId)
    {
        var json = PoolPluginJson.Default;
        handlers.Handle(
            PluginFilesTargets.List,
            json.PluginFilesListRequest,
            json.PluginFilesListResponse,
            (request, _, cancellationToken) => ListAsync(replicaId, request, cancellationToken));
        handlers.Handle(
            PluginFilesTargets.Read,
            json.PluginFileReadRequest,
            json.PluginFileChunk,
            (request, _, cancellationToken) => ReadAsync(replicaId, request, cancellationToken));
    }

    private async Task<PluginFilesListResponse> ListAsync(PoolReplicaId replicaId, PluginFilesListRequest request, CancellationToken cancellationToken)
    {
        var list = await ServedAsync(replicaId, request.PluginTypeId, request.Digest, cancellationToken).ConfigureAwait(false);
        LogServed(logger, request.PluginTypeId, list.Files.Count, list.Files.Sum(file => file.Size), list.Digest);
        return new PluginFilesListResponse(list.Files.Select(file => new PluginFileEntry(file.Path, file.Size, file.Sha256)).ToList());
    }

    private async Task<PluginFileChunk> ReadAsync(PoolReplicaId replicaId, PluginFileReadRequest request, CancellationToken cancellationToken)
    {
        if (request.Path.Length > PluginFilesLimits.MaxPathChars)
        {
            throw Refused(replicaId);
        }

        var list = await ServedAsync(replicaId, request.PluginTypeId, request.Digest, cancellationToken).ConfigureAwait(false);
        var file = list.Files.FirstOrDefault(listed => string.Equals(listed.Path, request.Path, StringComparison.Ordinal));
        if (file is null || request.Offset < 0 || request.Offset > file.Size)
        {
            throw Refused(replicaId);
        }

        try
        {
            using var handle = File.OpenHandle(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
            var length = RandomAccess.GetLength(handle);
            var wanted = (int)Math.Min(PluginFilesLimits.ChunkBytes, Math.Max(0, length - request.Offset));
            var buffer = new byte[wanted];
            var filled = 0;
            while (filled < wanted)
            {
                var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(filled), request.Offset + filled, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            return new PluginFileChunk(filled == wanted ? buffer : buffer[..filled], request.Offset + filled >= length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogUnreadable(logger, file.FullPath, exception);
            throw PluginFileFailures.UnreadableForPool(file.Path);
        }
    }

    private async Task<PluginFileList> ServedAsync(PoolReplicaId replicaId, string pluginTypeId, string digest, CancellationToken cancellationToken)
    {
        if (pluginTypeId.Length is 0 or > MaxTypeIdChars || !IsDigest(digest))
        {
            throw Refused(replicaId);
        }

        var current = served().BuildsOf(pluginTypeId, replicaId);
        var held = computed.GetOrAdd(pluginTypeId, _ => new ConcurrentDictionary<PluginBuildRef, PluginFileList>());
        foreach (var stale in held.Keys.Where(build => !current.Contains(build)))
        {
            held.TryRemove(stale, out _);
        }

        if (current.Select(build => held.GetValueOrDefault(build)).FirstOrDefault(list => list?.Digest == digest) is { } cached)
        {
            return cached;
        }

        PluginFilesUnreadableException? unreadable = null;
        await foreach (var build in CandidatesAsync(current, pluginTypeId, replicaId, cancellationToken).ConfigureAwait(false))
        {
            switch (await OpenedAsync(build, digest, held, cancellationToken).ConfigureAwait(false))
            {
                case OpenedBuild.Matching matching:
                    return matching.Files;
                case OpenedBuild.Unreadable failed:
                    unreadable = failed.Failure;
                    break;
            }
        }

        throw unreadable is null ? Refused(replicaId) : PluginFileFailures.UnreadableForPool(unreadable);
    }

    private async IAsyncEnumerable<PluginBuildRef> CandidatesAsync(
        IEnumerable<PluginBuildRef> current,
        string pluginTypeId,
        PoolReplicaId replicaId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var build in current)
        {
            yield return build;
        }

        if (await served().InstalledAsync(pluginTypeId, replicaId, cancellationToken).ConfigureAwait(false) is { } installed)
        {
            yield return installed;
        }
    }

    private async Task<OpenedBuild> OpenedAsync(
        PluginBuildRef build,
        string digest,
        ConcurrentDictionary<PluginBuildRef, PluginFileList> held,
        CancellationToken cancellationToken)
    {
        try
        {
            var list = (await builds.OpenAsync(build, cancellationToken).ConfigureAwait(false)).Files;
            if (build is PluginBuildRef.InDirectory)
            {
                held[build] = list;
            }

            return list.Digest == digest ? new OpenedBuild.Matching(list) : new OpenedBuild.Different();
        }
        catch (PluginFilesUnreadableException exception)
        {
            return new OpenedBuild.Unreadable(exception);
        }
    }

    private abstract record OpenedBuild
    {
        private OpenedBuild()
        {
        }

        public sealed record Matching(PluginFileList Files) : OpenedBuild;

        public sealed record Different : OpenedBuild;

        public sealed record Unreadable(PluginFilesUnreadableException Failure) : OpenedBuild;
    }

    private PoolCallException Refused(PoolReplicaId replicaId)
    {
        LogRefused(logger, replicaId.Value);
        return PluginFileFailures.NotServedToPool();
    }

    private static bool IsDigest(string digest) =>
        digest.Length == DigestChars && digest.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    [LoggerMessage(Level = LogLevel.Information, Message = "Served the plugin build of '{PluginTypeId}' to a pool: {Files} files, {Bytes} bytes, digest {Digest}.")]
    private static partial void LogServed(ILogger logger, string pluginTypeId, int files, long bytes, string digest);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A pool replica {ReplicaId} asked for a plugin file that is not the build this replica holds of its type.")]
    private static partial void LogRefused(ILogger logger, Guid replicaId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The file '{FilePath}' of a served plugin build cannot be read.")]
    private static partial void LogUnreadable(ILogger logger, string filePath, Exception exception);
}
