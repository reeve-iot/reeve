using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Files;

internal sealed class FilesRig : IAsyncDisposable
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    public const string TypeId = "acme.plugin";
    public const string ExtraPool = "extra";

    private readonly List<SessionPair> pairs = [];
    private readonly Dictionary<SessionPair, Task> dropped = [];

    public FilesRig(IPluginFileLists? lists = null, ILogger<PluginFilesHostEndpoints>? endpointLogger = null, PoolLaunches? launches = null)
    {
        Root = System.IO.Directory.CreateTempSubdirectory("pool-file-offers-").FullName;
        Directory = System.IO.Directory.CreateDirectory(Path.Combine(Root, "build")).FullName;
        Lists = lists ?? new PluginFileLists(NullLogger<PluginFileLists>.Instance, new PluginFileHashCache());
        Offers = new PoolFileOffers(Lists, launches ?? TestPoolLaunches.Child(), NullLogger<PoolFileOffers>.Instance);
        Endpoints = new PluginFilesHostEndpoints(Offers, endpointLogger ?? NullLogger<PluginFilesHostEndpoints>.Instance);
    }

    public string Root { get; }

    public string Directory { get; }

    public IPluginFileLists Lists { get; }

    public PoolFileOffers Offers { get; }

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

    public static PoolReplica ReplicaOf(string poolId) =>
        new(poolId, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);

    public async Task<SessionPair> ConnectAsync(PoolReplica replica)
    {
        var (pair, droppedAfterEnd) = await StartSessionAsync(Endpoints, replica);
        pairs.Add(pair);
        dropped[pair] = droppedAfterEnd;
        return pair;
    }

    public static async Task<(SessionPair Pair, Task DroppedAfterEnd)> StartSessionAsync(
        PluginFilesHostEndpoints endpoints, PoolReplica replica)
    {
        var pair = new SessionPair();
        try
        {
            var droppedAfterEnd = DroppedAfterEnd(pair);
            endpoints.Register(pair.A, replica.ReplicaId);
            await pair.StartAsync();
            return (pair, droppedAfterEnd);
        }
        catch
        {
            await pair.DisposeAsync();
            throw;
        }
    }

    private static Task DroppedAfterEnd(SessionPair pair)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.A.Ended.Register(done.SetResult);
        return done.Task;
    }

    public Task OffersDroppedAsync(SessionPair pair) => dropped[pair].WaitAsync(Guard);

    public static Task<PluginFilesListResponse> ListAsync(SessionPair pair, string typeId, string digest) =>
        pair.B.CallAsync(
            PluginFilesTargets.List,
            new PluginFilesListRequest(typeId, digest),
            PoolPluginJson.Default.PluginFilesListRequest,
            PoolPluginJson.Default.PluginFilesListResponse).WaitAsync(Guard);

    public static Task<PluginFileChunk> ReadAsync(SessionPair pair, string typeId, string digest, string path, long offset) =>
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
