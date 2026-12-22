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
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcReconcilerTests
{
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
