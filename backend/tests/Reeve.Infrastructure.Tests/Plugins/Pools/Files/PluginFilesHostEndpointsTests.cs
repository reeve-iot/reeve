using AwesomeAssertions;
using Microsoft.Extensions.Logging;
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
    public async Task A_digest_of_a_loaded_type_is_served_to_any_replica_even_when_no_offer_was_made_to_it()
    {
        var paths = new Paths();
        await using var rig = new FilesRig(paths: () => paths);
        rig.Write(Entry, "entry");
        paths.Of[FilesRig.TypeId] = rig.EntryPath;
        var digest = (await rig.Lists.OfAsync(rig.EntryPath, CancellationToken.None)).Digest;
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));

        var list = await FilesRig.ListAsync(pair, FilesRig.TypeId, digest);
        var chunk = await FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, Entry, 0);

        list.Files.Should().ContainSingle().Which.Path.Should().Be(Entry);
        chunk.End.Should().BeTrue();
    }

    [Fact]
    public async Task A_digest_that_is_not_the_build_the_replica_holds_of_the_type_is_not_served()
    {
        var paths = new Paths();
        await using var rig = new FilesRig(paths: () => paths);
        rig.Write(Entry, "entry");
        paths.Of[FilesRig.TypeId] = rig.EntryPath;
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));

        var list = () => FilesRig.ListAsync(pair, FilesRig.TypeId, new string('a', 64));
        var unloaded = () => FilesRig.ListAsync(pair, "unloaded.plugin", new string('a', 64));

        (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered);
        (await RefusalOf(unloaded)).Code.Should().Be(PluginFilesCodes.NotOffered);
    }

    [Fact]
    public async Task A_digest_is_not_served_to_a_pool_the_type_is_not_assigned_to()
    {
        var paths = new Paths();
        await using var rig = new FilesRig(paths: () => paths);
        rig.Write(Entry, "entry");
        paths.Of[FilesRig.TypeId] = rig.EntryPath;
        var digest = (await rig.Lists.OfAsync(rig.EntryPath, CancellationToken.None)).Digest;
        var other = FilesRig.ReplicaOf("another-pool");
        paths.Barred.Add(other.ReplicaId);
        var pair = await rig.ConnectAsync(other);

        var list = () => FilesRig.ListAsync(pair, FilesRig.TypeId, digest);

        (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered);
    }

    private sealed class Paths : IPooledTypePaths
    {
        public Dictionary<string, string> Of { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<PoolReplicaId> Barred { get; } = [];

        public string? PathOf(string pluginTypeId, PoolReplicaId asking) => Barred.Contains(asking) ? null : Of.GetValueOrDefault(pluginTypeId);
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
        File.WriteAllText(Path.Combine(rig.Root, "outside.txt"), "outside");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var pair = await rig.ConnectAsync(replica);
        var digest = await OfferAsync(rig, replica);
        var absolute = Path.Combine(rig.Directory, Entry);

        foreach (var path in new[] { "../outside.txt", "../x", absolute, "reeve-plugin.json", "acme.dll", "./Acme.dll", "Acme.dll/", "missing.dll" })
        {
            var read = () => FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, path, 0);
            var refusal = await RefusalOf(read);
            refusal.Code.Should().Be(PluginFilesCodes.NotOffered, path);
            refusal.Message.Should().NotContain(rig.Directory);
        }
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_logged_as_a_warning_with_its_full_path()
    {
        var logger = new RecordingLogger();
        await using var rig = new FilesRig(endpointLogger: logger);
        rig.Write(Entry, "entry");
        rig.Write(Other, "dependency");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var pair = await rig.ConnectAsync(replica);
        var digest = await OfferAsync(rig, replica);
        var full = Path.Combine(rig.Directory, "lib", "Dep.dll");
        File.Delete(full);

        await RefusalOf(() => FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, Other, 0));

        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(full));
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
        await rig.OffersDroppedAsync(first);

        rig.Offers.KeptFor(replica.ReplicaId).Should().Be(0);
        rig.Offers.Find(replica.ReplicaId, FilesRig.TypeId, digest).Should().BeNull();
    }

    [Fact]
    public async Task An_upper_case_digest_or_an_oversized_type_id_is_not_served_though_the_build_is_offered_under_it()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var replica = FilesRig.ReplicaOf(FilesRig.ExtraPool);
        var pair = await rig.ConnectAsync(replica);
        var oversized = new string('t', 513);
        var digest = await OfferAsync(rig, replica);
        await rig.Offers.ForAsync(replica, oversized, rig.EntryPath, CancellationToken.None);
        (await FilesRig.ListAsync(pair, FilesRig.TypeId, digest)).Files.Should().ContainSingle();
        rig.Offers.Find(replica.ReplicaId, oversized, digest).Should().NotBeNull();

        var cases = new (string TypeId, string Digest)[]
        {
            (FilesRig.TypeId, digest.ToUpperInvariant()),
            (oversized, digest),
        };

        foreach (var (typeId, asked) in cases)
        {
            var list = () => FilesRig.ListAsync(pair, typeId, asked);
            var read = () => FilesRig.ReadAsync(pair, typeId, asked, Entry, 0);
            (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered, $"{typeId.Length}/{asked}");
            (await RefusalOf(read)).Code.Should().Be(PluginFilesCodes.NotOffered, $"{typeId.Length}/{asked}");
        }
    }

    private sealed class RecordingLogger : ILogger<PluginFilesHostEndpoints>
    {
        private readonly object gate = new();
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (gate)
                {
                    return entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (gate)
            {
                entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
