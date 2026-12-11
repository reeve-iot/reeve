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

    [Fact]
    public void Staging_a_verdict_touches_neither_the_live_verdict_nor_the_stamp()
    {
        var installation = new PluginInstallation(Guid.NewGuid(), "my-plugin", "1.0.0", Guid.NewGuid(), Now);
        installation.SetSignature(SignatureStatus.Verified, "key-a");

        installation.StageSignature("  1.1.0  ", SignatureStatus.Unsigned, null);

        installation.StagedSignatureVersion.Should().Be("1.1.0");
        installation.SignatureStatus.Should().Be(SignatureStatus.Verified);
        installation.VerifyingPublicKeyMlDsa65.Should().Be("key-a");
        installation.UpdatedAtUtc.Should().Be(Now);
    }

    [Fact]
    public void A_staged_non_verified_verdict_drops_the_key()
    {
        var installation = new PluginInstallation(Guid.NewGuid(), "my-plugin", "1.0.0", Guid.NewGuid(), Now);

        installation.StageSignature("1.1.0", SignatureStatus.VerificationFailed, "key-b");

        installation.StagedVerifyingPublicKeyMlDsa65.Should().BeNull();
    }

    [Fact]
    public void A_staging_for_another_version_is_not_adopted_and_is_not_spent()
    {
        var installation = new PluginInstallation(Guid.NewGuid(), "my-plugin", "1.0.0", Guid.NewGuid(), Now);
        installation.StageSignature("1.1.0", SignatureStatus.Verified, "key-b");

        installation.TryAdoptStagedSignature().Should().BeFalse();

        installation.SignatureStatus.Should().Be(SignatureStatus.Unknown);
        installation.StagedSignatureVersion.Should().Be("1.1.0", "the move it describes has not happened yet");
    }

    [Fact]
    public void Adoption_records_the_staged_pair_and_spends_it()
    {
        var installation = new PluginInstallation(Guid.NewGuid(), "my-plugin", "1.0.0", Guid.NewGuid(), Now);
        installation.StageSignature("1.1.0", SignatureStatus.Verified, "key-b");
        installation.SetInstalledVersion("1.1.0", Now.AddHours(1));

        installation.TryAdoptStagedSignature().Should().BeTrue();

        installation.SignatureStatus.Should().Be(SignatureStatus.Verified);
        installation.VerifyingPublicKeyMlDsa65.Should().Be("key-b");
        installation.StagedSignatureVersion.Should().BeNull();
        installation.TryAdoptStagedSignature().Should().BeFalse("the staging was spent");
    }
}
