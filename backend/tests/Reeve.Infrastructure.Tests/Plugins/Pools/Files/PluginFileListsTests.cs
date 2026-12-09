using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Files;

public sealed class PluginFileListsTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly string directory = Directory.CreateTempSubdirectory("plugin-file-lists-").FullName;
    private readonly CapturingLogger logger = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(string relativePath, string content)
    {
        var path = Path.Combine(directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static string PathOfLength(int length)
    {
        const int directories = 4;
        var prefix = string.Concat(Enumerable.Repeat(new string('p', 100) + "/", directories));
        return prefix + new string('f', length - prefix.Length);
    }

    private static string Sha256(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private PluginFileLists Lists(CountingHasher? hasher = null) =>
        new(logger, (path, token) => (hasher ?? new CountingHasher()).ComputeAsync(path, token));

    [Fact]
    public async Task The_list_names_every_file_of_the_build_with_its_size_and_hash_and_its_digest_is_the_build_digest()
    {
        var entry = Write("Acme.dll", "entry");
        Write("lib/Dep.dll", "dependency");
        Write("reeve-plugin.json", "manifest");

        var list = await Lists().OfAsync(entry, CancellationToken.None);

        list.EntryPath.Should().Be("Acme.dll");
        list.Files.Select(file => (file.Path, file.Size, file.Sha256)).Should().Equal(
            ("Acme.dll", 5L, Sha256("entry")),
            ("lib/Dep.dll", 10L, Sha256("dependency")));
        list.Files.Select(file => file.FullPath).Should().OnlyContain(path => path.StartsWith(directory, StringComparison.Ordinal));
        list.Digest.Should().Be(PluginBuildDigest.Compute(directory, "Acme.dll").Digest);
    }

    [Fact]
    public async Task A_second_use_hashes_no_file_again()
    {
        var entry = Write("Acme.dll", "entry");
        Write("Dep.dll", "dependency");
        var hasher = new CountingHasher();
        var lists = Lists(hasher);
        var first = await lists.OfAsync(entry, CancellationToken.None);

        var second = await lists.OfAsync(entry, CancellationToken.None);

        hasher.Count.Should().Be(2);
        second.Digest.Should().Be(first.Digest);
    }

    [Fact]
    public async Task A_changed_file_is_hashed_again_and_changes_the_digest()
    {
        var entry = Write("Acme.dll", "entry");
        var dependency = Write("Dep.dll", "dependency");
        var hasher = new CountingHasher();
        var lists = Lists(hasher);
        var first = await lists.OfAsync(entry, CancellationToken.None);

        File.WriteAllText(dependency, "dependency, longer");
        var second = await lists.OfAsync(entry, CancellationToken.None);

        hasher.Count.Should().Be(3);
        second.Digest.Should().NotBe(first.Digest);
        second.Files.Single(file => file.Path == "Dep.dll").Sha256.Should().Be(Sha256("dependency, longer"));
    }

    [Fact]
    public async Task A_file_rewritten_to_the_same_length_with_another_write_time_is_hashed_again()
    {
        var entry = Write("Acme.dll", "entry");
        var dependency = Write("Dep.dll", "aaaa");
        var firstWrite = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(dependency, firstWrite);
        var hasher = new CountingHasher();
        var lists = Lists(hasher);
        var first = await lists.OfAsync(entry, CancellationToken.None);

        File.WriteAllText(dependency, "bbbb");
        File.SetLastWriteTimeUtc(dependency, firstWrite.AddSeconds(1));
        var second = await lists.OfAsync(entry, CancellationToken.None);

        hasher.Count.Should().Be(3);
        second.Digest.Should().NotBe(first.Digest);
        second.Files.Single(file => file.Path == "Dep.dll").Sha256.Should().Be(Sha256("bbbb"));
    }

    [Fact]
    public async Task The_entry_is_hashed_once_for_the_list_and_the_assembly_hash_that_share_one_cache()
    {
        var entry = Write("Acme.dll", "entry");
        Write("Dep.dll", "dependency");
        var computed = 0;
        var cache = new PluginFileHashCache((path, _) =>
        {
            Interlocked.Increment(ref computed);
            return Task.FromResult(Sha256(Path.GetFileName(path)));
        });
        var lists = new PluginFileLists(logger, cache);
        var assemblies = new PluginAssemblyHashes(NullLogger<PluginAssemblyHashes>.Instance, cache);

        var listed = await lists.OfAsync(entry, CancellationToken.None);
        var assembly = await assemblies.OfAsync(entry, CancellationToken.None);

        computed.Should().Be(2);
        assembly.Should().Be(Sha256("Acme.dll"));
        listed.Files.Single(file => file.Path == "Acme.dll").Sha256.Should().Be(assembly);
    }

    [Fact]
    public async Task An_entry_in_a_framework_directory_lists_that_directory_only()
    {
        Write("reeve-plugin.json", "manifest");
        Write("net10.0/Acme.dll", "ten");
        Write("net10.0/Dep.dll", "dependency");
        Write("net11.0/Acme.dll", "eleven");

        var list = await Lists().OfAsync(Path.Combine(directory, "net10.0", "Acme.dll"), CancellationToken.None);

        list.Files.Select(file => file.Path).Should().Equal("Acme.dll", "Dep.dll");
        list.EntryPath.Should().Be("Acme.dll");
        list.Digest.Should().Be(PluginBuildDigest.Compute(Path.Combine(directory, "net10.0"), "Acme.dll").Digest);
    }

    [Fact]
    public async Task A_build_whose_list_is_larger_than_the_bound_is_refused_and_the_text_names_the_bound()
    {
        var entry = Write("Acme.dll", "entry");
        var name = new string('n', 200);
        for (var index = 0; index < PluginFilesLimits.MaxListBytes / 280 + 100; index++)
            Write($"{name}{index:D6}.bin", "x");

        var act = async () => await Lists().OfAsync(entry, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginFilesUnreadableException>()).Which;
        thrown.Message.Should().Contain(PluginFilesLimits.MaxListBytes.ToString());
        thrown.Message.Should().NotContain(directory);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(directory);
    }

    [Fact]
    public async Task A_path_of_the_bound_is_listed_and_one_character_longer_is_refused()
    {
        var entry = Write("Acme.dll", "entry");
        var atBound = PathOfLength(PluginFilesLimits.MaxPathChars);
        Write(atBound, "x");

        var listed = await Lists().OfAsync(entry, CancellationToken.None);

        listed.Files.Select(file => file.Path).Should().Contain(atBound);

        Write(PathOfLength(PluginFilesLimits.MaxPathChars + 1), "x");
        var act = async () => await Lists().OfAsync(entry, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginFilesUnreadableException>()).Which;
        thrown.Message.Should().Contain(PluginFilesLimits.MaxPathChars.ToString());
        thrown.Message.Should().NotContain(directory);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(directory);
    }

    [Fact]
    public async Task A_build_without_its_entry_is_refused_by_the_entry_name_and_the_log_names_the_directory()
    {
        Write("Dep.dll", "dependency");

        var act = async () => await Lists().OfAsync(Path.Combine(directory, "Acme.dll"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginFilesUnreadableException>()).Which;
        thrown.Message.Should().Contain("Acme.dll");
        thrown.Message.Should().NotContain(directory);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(directory);
    }

    [Fact]
    public async Task A_build_directory_that_cannot_be_enumerated_is_refused_without_the_directory_in_the_text()
    {
        var missing = Path.Combine(directory, "gone", "Acme.dll");

        var act = async () => await Lists().OfAsync(missing, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginFilesUnreadableException>()).Which;
        thrown.Message.Should().NotContain(directory);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(Path.Combine(directory, "gone"));
    }

    [Fact]
    public async Task A_build_holding_a_link_is_refused_and_the_text_names_the_link_by_its_path_in_the_build()
    {
        var entry = Write("Acme.dll", "entry");
        File.CreateSymbolicLink(Path.Combine(directory, "Alias.dll"), entry);

        var act = async () => await Lists().OfAsync(entry, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginFilesUnreadableException>()).Which;
        thrown.Message.Should().Contain("Alias.dll");
        thrown.Message.Should().NotContain(directory);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(directory);
    }

    [Fact]
    public async Task A_build_that_holds_its_entry_alone_is_listed_as_that_one_file_with_the_digest_the_package_computes()
    {
        var entry = Write("Acme.dll", "entry");
        Write("reeve-plugin.json", "manifest");
        Write(".artifact-sha256", "marker");

        var list = await Lists().OfAsync(entry, CancellationToken.None);

        var package = PluginBuildDigest.Compute(directory, "Acme.dll");
        package.EntryOnly.Should().BeTrue();
        list.Files.Select(file => file.Path).Should().Equal("Acme.dll");
        list.Files.Should().HaveCount(package.FileCount);
        list.Digest.Should().Be(package.Digest);
    }

    [Theory]
    [InlineData("back\\slash.dll")]
    [InlineData("line\nfeed.dll")]
    [InlineData("carriage\rreturn.dll")]
    public async Task A_path_the_package_cannot_list_unambiguously_is_refused_as_a_build_that_cannot_be_listed(string name)
    {
        var entry = Write("Acme.dll", "entry");
        File.WriteAllText(Path.Combine(directory, name), "x");

        var act = async () => await Lists().OfAsync(entry, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginFilesUnreadableException>()).Which;
        thrown.Message.Should().Contain("cannot be listed unambiguously");
        thrown.Message.Should().NotContain(directory);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(directory);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_refused_by_its_path_in_the_build_and_the_text_holds_no_directory()
    {
        var entry = Write("Acme.dll", "entry");
        var unreadable = Write("lib/Locked.dll", "locked");
        var lists = new PluginFileLists(logger, (path, _) => path == unreadable
            ? throw new IOException($"Access to '{path}' is denied.")
            : Task.FromResult(Sha256("entry")));

        var act = async () => await lists.OfAsync(entry, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginFilesUnreadableException>()).Which;
        thrown.Message.Should().Contain("lib/Locked.dll");
        thrown.Message.Should().NotContain(directory);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(unreadable);
    }

    [Fact]
    public async Task Two_concurrent_first_uses_answer_the_same_list()
    {
        var entry = Write("Acme.dll", "entry");
        Write("Dep.dll", "dependency");
        var lists = Lists();

        var answers = await Task.WhenAll(
            Task.Run(async () => await lists.OfAsync(entry, CancellationToken.None)),
            Task.Run(async () => await lists.OfAsync(entry, CancellationToken.None))).WaitAsync(HangGuard);

        answers[1].Digest.Should().Be(answers[0].Digest);
        answers[1].Files.Should().Equal(answers[0].Files);
    }

    private sealed class CountingHasher
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public async Task<string> ComputeAsync(string path, CancellationToken token)
        {
            Interlocked.Increment(ref count);
            return Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, token))).ToLowerInvariant();
        }
    }

    private sealed class CapturingLogger : ILogger<PluginFileLists>
    {
        private readonly ConcurrentQueue<string> warnings = new();

        public IReadOnlyCollection<string> Warnings => warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                warnings.Enqueue(formatter(state, exception));
        }
    }
}
