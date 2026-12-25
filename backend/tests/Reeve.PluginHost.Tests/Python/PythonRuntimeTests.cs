using AwesomeAssertions;
using Reeve.PluginHost.Python;
using Reeve.PluginHost.Tests.Files;
using Xunit;

namespace Reeve.PluginHost.Tests.Python;

public sealed class PythonRuntimeTests : IDisposable
{
    private readonly FilesTestDirectory directory = new();
    private readonly PythonTestArchive archive = new();

    public void Dispose() => directory.Dispose();

    [Fact]
    public async Task The_archive_is_unpacked_once_and_leaves_only_the_installation()
    {
        var python = archive.RuntimeIn(directory.Root);

        var installed = await python.InstallationAsync();
        var again = await python.InstallationAsync();
        var afterRestart = await archive.RuntimeIn(directory.Root).InstallationAsync();

        (await File.ReadAllTextAsync(Path.Combine(installed.Home, "bin", "python3"))).Should().Be("interpreter");
        again.Should().Be(installed);
        afterRestart.Should().Be(installed);
        archive.Downloads.Should().Equal("3.14.11");
        Directory.GetFileSystemEntries(directory.Root).Should().Equal(installed.Home);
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

        (await archive.RuntimeIn(directory.Root, choice).InstallationAsync()).Version.Should().Be(Version.Parse(version));

        archive.Downloads.Should().Equal(version);
    }

    [Fact]
    public async Task A_restart_replaces_the_installation_with_a_newer_patch()
    {
        await archive.RuntimeIn(directory.Root).InstallationAsync();
        archive.Published = ["3.14.12"];

        var installed = await archive.RuntimeIn(directory.Root).InstallationAsync();

        installed.Version.Should().Be(new Version(3, 14, 12));
        Directory.GetFileSystemEntries(directory.Root).Should().Equal(installed.Home);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_restart_that_cannot_get_the_newer_patch_keeps_the_installation_and_says_so(bool offline)
    {
        var before = await archive.RuntimeIn(directory.Root).InstallationAsync();
        archive.Published = ["3.14.12"];
        archive.Offline = offline;
        archive.Changed = !offline;
        var logs = new RecordingLoggerFactory();
        var python = archive.RuntimeIn(directory.Root);

        await python.PrepareAsync(logs.CreateLogger("pool"), TestContext.Current.CancellationToken);

        (await python.InstallationAsync()).Home.Should().Be(before.Home);
        Directory.GetFileSystemEntries(directory.Root).Should().Equal(before.Home);
        await logs.WaitForAsync(static entry => entry.Message.Contains("keeps the Python 3.14.11", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_python_that_is_no_longer_published_is_refused_by_its_version()
    {
        archive.Published = ["3.15.3"];

        (await archive.RuntimeIn(directory.Root).Invoking(static python => python.InstallationAsync()).Should().ThrowAsync<PythonInstallException>())
            .Which.Message.Should().Contain("Python 3.14");
    }

    [Fact]
    public async Task An_archive_with_another_hash_is_not_installed()
    {
        archive.Changed = true;

        await archive.RuntimeIn(directory.Root).Invoking(static python => python.InstallationAsync()).Should().ThrowAsync<PythonInstallException>();

        Directory.GetFileSystemEntries(directory.Root).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_without_a_network_starts_and_a_later_try_installs()
    {
        var python = archive.RuntimeIn(directory.Root);
        archive.Offline = true;
        var logs = new RecordingLoggerFactory();

        await python.PrepareAsync(logs.CreateLogger("pool"), TestContext.Current.CancellationToken);
        archive.Offline = false;
        var installed = await python.InstallationAsync();

        Directory.Exists(installed.Home).Should().BeTrue();
        await logs.WaitForAsync(static entry => entry.Message.Contains("no route to the host", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("none", null)]
    [InlineData("3.14", "3.14")]
    [InlineData("latest", "latest")]
    public void The_pool_has_the_python_it_is_told_to_have(string? value, string? choice)
    {
        PythonRuntime.TryRead(_ => value, "garage", directory.Root, out var python, out _).Should().BeTrue();

        python?.Choice.Name.Should().Be(choice);
        (python is null).Should().Be(choice is null);
    }

    [Fact]
    public void A_version_the_pool_cannot_install_is_refused_by_the_name_of_the_variable()
    {
        PythonRuntime.TryRead(_ => "2.7", "garage", directory.Root, out _, out var error).Should().BeFalse();

        error.Should().Contain(PythonRuntime.ChoiceVariable).And.Contain("3.14");
    }
}
