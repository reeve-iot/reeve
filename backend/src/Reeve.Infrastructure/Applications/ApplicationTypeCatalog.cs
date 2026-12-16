using System.Text.Json;
using Reeve.Domain.Applications;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;

namespace Reeve.Infrastructure.Applications;

public sealed record ApplicationType(
    string TypeId,
    string DisplayName,
    string Version,
    string DeploymentJson,
    DeploymentManifest Deployment,
    bool Singleton);

public interface IApplicationTypeCatalog
{
    IReadOnlyList<ApplicationType> Types { get; }

    ApplicationType? Find(string? typeId);
}

public sealed class ApplicationTypeCatalog : IApplicationTypeCatalog
{
    private static readonly (string TypeId, string DisplayName, bool Singleton)[] BuiltIn =
    [
        ("matter-bridge", "Matter bridge", true),
        (PluginPoolApplication.TypeId, "Plugin pool", false),
        (MediaPlaneApplication.TypeId, "Media plane", true),
    ];

    public ApplicationTypeCatalog()
        : this(HostVersion.Current)
    {
    }

    internal ApplicationTypeCatalog(string version)
    {
        Types = [.. BuiltIn.Select(type => Load(type.TypeId, type.DisplayName, type.Singleton, version))];
    }

    public IReadOnlyList<ApplicationType> Types { get; }

    public static bool IsApplicationTypeId(string? typeId)
        => typeId is not null && BuiltIn.Any(type => string.Equals(type.TypeId, typeId, StringComparison.OrdinalIgnoreCase));

    public ApplicationType? Find(string? typeId)
        => typeId is null ? null : Types.FirstOrDefault(type => string.Equals(type.TypeId, typeId, StringComparison.Ordinal));

    public static DeploymentManifest? Parse(string deploymentJson, out IReadOnlyList<DeploymentValidationError> errors)
    {
        using var document = JsonDocument.Parse(deploymentJson);
        return DeploymentManifestParser.Parse(
            document.RootElement.Clone(), Reeve.PluginDeployment.ReeveManifestExtensionValidator.Registered, out errors);
    }

    private static ApplicationType Load(string typeId, string displayName, bool singleton, string version)
    {
        ApplicationTypeIdForm.Require(typeId, nameof(typeId));
        var resource = $"Reeve.Applications.{typeId}.json";
        using var stream = typeof(ApplicationTypeCatalog).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The application type '{typeId}' has no built-in manifest '{resource}'.");
        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        var deployment = Parse(json, out var errors);
        if (deployment is null || errors.Count > 0)
        {
            throw new InvalidOperationException(
                $"The built-in manifest of the application type '{typeId}' is refused: "
                + string.Join("; ", errors.Select(error => $"{error.Path}: {error.Message}")));
        }

        return new ApplicationType(typeId, displayName, version, json, deployment, singleton);
    }
}
