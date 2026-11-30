using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcReconcilerTests
{
    [Fact]
    public void A_changed_metadata_address_drops_the_old_and_new_documents()
    {
        var id = Guid.NewGuid();
        var previous = Build(Provider(id, "https://issuer.example", "https://issuer.example/old"));
        var next = Build(Provider(id, "https://issuer.example", "https://issuer.example/new"));

        OidcReconciler.ChangedAddresses(previous, next).Should().BeEquivalentTo(
            "https://issuer.example/old", "https://issuer.example/new");
    }

    [Fact]
    public void An_issuer_change_at_one_address_drops_it()
    {
        var id = Guid.NewGuid();
        var previous = Build(Provider(id, "https://issuer-a.example", "https://metadata.example/document"));
        var next = Build(Provider(id, "https://issuer-b.example", "https://metadata.example/document"));

        OidcReconciler.ChangedAddresses(previous, next).Should().ContainSingle("https://metadata.example/document");
    }

    [Fact]
    public void An_unchanged_provider_keeps_its_document()
    {
        var id = Guid.NewGuid();
        var state = Build(Provider(id, "https://issuer.example", null));

        OidcReconciler.ChangedAddresses(state, Build(Provider(id, "https://issuer.example", null))).Should().BeEmpty();
    }

    [Fact]
    public void The_first_load_drops_nothing()
    {
        OidcReconciler.ChangedAddresses(null, Build()).Should().BeEmpty();
    }

    [Fact]
    public async Task The_deferred_work_drops_the_cached_document_of_a_changed_provider_and_keeps_the_others()
    {
        var changed = Guid.NewGuid();
        var kept = Guid.NewGuid();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Cached(cache, "https://changed.example/old");
        Cached(cache, "https://changed.example/new");
        Cached(cache, "https://kept.example/document");
        var previous = Build(Provider(changed, "https://changed.example", "https://changed.example/old"),
            Provider(kept, "https://kept.example", "https://kept.example/document"));
        var next = Build(Provider(changed, "https://changed.example", "https://changed.example/new"),
            Provider(kept, "https://kept.example", "https://kept.example/document"));

        await Reconciler(cache).ResultOf(next, previous).Deferred!(Substitute.For<IGeneration>(), CancellationToken.None);

        IsCached(cache, "https://changed.example/old").Should().BeFalse();
        IsCached(cache, "https://changed.example/new").Should().BeFalse();
        IsCached(cache, "https://kept.example/document").Should().BeTrue();
    }

    [Fact]
    public async Task A_removed_provider_drops_its_document()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Cached(cache, "https://gone.example/document");
        var previous = Build(Provider(Guid.NewGuid(), "https://gone.example", "https://gone.example/document"));

        await Reconciler(cache).ResultOf(Build(), previous).Deferred!(Substitute.For<IGeneration>(), CancellationToken.None);

        IsCached(cache, "https://gone.example/document").Should().BeFalse();
    }

    [Fact]
    public void A_missing_settings_row_reconciles_to_the_unset_record()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());

        Reconciler(cache).ReconcileRow(null, null).State.Should().BeSameAs(OidcConfig.Unset);
    }

    [Fact]
    public void A_stored_settings_row_reconciles_to_the_settings_in_force()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var id = Guid.NewGuid();
        var row = Row(new IntegrationSettingsStore.StoredOidcSettings(true, true, [Provider(id, "https://issuer.example", null)]));

        var config = (OidcConfig)Reconciler(cache).ReconcileRow(row, null).State;

        config.Enabled.Should().BeTrue();
        config.DisableLocalLogin.Should().BeTrue();
        config.Providers.Should().ContainSingle().Which.Id.Should().Be(id);
        config.Providers[0].MetadataAddress.Should().EndWith("/.well-known/openid-configuration");
    }

    [Fact]
    public void A_settings_row_holding_json_null_reconciles_to_oidc_off()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var row = new IntegrationSetting(Guid.NewGuid(), "oidc", "settings", "null", DateTimeOffset.UtcNow);

        var config = (OidcConfig)Reconciler(cache).ReconcileRow(row, null).State;

        config.Enabled.Should().BeFalse();
        config.DisableLocalLogin.Should().BeFalse();
        config.Providers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reconciled_row_drops_the_cached_documents_of_the_providers_it_changed()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Cached(cache, "https://issuer.example/old");
        var id = Guid.NewGuid();
        var previous = Build(Provider(id, "https://issuer.example", "https://issuer.example/old"));
        var row = Row(new IntegrationSettingsStore.StoredOidcSettings(true, false, [Provider(id, "https://issuer.example", "https://issuer.example/new")]));

        await Reconciler(cache).ReconcileRow(row, previous).Deferred!(Substitute.For<IGeneration>(), CancellationToken.None);

        IsCached(cache, "https://issuer.example/old").Should().BeFalse();
    }

    private static IntegrationSetting Row(IntegrationSettingsStore.StoredOidcSettings stored) =>
        new(Guid.NewGuid(), "oidc", "settings",
            System.Text.Json.JsonSerializer.Serialize(stored, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            DateTimeOffset.UtcNow);

    private static OidcReconciler Reconciler(IMemoryCache cache) =>
        new(new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>()), cache,
            new OidcSettingsResolver(Substitute.For<IDataProtectionProvider>(), NullLogger.Instance,
                Substitute.For<IKnownSecretRegistry>()));

    private static void Cached(IMemoryCache cache, string address) =>
        cache.Set(OidcBackchannelClient.ConfigurationCacheKey(address), new object());

    private static bool IsCached(IMemoryCache cache, string address) =>
        cache.TryGetValue(OidcBackchannelClient.ConfigurationCacheKey(address), out _);

    private static OidcConfig Build(params IntegrationSettingsStore.StoredOidcProvider[] providers) =>
        OidcSettingsResolver.ToConfig(new IntegrationSettingsStore.StoredOidcSettings(true, false, providers));

    private static IntegrationSettingsStore.StoredOidcProvider Provider(Guid id, string issuer, string? address, bool useRoles = true) =>
        new(id, "provider", issuer, address ?? string.Empty, "https://auth.example", "https://token.example", "client", null,
            "openid", "/callback", false, useRoles, null);
}
