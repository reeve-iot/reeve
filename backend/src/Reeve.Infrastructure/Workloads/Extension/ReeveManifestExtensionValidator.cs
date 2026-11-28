using System.Collections.Frozen;
using System.Text.Json;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;

namespace Reeve.Infrastructure.Workloads.Extension;

public sealed class ReeveManifestExtensionValidator : IWorkloadExtensionValidator
{
    public static readonly IReadOnlyList<IWorkloadExtensionValidator> Registered =
        new IWorkloadExtensionValidator[] { new ReeveManifestExtensionValidator() };

    private const string BootstrapPrefix = "bootstrap:";

    private static readonly HashSet<string> Keys = new(StringComparer.Ordinal) { "protocol", "apiSchema" };

    private static readonly HashSet<string> ProtocolKeys = new(StringComparer.Ordinal) { "version", "minSupported" };

    private static readonly HashSet<string> KnownModes = new(StringComparer.Ordinal)
    {
        WorkloadHealthMode.Container.Value, WorkloadHealthMode.Http.Value, ReeveHealthModes.AdapterSession.Value,
    };

    private static readonly FrozenSet<string> ResolvedBootstrapKeys = new[]
    {
        "gatewayUrl", "backendBaseUrl", "workloadToken", "trustedCaCertificates",
    }.ToFrozenSet(StringComparer.Ordinal);

    public string Namespace => ReeveWorkloadExtension.ExtensionNamespace;

    public IReadOnlySet<string> BootstrapKeys => ResolvedBootstrapKeys;

    public bool Required => true;

    public void Validate(
        JsonElement workload, JsonElement extension, string path, ICollection<DeploymentValidationError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var workloadPath = WorkloadPath(path);
        ValidateHealthMode(workload, workloadPath, errors);

        foreach (var property in extension.EnumerateObject())
        {
            if (!Keys.Contains(property.Name))
            {
                errors.Add(new($"{path}.{property.Name}", $"Unknown key '{property.Name}' in the 'reeve' extension namespace.", DeploymentValidationCodes.UnknownKey));
            }
        }

        ValidateProtocol(extension, path, errors);
        ValidateApiSchema(extension, path, errors);
    }

    private static void ValidateHealthMode(
        JsonElement workload, string workloadPath, ICollection<DeploymentValidationError> errors)
    {
        if (ReadHealthMode(workload) is not { } value || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!KnownModes.Contains(value))
        {
            errors.Add(new(
                $"{workloadPath}.health.mode",
                $"health.mode '{value}' is not a mode this host understands (container, http, adapter-session).",
                DeploymentValidationCodes.UnknownEnumValue));
        }
    }

    private static string? ReadHealthMode(JsonElement workload)
        => workload.ValueKind == JsonValueKind.Object
            && workload.TryGetProperty("health", out var health)
            && health.ValueKind == JsonValueKind.Object
            && health.TryGetProperty("mode", out var mode)
            && mode.ValueKind == JsonValueKind.String
                ? mode.GetString()
                : null;

    private static string WorkloadPath(string extensionPath)
    {
        var namespaceSuffix = ".extensions." + ReeveWorkloadExtension.ExtensionNamespace;
        return extensionPath.EndsWith(namespaceSuffix, StringComparison.Ordinal)
            ? extensionPath[..^namespaceSuffix.Length]
            : extensionPath;
    }

    private static void ValidateProtocol(JsonElement extension, string path, ICollection<DeploymentValidationError> errors)
    {
        var protocolPath = $"{path}.protocol";
        if (!extension.TryGetProperty("protocol", out var protocol) || protocol.ValueKind == JsonValueKind.Null)
        {
            errors.Add(new(protocolPath, "Required field 'protocol' is missing.", DeploymentValidationCodes.MissingField));
            return;
        }

        if (protocol.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new(protocolPath, $"Field 'protocol' must be an object but was {protocol.ValueKind}.", DeploymentValidationCodes.WrongType));
            return;
        }

        foreach (var property in protocol.EnumerateObject())
        {
            if (!ProtocolKeys.Contains(property.Name))
            {
                errors.Add(new($"{protocolPath}.{property.Name}", $"Unknown key '{property.Name}' in 'protocol'.", DeploymentValidationCodes.UnknownKey));
            }
        }

        var version = ReadRequiredString(protocol, "version", $"{protocolPath}.version", errors);
        var minSupported = ReadRequiredString(protocol, "minSupported", $"{protocolPath}.minSupported", errors);

        var versionOk = string.IsNullOrEmpty(version) || WorkloadPathPolicy.IsNumericVersion(version);
        var minOk = string.IsNullOrEmpty(minSupported) || WorkloadPathPolicy.IsNumericVersion(minSupported);
        if (!versionOk)
        {
            errors.Add(new($"{protocolPath}.version", $"protocol.version '{version}' must be a numeric-version string (e.g. 1, 1.2).", ReeveDeploymentValidationCodes.InvalidProtocolVersion));
        }

        if (!minOk)
        {
            errors.Add(new($"{protocolPath}.minSupported", $"protocol.minSupported '{minSupported}' must be a numeric-version string (e.g. 1, 1.2).", ReeveDeploymentValidationCodes.InvalidProtocolVersion));
        }

        if (versionOk && minOk && !string.IsNullOrEmpty(version) && !string.IsNullOrEmpty(minSupported)
            && WorkloadPathPolicy.CompareNumericVersions(minSupported, version) > 0)
        {
            errors.Add(new(
                $"{protocolPath}.minSupported",
                $"protocol.minSupported '{minSupported}' cannot exceed protocol.version '{version}' (the accepted floor cannot be above the native version).",
                ReeveDeploymentValidationCodes.ProtocolFloorAboveVersion));
        }
    }

    private static void ValidateApiSchema(JsonElement extension, string path, ICollection<DeploymentValidationError> errors)
    {
        if (!extension.TryGetProperty("apiSchema", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        var apiPath = $"{path}.apiSchema";
        if (element.ValueKind != JsonValueKind.String)
        {
            errors.Add(new(apiPath, $"Field 'apiSchema' must be a string but was {element.ValueKind}.", DeploymentValidationCodes.WrongType));
            return;
        }

        var raw = element.GetString() ?? string.Empty;
        if (raw.Length is 0 or > 9 || !raw.All(char.IsAsciiDigit))
        {
            errors.Add(new(
                apiPath,
                $"apiSchema '{raw}' must be a non-negative integer of at most 9 digits (e.g. 1, 2). It is the "
                + "module↔sidecar pair contract, declared independently of protocol.version/minSupported (the "
                + "session envelope) and compared by equality, so it carries no dotted components.",
                ReeveDeploymentValidationCodes.InvalidApiSchema));
        }
    }

    private static string? ReadRequiredString(
        JsonElement parent, string name, string path, ICollection<DeploymentValidationError> errors)
    {
        if (!parent.TryGetProperty(name, out var element))
        {
            errors.Add(new(path, $"Required field '{name}' is missing.", DeploymentValidationCodes.MissingField));
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            errors.Add(new(path, $"Field '{name}' must be a string but was {element.ValueKind}.", DeploymentValidationCodes.WrongType));
            return null;
        }

        var value = element.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add(new(path, $"Field '{name}' must not be empty.", DeploymentValidationCodes.MissingField));
            return null;
        }

        return value;
    }
}
