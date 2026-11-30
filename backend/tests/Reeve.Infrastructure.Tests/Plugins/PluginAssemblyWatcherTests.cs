using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginAssemblyWatcherTests : IDisposable
{

    private readonly string tempDir;

    public PluginAssemblyWatcherTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"PluginWatcherTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private string WriteFile(string fileName, byte[] content)
    {
        var path = Path.Combine(tempDir, fileName);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static IOptions<PluginsOptions> MakeOptions(int intervalSeconds)
        => Options.Create(new PluginsOptions { AssemblyWatch = new AssemblyWatchOptions { IntervalSeconds = intervalSeconds } });

    [Fact]
    public async Task Watcher_detects_change_when_DLL_is_replaced_on_disk()
    {
        var dllPath = WriteFile("plugin.dll", new byte[] { 0x01, 0x02, 0x03, 0x04 });

        var loadedSha = await PluginAssemblyWatcher.ComputeSha256Async(dllPath, CancellationToken.None);
        loadedSha.Should().NotBeNull("loaded SHA should be computed successfully");

        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(new[] { dllPath });
        manager.GetLoadedAssemblySha(dllPath).Returns(loadedSha);

        var changeStore = new PluginAssemblyChangeStore();

        var watcher = new PluginAssemblyWatcher(
            manager,
            changeStore,
            MakeOptions(300),
            Substitute.For<ILogger<PluginAssemblyWatcher>>());

        File.WriteAllBytes(dllPath, new byte[] { 0xAA, 0xBB, 0xCC, 0xDD });
        await watcher.RunWatchTickAsync(CancellationToken.None);

        var pendingSha = changeStore.GetPendingSha(dllPath);
        pendingSha.Should().NotBeNull("pending SHA should be recorded after DLL changes on disk");
        pendingSha.Should().NotBe(loadedSha, "pending SHA must differ from the originally loaded SHA");
    }

    [Fact]
    public async Task Watcher_clears_pending_sha_when_DLL_matches_loaded_hash()
    {
        var content = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        var dllPath = WriteFile("plugin_match.dll", content);
        var sha = await PluginAssemblyWatcher.ComputeSha256Async(dllPath, CancellationToken.None);

        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(new[] { dllPath });
        manager.GetLoadedAssemblySha(dllPath).Returns(sha);

        var changeStore = new PluginAssemblyChangeStore();
        changeStore.SetPendingSha(dllPath, "stale-sha");

        var watcher = new PluginAssemblyWatcher(
            manager,
            changeStore,
            MakeOptions(300),
            Substitute.For<ILogger<PluginAssemblyWatcher>>());

        await watcher.RunWatchTickAsync(CancellationToken.None);

        changeStore.GetPendingSha(dllPath).Should().BeNull(
            "pending SHA entry should be cleared when the on-disk DLL matches the loaded SHA");
    }

    [Fact]
    public async Task Watcher_skips_path_when_loaded_sha_is_not_tracked()
    {
        var dllPath = WriteFile("untracked.dll", new byte[] { 0x55, 0x66 });

        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(new[] { dllPath });
        manager.GetLoadedAssemblySha(dllPath).Returns((string?)null);

        var changeStore = new PluginAssemblyChangeStore();
        var watcher = new PluginAssemblyWatcher(
            manager,
            changeStore,
            MakeOptions(300),
            Substitute.For<ILogger<PluginAssemblyWatcher>>());

        await watcher.RunWatchTickAsync(CancellationToken.None);

        changeStore.GetPendingSha(dllPath).Should().BeNull(
            "watcher must not set a pending SHA when the loaded SHA is unknown");
    }

    [Fact]
    public async Task Watcher_logs_warning_and_clamps_interval_when_configured_below_minimum()
    {
        var logger = Substitute.For<ILogger<PluginAssemblyWatcher>>();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(Array.Empty<string>());

        var changeStore = new PluginAssemblyChangeStore();

        var watcher = new PluginAssemblyWatcher(
            manager,
            changeStore,
            MakeOptions(intervalSeconds: 5),
            logger);

        await watcher.StartAsync(CancellationToken.None);
        await watcher.StopAsync(CancellationToken.None);

        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(9)]
    public async Task Watcher_clamps_any_value_below_10_to_10_with_warning(int configuredSeconds)
    {
        var logger = Substitute.For<ILogger<PluginAssemblyWatcher>>();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(Array.Empty<string>());

        var watcher = new PluginAssemblyWatcher(
            manager,
            new PluginAssemblyChangeStore(),
            MakeOptions(configuredSeconds),
            logger);

        await watcher.StartAsync(CancellationToken.None);
        await watcher.StopAsync(CancellationToken.None);

        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task Watcher_does_not_log_warning_when_interval_is_exactly_minimum()
    {
        var logger = Substitute.For<ILogger<PluginAssemblyWatcher>>();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(Array.Empty<string>());

        var watcher = new PluginAssemblyWatcher(
            manager,
            new PluginAssemblyChangeStore(),
            MakeOptions(intervalSeconds: 10),
            logger);

        await watcher.StartAsync(CancellationToken.None);
        await watcher.StopAsync(CancellationToken.None);

        logger.DidNotReceive().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task Watcher_reads_each_distinct_DLL_path_only_once_per_tick()
    {
        var dllPath = WriteFile("shared.dll", new byte[] { 0xCA, 0xFE, 0xBA, 0xBE });
        var loadedSha = await PluginAssemblyWatcher.ComputeSha256Async(dllPath, CancellationToken.None);

        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(new[] { dllPath });
        manager.GetLoadedAssemblySha(dllPath).Returns(loadedSha);

        var changeStore = new PluginAssemblyChangeStore();

        var watcher = new PluginAssemblyWatcher(
            manager,
            changeStore,
            MakeOptions(300),
            Substitute.For<ILogger<PluginAssemblyWatcher>>());

        await watcher.RunWatchTickAsync(CancellationToken.None);
        await watcher.RunWatchTickAsync(CancellationToken.None);

        manager.Received(2).GetLoadedAssemblyPaths();
        manager.Received(2).GetLoadedAssemblySha(dllPath);
    }

    [Fact]
    public async Task Watcher_processes_multiple_distinct_DLL_paths_independently()
    {
        var dll1 = WriteFile("plugin1.dll", new byte[] { 0x01 });
        var dll2 = WriteFile("plugin2.dll", new byte[] { 0x02 });

        var sha1 = await PluginAssemblyWatcher.ComputeSha256Async(dll1, CancellationToken.None);
        var sha2 = await PluginAssemblyWatcher.ComputeSha256Async(dll2, CancellationToken.None);

        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(new[] { dll1, dll2 });
        manager.GetLoadedAssemblySha(dll1).Returns(sha1);
        manager.GetLoadedAssemblySha(dll2).Returns(sha2);

        var changeStore = new PluginAssemblyChangeStore();

        var watcher = new PluginAssemblyWatcher(
            manager,
            changeStore,
            MakeOptions(300),
            Substitute.For<ILogger<PluginAssemblyWatcher>>());

        File.WriteAllBytes(dll2, new byte[] { 0xFF, 0xFF });
        await watcher.RunWatchTickAsync(CancellationToken.None);

        changeStore.GetPendingSha(dll1).Should().BeNull("dll1 has not changed");
        changeStore.GetPendingSha(dll2).Should().NotBeNull("dll2 content changed");
    }
    private static readonly DateTime FixedStamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private async Task<(PluginAssemblyWatcher Watcher, PluginAssemblyChangeStore Store, string Path, AdvanceableClock Clock)>
        LoadedDllAsync(string name)
    {
        var path = WriteFile(name, new byte[] { 1, 2, 3, 4 });
        File.SetLastWriteTimeUtc(path, FixedStamp);
        var loadedSha = await PluginAssemblyWatcher.ComputeSha256Async(path, CancellationToken.None);
        var loaded = new[] { path };
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(_ => loaded);
        manager.GetLoadedAssemblySha(path).Returns(loadedSha);
        var store = new PluginAssemblyChangeStore();
        var clock = new AdvanceableClock(DateTimeOffset.UnixEpoch);
        var watcher = new PluginAssemblyWatcher(
            manager, store, MakeOptions(300), Substitute.For<ILogger<PluginAssemblyWatcher>>())
        {
            Time = clock,
        };
        return (watcher, store, path, clock);
    }

    [Fact]
    public async Task A_settled_DLL_whose_length_and_timestamp_held_is_not_hashed_again_until_the_full_rehash()
    {
        var (watcher, store, path, clock) = await LoadedDllAsync("steady.dll");
        await watcher.RunWatchTickAsync(CancellationToken.None);
        await watcher.RunWatchTickAsync(CancellationToken.None);

        File.WriteAllBytes(path, new byte[] { 9, 9, 9, 9 });
        File.SetLastWriteTimeUtc(path, FixedStamp);
        await watcher.RunWatchTickAsync(CancellationToken.None);
        store.GetPendingSha(path).Should().BeNull("an unchanged stamp is answered from the remembered digest");

        clock.Advance(watcher.FullRehashInterval + TimeSpan.FromSeconds(1));
        await watcher.RunWatchTickAsync(CancellationToken.None);
        store.GetPendingSha(path).Should().NotBeNull("the slow full re-hash catches an in-place replacement");
    }

    [Fact]
    public async Task A_settled_DLL_that_changes_length_or_timestamp_is_hashed_and_reported_on_the_next_tick()
    {
        var (watcher, store, path, _) = await LoadedDllAsync("moved.dll");
        await watcher.RunWatchTickAsync(CancellationToken.None);
        await watcher.RunWatchTickAsync(CancellationToken.None);

        File.WriteAllBytes(path, new byte[] { 9, 9, 9, 9 });
        File.SetLastWriteTimeUtc(path, FixedStamp.AddMinutes(1));
        await watcher.RunWatchTickAsync(CancellationToken.None);

        store.GetPendingSha(path).Should().NotBeNull();
    }

    [Fact]
    public async Task A_DLL_changed_without_moving_its_stamp_after_the_first_hash_is_seen_on_the_second_tick()
    {
        var (watcher, store, path, _) = await LoadedDllAsync("coarse.dll");
        await watcher.RunWatchTickAsync(CancellationToken.None);

        File.WriteAllBytes(path, new byte[] { 9, 9, 9, 9 });
        File.SetLastWriteTimeUtc(path, FixedStamp);
        await watcher.RunWatchTickAsync(CancellationToken.None);

        store.GetPendingSha(path).Should().NotBeNull();
    }

    [Fact]
    public async Task A_reload_after_a_same_stamp_replacement_does_not_flag_the_old_digest_as_pending()
    {
        var path = WriteFile("reloaded.dll", new byte[] { 1, 2, 3, 4 });
        File.SetLastWriteTimeUtc(path, FixedStamp);
        var oldSha = await PluginAssemblyWatcher.ComputeSha256Async(path, CancellationToken.None);
        var loadedSha = oldSha;
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(new[] { path });
        manager.GetLoadedAssemblySha(path).Returns(_ => loadedSha);
        var store = new PluginAssemblyChangeStore();
        var watcher = new PluginAssemblyWatcher(
            manager, store, MakeOptions(300), Substitute.For<ILogger<PluginAssemblyWatcher>>())
        {
            Time = new AdvanceableClock(DateTimeOffset.UnixEpoch),
        };
        await watcher.RunWatchTickAsync(CancellationToken.None);
        await watcher.RunWatchTickAsync(CancellationToken.None);

        File.WriteAllBytes(path, new byte[] { 9, 9, 9, 9 });
        File.SetLastWriteTimeUtc(path, FixedStamp);
        loadedSha = await PluginAssemblyWatcher.ComputeSha256Async(path, CancellationToken.None);
        await watcher.RunWatchTickAsync(CancellationToken.None);

        store.GetPendingSha(path).Should().BeNull("the content on disk is exactly what is loaded now");
    }

    [Fact]
    public async Task A_DLL_that_left_the_loaded_set_is_hashed_afresh_when_it_comes_back()
    {
        var path = WriteFile("returns.dll", new byte[] { 1, 2, 3, 4 });
        File.SetLastWriteTimeUtc(path, FixedStamp);
        var loadedSha = await PluginAssemblyWatcher.ComputeSha256Async(path, CancellationToken.None);
        var present = true;
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedAssemblyPaths().Returns(_ => present ? new[] { path } : Array.Empty<string>());
        manager.GetLoadedAssemblySha(path).Returns(loadedSha);
        var store = new PluginAssemblyChangeStore();
        var watcher = new PluginAssemblyWatcher(
            manager, store, MakeOptions(300), Substitute.For<ILogger<PluginAssemblyWatcher>>())
        {
            Time = new AdvanceableClock(DateTimeOffset.UnixEpoch),
        };
        await watcher.RunWatchTickAsync(CancellationToken.None);
        await watcher.RunWatchTickAsync(CancellationToken.None);

        present = false;
        await watcher.RunWatchTickAsync(CancellationToken.None);
        File.WriteAllBytes(path, new byte[] { 9, 9, 9, 9 });
        File.SetLastWriteTimeUtc(path, FixedStamp);
        present = true;
        await watcher.RunWatchTickAsync(CancellationToken.None);

        store.GetPendingSha(path).Should().NotBeNull("nothing remembered about a path survives its leaving the loaded set");
    }
}
