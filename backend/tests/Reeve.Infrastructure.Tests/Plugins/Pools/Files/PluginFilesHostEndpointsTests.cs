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

    private static async Task<PoolCallException> RefusalOf(Func<Task> call)
    {
        var refused = await call.Should().ThrowAsync<PoolCallException>();
        return refused.Which;
    }

    [Fact]
    public async Task The_list_of_the_build_a_pool_names_by_digest_is_served_with_no_offer_and_no_binding()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        rig.Write(Other, "dependency");
        var digest = await rig.DigestAsync();
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));

        var response = await FilesRig.ListAsync(pair, FilesRig.TypeId, digest);

        response.Files.Select(file => (file.Path, file.Size)).Should().Equal((Entry, 5L), (Other, 10L));
        response.Files.Should().OnlyContain(file => file.Sha256.Length == 64);
    }

    [Fact]
    public async Task Every_replica_of_the_pool_serves_the_same_digest_whichever_session_asked_before()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var digest = await rig.DigestAsync();
        var first = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        var second = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));

        var fromFirst = await FilesRig.ListAsync(first, FilesRig.TypeId, digest);
        var fromSecond = await FilesRig.ReadAsync(second, FilesRig.TypeId, digest, Entry, 0);

        fromFirst.Files.Should().ContainSingle().Which.Path.Should().Be(Entry);
        fromSecond.Data.Should().Equal("entry"u8.ToArray());
    }

    [Fact]
    public async Task A_digest_that_is_not_the_build_the_replica_holds_of_the_type_is_not_served()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));

        var list = () => FilesRig.ListAsync(pair, FilesRig.TypeId, new string('a', 64));
        var read = () => FilesRig.ReadAsync(pair, FilesRig.TypeId, new string('a', 64), Entry, 0);
        var unloaded = () => FilesRig.ListAsync(pair, "unloaded.plugin", new string('a', 64));

        (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered);
        (await RefusalOf(read)).Code.Should().Be(PluginFilesCodes.NotOffered);
        (await RefusalOf(unloaded)).Code.Should().Be(PluginFilesCodes.NotOffered);
    }

    [Fact]
    public async Task A_changed_build_is_served_under_its_new_digest_and_the_old_digest_is_refused()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        rig.Write(Other, "dependency");
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        var before = await rig.DigestAsync();
        (await FilesRig.ListAsync(pair, FilesRig.TypeId, before)).Files.Should().HaveCount(2);

        rig.Write(Other, "dependency, rebuilt");
        var after = await rig.DigestAsync();
        var served = await FilesRig.ListAsync(pair, FilesRig.TypeId, after);
        var stale = () => FilesRig.ListAsync(pair, FilesRig.TypeId, before);

        after.Should().NotBe(before);
        served.Files.Single(file => file.Path == Other).Size.Should().Be("dependency, rebuilt".Length);
        (await RefusalOf(stale)).Code.Should().Be(PluginFilesCodes.NotOffered);
    }

    [Fact]
    public async Task A_digest_is_not_served_to_a_pool_the_type_is_not_assigned_to()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var digest = await rig.DigestAsync();
        var other = FilesRig.ReplicaOf("another-pool");
        rig.Served.Barred.Add(other);
        var pair = await rig.ConnectAsync(other);

        var list = () => FilesRig.ListAsync(pair, FilesRig.TypeId, digest);

        (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered);
    }

    [Fact]
    public async Task A_digest_of_one_type_is_not_served_under_another_type()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var digest = await rig.DigestAsync();
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));

        var list = () => FilesRig.ListAsync(pair, "other.plugin", digest);
        var read = () => FilesRig.ReadAsync(pair, "other.plugin", digest, Entry, 0);

        (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered);
        (await RefusalOf(read)).Code.Should().Be(PluginFilesCodes.NotOffered);
        (await FilesRig.ListAsync(pair, FilesRig.TypeId.ToUpperInvariant(), digest)).Files.Should().ContainSingle();
    }

    [Fact]
    public async Task The_digest_of_the_second_build_a_type_has_is_served_from_the_lists_kept_and_the_reads_list_nothing_again()
    {
        var counting = new CountingLists(new PluginFileLists(Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginFileLists>.Instance, new PluginFileHashCache()));
        await using var rig = new FilesRig(lists: counting);
        rig.Write(Entry, "entry");
        var secondEntry = Path.Combine(rig.Root, "second", Entry);
        Directory.CreateDirectory(Path.GetDirectoryName(secondEntry)!);
        File.WriteAllText(secondEntry, "second entry");
        rig.Served.Add(FilesRig.TypeId, secondEntry);
        var second = (await counting.OfAsync(secondEntry, CancellationToken.None)).Digest;
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        await FilesRig.ListAsync(pair, FilesRig.TypeId, second);
        var listed = counting.Calls;

        await FilesRig.ReadAsync(pair, FilesRig.TypeId, second, Entry, 0);
        await FilesRig.ReadAsync(pair, FilesRig.TypeId, second, Entry, 0);

        counting.Calls.Should().Be(listed);
    }

    [Fact]
    public async Task A_build_the_type_no_longer_has_is_not_served_though_its_list_was_kept()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var digest = await rig.DigestAsync();
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        (await FilesRig.ListAsync(pair, FilesRig.TypeId, digest)).Files.Should().ContainSingle();
        var other = Path.Combine(rig.Root, "other", Entry);
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "other entry");
        rig.Served.Of[FilesRig.TypeId].Clear();
        rig.Served.Add(FilesRig.TypeId, other);

        var list = () => FilesRig.ListAsync(pair, FilesRig.TypeId, digest);

        (await RefusalOf(list)).Code.Should().Be(PluginFilesCodes.NotOffered);
    }

    [Fact]
    public async Task A_replica_without_the_files_serves_the_installed_build_to_the_pool_the_type_is_assigned_to()
    {
        await using var stored = new StoredBuild();
        await using var rig = new FilesRig(lists: stored.Lists, builds: stored.Builds);
        rig.Served.Installed[FilesRig.TypeId] = stored.Artifact;
        var digest = (await stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None)).Files.Digest;
        var owner = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        var other = FilesRig.ReplicaOf("another-pool");
        rig.Served.Barred.Add(other);
        var barred = await rig.ConnectAsync(other);

        var listed = await FilesRig.ListAsync(owner, FilesRig.TypeId, digest);
        var read = await FilesRig.ReadAsync(owner, FilesRig.TypeId, digest, StoredBuild.Entry, 0);

        listed.Files.Select(file => file.Path).Should().Equal(StoredBuild.Entry, StoredBuild.Dependency);
        read.Data.Should().Equal(stored.EntryBytes);
        (await RefusalOf(() => FilesRig.ListAsync(barred, FilesRig.TypeId, digest))).Code.Should().Be(PluginFilesCodes.NotOffered);
    }

    [Fact]
    public async Task An_installed_build_with_another_digest_than_the_pool_asked_for_is_not_served()
    {
        await using var stored = new StoredBuild();
        await using var rig = new FilesRig(lists: stored.Lists, builds: stored.Builds);
        rig.Write(Entry, "entry");
        rig.Served.Installed[FilesRig.TypeId] = stored.Artifact;
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));

        (await RefusalOf(() => FilesRig.ListAsync(pair, FilesRig.TypeId, new string('a', 64)))).Code.Should().Be(PluginFilesCodes.NotOffered);
    }

    [Fact]
    public async Task A_replica_whose_own_build_is_another_one_serves_the_installed_build_the_pool_asked_for()
    {
        await using var stored = new StoredBuild();
        await using var rig = new FilesRig(lists: stored.Lists, builds: stored.Builds);
        rig.Write(Entry, "another build");
        rig.Served.Installed[FilesRig.TypeId] = stored.Artifact;
        var digest = (await stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None)).Files.Digest;
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));

        var listed = await FilesRig.ListAsync(pair, FilesRig.TypeId, digest);

        listed.Files.Select(file => file.Path).Should().Equal(StoredBuild.Entry, StoredBuild.Dependency);
    }

    [Fact]
    public async Task An_installed_build_no_source_has_is_unreadable_and_the_pool_is_told_to_install_it_again()
    {
        await using var stored = new StoredBuild();
        await using var rig = new FilesRig(lists: stored.Lists, builds: stored.Builds);
        rig.Served.Installed[FilesRig.TypeId] = stored.Artifact;
        await stored.Store.DeleteAsync(stored.Artifact.ArtifactSha256);
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));

        var refusal = await RefusalOf(() => FilesRig.ListAsync(pair, FilesRig.TypeId, new string('a', 64)));

        refusal.Code.Should().Be(PluginFilesCodes.Unreadable);
        refusal.Message.Should().Contain(StoredBuild.TypeId).And.Contain("Install the plugin again");
    }

    [Fact]
    public async Task A_served_list_is_logged_once_at_information_with_the_type_the_files_and_the_digest()
    {
        var logger = new RecordingLogger();
        await using var rig = new FilesRig(endpointLogger: logger);
        rig.Write(Entry, "entry");
        rig.Write(Other, "dependency");
        var digest = await rig.DigestAsync();
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));

        await FilesRig.ListAsync(pair, FilesRig.TypeId, digest);
        await FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, Entry, 0);

        var line = logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Information).Subject;
        line.Message.Should().Contain($"'{FilesRig.TypeId}'").And.Contain("2 files").And.Contain("15 bytes").And.Contain(digest).And.NotContain(rig.Directory);
    }

    [Fact]
    public async Task A_file_is_read_in_chunks_until_its_end()
    {
        await using var rig = new FilesRig();
        var content = new byte[(PluginFilesLimits.ChunkBytes * 5) / 2];
        Random.Shared.NextBytes(content);
        rig.Write(Entry, "entry");
        rig.Write("big.bin", content);
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        var digest = await rig.DigestAsync();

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
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        var digest = await rig.DigestAsync();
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
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        var digest = await rig.DigestAsync();
        var full = Path.Combine(rig.Directory, "lib", "Dep.dll");
        await FilesRig.ListAsync(pair, FilesRig.TypeId, digest);
        File.Delete(full);

        await RefusalOf(() => FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, Other, 0));

        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(full));
    }

    [Fact]
    public async Task An_offset_outside_the_file_is_not_served()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        var digest = await rig.DigestAsync();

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
    public async Task A_file_removed_after_the_digest_was_computed_is_unreadable_and_the_text_holds_no_directory()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        rig.Write(Other, "dependency");
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        var digest = await rig.DigestAsync();
        await FilesRig.ListAsync(pair, FilesRig.TypeId, digest);
        File.Delete(Path.Combine(rig.Directory, "lib", "Dep.dll"));

        var read = () => FilesRig.ReadAsync(pair, FilesRig.TypeId, digest, Other, 0);

        var refusal = await RefusalOf(read);
        refusal.Code.Should().Be(PluginFilesCodes.Unreadable);
        refusal.Message.Should().Contain(Other).And.NotContain(rig.Directory);
    }

    [Fact]
    public async Task An_upper_case_digest_or_an_oversized_type_id_is_not_served_though_the_type_is_loaded_under_it()
    {
        await using var rig = new FilesRig();
        rig.Write(Entry, "entry");
        var pair = await rig.ConnectAsync(FilesRig.ReplicaOf(FilesRig.ExtraPool));
        var oversized = new string('t', 513);
        var digest = await rig.DigestAsync();
        rig.Served.Add(oversized, rig.EntryPath);
        (await FilesRig.ListAsync(pair, FilesRig.TypeId, digest)).Files.Should().ContainSingle();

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

    private sealed class CountingLists(IPluginFileLists inner) : IPluginFileLists
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public ValueTask<PluginFileList> OfAsync(string assemblyPath, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return inner.OfAsync(assemblyPath, cancellationToken);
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
