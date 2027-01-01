using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class PluginInstallationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    [Fact]
    public void Constructor_keeps_the_canonical_identity_and_trims_the_version()
    {
        var repositoryId = Guid.NewGuid();

        var installation = new PluginInstallation(repositoryId, "my-plugin", "  1.2.3  ", Guid.NewGuid(), Now);

        installation.RepositoryId.Should().Be(repositoryId);
        installation.PluginTypeId.Should().Be("my-plugin");
        installation.InstalledVersion.Should().Be("1.2.3");
        installation.InstalledUtc.Should().Be(Now);
        installation.UpdatedAtUtc.Should().Be(Now);
    }

    [Fact]
    public void Constructor_refuses_an_empty_repository_id()
    {
        var act = () => new PluginInstallation(Guid.Empty, "my-plugin", "1.2.3", Guid.NewGuid(), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_refuses_the_bundled_sentinel_repository_id()
    {
        var act = () => new PluginInstallation(
            PluginGrant.BundledRepositoryId, "my-plugin", "1.2.3", Guid.NewGuid(), Now);

        act.Should().Throw<ArgumentException>("a bundled plugin ships in the image and has no installation row");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_refuses_a_blank_version(string version)
    {
        var act = () => new PluginInstallation(Guid.NewGuid(), "my-plugin", version, Guid.NewGuid(), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void SetInstalledVersion_moves_the_version_without_moving_the_install_time()
    {
        var installation = new PluginInstallation(Guid.NewGuid(), "my-plugin", "1.2.3", Guid.NewGuid(), Now);

        installation.SetInstalledVersion("1.3.0", Now.AddHours(1));

        installation.InstalledVersion.Should().Be("1.3.0");
        installation.UpdatedAtUtc.Should().Be(Now.AddHours(1));
        installation.InstalledUtc.Should().Be(Now);
    }

    [Fact]
    public void SetInstalledVersion_refuses_a_blank_version()
    {
        var installation = new PluginInstallation(Guid.NewGuid(), "my-plugin", "1.2.3", Guid.NewGuid(), Now);

        var act = () => installation.SetInstalledVersion("  ", Now.AddHours(1));

        act.Should().Throw<ArgumentException>();
    }
}
