using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class SignInConfigSecretsTests
{
    [Fact]
    public async Task A_stored_client_secret_is_decrypted_into_the_record_and_registered_for_redaction()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_stored_client_secret_is_decrypted_into_the_record_and_registered_for_redaction)}-{Guid.NewGuid():N}");
        var providerId = Guid.NewGuid();
        await StoreFor(db).SaveOidcAsync(Request(providerId, "typed-client-secret-value"), DateTimeOffset.UtcNow);
        var secrets = new KnownSecretRegistry();

        var config = await LoadAsync(db, secrets);

        config.Providers.Should().ContainSingle().Which.ClientSecret.Should().Be("typed-client-secret-value");
        secrets.Mask("token typed-client-secret-value sent").Should().NotContain("typed-client-secret-value");
    }

    private static OidcSettingsResolver ResolverFor(IKnownSecretRegistry secrets) =>
        new(TestDbContextFactory.DataProtectionProvider, NullLogger.Instance, secrets);

    private static IntegrationSettingsStore StoreFor(ReeveDbContext db) =>
        IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);

    private static UpdateOidcSettingsRequest Request(Guid providerId, string secret) => new(true, false,
    [
        new OidcProviderConfigurationRequest(providerId, "idp", "https://idp.example/", null, "https://idp.example/authorize",
            "https://idp.example/token", "client", secret, "openid", "/callback", true, false, null),
    ]);

    private static async Task<OidcConfig> LoadAsync(ReeveDbContext source, IKnownSecretRegistry secrets) =>
        SignInConfigGroup.Build(
            await SnapshotPass.ReadAsync(source, db => SignInConfigGroup.LoadAsync(db, CancellationToken.None)), ResolverFor(secrets));
}
