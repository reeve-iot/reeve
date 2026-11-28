using System.Text.Json;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed record GatewaySettingsKey(string Provider, string EntryName);

public static class GatewaySettingsKeys
{
    public static readonly GatewaySettingsKey DockerGatewayUrl = new("docker", "gatewayUrl");

    public static readonly GatewaySettingsKey KubernetesGatewayUrl = new("kubernetes", "gatewayUrl");

    public static readonly GatewaySettingsKey KubernetesNamespace = new("kubernetes", "namespace");

    public static readonly GatewaySettingsKey ManualExternalGatewayUrl = new("manual", "externalGatewayUrl");

    public static readonly IReadOnlyList<GatewaySettingsKey> Urls =
        [DockerGatewayUrl, KubernetesGatewayUrl, ManualExternalGatewayUrl];

    public static JsonElement Resolve(JsonElement row, GatewaySettingsKey key) =>
        row.ValueKind is JsonValueKind.Object && TryProvidersEntry(row, key.Provider, out var entry) ? entry : default;

    public static string? Value(JsonElement row, GatewaySettingsKey key)
    {
        var resolution = Resolve(row, key);
        return resolution.ValueKind is JsonValueKind.Object
            && resolution.TryGetProperty(key.EntryName, out var value)
            && value.ValueKind is JsonValueKind.String
                ? value.GetString()
                : null;
    }

    public static bool CarriesGatewayUrlKey(WorkloadOrchestratorSettings? settings)
    {
        if (settings?.Providers is not { } providers)
        {
            return false;
        }

        foreach (var key in Urls)
        {
            foreach (var (provider, entry) in providers)
            {
                if (MatchesProvider(provider.Value, key.Provider) && CarriesKey(entry, key))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool MatchesProvider(string? entryName, string provider) =>
        string.Equals(entryName?.ToLowerInvariant(), provider, StringComparison.Ordinal);

    internal static bool MatchesEntryKey(string propertyName, GatewaySettingsKey key) =>
        string.Equals(propertyName, key.EntryName, StringComparison.OrdinalIgnoreCase);

    internal static bool CarriesKey(JsonElement entry, GatewaySettingsKey key) =>
        entry.ValueKind is JsonValueKind.Object
        && entry.EnumerateObject().Any(property => MatchesEntryKey(property.Name, key));

    private static bool TryProvidersEntry(JsonElement row, string provider, out JsonElement entry)
    {
        entry = default;
        if (!row.TryGetProperty("providers", out var providers) || providers.ValueKind is not JsonValueKind.Object)
        {
            return false;
        }

        var found = false;
        foreach (var property in providers.EnumerateObject())
        {
            if (MatchesProvider(property.Name, provider))
            {
                entry = property.Value.ValueKind is JsonValueKind.Null ? default : property.Value;
                found = true;
            }
        }

        return found;
    }
}
