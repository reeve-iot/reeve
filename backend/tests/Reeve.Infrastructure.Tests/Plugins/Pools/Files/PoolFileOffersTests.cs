using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Files;

public sealed class PoolFileOffersTests
{
    [Fact]
    public async Task The_default_pool_is_told_the_path_and_no_digest_and_nothing_is_listed()
    {
        var lists = new CountingLists();
        await using var rig = new FilesRig(lists);
        var replica = FilesRig.ReplicaOf(PoolIds.Default);

        var offer = await rig.Offers.ForAsync(replica, FilesRig.TypeId, rig.EntryPath, CancellationToken.None);

        offer.Should().Be(new PoolFileOffer(rig.EntryPath, null));
        lists.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_pool_that_connects_from_outside_is_told_the_entry_within_the_build_and_the_digest()
    {
        await using var rig = new FilesRig();
        rig.Write("Acme.dll", "entry");
        rig.Write("lib/Dep.dll", "dependency");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        await rig.ConnectAsync(replica);

        var offer = await rig.Offers.ForAsync(replica, FilesRig.TypeId, rig.EntryPath, CancellationToken.None);

        var list = await rig.Lists.OfAsync(rig.EntryPath, CancellationToken.None);
        offer.AssemblyPath.Should().Be("Acme.dll");
        offer.FilesDigest.Should().Be(list.Digest).And.MatchRegex("^[0-9a-f]{64}$");
        rig.Offers.Find(replica.ReplicaId, FilesRig.TypeId, list.Digest).Should().NotBeNull();
        rig.Offers.Find(replica.ReplicaId, "other.plugin", list.Digest).Should().BeNull();
    }

    [Fact]
    public async Task The_default_pool_that_connects_is_told_the_entry_within_the_build_and_the_digest()
    {
        await using var rig = new FilesRig(launches: TestPoolLaunches.None());
        rig.Write("Acme.dll", "entry");
        rig.Write("lib/Dep.dll", "dependency");
        var replica = FilesRig.ReplicaOf(PoolIds.Default);
        await rig.ConnectAsync(replica);

        var offer = await rig.Offers.ForAsync(replica, FilesRig.TypeId, rig.EntryPath, CancellationToken.None);

        var list = await rig.Lists.OfAsync(rig.EntryPath, CancellationToken.None);
        offer.AssemblyPath.Should().Be("Acme.dll");
        offer.FilesDigest.Should().Be(list.Digest).And.MatchRegex("^[0-9a-f]{64}$");
        rig.Offers.Find(replica.ReplicaId, FilesRig.TypeId, list.Digest).Should().NotBeNull();
    }

    [Fact]
    public async Task A_changed_build_is_offered_under_a_new_digest()
    {
        await using var rig = new FilesRig();
        rig.Write("Acme.dll", "entry");
        rig.Write("lib/Dep.dll", "dependency");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        await rig.ConnectAsync(replica);
        var first = await rig.Offers.ForAsync(replica, FilesRig.TypeId, rig.EntryPath, CancellationToken.None);

        rig.Write("lib/Dep.dll", "dependency, rebuilt");
        var second = await rig.Offers.ForAsync(replica, FilesRig.TypeId, rig.EntryPath, CancellationToken.None);

        second.FilesDigest.Should().NotBe(first.FilesDigest);
        rig.Offers.Find(replica.ReplicaId, FilesRig.TypeId, first.FilesDigest!).Should().NotBeNull();
        rig.Offers.Find(replica.ReplicaId, FilesRig.TypeId, second.FilesDigest!).Should().NotBeNull();
    }

    [Fact]
    public async Task An_offer_that_completes_after_the_session_ended_keeps_nothing_and_so_does_an_offer_made_after_it()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new FilesRig();
        var lists = new GatedLists(rig.Lists, started, gate.Task);
        var offers = new PoolFileOffers(lists, TestPoolLaunches.Child(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PoolFileOffers>.Instance);
        var endpoints = new PluginFilesHostEndpoints(offers, Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginFilesHostEndpoints>.Instance);
        rig.Write("Acme.dll", "entry");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var (pair, dropped) = await FilesRig.StartSessionAsync(endpoints, replica);
        await using var ownedPair = pair;

        var pending = offers.ForAsync(replica, FilesRig.TypeId, rig.EntryPath, CancellationToken.None).AsTask();
        await started.Task.WaitAsync(FilesRig.Guard);
        await pair.StopAAsync();
        await dropped.WaitAsync(FilesRig.Guard);
        gate.SetResult();
        var late = await pending.WaitAsync(FilesRig.Guard);
        var after = await offers.ForAsync(replica, FilesRig.TypeId, rig.EntryPath, CancellationToken.None).AsTask().WaitAsync(FilesRig.Guard);

        offers.KeptFor(replica.ReplicaId).Should().Be(0);
        offers.Find(replica.ReplicaId, FilesRig.TypeId, late.FilesDigest!).Should().BeNull();
        offers.Find(replica.ReplicaId, FilesRig.TypeId, after.FilesDigest!).Should().BeNull();
    }

    [Fact]
    public async Task The_late_end_of_an_old_session_of_a_replica_keeps_the_offers_of_its_new_session()
    {
        await using var rig = new FilesRig();
        rig.Write("Acme.dll", "entry");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var oldSession = rig.Offers.Begin(replica.ReplicaId);
        var newSession = rig.Offers.Begin(replica.ReplicaId);
        await rig.Offers.ForAsync(replica, FilesRig.TypeId, rig.EntryPath, CancellationToken.None);

        oldSession.Dispose();

        rig.Offers.KeptFor(replica.ReplicaId).Should().Be(1);
        newSession.Dispose();
        rig.Offers.KeptFor(replica.ReplicaId).Should().Be(0);
    }

    private sealed class CountingLists : IPluginFileLists
    {
        public int Calls { get; private set; }

        public ValueTask<PluginFileList> OfAsync(string assemblyPath, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("The default pool must not list.");
        }
    }

    private sealed class GatedLists(IPluginFileLists inner, TaskCompletionSource started, Task gate) : IPluginFileLists
    {
        public async ValueTask<PluginFileList> OfAsync(string assemblyPath, CancellationToken cancellationToken)
        {
            var list = await inner.OfAsync(assemblyPath, cancellationToken);
            started.TrySetResult();
            await gate.WaitAsync(cancellationToken);
            return list;
        }
    }
}
