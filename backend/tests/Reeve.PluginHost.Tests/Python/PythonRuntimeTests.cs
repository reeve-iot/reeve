using System.Runtime.Versioning;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Python;
using Reeve.PluginHost.Tests.Files;
using Xunit;

namespace Reeve.PluginHost.Tests.Python;

public sealed class PythonRuntimeTests : IDisposable
{
    private const string Mirror = "http://mirror.test:8080/files/python";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FilesTestDirectory directory = new();
    private readonly PythonTestArchive archive = new();
    private readonly ObservedTimeProvider clock = new();
    private readonly RecordingLoggerFactory logs = new();

    public void Dispose() => directory.Dispose();

    [Fact]
    public async Task The_archive_is_unpacked_once_and_leaves_only_the_installation()
    {
        await using var python = Runtime();

        var installed = await python.InstallationAsync();
        var again = await python.InstallationAsync();
        var afterRestart = await InstalledAsync();

        (await File.ReadAllTextAsync(Path.Combine(installed.Home, "bin", "python3"))).Should().Be("interpreter");
        again.Should().Be(installed);
        afterRestart.Should().Be(installed);
        archive.Downloads.Should().Equal("3.14.11");
        OnDisk().Should().Equal(installed.Home);
    }

    [Theory]
    [InlineData("3.12", "3.12.16")]
    [InlineData("3.13", "3.13.18")]
    [InlineData("3.14", "3.14.11")]
    [InlineData("recommended", "3.14.11")]
    [InlineData("latest", "3.15.3")]
    public async Task Each_choice_installs_its_newest_patch_and_no_preview(string choice, string version)
    {
        archive.Published = ["3.9.25", "3.12.16", "3.13.18", "3.14.9", "3.14.11", "3.15.3", "3.16.0a3"];

        (await InstalledAsync(choice)).Version.Should().Be(Version.Parse(version));

        archive.Downloads.Should().Equal(version);
    }

    [Fact]
    public async Task Without_a_mirror_the_list_and_the_archive_come_from_the_releases_of_the_project_over_https()
    {
        await InstalledAsync();

        archive.Requests.Select(static address => address.AbsoluteUri).Should().Equal(
            "https://github.com/astral-sh/python-build-standalone/releases/latest/download/SHA256SUMS",
            $"https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.14.11%2B20261215-{PythonArchive.Machine}-unknown-linux-gnu-install_only_stripped.tar.gz");
    }

    [Theory]
    [InlineData(Mirror)]
    [InlineData(Mirror + "/")]
    public async Task A_mirror_gives_the_list_and_the_archive_from_one_directory(string address)
    {
        await using var python = Runtime(source: new PythonSource(new Uri(address)));

        await python.InstallationAsync();

        archive.Requests.Select(static address => address.AbsoluteUri).Should().Equal(
            $"{Mirror}/SHA256SUMS",
            $"{Mirror}/cpython-3.14.11%2B20261215-{PythonArchive.Machine}-unknown-linux-gnu-install_only_stripped.tar.gz");
    }

    [Fact]
    public async Task A_restart_replaces_the_installation_with_a_newer_patch()
    {
        await InstalledAsync();
        archive.Published = ["3.14.12"];

        var installed = await InstalledAsync();

        installed.Version.Should().Be(new Version(3, 14, 12));
        OnDisk().Should().Equal(installed.Home);
    }

    [Fact]
    public async Task A_start_deletes_the_versions_of_an_earlier_setting_and_what_an_interrupted_start_left()
    {
        archive.Published = ["3.13.18", "3.14.11"];
        await InstalledAsync("3.13");
        Directory.CreateDirectory(directory.Combine("interrupted", "python", "bin"));

        var installed = await InstalledAsync("3.14");

        OnDisk().Should().Equal(installed.Home);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_directory_that_cannot_be_deleted_is_a_warning_and_the_new_python_is_used()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a locked directory is made with POSIX modes");
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "a privileged process writes to any directory");
        archive.Published = ["3.13.18", "3.14.11"];
        var old = await InstalledAsync("3.13");
        var locked = Path.Combine(old.Home, "bin");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await using var python = Runtime("3.14");

            await python.PrepareAsync().WaitAsync(HangGuard);

            Directory.Exists((await python.InstallationAsync()).Home).Should().BeTrue();
            logs.Entries.Should().ContainSingle(static entry => entry.Level == LogLevel.Warning).Which.Message.Should().Contain(old.Home);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task A_restart_without_a_network_keeps_the_installation_and_says_so() =>
        await KeepsTheInstallationAsync(PythonLimits.Default, "no route to the host", () => archive.Offline = true);

    [Fact]
    public async Task A_restart_that_gets_a_damaged_archive_keeps_the_installation_and_says_so() =>
        await KeepsTheInstallationAsync(PythonLimits.Default, "SHA-256", () => archive.Changed = true);

    [Fact]
    public async Task A_restart_that_gets_too_large_a_list_keeps_the_installation_and_says_so() =>
        await KeepsTheInstallationAsync(PythonLimits.Default with { List = 10 }, "SHA256SUMS", static () => { });

    [Fact]
    public async Task A_restart_that_gets_too_large_an_archive_keeps_the_installation_and_says_so() =>
        await KeepsTheInstallationAsync(PythonLimits.Default with { Archive = 10 }, "the archive is larger than", static () => { });

    [Fact]
    public async Task A_restart_that_gets_an_archive_with_too_much_in_it_keeps_the_installation_and_says_so() =>
        await KeepsTheInstallationAsync(PythonLimits.Default with { Unpacked = 1000 }, "the archive unpacks to more than", static () => { });

    [Fact]
    public async Task A_list_that_does_not_come_is_given_up_and_the_installation_is_kept()
    {
        var before = await InstalledAsync();
        archive.HeldList = new PythonTestArchive.Held();
        await using var python = Runtime();
        var prepared = python.PrepareAsync();
        await archive.HeldList.WaitAsync();

        clock.Advance(PythonRuntime.ListPatience);
        await prepared.WaitAsync(HangGuard);

        (await python.InstallationAsync()).Should().Be(before);
        logs.Entries.Should().ContainSingle(static entry => entry.Level == LogLevel.Warning).Which.Message.Should().Contain("15 seconds");
    }

    [Fact]
    public async Task A_newer_patch_that_takes_too_long_is_given_up_and_the_installation_is_kept_for_this_run()
    {
        var before = await InstalledAsync();
        archive.Published = ["3.14.12"];
        archive.HeldArchive = new PythonTestArchive.Held();
        await using var python = Runtime();
        var prepared = python.PrepareAsync();
        await archive.HeldArchive.WaitAsync();

        clock.Advance(PythonRuntime.JoinPatience - TimeSpan.FromSeconds(1));
        prepared.IsCompleted.Should().BeFalse("the time to join is not over");
        clock.Advance(TimeSpan.FromSeconds(1));
        await prepared.WaitAsync(HangGuard);
        archive.HeldArchive.Released.SetResult();

        (await python.InstallationAsync()).Should().Be(before);
        OnDisk().Should().Equal(before.Home);
        logs.Entries.Should().Contain(static entry => entry.Level == LogLevel.Warning && entry.Message.Contains("keeps the Python 3.14.11", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pool_without_a_python_starts_after_its_patience_and_the_installation_goes_on()
    {
        archive.HeldArchive = new PythonTestArchive.Held();
        await using var python = Runtime();
        var prepared = python.PrepareAsync();
        await archive.HeldArchive.WaitAsync();

        clock.Advance(PythonRuntime.JoinPatience);
        await prepared.WaitAsync(HangGuard);
        archive.HeldArchive.Released.SetResult();
        var installed = await python.InstallationAsync().WaitAsync(HangGuard);

        OnDisk().Should().Equal(installed.Home);
        archive.Downloads.Should().ContainSingle();
        logs.Entries.Should().ContainSingle(static entry => entry.Level == LogLevel.Warning).Which.Message.Should().Contain("goes on installing");
    }

    [Fact]
    public async Task A_stop_ends_the_installation_and_leaves_nothing_of_it()
    {
        using var stop = new CancellationTokenSource();
        archive.HeldArchive = new PythonTestArchive.Held();
        await using (var python = Runtime(stop: stop.Token))
        {
            var prepared = python.PrepareAsync();
            await archive.HeldArchive.WaitAsync();

            await stop.CancelAsync();
            await prepared.WaitAsync(HangGuard);
        }

        OnDisk().Should().BeEmpty();
        logs.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("3.14", null, "Python 3.14 is no longer built")]
    [InlineData("3.14", Mirror, Mirror + "/SHA256SUMS has no build of Python 3.14")]
    [InlineData("latest", null, "no build of the latest Python")]
    public async Task A_list_without_the_python_is_refused_by_what_is_missing(string choice, string? mirror, string said)
    {
        archive.Published = choice == "latest" ? [] : ["3.15.3"];
        await using var python = Runtime(choice, new PythonSource(mirror is null ? null : new Uri(mirror)));

        (await python.Invoking(static python => python.InstallationAsync()).Should().ThrowAsync<PythonInstallException>())
            .Which.Message.Should().Contain(said);
    }

    [Fact]
    public async Task A_pool_without_a_network_starts_and_a_later_try_installs()
    {
        archive.Offline = true;
        await using var python = Runtime();

        await python.PrepareAsync().WaitAsync(HangGuard);
        archive.Offline = false;
        var installed = await python.InstallationAsync();

        Directory.Exists(installed.Home).Should().BeTrue();
        logs.Entries.Should().ContainSingle(static entry => entry.Level == LogLevel.Error).Which.Message.Should().Contain("no route to the host");
    }

    [Fact]
    public async Task A_plugin_that_waits_for_another_try_is_told_why_the_one_before_failed()
    {
        archive.Offline = true;
        await using var python = Runtime();
        await python.PrepareAsync().WaitAsync(HangGuard);
        archive.Offline = false;
        archive.HeldArchive = new PythonTestArchive.Held();
        var start = python.ForPluginAsync(TestContext.Current.CancellationToken);
        await archive.HeldArchive.WaitAsync();
        await clock.WhenTimerCreated(PythonRuntime.PluginPatience).WaitAsync(HangGuard);

        clock.Advance(PythonRuntime.PluginPatience);

        (await start.Awaiting(static start => start).Should().ThrowAsync<PythonInstallException>())
            .Which.Message.Should().Contain("still installing Python 3.14").And.Contain("no route to the host");
    }

    private async Task KeepsTheInstallationAsync(PythonLimits limits, string reason, Action fail)
    {
        var before = await InstalledAsync();
        archive.Published = ["3.14.12"];
        fail();
        await using var python = Runtime(limits: limits);

        await python.PrepareAsync().WaitAsync(HangGuard);

        (await python.InstallationAsync()).Should().Be(before);
        OnDisk().Should().Equal(before.Home);
        logs.Entries.Should().ContainSingle(static entry => entry.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("keeps the Python 3.14.11").And.Contain(reason);
    }

    private async Task<PythonInstallation> InstalledAsync(string choice = "3.14")
    {
        await using var python = archive.RuntimeIn(directory.Root, choice);
        return await python.InstallationAsync();
    }

    private PythonRuntime Runtime(string choice = "3.14", PythonSource? source = null, PythonLimits? limits = null, CancellationToken stop = default) =>
        archive.RuntimeIn(directory.Root, choice, source, clock, logs.CreateLogger("pool"), limits, stop);

    private string[] OnDisk() => Directory.GetFileSystemEntries(directory.Root);
}
