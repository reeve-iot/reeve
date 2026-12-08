using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallationSignatureTests
{
    private static readonly Guid Repo = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly Guid LosingRepo = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid WinningRepo = Guid.Parse("00000000-0000-0000-0000-0000000000b2");

    private static PluginInstallation Installation() =>
        new(Repo, "acme.thermostat", "1.0.0", Guid.Empty, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Starts_unknown_until_an_install_records_a_verdict()
    {
        var installation = Installation();
        installation.SignatureStatus.Should().Be(SignatureStatus.Unknown);
        installation.VerifyingPublicKeyMlDsa65.Should().BeNull();
    }

    [Fact]
    public void Records_the_verifying_key_only_for_a_verified_artifact()
    {
        var installation = Installation();
        installation.SetSignature(SignatureStatus.Verified, "key-a");
        installation.SignatureStatus.Should().Be(SignatureStatus.Verified);
        installation.VerifyingPublicKeyMlDsa65.Should().Be("key-a");
    }

    [Fact]
    public void Drops_a_key_offered_with_a_failing_verdict()
    {
        var installation = Installation();
        installation.SetSignature(SignatureStatus.VerificationFailed, "key-a");
        installation.VerifyingPublicKeyMlDsa65.Should().BeNull();
    }

    [Fact]
    public void Clears_a_previously_recorded_key_when_a_later_install_is_unsigned()
    {
        var installation = Installation();
        installation.SetSignature(SignatureStatus.Verified, "key-a");
        installation.SetSignature(SignatureStatus.Unsigned, null);
        installation.SignatureStatus.Should().Be(SignatureStatus.Unsigned);
        installation.VerifyingPublicKeyMlDsa65.Should().BeNull();
    }

    [Fact]
    public void Recording_a_verdict_leaves_the_precedence_stamp_untouched()
    {
        var installation = Installation();
        var before = installation.UpdatedAtUtc;

        installation.SetSignature(SignatureStatus.Verified, "key-a");

        installation.UpdatedAtUtc.Should().Be(before);
    }

    [Fact]
    public void Recording_a_verdict_on_a_losing_row_does_not_change_which_row_speaks_for_the_type()
    {
        var losing = new PluginInstallation(LosingRepo, "acme.thermostat", "1.0.0", Guid.Empty,
            DateTimeOffset.UnixEpoch);
        var winning = new PluginInstallation(WinningRepo, "acme.thermostat", "2.0.0", Guid.Empty,
            DateTimeOffset.UnixEpoch.AddHours(1));
        var rows = new[] { losing, winning };
        PluginInstallationPrecedence.Pick(rows, "acme.thermostat").Should().BeSameAs(winning);

        losing.SetSignature(SignatureStatus.Verified, "key-a");

        PluginInstallationPrecedence.Pick(rows, "acme.thermostat").Should().BeSameAs(winning,
            "a signature verdict is not an installation event and must not reorder the rows");
    }
}
