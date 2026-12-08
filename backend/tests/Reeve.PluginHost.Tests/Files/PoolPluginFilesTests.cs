using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Files;

public sealed class PoolPluginFilesTests
{
    private const string TypeId = "pool-fixture";
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    public static TheoryData<string> RefusedPaths => new()
    {
        "../x",
        "/x",
        "a/../../x",
        "a/./x",
        "./x",
        "a\\b",
        "a//b",
        "a/",
        "",
        "a\nb",
        new string('a', 513),
    };

    [Fact]
    public async Task A_build_is_fetched_once_and_its_files_equal_the_backends()
    {
        await using var fixture = await Fixture.StartAsync();
        var big = RandomNumberGenerator.GetBytes((PluginFilesLimits.ChunkBytes * 2) + 17);
        var small = RandomNumberGenerator.GetBytes(40);
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", big), ("lib/dep.dll", small), ("empty.bin", []));

        var first = await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        var second = await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        first.Check();

        second.Should().BeSameAs(first);
        fixture.Rig.Files.ListCalls.Should().Be(1);
        fixture.Rig.Files.ReadCalls.Should().Be(5);
        (await File.ReadAllBytesAsync(first.PathOf("plugin.dll"))).Should().Equal(big);
        (await File.ReadAllBytesAsync(first.PathOf("lib/dep.dll"))).Should().Equal(small);
        new FileInfo(first.PathOf("empty.bin")).Length.Should().Be(0);
        first.PathOf("plugin.dll").Should().StartWith(fixture.Directory.Path);
        Directory.EnumerateDirectories(fixture.Directory.Path).Should().ContainSingle().Which.Should().NotEndWith(".partial");
    }

    [Fact]
    public async Task Sixteen_concurrent_first_uses_fetch_once()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rig.Files.BeforeRead = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callers = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(async () =>
            {
                await start.Task;
                return await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None);
            }))
            .ToList();

        start.SetResult();
        await entered.Task.WaitAsync(HangGuard);
        release.SetResult();
        var builds = await Task.WhenAll(callers).WaitAsync(HangGuard);

        fixture.Rig.Files.ListCalls.Should().Be(1);
        builds.Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_end_the_fetch_and_the_next_caller_finds_the_build()
    {
        await using var fixture = await Fixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(100);
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", content));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rig.Files.BeforeRead = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        using var giveUp = new CancellationTokenSource();
        var first = fixture.Files.EnsureAsync(TypeId, Digest, giveUp.Token).AsTask();
        await entered.Task.WaitAsync(HangGuard);

        await giveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first).WaitAsync(HangGuard);
        release.SetResult();
        var second = await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        fixture.Rig.Files.ListCalls.Should().Be(1);
        (await File.ReadAllBytesAsync(second.PathOf("plugin.dll"))).Should().Equal(content);
    }

    [Fact]
    public async Task A_failed_fetch_leaves_no_directory_and_the_next_caller_fetches_again()
    {
        await using var fixture = await Fixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(100);
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", content), ("lib/dep.dll", content));
        fixture.Rig.Files.ReadFailure = new PoolCallException(PluginFilesCodes.Unreadable, "The file 'lib/dep.dll' of the plugin build cannot be read.");

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain(PluginFilesCodes.Unreadable).And.Contain("lib/dep.dll");
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
        fixture.Rig.Files.ReadFailure = null;

        var build = await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        fixture.Rig.Files.ListCalls.Should().Be(2);
        (await File.ReadAllBytesAsync(build.PathOf("lib/dep.dll"))).Should().Equal(content);
    }

    [Fact]
    public async Task A_file_that_differs_from_its_listed_hash_fails_the_fetch_and_nothing_is_loadable()
    {
        await using var fixture = await Fixture.StartAsync();
        var listed = RandomNumberGenerator.GetBytes(100);
        var served = RandomNumberGenerator.GetBytes(100);
        fixture.Rig.Files.Offer(TypeId, Digest, [ScriptedPluginFiles.EntryOf("plugin.dll", listed)], ("plugin.dll", served));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("plugin.dll");
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task A_file_longer_than_its_listed_size_fails_the_fetch()
    {
        await using var fixture = await Fixture.StartAsync();
        var served = RandomNumberGenerator.GetBytes(100);
        fixture.Rig.Files.Offer(TypeId, Digest, [new PluginFileEntry("plugin.dll", 40, ScriptedPluginFiles.EntryOf("plugin.dll", served).Sha256)], ("plugin.dll", served));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("plugin.dll");
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task A_file_shorter_than_its_listed_size_fails_the_fetch()
    {
        await using var fixture = await Fixture.StartAsync();
        var served = RandomNumberGenerator.GetBytes(40);
        fixture.Rig.Files.Offer(TypeId, Digest, [new PluginFileEntry("plugin.dll", 100, ScriptedPluginFiles.EntryOf("plugin.dll", served).Sha256)], ("plugin.dll", served));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("plugin.dll");
    }

    [Fact]
    public async Task An_empty_chunk_that_is_not_the_end_fails_the_fetch()
    {
        await using var fixture = await Fixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(100);
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", content));
        fixture.Rig.Files.ReadOverride = _ => new PluginFileChunk([], false);

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        fixture.Rig.Files.ReadCalls.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(RefusedPaths))]
    public async Task A_listed_path_that_leaves_the_directory_is_refused(string path)
    {
        await using var fixture = await Fixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(10);
        fixture.Rig.Files.Offer(TypeId, Digest, [ScriptedPluginFiles.EntryOf(path, content)], (path, content));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        if (path.Length > 0)
        {
            failure.Message.Should().NotContain(path);
        }

        fixture.Rig.Files.ReadCalls.Should().Be(0);
        Directory.EnumerateFiles(fixture.Root.Root, "*", SearchOption.AllDirectories).Should().BeEmpty();
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task A_list_that_names_a_path_twice_is_refused()
    {
        await using var fixture = await Fixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(10);
        fixture.Rig.Files.Offer(TypeId, Digest, [ScriptedPluginFiles.EntryOf("a.dll", content), ScriptedPluginFiles.EntryOf("a.dll", content)], ("a.dll", content));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("a.dll");
        fixture.Rig.Files.ReadCalls.Should().Be(0);
    }

    [Fact]
    public async Task An_empty_list_is_refused()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, Array.Empty<PluginFileEntry>());

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task A_negative_size_is_refused()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, [new PluginFileEntry("a.dll", -1, new string('0', 64))], ("a.dll", []));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        fixture.Rig.Files.ReadCalls.Should().Be(0);
    }

    [Fact]
    public async Task The_session_s_end_ends_the_fetch_and_every_waiting_caller_fails()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rig.Files.BeforeRead = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        var callers = Enumerable.Range(0, 3)
            .Select(_ => FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None)))
            .ToList();
        await entered.Task.WaitAsync(HangGuard);

        fixture.Rig.Pair.TimeB.Advance(TimeSpan.FromSeconds(60));
        var failures = await Task.WhenAll(callers).WaitAsync(HangGuard);

        failures.Should().OnlyContain(failure => failure.Code == PluginCallCodes.FilesUnavailable);
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task Disposing_the_files_ends_a_fetch_that_waits_for_a_read_and_its_callers_fail()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rig.Files.BeforeRead = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var caller = FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));
        await entered.Task.WaitAsync(HangGuard);

        await fixture.Files.DisposeAsync().AsTask().WaitAsync(HangGuard);
        release.SetResult();

        (await caller.WaitAsync(HangGuard)).Code.Should().Be(PluginCallCodes.FilesUnavailable);
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task A_changed_file_fails_the_check_and_the_text_names_the_file_and_the_restart()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", RandomNumberGenerator.GetBytes(100)), ("lib/dep.dll", RandomNumberGenerator.GetBytes(30)));
        var build = await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        await File.WriteAllBytesAsync(build.PathOf("lib/dep.dll"), RandomNumberGenerator.GetBytes(30));

        var failure = Record.Exception(build.Check);

        failure.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure!.Message.Should().Contain("lib/dep.dll").And.Contain("Restart the pool to fetch its files again.");
        failure.Message.Should().NotContain(fixture.Root.Root);
    }

    [Fact]
    public async Task A_missing_file_fails_the_check()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var build = await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        File.Delete(build.PathOf("plugin.dll"));

        var failure = Record.Exception(build.Check);

        failure.Should().BeOfType<PoolCallException>().Which.Message.Should().Contain("plugin.dll").And.Contain("Restart the pool");
    }

    [Fact]
    public async Task A_file_of_another_size_fails_the_check()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var build = await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        await File.AppendAllTextAsync(build.PathOf("plugin.dll"), "more");

        var failure = Record.Exception(build.Check);

        failure.Should().BeOfType<PoolCallException>().Which.Message.Should().Contain("plugin.dll").And.Contain("Restart the pool");
    }

    [Fact]
    public async Task A_file_added_to_the_directory_fails_the_check()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", RandomNumberGenerator.GetBytes(100)), ("lib/dep.dll", RandomNumberGenerator.GetBytes(30)));
        var build = await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        var directory = Path.GetDirectoryName(build.PathOf("plugin.dll"))!;
        await File.WriteAllTextAsync(Path.Combine(directory, "lib", ".added.dll"), "added");

        var failure = Record.Exception(build.Check);

        failure.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure!.Message.Should().Contain("lib/.added.dll").And.Contain("Restart the pool to fetch its files again.");
    }

    [Fact]
    public async Task A_path_that_is_not_listed_is_refused_by_the_build()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var build = await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        var failure = Record.Exception(() => build.PathOf("../plugin.dll"));

        failure.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure!.Message.Should().NotContain("../plugin.dll");
    }

    [Fact]
    public async Task A_pool_without_a_directory_fails_the_call()
    {
        await using var rig = await PoolRig.StartAsync();
        await using var files = new PoolPluginFiles(null, rig.Caller, rig.HostTime, rig.Logs.CreateLogger<PoolPluginFiles>());

        var failure = await FailureOf(() => files.EnsureAsync(TypeId, Digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("no directory");
        rig.Files.ListCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_fetched_build_is_logged_once_at_information_with_its_type_files_bytes_and_the_name_of_its_directory()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", RandomNumberGenerator.GetBytes(100)), ("lib/dep.dll", RandomNumberGenerator.GetBytes(30)));

        await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        var line = fixture.Lines().Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Information);
        line.Message.Should().Contain($"'{TypeId}'").And.Contain("2 files").And.Contain("130 bytes");
        line.Message.Should().Contain(Path.GetFileName(Directory.EnumerateDirectories(fixture.Directory.Path).Single()));
        line.Message.Should().NotContain(fixture.Root.Root);
    }

    [Fact]
    public async Task A_failed_fetch_and_a_failed_check_are_logged_at_warning_and_no_line_names_a_directory_of_either_side()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Rig.Files.Offer(TypeId, Digest, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        fixture.Rig.Files.ListFailure = new PoolCallException(PluginFilesCodes.NotOffered, "The plugin build is not offered to this pool.");
        await FailureOf(() => fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None));
        fixture.Rig.Files.ListFailure = null;
        var build = await fixture.Files.EnsureAsync(TypeId, Digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        await File.WriteAllTextAsync(build.PathOf("plugin.dll"), "changed");
        Record.Exception(build.Check).Should().BeOfType<PoolCallException>();

        var lines = fixture.Lines();

        lines.Select(line => line.Level).Should().Equal(LogLevel.Warning, LogLevel.Information, LogLevel.Warning);
        lines[0].Message.Should().Contain($"'{TypeId}'").And.Contain(PluginFilesCodes.NotOffered);
        lines[2].Message.Should().Contain($"'{TypeId}'").And.Contain("plugin.dll");
        lines.Should().NotContain(line => line.Message.Contains(fixture.Root.Root, StringComparison.Ordinal));
    }

    private static async Task<PoolCallException> FailureOf(Func<ValueTask<FetchedBuild>> call)
    {
        try
        {
            await call().AsTask().WaitAsync(HangGuard);
        }
        catch (PoolCallException exception)
        {
            return exception;
        }

        throw new Xunit.Sdk.XunitException("The call was expected to fail and it did not.");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(FilesTestDirectory root, PoolFileDirectory directory, PoolRig rig)
        {
            Root = root;
            Directory = directory;
            Rig = rig;
            Files = new PoolPluginFiles(directory, rig.Caller, rig.HostTime, rig.Logs.CreateLogger<PoolPluginFiles>());
        }

        public FilesTestDirectory Root { get; }

        public PoolFileDirectory Directory { get; }

        public PoolRig Rig { get; }

        public PoolPluginFiles Files { get; }

        public static async Task<Fixture> StartAsync()
        {
            var root = new FilesTestDirectory();
            var directory = PoolFileDirectory.Resolve("garage", root.Root);
            directory.Prepare();
            return new Fixture(root, directory, await PoolRig.StartAsync());
        }

        public IReadOnlyList<RecordingLoggerFactory.Entry> Lines() =>
            Rig.Logs.Entries.Where(entry => entry.Category == typeof(PoolPluginFiles).FullName).ToList();

        public async ValueTask DisposeAsync()
        {
            await Files.DisposeAsync();
            await Rig.DisposeAsync();
            Root.Dispose();
        }
    }
}
