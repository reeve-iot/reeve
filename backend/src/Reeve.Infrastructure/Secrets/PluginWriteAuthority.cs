using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public static class PluginWriteAuthority
{
    public static bool CanWriteInstanceReferences(IReadOnlyDictionary<string, string> prior,
        IReadOnlyDictionary<string, string> merged) => !SecretReferenceMerge.HasBindingChanges(prior, merged);

    public static bool CanDeleteInstanceConfig(IReadOnlyDictionary<string, string> prior) =>
        !prior.Values.Any(SecretReferenceParser.IsReference);

    public static bool IsInstanceSettingsValueKey(string integrationKey, string settingKey) =>
        string.Equals(settingKey, "settings", StringComparison.Ordinal)
        && Guid.TryParseExact(integrationKey, "N", out _);
}
