using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public static class GatewayUrlsInDocument
{
    public static GatewaySettingsRow Read(WorkloadOrchestratorSettings document) => new(
        Value(document, GatewaySettingsKeys.DockerGatewayUrl),
        Value(document, GatewaySettingsKeys.KubernetesGatewayUrl),
        Value(document, GatewaySettingsKeys.KubernetesNamespace),
        Value(document, GatewaySettingsKeys.ManualExternalGatewayUrl));

    public static WorkloadOrchestratorSettings With(WorkloadOrchestratorSettings document, GatewaySettingsRow urls)
    {
        var entries = Entries(document);
        foreach (var key in GatewaySettingsKeys.Urls)
        {
            var url = urls.Url(key);
            WorkloadProviderId? found = entries.Keys
                .Where(provider => GatewaySettingsKeys.MatchesProvider(provider.Value, key.Provider))
                .Select(provider => (WorkloadProviderId?)provider)
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(url))
            {
                if (found is { } existing && RemoveKey(entries[existing], key) && entries[existing].Count == 0)
                {
                    entries.Remove(existing);
                }

                continue;
            }

            var name = found ?? WorkloadProviderId.Parse(key.Provider);
            if (!entries.TryGetValue(name, out var entry))
            {
                entry = new JsonObject();
                entries[name] = entry;
            }

            RemoveKey(entry, key);
            entry[key.EntryName] = url;
        }

        return Rebuild(document, entries);
    }

    public static WorkloadOrchestratorSettings Strip(WorkloadOrchestratorSettings document)
    {
        var entries = Entries(document);
        foreach (var key in GatewaySettingsKeys.Urls)
        {
            foreach (var (provider, entry) in entries)
            {
                if (GatewaySettingsKeys.MatchesProvider(provider.Value, key.Provider))
                {
                    RemoveKey(entry, key);
                }
            }
        }

        return Rebuild(document, entries);
    }

    public static bool HoldsOnlyUrls(WorkloadOrchestratorSettings document)
    {
        var stripped = Strip(document);
        var remaining = stripped with
        {
            Providers = stripped.Providers
                .Where(pair => pair.Value.ValueKind is not JsonValueKind.Object || pair.Value.EnumerateObject().Any())
                .ToDictionary(pair => pair.Key, pair => pair.Value),
        };
        return JsonNode.DeepEquals(JsonSerializer.SerializeToNode(remaining), JsonSerializer.SerializeToNode(new WorkloadOrchestratorSettings()));
    }

    public static WorkloadOrchestratorSettings Carry(WorkloadOrchestratorSettings submitted, WorkloadOrchestratorSettings stored) =>
        With(submitted, Read(stored) with { KubernetesNamespace = null });

    private static string? Value(WorkloadOrchestratorSettings document, GatewaySettingsKey key)
    {
        foreach (var (provider, entry) in document.Providers)
        {
            if (!GatewaySettingsKeys.MatchesProvider(provider.Value, key.Provider) || entry.ValueKind is not JsonValueKind.Object)
            {
                continue;
            }

            foreach (var property in entry.EnumerateObject())
            {
                if (GatewaySettingsKeys.MatchesEntryKey(property.Name, key) && property.Value.ValueKind is JsonValueKind.String)
                {
                    return property.Value.GetString();
                }
            }
        }

        return null;
    }

    private static Dictionary<WorkloadProviderId, JsonObject> Entries(WorkloadOrchestratorSettings document)
    {
        var entries = new Dictionary<WorkloadProviderId, JsonObject>();
        foreach (var (provider, entry) in document.Providers)
        {
            entries[provider] = JsonNode.Parse(entry.GetRawText()) as JsonObject ?? new JsonObject();
        }

        return entries;
    }

    private static bool RemoveKey(JsonObject entry, GatewaySettingsKey key)
    {
        var removed = false;
        foreach (var name in entry.Select(property => property.Key).Where(name => GatewaySettingsKeys.MatchesEntryKey(name, key)).ToList())
        {
            removed |= entry.Remove(name);
        }

        return removed;
    }

    private static WorkloadOrchestratorSettings Rebuild(
        WorkloadOrchestratorSettings document, Dictionary<WorkloadProviderId, JsonObject> entries) =>
        document with
        {
            Providers = entries.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value)),
        };
}
