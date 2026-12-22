using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Files;

internal sealed class FilesRig : IAsyncDisposable
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    public const string TypeId = "acme.plugin";
    public const string ExtraPool = "extra";

    private readonly List<LoopbackPair> pairs = [];

    public FilesRig(IPluginFileLists? lists = null, IPluginBuilds? builds = null, IServedPluginBuilds? served = null, ILogger<PluginFilesHostEndpoints>? endpointLogger = null)
    {
        Root = System.IO.Directory.CreateTempSubdirectory("pool-files-").FullName;
        Directory = System.IO.Directory.CreateDirectory(Path.Combine(Root, "build")).FullName;
        Lists = lists ?? new PluginFileLists(NullLogger<PluginFileLists>.Instance, new PluginFileHashCache());
        Builds = builds ?? TestPluginBuilds.Over(Lists);
        Served.Add(TypeId, EntryPath);
        Endpoints = new PluginFilesHostEndpoints(Builds, () => served ?? Served, endpointLogger ?? NullLogger<PluginFilesHostEndpoints>.Instance);
    }

    public string Root { get; }

    public string Directory { get; }

    public IPluginFileLists Lists { get; }

    public IPluginBuilds Builds { get; }

    public TypeBuilds Served { get; } = new();

    public PluginFilesHostEndpoints Endpoints { get; }

    public string EntryPath => Path.Combine(Directory, "Acme.dll");

    public string Write(string relativePath, byte[] content)
    {
        var path = Path.Combine(Directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    public string Write(string relativePath, string content) => Write(relativePath, System.Text.Encoding.UTF8.GetBytes(content));

    public static PoolReplicaId ReplicaOf(string poolId) => PoolReplicaId.New();

    public async Task<LoopbackPair> ConnectAsync(PoolReplicaId replica)
    {
        var pair = new LoopbackPair();
        try
        {
            Endpoints.Register(pair.A, replica);
            await pair.StartAsync();
        }
        catch
        {
            await pair.DisposeAsync();
            throw;
        }

        pairs.Add(pair);
        return pair;
    }

    public async Task<string> DigestAsync() => (await Lists.OfAsync(EntryPath, CancellationToken.None)).Digest;

    public static Task<PluginFilesListResponse> ListAsync(LoopbackPair pair, string typeId, string digest) =>
        pair.B.CallAsync(
            PluginFilesTargets.List,
            new PluginFilesListRequest(typeId, digest),
            PoolPluginJson.Default.PluginFilesListRequest,
            PoolPluginJson.Default.PluginFilesListResponse).WaitAsync(Guard);

    public static Task<PluginFileChunk> ReadAsync(LoopbackPair pair, string typeId, string digest, string path, long offset) =>
        pair.B.CallAsync(
            PluginFilesTargets.Read,
            new PluginFileReadRequest(typeId, digest, path, offset),
            PoolPluginJson.Default.PluginFileReadRequest,
            PoolPluginJson.Default.PluginFileChunk).WaitAsync(Guard);

    public async ValueTask DisposeAsync()
    {
        foreach (var pair in pairs)
        {
            await pair.DisposeAsync();
        }

        System.IO.Directory.Delete(Root, recursive: true);
    }
}
