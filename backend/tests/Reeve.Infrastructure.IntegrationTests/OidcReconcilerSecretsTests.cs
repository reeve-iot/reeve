using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class OidcReconcilerSecretsTests
{
    [Fact]
    public async Task A_stored_client_secret_is_decrypted_into_the_record_and_registered_for_redaction()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_stored_client_secret_is_decrypted_into_the_record_and_registered_for_redaction)}-{Guid.NewGuid():N}");
        var providerId = Guid.NewGuid();
        await StoreFor(db).SaveOidcAsync(Request(providerId, "typed-client-secret-value"), DateTimeOffset.UtcNow);
        var secrets = new KnownSecretRegistry();

        var config = await ReconcileAsync(db, secrets);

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

    private static async Task<OidcConfig> ReconcileAsync(ReeveDbContext source, IKnownSecretRegistry secrets)
    {
        await using var connection = new NpgsqlConnection(source.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await using var services = ReconcileTestServices.Create();
        var contexts = new ReconcileDbContextFactory(Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var reconciler = new OidcReconciler(contexts, cache, ResolverFor(secrets));
        var context = new ReconcileContext(OidcReconciler.Type, 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());
        return (OidcConfig)(await reconciler.ReconcileAsync(context, CancellationToken.None)).State;
    }
}
