using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal sealed partial class PluginFilesHostEndpoints(PoolFileOffers offers, ILogger<PluginFilesHostEndpoints> logger) : IPoolHostEndpoints
{
    private const int MaxTypeIdChars = 512;
    private const int DigestChars = 64;

    public void Register(IPoolHandlers session, PoolReplicaId replicaId)
    {
        var json = PoolPluginJson.Default;
        var offered = offers.Begin(replicaId);
        session.Handle(
            PluginFilesTargets.List,
            json.PluginFilesListRequest,
            json.PluginFilesListResponse,
            (request, _, cancellationToken) => ListAsync(replicaId, request, cancellationToken));
        session.Handle(
            PluginFilesTargets.Read,
            json.PluginFileReadRequest,
            json.PluginFileChunk,
            (request, _, cancellationToken) => ReadAsync(replicaId, request, cancellationToken));
        session.Ended.Register(offered.Dispose);
    }

    private async Task<PluginFilesListResponse> ListAsync(PoolReplicaId replicaId, PluginFilesListRequest request, CancellationToken cancellationToken)
    {
        var list = await OfferedAsync(replicaId, request.PluginTypeId, request.Digest, cancellationToken).ConfigureAwait(false);
        return new PluginFilesListResponse(list.Files.Select(file => new PluginFileEntry(file.Path, file.Size, file.Sha256)).ToList());
    }

    private async Task<PluginFileChunk> ReadAsync(PoolReplicaId replicaId, PluginFileReadRequest request, CancellationToken cancellationToken)
    {
        if (request.Path.Length > PluginFilesLimits.MaxPathChars)
        {
            throw Refused(replicaId);
        }

        var list = await OfferedAsync(replicaId, request.PluginTypeId, request.Digest, cancellationToken).ConfigureAwait(false);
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

    private async Task<PluginFileList> OfferedAsync(PoolReplicaId replicaId, string pluginTypeId, string digest, CancellationToken cancellationToken)
    {
        if (pluginTypeId.Length is 0 or > MaxTypeIdChars || !IsDigest(digest))
        {
            throw Refused(replicaId);
        }

        return offers.Find(replicaId, pluginTypeId, digest)
            ?? await offers.FindByDigestAsync(replicaId, pluginTypeId, digest, cancellationToken).ConfigureAwait(false)
            ?? throw Refused(replicaId);
    }

    private PoolCallException Refused(PoolReplicaId replicaId)
    {
        LogRefused(logger, replicaId.Value);
        return PluginFileFailures.NotOfferedToPool();
    }

    private static bool IsDigest(string digest) =>
        digest.Length == DigestChars && digest.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    [LoggerMessage(Level = LogLevel.Debug, Message = "A pool replica {ReplicaId} asked for a plugin file that is not offered to it.")]
    private static partial void LogRefused(ILogger logger, Guid replicaId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The file '{FilePath}' of an offered plugin build cannot be read.")]
    private static partial void LogUnreadable(ILogger logger, string filePath, Exception exception);
}
