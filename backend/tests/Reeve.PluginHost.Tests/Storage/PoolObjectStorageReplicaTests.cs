using AwesomeAssertions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Storage;
using Xunit;

namespace Reeve.PluginHost.Tests.Storage;

public sealed class PoolObjectStorageReplicaTests
{
    private static readonly Guid Handle = Guid.NewGuid();

    private readonly ScriptedStorageCaller caller = new();
    private readonly SwitchableReplicas replicas = new("one");

    private PoolObjectStorage Storage() =>
        new(Guid.NewGuid(), new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), caller), TimeProvider.System, replicas);

    [Fact]
    public async Task An_upload_stays_with_the_replica_that_opened_it()
    {
        caller.Script(StorageTargets.WriteOpen, new StorageWriteOpenResponse(Handle));
        caller.Script(StorageTargets.WriteChunk, new PoolEmpty(), new PoolEmpty());
        caller.Script(StorageTargets.WriteCommit, new PoolEmpty());

        await Storage().PutStreamAsync("k", new SwitchingStream(new byte[StorageWireLimits.ChunkBytes + 1], () => replicas.Next = "two"));

        caller.Routes.Should().HaveCount(4).And.AllBeEquivalentTo(new PoolRoute.Replica("one"));
    }

    [Fact]
    public async Task A_read_and_its_close_stay_with_the_replica_that_opened_it()
    {
        caller.Script(StorageTargets.ReadOpen, new StorageReadOpenResponse(true, Handle, 9, [1], false));
        caller.Script(StorageTargets.ReadNext, new StorageChunkResponse([2], false));
        caller.Script(StorageTargets.Close, new PoolEmpty());

        await using (var stream = (await Storage().OpenReadAsync("k"))!)
        {
            replicas.Next = "two";
            await stream.ReadExactlyAsync(new byte[2]);
        }

        await caller.CloseSeen.WaitAsync(TimeSpan.FromSeconds(30));
        caller.Routes.Should().HaveCount(3).And.AllBeEquivalentTo(new PoolRoute.Replica("one"));
    }

    [Fact]
    public async Task A_listing_stays_with_the_replica_that_opened_it_and_the_next_one_goes_to_the_new_one()
    {
        caller.Script(StorageTargets.ListOpen, new StorageListResponse(Handle, ["a"], false), new StorageListResponse(null, [], true));
        caller.Script(StorageTargets.ListNext, new StorageListResponse(null, ["b"], true));
        var storage = Storage();

        await foreach (var _ in storage.ListKeysAsync())
        {
            replicas.Next = "two";
        }

        await foreach (var _ in storage.ListKeysAsync())
        {
        }

        caller.Routes.Should().Equal(new PoolRoute.Replica("one"), new PoolRoute.Replica("one"), new PoolRoute.Replica("two"));
    }

    [Theory]
    [InlineData(PoolCallCodes.SessionEnded)]
    [InlineData(PoolCallCodes.DeadlineExceeded)]
    [InlineData(PluginCallCodes.InstanceUnknown)]
    [InlineData(HandleCodes.Unknown)]
    public async Task A_transfer_whose_replica_is_gone_is_cut_and_asks_to_be_repeated(string code)
    {
        var lost = new PoolCallException(code, "The replica is gone.");
        caller.Script(StorageTargets.WriteOpen, new StorageWriteOpenResponse(Handle));
        caller.Script(StorageTargets.WriteChunk, lost);
        caller.Script(StorageTargets.ReadOpen, new StorageReadOpenResponse(true, Handle, 9, [1], false));
        caller.Script(StorageTargets.ReadNext, lost);
        caller.Script(StorageTargets.ListOpen, new StorageListResponse(Handle, ["a"], false));
        caller.Script(StorageTargets.ListNext, lost);
        caller.Script(StorageTargets.Close, new PoolEmpty(), new PoolEmpty(), new PoolEmpty());
        var storage = Storage();

        Func<Task>[] transfers =
        [
            () => storage.PutStreamAsync("k", new MemoryStream(new byte[1])),
            () => storage.GetBytesAsync("k"),
            async () => await storage.ListKeysAsync().ToListAsync(),
        ];

        foreach (var transfer in transfers)
        {
            (await transfer.Should().ThrowAsync<IOException>()).Which.Message.Should().EndWith("Repeat the transfer.");
        }
    }

    [Fact]
    public async Task An_upload_whose_end_was_not_confirmed_says_that_it_may_have_been_stored()
    {
        caller.Script(StorageTargets.WriteOpen, new StorageWriteOpenResponse(Handle));
        caller.Script(StorageTargets.WriteChunk, new PoolEmpty());
        caller.Script(StorageTargets.WriteCommit, new PoolCallException(PoolCallCodes.DeadlineExceeded, "No answer."));
        caller.Script(StorageTargets.Close, new PoolEmpty());

        var put = () => Storage().PutStreamAsync("k", new MemoryStream(new byte[1]));

        (await put.Should().ThrowAsync<IOException>()).Which.Message.Should().Be(PoolStorageFaults.UnconfirmedCommitMessage);
    }

    [Fact]
    public async Task A_transfer_is_refused_while_no_replica_is_live()
    {
        replicas.Next = null;

        await Assert.ThrowsAsync<ObjectStorageUnavailableException>(() => Storage().GetBytesAsync("k"));

        caller.Targets.Should().BeEmpty();
    }

    private sealed class SwitchableReplicas(string? first) : IHostReplicas
    {
        public string? Next { get; set; } = first;

        public bool Complete => true;

        public IReadOnlyList<LiveReplica> Live => For(Guid.Empty) is { } live ? [live] : [];

        public LiveReplica? For(Guid instanceId, LiveReplica? except = null) => Next is { } id ? Find(id) : null;

        public LiveReplica? Find(string replicaId) => new(replicaId, "incarnation", null, null!);

        public void Unreachable(LiveReplica replica)
        {
        }

        public Task ReadAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class SwitchingStream(byte[] content, Action read) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            read();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
