using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests;

internal static class InstalledPluginTypeApi
{
    public static Task<HttpResponseMessage> CreateInstanceAfterInstallAsync(
        this WebApplicationFactory<Program> factory,
        string pluginTypeId,
        string displayName,
        IReadOnlyDictionary<string, string?>? deploymentParameters = null,
        bool isEnabled = false,
        IReadOnlyCollection<PluginConfigField>? configurationSchema = null)
    {
        factory.Services.GetRequiredService<PluginRegistry>()
            .TryRegister(new StubInstalledPluginFactory(pluginTypeId, configurationSchema ?? []), PluginFactoryOrigin.HotNativeInstall, null);

        return factory.CreateClient().PostAsJsonAsync(
            "/api/plugins/instances",
            new CreatePluginInstanceRequest(
                pluginTypeId,
                displayName,
                isEnabled,
                Config: new Dictionary<string, string>(StringComparer.Ordinal),
                Grant: null,
                DeploymentParameters: deploymentParameters));
    }
}

internal sealed class StubInstalledPluginFactory(string pluginTypeId, IReadOnlyCollection<PluginConfigField> configurationSchema)
    : IPluginFactory
{
    public string PluginTypeId { get; } = pluginTypeId;
    public string DisplayName => "Installed Fixture Plugin";
    public string Description => "Test stub standing in for a hot-registered native install.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema { get; } = configurationSchema;

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        throw new NotSupportedException("The installed-plugin stub is never started.");
}
