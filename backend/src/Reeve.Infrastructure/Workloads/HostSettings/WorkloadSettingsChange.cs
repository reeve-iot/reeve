using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public static class WorkloadSettingsChange
{
    public static WorkloadOrchestratorSettings ReplaceProviderEntry(
        IWorkloadOrchestratorSettingsRules rules,
        WorkloadOrchestratorSettings stored,
        WorkloadProviderId provider,
        JsonElement entry)
    {
        if (entry.ValueKind is not JsonValueKind.Object)
        {
            throw new WorkloadOrchestratorSettingsValidationException($"The '{provider}' provider settings must be a JSON object.");
        }

        var submitted = new Dictionary<WorkloadProviderId, JsonElement>(stored.Providers)
        {
            [provider] = KeepOmittedSecrets(rules, stored, provider, entry),
        };
        try
        {
            return WorkloadSettingsSubmission.Resolve(rules, stored with { Providers = submitted }, stored);
        }
        catch (JsonException ex)
        {
            throw new WorkloadOrchestratorSettingsValidationException($"The '{provider}' provider settings are not valid: {ex.Message}");
        }
    }

    public static WorkloadOrchestratorSettings ReplaceSelection(
        IWorkloadOrchestratorSettingsRules rules, WorkloadOrchestratorSettings stored, WorkloadOrchestratorConfig selection) =>
        selection.Mirrors is null
            ? throw new ArgumentException("The selection needs a mirrors list; send an empty one for none.")
            : WorkloadSettingsSubmission.Resolve(
            rules,
            stored with
            {
                Provider = selection.Provider,
                AllowUnpinnedImages = selection.AllowUnpinnedImages,
                Mirrors = selection.Mirrors,
            },
            stored);

    public static WorkloadOrchestratorSettings SetPaused(WorkloadOrchestratorSettings stored, bool paused) =>
        stored with { ReconciliationPaused = paused };

    private static JsonElement KeepOmittedSecrets(
        IWorkloadOrchestratorSettingsRules rules, WorkloadOrchestratorSettings stored, WorkloadProviderId provider, JsonElement entry)
    {
        var node = JsonNode.Parse(entry.GetRawText())!;
        var storedEntry = stored.Entry(provider);
        var storedNode = storedEntry.ValueKind is JsonValueKind.Object ? JsonNode.Parse(storedEntry.GetRawText()) : null;
        var fields = rules.Secrets(stored).Where(field => field.Provider == provider).ToList();
        foreach (var secret in fields)
        {
            var segments = Segments(secret.Path);
            if (storedNode is not null && AbsentContainer(node, segments) is { } missing)
            {
                var copied = Descend(storedNode, segments[..(missing + 1)])?.DeepClone();
                if (copied is not null && Descend(node, segments[..missing]) is JsonObject owner)
                {
                    owner[segments[missing]] = copied;
                    foreach (var inside in fields.Where(field => Segments(field.Path).Take(missing + 1).SequenceEqual(segments[..(missing + 1)])))
                    {
                        Set(node, inside.Path, WorkloadSecretMask.Sentinel);
                    }
                }

                continue;
            }

            if (Omitted(node, secret.Path))
            {
                Set(node, secret.Path, WorkloadSecretMask.Sentinel);
            }
        }

        return JsonSerializer.SerializeToElement(node);
    }

    private static int? AbsentContainer(JsonNode root, string[] segments)
    {
        JsonNode? current = root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (current is JsonObject obj && !obj.ContainsKey(segments[index]))
            {
                return index;
            }

            current = Descend(current!, [segments[index]]);
            if (current is null)
            {
                return null;
            }
        }

        return null;
    }

    private static bool Omitted(JsonNode root, string pointer)
    {
        var segments = Segments(pointer);
        var parent = Descend(root, segments[..^1]);
        return parent switch
        {
            JsonObject obj => !obj.ContainsKey(segments[^1]),
            _ => false,
        };
    }

    private static void Set(JsonNode root, string pointer, string value)
    {
        var segments = Segments(pointer);
        if (Descend(root, segments[..^1]) is JsonObject parent)
        {
            parent[segments[^1]] = value;
        }
    }

    private static JsonNode? Descend(JsonNode root, string[] segments)
    {
        JsonNode? current = root;
        foreach (var segment in segments)
        {
            current = current switch
            {
                JsonObject obj => obj.TryGetPropertyValue(segment, out var child) ? child : null,
                JsonArray array when int.TryParse(segment, out var index) && index >= 0 && index < array.Count => array[index],
                _ => null,
            };
        }

        return current;
    }

    private static string[] Segments(string pointer) =>
        [.. pointer.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(segment => segment.Replace("~1", "/").Replace("~0", "~"))];
}
