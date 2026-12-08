using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Files;

public sealed class PluginFilesHostEndpointsTests
{
    private const string Entry = "Acme.dll";
    private const string Other = "lib/Dep.dll";

    private static async Task<string> OfferAsync(FilesRig rig, PoolReplica replica) =>
        (await rig.Offers.ForAsync(replica, FilesRig.TypeId, rig.EntryPath, CancellationToken.None)).FilesDigest!;

    private static async Task<PoolCallException> RefusalOf(Func<Task> call)
    {
        var refused = await call.Should().ThrowAsync<PoolCallException>();
        return refused.Which;
    }

    [Fact]
    public async Task An_offered_list_is_served_without_a_binding()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        rig.Write(Other, "dependency");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var pair = await rig.ConnectAsync(replica);
        var digest = await OfferAsync(rig, replica);

        var response = await FilesRig.ListAsync(pair, FilesRig.TypeId, digest);

        response.Files.Select(file => (file.Path, file.Size)).Should().Equal((Entry, 5L), (Other, 10L));
        response.Files.Should().OnlyContain(file => file.Sha256.Length == 64);
    }

    [Fact]
    public async Task A_digest_offered_to_another_replica_is_not_served()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var offeredTo = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var asking = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        await rig.ConnectAsync(offeredTo);
        var pair = await rig.ConnectAsync(asking);
        var digest = await OfferAsync(rig, offeredTo);

        var list = () => FilesRig.ListAsync(pair, FilesRig.TypeId, digest);
        var read = () => FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, Entry, 0);

        (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered);
        (await RefusalOf(read)).Code.Should().Be(PluginFilesCodes.NotOffered);
    }

    [Fact]
    public async Task A_digest_offered_for_another_type_is_not_served()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var pair = await rig.ConnectAsync(replica);
        var digest = await OfferAsync(rig, replica);

        var list = () => FilesRig.ListAsync(pair, "other.plugin", digest);
        var read = () => FilesRig.ReadAsync(pair, "other.plugin", digest, Entry, 0);

        (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered);
        (await RefusalOf(read)).Code.Should().Be(PluginFilesCodes.NotOffered);
        (await FilesRig.ListAsync(pair, FilesRig.TypeId.ToUpperInvariant(), digest)).Files.Should().ContainSingle();
    }

    [Fact]
    public async Task A_file_is_read_in_chunks_until_its_end()
    {
        await using var rig = new FilesRig();
        var content = new byte[(PluginFilesLimits.ChunkBytes * 5) / 2];
        Random.Shared.NextBytes(content);
        rig.Write(Entry, "entry");
        rig.Write("big.bin", content);
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var pair = await rig.ConnectAsync(replica);
        var digest = await OfferAsync(rig, replica);

        var received = new List<byte>();
        var chunks = new List<PluginFileChunk>();
        do
        {
            chunks.Add(await FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, "big.bin", received.Count));
            received.AddRange(chunks[^1].Data);
        }
        while (!chunks[^1].End);

        chunks.Should().HaveCount(3);
        chunks.Select(chunk => chunk.Data.Length).Should().Equal(PluginFilesLimits.ChunkBytes, PluginFilesLimits.ChunkBytes, PluginFilesLimits.ChunkBytes / 2);
        chunks.Take(2).Should().OnlyContain(chunk => !chunk.End);
        received.Should().Equal(content);
    }

    [Fact]
    public async Task A_path_that_is_not_in_the_list_is_not_served()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        rig.Write("reeve-plugin.json", "host-written");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(rig.Directory)!, "pool-file-offers-outside.txt"), "outside");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var pair = await rig.ConnectAsync(replica);
        var digest = await OfferAsync(rig, replica);
        var absolute = Path.Combine(rig.Directory, Entry);

        try
        {
            foreach (var path in new[] { "../pool-file-offers-outside.txt", "../x", absolute, "reeve-plugin.json", "acme.dll", "./Acme.dll", "Acme.dll/", "missing.dll" })
            {
                var read = () => FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, path, 0);
                var refusal = await RefusalOf(read);
                refusal.Code.Should().Be(PluginFilesCodes.NotOffered, path);
                refusal.Message.Should().NotContain(rig.Directory);
            }
        }
        finally
        {
            File.Delete(Path.Combine(Path.GetDirectoryName(rig.Directory)!, "pool-file-offers-outside.txt"));
        }
    }

    [Fact]
    public async Task An_offset_outside_the_file_is_not_served()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var pair = await rig.ConnectAsync(replica);
        var digest = await OfferAsync(rig, replica);

        foreach (var offset in new long[] { -1, 6, long.MaxValue })
        {
            var read = () => FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, Entry, offset);
            (await RefusalOf(read)).Code.Should().Be(PluginFilesCodes.NotOffered, offset.ToString());
        }

        var atEnd = await FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, Entry, 5);
        atEnd.Data.Should().BeEmpty();
        atEnd.End.Should().BeTrue();
    }

    [Fact]
    public async Task A_file_removed_after_the_offer_is_unreadable_and_the_text_holds_no_directory()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        rig.Write(Other, "dependency");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var pair = await rig.ConnectAsync(replica);
        var digest = await OfferAsync(rig, replica);
        File.Delete(Path.Combine(rig.Directory, "lib", "Dep.dll"));

        var read = () => FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, Other, 0);

        var refusal = await RefusalOf(read);
        refusal.Code.Should().Be(PluginFilesCodes.Unreadable);
        refusal.Message.Should().Contain(Other).And.NotContain(rig.Directory);
    }

    [Fact]
    public async Task The_offers_of_a_replica_are_gone_when_its_session_ended()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var first = await rig.ConnectAsync(replica);
        var digest = await OfferAsync(rig, replica);
        (await FilesRig.ListAsync(first, FilesRig.TypeId, digest)).Files.Should().ContainSingle();

        await first.StopAAsync();
        var second = await rig.ConnectAsync(replica);

        var list = () => FilesRig.ListAsync(second, FilesRig.TypeId, digest);
        (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered);
        rig.Offers.KeptFor(replica.ReplicaId).Should().Be(0);
        await OfferAsync(rig, replica);
        (await FilesRig.ListAsync(second, FilesRig.TypeId, digest)).Files.Should().ContainSingle();
    }

    [Fact]
    public async Task A_malformed_digest_or_an_oversized_name_is_refused_before_any_lookup()
    {
        var lists = new FailingLists();
        await using var rig = new FilesRig(lists);
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var pair = await rig.ConnectAsync(replica);
        var good = new string('a', 64);
        var cases = new (string TypeId, string Digest, string Path)[]
        {
            (FilesRig.TypeId, new string('a', 63), "a"),
            (FilesRig.TypeId, new string('a', 65), "a"),
            (FilesRig.TypeId, new string('A', 64), "a"),
            (FilesRig.TypeId, new string('g', 64), "a"),
            (FilesRig.TypeId, string.Empty, "a"),
            (string.Empty, good, "a"),
            (new string('t', 513), good, "a"),
            (FilesRig.TypeId, good, new string('p', PluginFilesLimits.MaxPathChars + 1)),
        };

        foreach (var (typeId, digest, path) in cases)
        {
            var list = () => FilesRig.ListAsync(pair, typeId, digest);
            var read = () => FilesRig.ReadAsync(pair, typeId, digest, path, 0);
            if (path.Length <= PluginFilesLimits.MaxPathChars)
            {
                (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered, $"{typeId.Length}/{digest}");
            }

            (await RefusalOf(read)).Code.Should().Be(PluginFilesCodes.NotOffered, $"{typeId.Length}/{digest}/{path.Length}");
        }

        lists.Calls.Should().Be(0);
    }

    private sealed class FailingLists : IPluginFileLists
    {
        public int Calls { get; private set; }

        public ValueTask<PluginFileList> OfAsync(string assemblyPath, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("No lookup may reach the lists.");
        }
    }
}
