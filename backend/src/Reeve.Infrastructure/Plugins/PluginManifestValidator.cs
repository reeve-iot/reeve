using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginManifestValidator
{
    private static readonly HashSet<string> KnownMatcherTypes =
        new(StringComparer.OrdinalIgnoreCase) { "mdns", "ssdp", "usb", "ble", "dhcp", "bluetooth" };

    public static IReadOnlyList<string> Validate(
        IPluginFactory factory,
        IReadOnlyCollection<string>? allowNonPkcePluginTypes = null,
        IReadOnlyCollection<string>? manifestHosts = null,
        IReadOnlyList<PluginDiscoveryMatcher>? declaredMatchers = null)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(factory.PluginTypeId))
            errors.Add("PluginTypeId must not be empty.");

        CheckDisplayName(factory.DisplayName, errors);
        CheckFieldNames(factory.ConfigurationSchema.Select(field => field.Name), errors);
        CheckMatchers(declaredMatchers ?? factory.DiscoveryMatchers, errors);

        if (PluginCapabilities.Of<IConfigFlowFactory>(factory) is { StartStep: { } start })
        {
            ValidateOAuth2Recursively(start, factory.PluginTypeId, allowNonPkcePluginTypes, errors);
        }

        CheckRequests(
            factory.RequestedPermissions ?? Array.Empty<string>(),
            factory.RequestedDeviceTypes ?? Array.Empty<string>(),
            factory.RequestedHosts ?? Array.Empty<string>(),
            PluginConfigHostToken.FactoryFaults(factory, manifestHosts).Select(f => f.Message),
            errors);

        return errors;
    }

    internal static IReadOnlyList<string> ValidateDeclared(string pluginTypeId, PluginFactoryDescriptor factory)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(pluginTypeId))
            errors.Add("PluginTypeId must not be empty.");

        CheckDisplayName(factory.DisplayName, errors);
        CheckFieldNames(factory.ConfigurationSchema.Select(field => field.Name), errors);
        CheckMatchers(factory.DiscoveryMatchers, errors);
        CheckRequests(factory.RequestedPermissions, factory.RequestedDeviceTypes, factory.RequestedHosts, [], errors);

        return errors;
    }

    private static void CheckDisplayName(string displayName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            errors.Add("DisplayName must not be empty.");
    }

    private static void CheckFieldNames(IEnumerable<string> names, List<string> errors)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
                errors.Add("A ConfigurationSchema field has an empty Name.");
            else if (!seen.Add(name))
                errors.Add($"Duplicate ConfigurationSchema field name: '{name}'.");
        }
    }

    private static void CheckMatchers(IReadOnlyList<PluginDiscoveryMatcher> matchers, List<string> errors)
    {
        for (var i = 0; i < matchers.Count; i++)
        {
            var matcher = matchers[i];

            if (!string.IsNullOrWhiteSpace(matcher.Type) && !KnownMatcherTypes.Contains(matcher.Type))
            {
                errors.Add($"discoveryMatchers[{i}]: unknown type '{matcher.Type}'. Known types: {string.Join(", ", KnownMatcherTypes)}.");
            }

            if (matcher.Criteria == null || matcher.Criteria.Count == 0)
            {
                errors.Add($"discoveryMatchers[{i}]: 'criteria' must not be null or empty.");
            }
        }
    }

    private static void CheckRequests(
        IReadOnlyList<string> permissions,
        IReadOnlyList<string> deviceTypes,
        IReadOnlyList<string> hosts,
        IEnumerable<string> configHostFaults,
        List<string> errors)
    {
        foreach (var code in permissions)
        {
            if (string.IsNullOrWhiteSpace(code))
                errors.Add("RequestedPermissions contains a blank code.");
            else if (!PluginPermissions.IsKnown(code))
                errors.Add($"RequestedPermissions contains an unknown permission code '{code}'.");
        }

        foreach (var typeName in deviceTypes)
        {
            if (string.IsNullOrWhiteSpace(typeName))
                errors.Add("RequestedDeviceTypes contains a blank device-type name.");
            else if (!PluginDeviceTypeScope.TryParseName(typeName, out _))
                errors.Add($"RequestedDeviceTypes contains an unknown or unscopable device-type name '{typeName}'.");
        }

        var sawAnyHost = false;
        var hostTokenCount = 0;
        foreach (var host in hosts)
        {
            hostTokenCount++;
            if (string.IsNullOrWhiteSpace(host)) { errors.Add("RequestedHosts contains a blank host token."); continue; }
            var token = host.Trim();
            if (token.Contains(',')) { errors.Add($"RequestedHosts token '{token}' must not contain a comma."); continue; }
            if (token == "*") { sawAnyHost = true; continue; }
            if (PluginConfigHostToken.IsConfigToken(token)) continue;
            if (SsrfHostPattern.TryParse(token) is null)
                errors.Add($"RequestedHosts contains an invalid host pattern '{token}'.");
        }
        errors.AddRange(configHostFaults);
        if (sawAnyHost && hostTokenCount > 1)
            errors.Add("RequestedHosts may not mix the \"*\" (any-host) token with specific host patterns.");
        var declaresHostScoped = PluginPermissions.DeclaresHostScopedCode(permissions);
        var hostScopedNames = string.Join("' or '", PluginPermissions.HostScopedCodes);
        if (hostTokenCount > 0 && !declaresHostScoped)
            errors.Add($"RequestedHosts requires the '{hostScopedNames}' permission.");
        if (declaresHostScoped && hostTokenCount == 0)
            errors.Add($"Permission '{hostScopedNames}' requires a non-empty RequestedHosts list, or the explicit \"*\" token.");
    }

    private static void ValidateOAuth2Recursively(
        ConfigFlowStep step,
        string pluginTypeId,
        IReadOnlyCollection<string>? allowNonPkcePluginTypes,
        List<string> errors)
    {
        if (step.Mode != ConfigFlowStepMode.OAuth2) return;
        if (step.OAuth2Definition is null)
        {
            errors.Add($"OAuth2 step '{step.Id}' has no OAuth2Definition.");
            return;
        }
        var def = step.OAuth2Definition;
        if (!string.Equals(def.AuthorizationEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("oauth_endpoint_must_be_https");
        }
        if (!string.Equals(def.TokenEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("oauth_endpoint_must_be_https");
        }
        if (!def.Pkce && (allowNonPkcePluginTypes is null || !allowNonPkcePluginTypes.Contains(pluginTypeId)))
        {
            errors.Add("non_pkce_disabled");
        }
    }
}
