using System.Text.Json;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginPackaging.Tests;

internal sealed class AcceptingHostRules : IPluginManifestHostRules
{
    public List<string> Calls { get; } = [];

    public string? AbiRefusal { get; init; }

    public string? HostTokenRefusal { get; init; }

    public string? DeploymentRefusal { get; init; }

    public string? FactoryRefusal { get; init; }

    public string? RefuseAbiVersion(string abiVersion)
    {
        Calls.Add("abi");
        return AbiRefusal;
    }

    public string? RefuseHostToken(string token, IReadOnlyList<string> accepted)
    {
        Calls.Add("host");
        return HostTokenRefusal;
    }

    public string? RefuseDeployment(JsonElement deployment)
    {
        Calls.Add("deployment");
        return DeploymentRefusal;
    }

    public IReadOnlyList<string> ValidateDeclaredFactory(string pluginTypeId, PluginFactoryDescriptor factory)
    {
        Calls.Add("declared");
        return FactoryRefusal is { } refusal ? [refusal] : [];
    }
}
