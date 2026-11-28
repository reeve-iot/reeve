using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public sealed class WorkloadSecretProtection(IDataProtectionProvider dataProtection, IWorkloadOrchestratorSettingsRules rules)
{
    public const string Purpose = "Reeve.Workloads.HostSettings";

    internal const string Prefix = "enc:";

    private readonly IDataProtector protector = dataProtection.CreateProtector(Purpose);

    public WorkloadOrchestratorSettings Protect(WorkloadOrchestratorSettings plaintext) =>
        Rewrite(plaintext, field => Prefix + protector.Protect(field.Value), unreadable: null);

    public WorkloadOrchestratorSettings Unprotect(WorkloadOrchestratorSettings stored, ICollection<WorkloadSecretField>? unreadable = null) =>
        Rewrite(stored, field => Reveal(field, unreadable), unreadable);

    internal static WorkloadOrchestratorSettings Replace(
        WorkloadOrchestratorSettings document, IEnumerable<(WorkloadSecretField Field, string Value)> replacements)
    {
        var entries = document.Providers.ToDictionary(pair => pair.Key, pair => JsonNode.Parse(pair.Value.GetRawText()));
        foreach (var (field, value) in replacements)
        {
            if (entries.TryGetValue(field.Provider, out var entry) && entry is not null)
            {
                SetAt(entry, field.Path, value);
            }
        }

        return document with
        {
            Providers = entries.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value)),
        };
    }

    private WorkloadOrchestratorSettings Rewrite(
        WorkloadOrchestratorSettings document, Func<WorkloadSecretField, string> transform, ICollection<WorkloadSecretField>? unreadable) =>
        Replace(document, rules.Secrets(document).Select(field => (field, transform(field))).ToList());

    private string Reveal(WorkloadSecretField field, ICollection<WorkloadSecretField>? unreadable)
    {
        if (!field.Value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The stored secret at '{field.Path}' of provider '{field.Provider}' is not protected, and is not read as plaintext.");
        }

        try
        {
            return protector.Unprotect(field.Value[Prefix.Length..]);
        }
        catch (CryptographicException)
        {
            unreadable?.Add(field);
            return string.Empty;
        }
    }

    private static void SetAt(JsonNode root, string pointer, string value)
    {
        var segments = pointer.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(segment => segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))
            .ToArray();
        var current = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = Child(current, segments[i]) ?? throw new InvalidOperationException($"No value at '{pointer}'.");
        }

        var last = segments[^1];
        if (current is JsonArray array)
        {
            array[int.Parse(last, System.Globalization.CultureInfo.InvariantCulture)] = value;
        }
        else
        {
            current[last] = value;
        }
    }

    private static JsonNode? Child(JsonNode node, string segment) => node is JsonArray array
        ? array[int.Parse(segment, System.Globalization.CultureInfo.InvariantCulture)]
        : node[segment];
}
