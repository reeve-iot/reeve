using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class SystemPluginBootstrapOwnedUnitTests
{
    private const string SystemPluginTypeId = "discovery-host";

    private const string DeploymentJson = """
    {
      "schemaVersion": 1,
      "workloads": [
        {
          "id": "discovery",
          "displayName": "Discovery host",
          "image": {
            "ref": "registry.example.com/reeve/discovery-host",
            "digest": "sha256:1111111111111111111111111111111111111111111111111111111111111111",
            "platforms": ["linux/amd64"]
          },
          "kind": "single-node",
          "health": { "mode": "container" },
          "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
        }
      ]
    }
    """;

    [Fact]
    public async Task Deterministic_instance_id_is_stable_for_a_plugin_type()
    {
        SystemPluginBootstrapOwnedUnit.DeterministicInstanceId(SystemPluginTypeId)
            .Should().Be(SystemPluginBootstrapOwnedUnit.DeterministicInstanceId(SystemPluginTypeId),
                "a stable id is what lets a concurrent duplicate insert collide on the PK rather than create a second row");
        SystemPluginBootstrapOwnedUnit.DeterministicInstanceId("a")
            .Should().NotBe(SystemPluginBootstrapOwnedUnit.DeterministicInstanceId("b"),
                "different plugin types must map to different instance ids");
    }

    [Fact]
    public async Task A_run_whose_system_plugin_could_not_be_ensured_fails_so_the_job_host_runs_it_again()
    {
        var job = Job(new SystemFactory());

        var run = () => job.RunAsync(new TestOwnedContext(), CancellationToken.None);

        await run.Should().ThrowAsync<AggregateException>();
    }

    [Fact]
    public async Task A_run_with_no_system_plugin_completes()
    {
        var job = Job(new SystemFactory(isSystem: false));

        var run = () => job.RunAsync(new TestOwnedContext(), CancellationToken.None);

        await run.Should().NotThrowAsync();
    }

    private static SystemPluginBootstrapOwnedUnit Job(IPluginFactory factory)
    {
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { [factory.PluginTypeId] = factory },
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new SystemPluginBootstrapOwnedUnit(registry, scopes, new FixedClock(), NullLogger<SystemPluginBootstrapOwnedUnit>.Instance);
    }

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class SystemFactory(bool isSystem = true) : IPluginFactory
    {
        public string PluginTypeId => SystemPluginTypeId;
        public string DisplayName => PluginTypeId;
        public string Description => "test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public string? DeploymentManifestJson => DeploymentJson;
        public bool IsSystem => isSystem;
        public IReadOnlyList<string> RequestedPermissions => [Reeve.Domain.Entities.DeploymentGrantPrecedence.DeployCode];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => throw new NotSupportedException("not started in these tests");
    }
}
