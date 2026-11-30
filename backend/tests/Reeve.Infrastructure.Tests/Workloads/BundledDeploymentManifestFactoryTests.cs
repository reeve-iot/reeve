using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class BundledDeploymentManifestFactoryTests
{
    private static readonly IReadOnlyList<IWorkloadExtensionValidator> NoValidators = [];

    [Fact]
    public void DeploymentManifestJson_default_is_null_for_a_factory_that_does_not_override_it()
    {
        IPluginFactory factory = new NonBundledFactory();

        factory.DeploymentManifestJson.Should().BeNull();
    }

    [Fact]
    public void A_factory_sourced_manifest_derives_the_same_consented_profile_as_an_equivalent_external_manifest()
    {
        const string privilegedJson = """
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "vd-service",
              "displayName": "Virtual devices",
              "image": { "ref": "reg/img", "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
              "kind": "single-node",
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } },
              "network": { "hostNetwork": true },
              "privileges": { "runAsRoot": true }
            }
          ]
        }
        """;

        var fromFactory = BundledDeploymentManifestReader.Parse(privilegedJson, NoValidators);
        fromFactory.Should().NotBeNull();

        var profile = PluginRepositoryService.DeriveConsentedDeploymentProfile(
            fromFactory!, operatorParameters: null, provider: KubernetesProvider.Descriptor);

        profile.Workloads.Should().ContainKey("vd-service");
        var consented = profile.Workloads["vd-service"];
        consented.HostNetwork.Should().BeTrue("the factory-sourced manifest's privileged network flag must survive derivation");
        consented.RunAsRoot.Should().BeTrue("the factory-sourced manifest's runAsRoot must survive derivation");
    }

    private sealed class BundledFactory : IPluginFactory
    {
        public BundledFactory(string pluginTypeId, string? deploymentJson)
        {
            PluginTypeId = pluginTypeId;
            DeploymentManifestJson = deploymentJson;
        }

        public string PluginTypeId { get; }
        public string DisplayName => PluginTypeId;
        public string Description => string.Empty;
        public PluginCategory Category => PluginCategory.InputOutput;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => throw new NotSupportedException();

        public string? DeploymentManifestJson { get; }
    }

    private sealed class NonBundledFactory : IPluginFactory
    {
        public string PluginTypeId => "external.thing";
        public string DisplayName => "External";
        public string Description => string.Empty;
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => throw new NotSupportedException();
    }
}
