using System.Runtime.Versioning;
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
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", big), ("lib/dep.dll", small), ("empty.bin", []));

        var first = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        var second = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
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
    public async Task A_second_digest_of_one_type_is_fetched_into_its_own_directory_and_the_first_build_still_passes_its_check()
    {
        await using var fixture = await Fixture.StartAsync();
        var oldEntry = RandomNumberGenerator.GetBytes(100);
        var newEntry = RandomNumberGenerator.GetBytes(120);
        var dependency = RandomNumberGenerator.GetBytes(40);
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", oldEntry), ("lib/dep.dll", dependency));
        var updatedDigest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", newEntry), ("lib/dep.dll", dependency));
        var first = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        var second = await fixture.Files.EnsureAsync(TypeId, updatedDigest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        second.Should().NotBeSameAs(first);
        fixture.Rig.Files.ListCalls.Should().Be(2);
        Directory.EnumerateDirectories(fixture.Directory.Path).Should().HaveCount(2);
        first.PathOf("plugin.dll").Should().NotBe(second.PathOf("plugin.dll"));
        first.Check();
        second.Check();
        (await File.ReadAllBytesAsync(first.PathOf("plugin.dll"))).Should().Equal(oldEntry);
        (await File.ReadAllBytesAsync(second.PathOf("plugin.dll"))).Should().Equal(newEntry);
        (await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard)).Should().BeSameAs(first);
    }

    [Fact]
    public async Task Sixteen_concurrent_first_uses_fetch_once()
    {
        await using var fixture = await Fixture.StartAsync();
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var allCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rig.Files.BeforeRead = async (_, cancellationToken) =>
        {
            await allCalled.Task.WaitAsync(cancellationToken);
        };

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var callers = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(async () =>
            {
                await start.Task;
                var pending = fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None);
                pending.IsCompleted.Should().BeFalse("the shared fetch is still blocked");
                if (Interlocked.Increment(ref entered) == 16)
                {
                    allCalled.SetResult();
                }

                return await pending;
            }))
            .ToList();

        start.SetResult();
        await allCalled.Task.WaitAsync(HangGuard);
        var builds = await Task.WhenAll(callers).WaitAsync(HangGuard);

        fixture.Rig.Files.ListCalls.Should().Be(1);
        builds.Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task A_failure_that_is_not_a_pool_failure_is_refused_as_unavailable_and_the_next_caller_fetches_again()
    {
        var probe = new CallerProbe();
        await using var fixture = await Fixture.StartAsync(caller => new WrappedCaller(caller, probe));
        var content = RandomNumberGenerator.GetBytes(100);
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", content));
        var cause = new InvalidOperationException("the write failed");
        probe.Failure = cause;

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.InnerException.Should().BeSameAs(cause);
        failure.Message.Should().Contain("the fetch failed (InvalidOperationException)").And.NotContain("write its copy");
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
        probe.Failure = null;

        var build = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        (await File.ReadAllBytesAsync(build.PathOf("plugin.dll"))).Should().Equal(content);
        await fixture.Files.DisposeAsync().AsTask().WaitAsync(HangGuard);
    }

    [Fact]
    public async Task The_shared_fetch_does_not_hold_the_execution_context_of_the_caller_that_started_it()
    {
        var probe = new CallerProbe();
        await using var fixture = await Fixture.StartAsync(caller => new WrappedCaller(caller, probe));
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        probe.Marker.Value = "first caller";

        await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        probe.Seen.Should().NotBeEmpty().And.OnlyContain(value => value == null);
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_end_the_fetch_and_the_next_caller_finds_the_build()
    {
        await using var fixture = await Fixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(100);
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", content));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rig.Files.BeforeRead = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        using var giveUp = new CancellationTokenSource();
        var first = fixture.Files.EnsureAsync(TypeId, digest, giveUp.Token).AsTask();
        await entered.Task.WaitAsync(HangGuard);

        await giveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first).WaitAsync(HangGuard);
        release.SetResult();
        var second = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        fixture.Rig.Files.ListCalls.Should().Be(1);
        (await File.ReadAllBytesAsync(second.PathOf("plugin.dll"))).Should().Equal(content);
    }

    [Fact]
    public async Task A_failed_fetch_leaves_no_directory_and_the_next_caller_fetches_again()
    {
        await using var fixture = await Fixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(100);
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", content), ("lib/dep.dll", content));
        fixture.Rig.Files.ReadFailure = new PoolCallException(PluginFilesCodes.Unreadable, "The file 'lib/dep.dll' of the plugin build cannot be read.");

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain(PluginFilesCodes.Unreadable).And.Contain("lib/dep.dll");
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
        fixture.Rig.Files.ReadFailure = null;

        var build = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        fixture.Rig.Files.ListCalls.Should().Be(2);
        (await File.ReadAllBytesAsync(build.PathOf("lib/dep.dll"))).Should().Equal(content);
    }

    [Fact]
    public async Task A_copy_that_cannot_be_written_to_the_directory_fails_with_the_text_of_the_directory_and_the_warning_carries_the_exception()
    {
        await using var fixture = await Fixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(100);
        var digest = fixture.Rig.Files.Offer(TypeId, ("lib", content), ("lib/dep.dll", content));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("REEVE_POOL_FILES_DIR").And.Contain("free space").And.Contain("A restart of the pool empties");
        failure.Message.Should().NotContain("could not be fetched").And.NotContain(fixture.Root.Root);
        var warning = fixture.Lines().Should().ContainSingle(line => line.Level == LogLevel.Warning).Subject;
        warning.Exception.Should().BeAssignableTo<IOException>();
        warning.Message.Should().NotContain(fixture.Root.Root);
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task A_file_that_differs_from_its_listed_hash_fails_the_fetch_and_nothing_is_loadable()
    {
        await using var fixture = await Fixture.StartAsync();
        var listed = RandomNumberGenerator.GetBytes(100);
        var served = RandomNumberGenerator.GetBytes(100);
        var digest = fixture.Rig.Files.Offer(TypeId, [ScriptedPluginFiles.EntryOf("plugin.dll", listed)], ("plugin.dll", served));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("plugin.dll");
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task A_list_that_is_not_the_build_the_spec_names_is_refused_before_any_file_is_read()
    {
        await using var fixture = await Fixture.StartAsync();
        var named = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var served = fixture.Rig.Files.Offer("served", ("plugin.dll", RandomNumberGenerator.GetBytes(100)), ("lib/dep.dll", RandomNumberGenerator.GetBytes(30)));
        fixture.Rig.Files.ServeInstead(TypeId, named, "served", served);

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, named, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain($"'{TypeId}'").And.Contain("do not make the digest");
        fixture.Rig.Files.ReadCalls.Should().Be(0);
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task A_list_that_is_not_in_the_order_of_a_build_listing_is_refused()
    {
        await using var fixture = await Fixture.StartAsync();
        var first = ScriptedPluginFiles.EntryOf("a.dll", [1]);
        var second = ScriptedPluginFiles.EntryOf("b.dll", [2]);
        var digest = fixture.Rig.Files.Offer(TypeId, [second, first], ("a.dll", [1]), ("b.dll", [2]));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("not the listing of a build");
        fixture.Rig.Files.ReadCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_file_longer_than_its_listed_size_fails_the_fetch()
    {
        await using var fixture = await Fixture.StartAsync();
        var served = RandomNumberGenerator.GetBytes(100);
        var digest = fixture.Rig.Files.Offer(TypeId, [new PluginFileEntry("plugin.dll", 40, ScriptedPluginFiles.EntryOf("plugin.dll", served).Sha256)], ("plugin.dll", served));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("plugin.dll");
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task A_file_shorter_than_its_listed_size_fails_the_fetch()
    {
        await using var fixture = await Fixture.StartAsync();
        var served = RandomNumberGenerator.GetBytes(40);
        var digest = fixture.Rig.Files.Offer(TypeId, [new PluginFileEntry("plugin.dll", 100, ScriptedPluginFiles.EntryOf("plugin.dll", served).Sha256)], ("plugin.dll", served));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("plugin.dll");
    }

    [Fact]
    public async Task An_empty_chunk_that_is_not_the_end_fails_the_fetch()
    {
        await using var fixture = await Fixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(100);
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", content));
        fixture.Rig.Files.ReadOverride = _ => new PluginFileChunk([], false);

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        fixture.Rig.Files.ReadCalls.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(RefusedPaths))]
    public async Task A_listed_path_that_leaves_the_directory_is_refused(string path)
    {
        await using var fixture = await Fixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(10);
        var digest = fixture.Rig.Files.Offer(TypeId, [ScriptedPluginFiles.EntryOf(path, content)], (path, content));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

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
        var digest = fixture.Rig.Files.Offer(TypeId, [ScriptedPluginFiles.EntryOf("a.dll", content), ScriptedPluginFiles.EntryOf("a.dll", content)], ("a.dll", content));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("a.dll");
        fixture.Rig.Files.ReadCalls.Should().Be(0);
    }

    [Fact]
    public async Task An_empty_list_is_refused()
    {
        await using var fixture = await Fixture.StartAsync();
        var digest = fixture.Rig.Files.Offer(TypeId, Array.Empty<PluginFileEntry>());

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        Directory.EnumerateFileSystemEntries(fixture.Directory.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task A_negative_size_is_refused()
    {
        await using var fixture = await Fixture.StartAsync();
        var digest = fixture.Rig.Files.Offer(TypeId, [new PluginFileEntry("a.dll", -1, new string('0', 64))], ("a.dll", []));

        var failure = await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        fixture.Rig.Files.ReadCalls.Should().Be(0);
    }

    [Fact]
    public async Task The_session_s_end_ends_the_fetch_and_every_waiting_caller_fails()
    {
        await using var fixture = await Fixture.StartAsync();
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rig.Files.BeforeRead = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        var callers = Enumerable.Range(0, 3)
            .Select(_ => FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None)))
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
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rig.Files.BeforeRead = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var caller = FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));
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
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)), ("lib/dep.dll", RandomNumberGenerator.GetBytes(30)));
        var build = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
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
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var build = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        File.Delete(build.PathOf("plugin.dll"));

        var failure = Record.Exception(build.Check);

        failure.Should().BeOfType<PoolCallException>().Which.Message.Should().Contain("plugin.dll").And.Contain("Restart the pool");
    }

    [Fact]
    public async Task A_file_of_another_size_fails_the_check()
    {
        await using var fixture = await Fixture.StartAsync();
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var build = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        await File.AppendAllTextAsync(build.PathOf("plugin.dll"), "more");

        var failure = Record.Exception(build.Check);

        failure.Should().BeOfType<PoolCallException>().Which.Message.Should().Contain("plugin.dll").And.Contain("Restart the pool");
    }

    [Fact]
    public async Task A_file_added_to_the_directory_fails_the_check()
    {
        await using var fixture = await Fixture.StartAsync();
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)), ("lib/dep.dll", RandomNumberGenerator.GetBytes(30)));
        var build = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        var directory = Path.GetDirectoryName(build.PathOf("plugin.dll"))!;
        await File.WriteAllTextAsync(Path.Combine(directory, "lib", ".added.dll"), "added");

        var failure = Record.Exception(build.Check);

        failure.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure!.Message.Should().Contain("'lib/.added.dll'")
            .And.Contain("is not one of the plugin's files")
            .And.Contain("runs a plugin only from the files of its build")
            .And.Contain("If the plugin writes beside its assembly, use a release that does not")
            .And.Contain("A restart of the pool fetches a clean copy.");
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_directory_of_the_copy_that_cannot_be_read_fails_the_check_with_the_restart_text()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "an unreadable directory is made with POSIX modes");
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "a privileged process reads any directory");
        await using var fixture = await Fixture.StartAsync();
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var build = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        var hidden = Path.Combine(Path.GetDirectoryName(build.PathOf("plugin.dll"))!, "hidden");
        Directory.CreateDirectory(hidden);
        File.SetUnixFileMode(hidden, UnixFileMode.None);

        Exception? failure;
        try
        {
            failure = Record.Exception(build.Check);
        }
        finally
        {
            File.SetUnixFileMode(hidden, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var refused = failure.Should().BeOfType<PoolCallException>().Subject;
        refused.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        refused.Message.Should().Contain($"'{TypeId}'").And.Contain("Restart the pool").And.NotContain(fixture.Root.Root);
    }

    [Fact]
    public async Task A_path_that_is_not_listed_is_refused_by_the_build()
    {
        await using var fixture = await Fixture.StartAsync();
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        var build = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        var failure = Record.Exception(() => build.PathOf("../plugin.dll"));

        failure.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure!.Message.Should().NotContain("../plugin.dll");
    }

    [Fact]
    public async Task A_fetched_build_is_logged_once_at_information_with_its_type_files_bytes_and_the_name_of_its_directory()
    {
        await using var fixture = await Fixture.StartAsync();
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)), ("lib/dep.dll", RandomNumberGenerator.GetBytes(30)));

        await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);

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
        var digest = fixture.Rig.Files.Offer(TypeId, ("plugin.dll", RandomNumberGenerator.GetBytes(100)));
        fixture.Rig.Files.ListFailure = new PoolCallException(PluginFilesCodes.NotOffered, "The plugin build is not one this replica serves to this pool.");
        await FailureOf(() => fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None));
        fixture.Rig.Files.ListFailure = null;
        var build = await fixture.Files.EnsureAsync(TypeId, digest, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        await File.WriteAllTextAsync(build.PathOf("plugin.dll"), "changed");
        Record.Exception(build.Check).Should().BeOfType<PoolCallException>();

        var lines = fixture.Lines();

        lines.Select(line => line.Level).Should().Equal(LogLevel.Warning, LogLevel.Information, LogLevel.Warning);
        lines[0].Message.Should().Contain($"'{TypeId}'").And.Contain(PluginFilesCodes.NotOffered);
        lines[2].Message.Should().Contain($"'{TypeId}'").And.Contain("plugin.dll");
        lines.Should().NotContain(line => line.Message.Contains(fixture.Root.Root, StringComparison.Ordinal));
    }

    private sealed class CallerProbe
    {
        private readonly List<string?> seen = [];

        public AsyncLocal<string?> Marker { get; } = new();

        public Exception? Failure { get; set; }

        public IReadOnlyList<string?> Seen
        {
            get
            {
                lock (seen)
                {
                    return seen.ToList();
                }
            }
        }

        public void Record()
        {
            lock (seen)
            {
                seen.Add(Marker.Value);
            }
        }
    }

    private sealed class WrappedCaller(IPoolCaller inner, CallerProbe probe) : IPoolCaller
    {
        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> requestInfo,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            probe.Record();
            if (target == PluginFilesTargets.Read && probe.Failure is { } failure)
            {
                return Task.FromException<TResponse>(failure);
            }

            return inner.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken);
        }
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
        private Fixture(FilesTestDirectory root, PoolFileDirectory directory, PoolRig rig, Func<IPoolCaller, IPoolCaller>? wrap)
        {
            Root = root;
            Directory = directory;
            Rig = rig;
            Files = new PoolPluginFiles(directory, wrap is null ? rig.Caller : wrap(rig.Caller), rig.HostTime, rig.Logs.CreateLogger<PoolPluginFiles>());
        }

        public FilesTestDirectory Root { get; }

        public PoolFileDirectory Directory { get; }

        public PoolRig Rig { get; }

        public PoolPluginFiles Files { get; }

        public static async Task<Fixture> StartAsync(Func<IPoolCaller, IPoolCaller>? wrap = null)
        {
            var root = new FilesTestDirectory();
            var directory = PoolFileDirectory.Resolve("garage", root.Root);
            directory.Prepare();
            return new Fixture(root, directory, await PoolRig.StartAsync(), wrap);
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
