using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class OidcReconcilerSecretResolutionTests
{
    private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();
    private readonly OidcWarningLog log = new();
    private readonly IKnownSecretRegistry secrets = Substitute.For<IKnownSecretRegistry>();

    private OidcSettingsResolver Resolver(IDataProtectionProvider? provider = null) => new(provider ?? protection, log, secrets);

    private static string SealedBy(IDataProtectionProvider provider, string secret) =>
        "enc:" + provider.CreateProtector("Reeve.Integrations.Settings").Protect(secret);

    private static IntegrationSettingsStore.StoredOidcSettings Settings(Guid id, string? secret) =>
        new(true, false,
        [
            new IntegrationSettingsStore.StoredOidcProvider(id, "idp-name", "https://idp.example", string.Empty, "https://idp.example/authorize",
                "https://idp.example/token", "client", secret, "openid", "/callback", false, false, null),
        ]);

    private static string? SecretOf(OidcSettingsResolver resolver, Guid id, string? stored) =>
        resolver.Resolve(Settings(id, stored)).Providers.Single().ClientSecret;

    [Fact]
    public void A_missing_data_protection_provider_is_refused()
    {
        var create = () => new OidcSettingsResolver(null!, log, secrets);

        create.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_sealed_secret_is_opened_and_registered_for_redaction_under_its_provider()
    {
        var id = Guid.NewGuid();

        SecretOf(Resolver(), id, SealedBy(protection, "typed-client-secret")).Should().Be("typed-client-secret");

        secrets.Received(1).Register($"oidc:{id:D}:client-secret", "typed-client-secret");
    }

    [Fact]
    public void The_protector_is_created_once_for_all_the_secrets_of_one_resolver()
    {
        var provider = Substitute.For<IDataProtectionProvider>();
        provider.CreateProtector(Arg.Any<string>()).Returns(protection.CreateProtector("Reeve.Integrations.Settings"));
        var resolver = Resolver(provider);
        var sealedSecret = SealedBy(protection, "typed-client-secret");

        SecretOf(resolver, Guid.NewGuid(), sealedSecret);
        SecretOf(resolver, Guid.NewGuid(), sealedSecret);

        provider.Received(1).CreateProtector(Arg.Any<string>());
    }

    [Fact]
    public void A_plain_stored_secret_is_returned_trimmed_and_left_to_its_own_registration()
    {
        SecretOf(Resolver(), Guid.NewGuid(), "  plain-secret  ").Should().Be("plain-secret");

        secrets.DidNotReceiveWithAnyArgs().Register(default!, default!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_absent_stored_secret_stays_absent(string? stored)
    {
        SecretOf(Resolver(), Guid.NewGuid(), stored).Should().BeNull();

        secrets.DidNotReceiveWithAnyArgs().Register(default!, default!);
    }

    [Fact]
    public void A_sealed_marker_without_a_payload_is_no_secret_and_is_not_a_decryption_failure()
    {
        SecretOf(Resolver(), Guid.NewGuid(), "enc:").Should().BeNull();

        log.Warnings.Should().BeEmpty();
        secrets.DidNotReceiveWithAnyArgs().Register(default!, default!);
    }

    [Fact]
    public void A_secret_sealed_by_another_key_ring_is_no_secret_and_is_warned_about_once_per_provider()
    {
        var id = Guid.NewGuid();
        var foreign = SealedBy(new EphemeralDataProtectionProvider(), "lost-secret");

        SecretOf(Resolver(), id, foreign).Should().BeNull();
        SecretOf(Resolver(), id, foreign).Should().BeNull();

        log.Warnings.Should().ContainSingle().Which.Should().Contain("idp-name").And.Contain(id.ToString());
        secrets.DidNotReceiveWithAnyArgs().Register(default!, default!);
    }

    [Fact]
    public void A_provider_warns_again_after_its_secret_was_re_entered_as_plain_text()
    {
        var id = Guid.NewGuid();
        var foreign = SealedBy(new EphemeralDataProtectionProvider(), "lost-secret");
        SecretOf(Resolver(), id, foreign);

        SecretOf(Resolver(), id, "re-entered-secret");
        SecretOf(Resolver(), id, foreign);

        log.Warnings.Should().HaveCount(2);
    }

    [Fact]
    public void A_provider_warns_again_after_its_secret_was_readable_once()
    {
        var id = Guid.NewGuid();
        var foreign = SealedBy(new EphemeralDataProtectionProvider(), "lost-secret");
        SecretOf(Resolver(), id, foreign);

        SecretOf(Resolver(), id, SealedBy(protection, "restored-secret")).Should().Be("restored-secret");
        SecretOf(Resolver(), id, foreign);

        log.Warnings.Should().HaveCount(2);
    }
}
