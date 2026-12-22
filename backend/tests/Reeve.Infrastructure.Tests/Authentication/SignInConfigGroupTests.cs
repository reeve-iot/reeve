using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Tests.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class SignInConfigGroupTests
{
    [Fact]
    public void A_changed_metadata_address_drops_the_old_and_new_documents()
    {
        var id = Guid.NewGuid();
        var previous = Build(Provider(id, "https://issuer.example", "https://issuer.example/old"));
        var next = Build(Provider(id, "https://issuer.example", "https://issuer.example/new"));

        SignInConfigGroup.ChangedAddresses(previous, next).Should().BeEquivalentTo(
            "https://issuer.example/old", "https://issuer.example/new");
    }

    [Fact]
    public void An_issuer_change_at_one_address_drops_it()
    {
        var id = Guid.NewGuid();
        var previous = Build(Provider(id, "https://issuer-a.example", "https://metadata.example/document"));
        var next = Build(Provider(id, "https://issuer-b.example", "https://metadata.example/document"));

        SignInConfigGroup.ChangedAddresses(previous, next).Should().ContainSingle("https://metadata.example/document");
    }

    [Fact]
    public void An_unchanged_provider_keeps_its_document()
    {
        var id = Guid.NewGuid();
        var state = Build(Provider(id, "https://issuer.example", null));

        SignInConfigGroup.ChangedAddresses(state, Build(Provider(id, "https://issuer.example", null))).Should().BeEmpty();
    }

    [Fact]
    public void The_first_load_drops_nothing()
    {
        SignInConfigGroup.ChangedAddresses(null, Build()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_changed_or_removed_provider_loses_its_document_and_the_others_keep_theirs()
    {
        var moving = Guid.NewGuid();
        var kept = Provider(Guid.NewGuid(), "https://kept.example", "https://kept.example/document");
        var moved = Provider(moving, "https://moving.example", "https://moving.example/new");
        var gone = Provider(Guid.NewGuid(), "https://gone.example", "https://gone.example/document");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var old = Cached(cache, "https://moving.example/old");
        var removed = Cached(cache, "https://gone.example/document");
        var untouched = Cached(cache, "https://kept.example/document");
        await using var reaction = await RunningConfigReaction<OidcConfig>.StartAsync(
            Build(Provider(moving, "https://moving.example", "https://moving.example/old"), kept, gone),
            services => services.AddSingleton<IMemoryCache>(cache).AddSignInConfigGroup());

        reaction.View.Set(Build(moved, kept, gone));
        await old.Guarded();
        reaction.View.Set(Build(moved, kept));
        await removed.Guarded();

        cache.TryGetValue(OidcBackchannelClient.ConfigurationCacheKey("https://kept.example/document"), out _).Should().BeTrue();
        untouched.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public void A_missing_settings_row_loads_as_the_unset_record()
    {
        SignInConfigGroup.Build(null, Resolver()).Should().BeSameAs(OidcConfig.Unset);
    }

    [Fact]
    public void A_stored_settings_row_loads_as_the_settings_in_force()
    {
        var id = Guid.NewGuid();
        var row = Row(new IntegrationSettingsStore.StoredOidcSettings(true, true, [Provider(id, "https://issuer.example", null)]));

        var config = SignInConfigGroup.Build(row, Resolver());

        config.Enabled.Should().BeTrue();
        config.DisableLocalLogin.Should().BeTrue();
        config.Providers.Should().ContainSingle().Which.Id.Should().Be(id);
        config.Providers[0].MetadataAddress.Should().EndWith("/.well-known/openid-configuration");
    }

    [Fact]
    public void A_settings_row_holding_json_null_loads_as_oidc_off()
    {
        var config = SignInConfigGroup.Build("null", Resolver());

        config.Enabled.Should().BeFalse();
        config.DisableLocalLogin.Should().BeFalse();
        config.Providers.Should().BeEmpty();
    }

    private static string Row(IntegrationSettingsStore.StoredOidcSettings stored) =>
        System.Text.Json.JsonSerializer.Serialize(stored, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

    private static OidcSettingsResolver Resolver() =>
        new(Substitute.For<IDataProtectionProvider>(), NullLogger.Instance, Substitute.For<IKnownSecretRegistry>());

    private static Task Cached(IMemoryCache cache, string address)
    {
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.Set(OidcBackchannelClient.ConfigurationCacheKey(address), new object(), new MemoryCacheEntryOptions()
            .RegisterPostEvictionCallback((_, _, _, _) => dropped.TrySetResult()));
        return dropped.Task;
    }

    private static OidcConfig Build(params IntegrationSettingsStore.StoredOidcProvider[] providers) =>
        OidcSettingsResolver.ToConfig(new IntegrationSettingsStore.StoredOidcSettings(true, false, providers));

    private static IntegrationSettingsStore.StoredOidcProvider Provider(Guid id, string issuer, string? address, bool useRoles = true) =>
        new(id, "provider", issuer, address ?? string.Empty, "https://auth.example", "https://token.example", "client", null,
            "openid", "/callback", false, useRoles, null);
}
