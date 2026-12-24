using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed class BuildSource : IPoolCaller
{
    private readonly ConcurrentDictionary<string, string> builds = new();

    public string Offer(string directory)
    {
        var digest = PluginBuildDigest.DigestOf(Entries(directory).Select(file => (file.Sha256, file.Path)));
        builds[digest] = directory;
        return digest;
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions options, CancellationToken cancellationToken)
    {
        object answer = request switch
        {
            PluginFilesListRequest list => new PluginFilesListResponse(Entries(builds[list.Digest])),
            PluginFileReadRequest read => await ReadAsync(read, cancellationToken),
            _ => throw new NotSupportedException($"The source of the builds does not answer {target}."),
        };
        return (TResponse)answer;
    }

    private static List<PluginFileEntry> Entries(string directory) =>
        [.. PluginBuildDigest.Files(directory).Select(file => new PluginFileEntry(file.RelativePath, new FileInfo(file.FullPath).Length, HashOf(file.FullPath)))];

    private static string HashOf(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private async Task<PluginFileChunk> ReadAsync(PluginFileReadRequest request, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(Path.Combine(builds[request.Digest], request.Path));
        file.Position = request.Offset;
        var data = new byte[Math.Min(PluginFilesLimits.ChunkBytes, file.Length - request.Offset)];
        await file.ReadExactlyAsync(data, cancellationToken);
        return new PluginFileChunk(data, file.Position == file.Length);
    }
}
