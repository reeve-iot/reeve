using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Secrets;

public interface ISecretReferenceReader
{
    Task<IReadOnlyList<SecretReferenceOccurrence>> GetSecretReferenceOccurrencesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<Guid, string>> GetEnabledPluginNamesAsync(CancellationToken cancellationToken);
}

public sealed record SecretReferenceOccurrence(string Reference, string OwnerType, string Owner, string Path)
{
    public const string PluginInstance = "plugin-instance";
}

public sealed class SecretReferenceReader(IServiceScopeFactory scopes,
    ILogger<SecretReferenceReader> logger, IConfiguration configuration) : ISecretReferenceReader
{
    public static IReadOnlySet<string> CollectRefreshReferences(IEnumerable<SecretReferenceOccurrence> occurrences) =>
        occurrences.Where(item => item.OwnerType != "setting")
            .Select(item => item.Reference).ToHashSet(StringComparer.Ordinal);

    public async Task<IReadOnlyDictionary<Guid, string>> GetEnabledPluginNamesAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstances.AsNoTracking()
            .Where(row => row.IsEnabled)
            .ToDictionaryAsync(row => row.Id, row => row.DisplayName, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SecretReferenceOccurrence>> GetSecretReferenceOccurrencesAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IntegrationSettingsStore>();
        var registry = scope.ServiceProvider.GetRequiredService<PluginRegistry>();
        var instances = await db.PluginInstances.AsNoTracking()
            .Select(row => new { row.Id, row.PluginTypeId, row.SensitiveFieldNamesJson }).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var found = new List<SecretReferenceOccurrence>();
        foreach (var row in instances)
        {
            var fieldSet = SecretBearingFields.Of(registry.Find(row.PluginTypeId)?.ConfigurationSchema,
                PluginSensitiveFields.Union(null, row.SensitiveFieldNamesJson));
            var config = await store.GetRawInstanceConfigAsync(row.Id, cancellationToken).ConfigureAwait(false);
            foreach (var pair in config)
                if (fieldSet.Allows(pair.Key) && SecretReferenceParser.IsReference(pair.Value))
                    found.Add(new(pair.Value[4..], SecretReferenceOccurrence.PluginInstance, row.Id.ToString(), pair.Key));
        }
        var workloads = scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>();
        var workloadInstances = await workloads.ListAllAsync(cancellationToken).ConfigureAwait(false);
        var pluginTypeByInstance = instances.ToDictionary(row => row.Id, row => row.PluginTypeId);
        var pluginTypes = workloadInstances.Select(row => pluginTypeByInstance.GetValueOrDefault(row.GroupInstanceId))
            .Where(type => type is not null).Distinct(StringComparer.Ordinal).ToArray();
        var installations = await db.PluginInstallations.AsNoTracking().Where(row => pluginTypes.Contains(row.PluginTypeId))
            .ToDictionaryAsync(row => row.PluginTypeId, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        var passwordNamesByType = ReadPasswordNamesByType(installations, pluginTypes);
        foreach (var instance in workloadInstances)
            CollectWorkloadInstanceReferences(instance, pluginTypeByInstance, passwordNamesByType, found);
        found.AddRange(CollectSettingReferences(configuration));
        return found;
    }

    private Dictionary<string, IReadOnlySet<string>?> ReadPasswordNamesByType(
        Dictionary<string, Reeve.Domain.Entities.PluginInstallation> installations, IEnumerable<string?> pluginTypes)
    {
        var passwordNamesByType = new Dictionary<string, IReadOnlySet<string>?>(StringComparer.Ordinal);
        foreach (var pluginType in pluginTypes)
        {
            var installation = installations.GetValueOrDefault(pluginType!);
            if (installation is null || installation.ArtifactManifestJson is null) continue;
            var names = ReadWorkloadPasswordNames(installation.ArtifactManifestJson);
            if (names is null)
                logger.LogWarning("Secret refresh is collecting all workload references for plugin type {PluginTypeId}: its artifact manifest is malformed.", pluginType);
            else
                passwordNamesByType[pluginType!] = names;
        }
        return passwordNamesByType;
    }

    private static void CollectWorkloadInstanceReferences(
        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance instance,
        Dictionary<Guid, string> pluginTypeByInstance,
        Dictionary<string, IReadOnlySet<string>?> passwordNamesByType,
        List<SecretReferenceOccurrence> found)
    {
        IReadOnlySet<string>? passwordNames = null;
        var manifestKnown = pluginTypeByInstance.TryGetValue(instance.GroupInstanceId, out var pluginType)
            && passwordNamesByType.TryGetValue(pluginType, out passwordNames);
        foreach (var (name, value) in instance.GetResolvedParameters())
            if (ShouldRefreshWorkloadParameter(name, manifestKnown, passwordNames)
                && value is not null && SecretReferenceParser.IsReference(value))
                found.Add(new(value[4..], "workload", instance.Id.ToString(), name));
    }

    internal static IReadOnlyList<SecretReferenceOccurrence> CollectSettingReferences(IConfiguration configuration) =>
        configuration.AsEnumerable()
            .Where(pair => pair.Key.EndsWith("_REF", StringComparison.OrdinalIgnoreCase)
                && Reeve.Application.Secrets.SecretSettingNames.IsKnown(pair.Key[..^4].Replace("__", ":", StringComparison.Ordinal))
                && !string.IsNullOrWhiteSpace(pair.Value))
            .Select(pair => new SecretReferenceOccurrence(
                pair.Value!.StartsWith("ref:", StringComparison.Ordinal) ? pair.Value[4..] : pair.Value,
                "setting", "deployment", pair.Key[..^4]))
            .ToArray();

    internal static IReadOnlySet<string>? ReadWorkloadPasswordNames(string manifestJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(manifestJson);
            if (!TryGetWorkloadsArray(document.RootElement, out var workloads)) return null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var workload in workloads.EnumerateArray())
            {
                if (!TryAddPasswordParameterNames(workload, names)) return null;
            }
            return names;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static bool TryGetWorkloadsArray(System.Text.Json.JsonElement root, out System.Text.Json.JsonElement workloads)
    {
        workloads = default;
        return root.ValueKind == System.Text.Json.JsonValueKind.Object
            && root.TryGetProperty("deployment", out var deployment)
            && deployment.ValueKind == System.Text.Json.JsonValueKind.Object
            && deployment.TryGetProperty("workloads", out workloads)
            && workloads.ValueKind == System.Text.Json.JsonValueKind.Array;
    }

    private static bool TryAddPasswordParameterNames(System.Text.Json.JsonElement workload, HashSet<string> names)
    {
        if (workload.ValueKind != System.Text.Json.JsonValueKind.Object
            || !workload.TryGetProperty("parameters", out var parameters)) return true;
        if (parameters.ValueKind != System.Text.Json.JsonValueKind.Array) return false;
        foreach (var parameter in parameters.EnumerateArray())
        {
            if (parameter.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            if (!parameter.TryGetProperty("type", out var type) || !parameter.TryGetProperty("name", out var name)) continue;
            if (type.ValueKind != System.Text.Json.JsonValueKind.String || name.ValueKind != System.Text.Json.JsonValueKind.String) return false;
            if (string.Equals(type.GetString(), "password", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(name.GetString())) names.Add(name.GetString()!);
        }
        return true;
    }

    internal static bool ShouldRefreshWorkloadParameter(string name, bool manifestKnown, IReadOnlySet<string>? passwordNames) =>
        !manifestKnown || passwordNames?.Contains(name) == true;
}
