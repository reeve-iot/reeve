using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Workloads.Abstractions;
using NSubstitute;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

internal static class WorkloadSettingsKit
{
    public const string DockerToken = "docker-token-for-tests";

    public const string Kubeconfig = "kubeconfig-for-tests";

    public static IWorkloadOrchestratorSettingsRules Rules()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddReeveWorkloads(configuration).AddEngine().AddDockerProvider().AddKubernetesProvider().AddManualProvider();
        return services.BuildServiceProvider().GetRequiredService<IWorkloadOrchestratorSettingsRules>();
    }

    public static IWorkloadOrchestratorSettingsJudge Judge(
        WorkloadOrchestratorSettings served,
        IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> instances,
        IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.RetainedVolume>? volumes = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddReeveWorkloads(configuration).AddEngine().AddDockerProvider().AddKubernetesProvider().AddManualProvider();
        var provider = services.BuildServiceProvider();
        var source = Substitute.For<IWorkloadOrchestratorSettingsSource>();
        source.GetAsync(Arg.Any<CancellationToken>()).Returns(served);
        var instanceRepository = Repository(instances);
        var volumeRepository = Volumes(volumes);
        return new WorkloadOrchestratorSettingsJudge(
            source,
            instanceRepository,
            volumeRepository,
            provider.GetRequiredService<ICompiledProviderCatalog>(),
            provider.GetServices<IWorkloadProviderSettingsCodec>(),
            provider.GetServices<IWorkloadProviderAutoDetect>());
    }

    public static IWorkloadInstanceRepository Repository(IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> instances)
    {
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(instances);
        return repository;
    }

    public static IRetainedVolumeRepository Volumes(IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.RetainedVolume>? volumes)
    {
        var repository = Substitute.For<IRetainedVolumeRepository>();
        repository.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(volumes ?? []);
        return repository;
    }

    public static ICompiledProviderCatalog Catalog()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddReeveWorkloads(configuration).AddEngine().AddDockerProvider().AddKubernetesProvider().AddManualProvider();
        return services.BuildServiceProvider().GetRequiredService<ICompiledProviderCatalog>();
    }

    public static Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance InstanceOn(
        WorkloadProviderId provider, string groupId = "acme.zwave", string workloadId = "controller")
    {
        var instance = Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.Create(
            Guid.NewGuid(), Guid.NewGuid(), groupId, workloadId, DateTimeOffset.UtcNow);
        instance.SetProvider(provider, DateTimeOffset.UtcNow);
        return instance;
    }

    public static IDataProtectionProvider Keys() => new EphemeralDataProtectionProvider();

    public static WorkloadOrchestratorSettings Doc(string json) =>
        JsonSerializer.Deserialize<WorkloadOrchestratorSettings>(json)!;

    public static WorkloadOrchestratorSettings Installation(
        string dockerToken = DockerToken, string kubeconfig = Kubeconfig, bool paused = false) => Doc(
        $$"""
        {
          "provider": "kubernetes",
          "providers": {
            "docker": {
              "socketUri": "unix:///var/run/docker.sock",
              "registryCredentials": [
                { "hostPattern": "registry.test", "username": "deploy", "token": "{{dockerToken}}", "authType": "basic" },
                { "hostPattern": "mirror.test", "username": "other", "token": "second-{{dockerToken}}", "authType": "bearer" }
              ]
            },
            "kubernetes": { "namespace": "reeve", "kubeconfig": "{{kubeconfig}}", "defaultStorageClassName": "fast" }
          },
          "allowUnpinnedImages": true,
          "mirrors": [ { "matchRegistry": "docker.io", "mirrorRegistry": "mirror.test" } ],
          "reconciliationPaused": {{(paused ? "true" : "false")}}
        }
        """);

    public static JsonNode Node(WorkloadOrchestratorSettings document) =>
        JsonSerializer.SerializeToNode(document)!;

    public static bool Same(WorkloadOrchestratorSettings left, WorkloadOrchestratorSettings right) =>
        JsonNode.DeepEquals(Node(left), Node(right));

    public static JsonObject Entry(WorkloadOrchestratorSettings document, WorkloadProviderId provider) =>
        (JsonObject)JsonNode.Parse(document.Entry(provider).GetRawText())!;
}
