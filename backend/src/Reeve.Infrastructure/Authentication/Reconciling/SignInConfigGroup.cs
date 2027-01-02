using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication.Reconciling;

public static class SignInConfigGroup
{
    internal const string IntegrationKey = "oidc";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public static IServiceCollection AddSignInConfigGroup(this IServiceCollection services) => services
        .AddStatementConfigSnapshot<string?, OidcConfig>(
            ConfigGroup.SignIn,
            LoadAsync,
            sp =>
            {
                var resolver = sp.GetRequiredService<OidcSettingsResolver>();
                return (stored, _) => Build(stored, resolver);
            })
        .AddConfigReaction<OidcConfig>(sp =>
        {
            var cache = sp.GetRequiredService<IMemoryCache>();
            OidcConfig? handled = null;
            return (config, _) =>
            {
                foreach (var address in ChangedAddresses(handled, config))
                    OidcBackchannelClient.ForgetConfiguration(cache, address);
                handled = config;
                return Task.CompletedTask;
            };
        });

    internal static Task<string?> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.IntegrationSettings.AsNoTracking()
            .Where(setting => setting.IntegrationKey == IntegrationKey && setting.SettingKey == "settings")
            .Select(setting => setting.ValueJson)
            .SingleOrDefaultAsync(cancellationToken);

    internal static OidcConfig Build(string? stored, OidcSettingsResolver resolver)
    {
        if (stored is null) return OidcConfig.Unset;
        var settings = JsonSerializer.Deserialize<IntegrationSettingsStore.StoredOidcSettings>(stored, SerializerOptions)
            ?? new IntegrationSettingsStore.StoredOidcSettings(false, false, []);
        return OidcSettingsResolver.ToConfig(resolver.Resolve(settings));
    }

    internal static IReadOnlyCollection<string> ChangedAddresses(OidcConfig? previous, OidcConfig next)
    {
        if (previous is null) return [];
        var before = Endpoints(previous);
        var after = Endpoints(next);
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, endpoint) in before)
        {
            if (!after.TryGetValue(id, out var current) || current != endpoint)
                addresses.Add(endpoint.MetadataAddress);
        }
        foreach (var (id, endpoint) in after)
        {
            if (!before.TryGetValue(id, out var old) || old != endpoint)
                addresses.Add(endpoint.MetadataAddress);
        }
        return addresses;
    }

    private static Dictionary<Guid, OidcEndpoint> Endpoints(OidcConfig config) =>
        config.Providers.ToDictionary(provider => provider.Id, provider => new OidcEndpoint(provider.Issuer, provider.MetadataAddress));

    private readonly record struct OidcEndpoint(string Issuer, string MetadataAddress);
}
