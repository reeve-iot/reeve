using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Authentication.Reconciling;

public sealed class OidcReconciler(
    ReconcileDbContextFactory contexts,
    IMemoryCache cache,
    OidcSettingsResolver resolver) : IReconciler
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    public const string Type = "oidc";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        var row = await db.IntegrationSettings.AsNoTracking()
            .SingleOrDefaultAsync(setting => setting.IntegrationKey == "oidc" && setting.SettingKey == "settings", cancellationToken);
        return ReconcileRow(row, context.Previous as OidcConfig);
    }

    internal ReconcileResult ReconcileRow(IntegrationSetting? row, OidcConfig? previous)
    {
        if (row is null) return ResultOf(OidcConfig.Unset, previous);

        var stored = JsonSerializer.Deserialize<IntegrationSettingsStore.StoredOidcSettings>(row.ValueJson, SerializerOptions)
            ?? new IntegrationSettingsStore.StoredOidcSettings(false, false, []);
        return ResultOf(OidcSettingsResolver.ToConfig(resolver.Resolve(stored)), previous);
    }

    internal ReconcileResult ResultOf(OidcConfig state, OidcConfig? previous) => new(state)
    {
        Deferred = (_, _) =>
        {
            foreach (var address in ChangedAddresses(previous, state))
                OidcBackchannelClient.ForgetConfiguration(cache, address);
            return Task.CompletedTask;
        },
    };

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
