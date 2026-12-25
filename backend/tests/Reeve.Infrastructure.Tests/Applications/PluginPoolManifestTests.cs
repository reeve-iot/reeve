using AwesomeAssertions;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginHost.Protocol.Python;
using Reeve.PluginHost.Python;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Infrastructure.Tests.Applications;

public sealed class PluginPoolManifestTests
{
    private const string ReplicasParameter = "workload.replicas";

    public static TheoryData<string> ProviderNames => new() { "kubernetes", "manual", "docker" };

    private static WorkloadManifest PoolWorkload()
        => new ApplicationTypeCatalog("1.0.0").Find(PluginPoolApplication.TypeId)!.Deployment.Workloads.Should().ContainSingle().Subject;

    private static WorkloadProviderDescriptor Provider(string name) => name switch
    {
        "kubernetes" => KubernetesProvider.Descriptor,
        "manual" => ManualProvider.Descriptor,
        "docker" => DockerProvider.Descriptor,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static Dictionary<string, string?> Values(string replicas)
        => new(StringComparer.Ordinal) { [ReplicasParameter] = replicas };

    private static ProductImageOptions ProductImages()
    {
        var options = new ProductImageOptions();
        options.Components["plugin-pool"] = new ProductImageEntry
        {
            Ref = "registry.example.org/reeve/plugin-pool",
            Tag = "1.0.0",
        };
        return options;
    }

    private static WorkloadDesiredSpec Compute(WorkloadManifest workload, WorkloadProviderDescriptor provider, string replicas)
    {
        var resolved = WorkloadParameterResolver.Resolve(workload, Values(replicas), provider);
        return WorkloadDesiredSpecFactory.Compute(
            workload,
            new WorkloadOrchestratorSettings(),
            resolved,
            new WorkloadBootstrapContext { InstanceId = Guid.NewGuid(), SecretName = "reeve-wl-pool" },
            provider,
            DefaultWorkloadResourceNamer.Instance,
            pluginInstanceId: Guid.Empty,
            pluginTypeId: PluginPoolApplication.TypeId,
            instanceId: Guid.NewGuid(),
            installationId: "test",
            productImages: ProductImages());
    }

    private static WorkloadPrivilegeRequirements ConsentedRequirements(WorkloadManifest workload, WorkloadProviderDescriptor provider)
    {
        var resolved = WorkloadParameterResolver.Resolve(workload, Values("1"), provider)
            .Where(entry => entry.Value is not null)
            .ToDictionary(entry => entry.Key, entry => entry.Value!, StringComparer.Ordinal);
        return WorkloadPrivilegeRequirements.FromWorkload(workload, resolved, provider);
    }

    private static WorkloadPrivilegeRequirements UpdateRequirements(WorkloadManifest workload, WorkloadProviderDescriptor provider)
        => WorkloadPrivilegeRequirements.FromDesiredSpec(Compute(workload, provider, "1"));

    private static WorkloadManifest PreviousPoolWorkload() => PoolWorkload() with
    {
        Parameters = PoolWorkload().Parameters.Where(parameter => !parameter.Name.StartsWith("python", StringComparison.Ordinal)).ToList(),
        Env = PoolWorkload().Env.Where(env => !env.From.StartsWith("parameter:python", StringComparison.Ordinal)).ToList(),
        Volumes =
        [
            new WorkloadVolume
            {
                Id = "files",
                MountPath = "/var/lib/reeve",
                Size = "2Gi",
                Criticality = VolumeCriticality.Cache,
            },
        ],
        Scratch = PoolWorkload().Scratch.Where(mount => mount.Medium != ScratchMedium.Disk).ToList(),
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };

    [Theory]
    [InlineData("kubernetes")]
    [InlineData("manual")]
    public void Several_replicas_run_as_asked_on_a_provider_that_offers_them(string provider)
    {
        var spec = Compute(PoolWorkload(), Provider(provider), "3");

        spec.Replicas.Should().Be(3);
        spec.Degradations.Should().NotContain(degradation => degradation.Feature == WorkloadFeature.Replicas);
    }

    [Fact]
    public void Docker_runs_one_replica_and_reports_that_it_does_not_support_several()
    {
        var spec = Compute(PoolWorkload(), Provider("docker"), "3");

        spec.Replicas.Should().Be(1);
        spec.Degradations.Should().Contain(degradation =>
            degradation.Feature == WorkloadFeature.Replicas && degradation.Reason == WorkloadDegradationReason.ProviderUnsupported);
    }

    [Fact]
    public void The_files_directory_of_the_pool_is_a_disk_scratch_mount()
    {
        var workload = PoolWorkload();
        var filesDirectory = workload.Env.Should().ContainSingle(env => env.Name == "REEVE_POOL_FILES_DIR").Subject.From;

        filesDirectory.Should().StartWith("literal:");
        var path = filesDirectory["literal:".Length..];
        workload.Volumes.Should().BeEmpty();
        workload.Scratch.Should().ContainSingle(mount => mount.MountPath == path)
            .Which.Medium.Should().Be(ScratchMedium.Disk);
    }

    [Fact]
    public void The_pool_accepts_every_python_the_settings_offer_and_the_settings_offer_every_python_it_can_install()
    {
        var workload = PoolWorkload();
        var source = workload.Env.Should().ContainSingle(env => env.Name == PythonRuntime.ChoiceVariable).Subject.From;
        var offered = workload.Parameters.Should().ContainSingle(parameter => "parameter:" + parameter.Name == source).Subject;

        offered.EnumValues.Should().BeEquivalentTo([PythonChoice.None, .. PythonChoice.All.Select(static choice => choice.Name)]);
        offered.Default.Should().Be(PythonChoice.None);
        PythonChoice.All.Should().OnlyContain(choice => offered.EnumLabels![choice.Name].Contains(choice.Minor == null ? "Latest" : choice.Minor.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void A_pool_that_was_deployed_before_the_python_settings_updates_to_no_python()
    {
        var environment = Compute(PoolWorkload(), Provider("kubernetes"), "1").Env;

        environment.Should().ContainSingle(env => env.Name == PythonRuntime.ChoiceVariable).Which.Value.Should().Be(PythonChoice.None);
        environment.Should().NotContain(env => env.Name == PythonRuntime.SourceVariable);
    }

    [Theory]
    [InlineData("http://mirror.test/python", true)]
    [InlineData("", true)]
    [InlineData("mirror.test/python", false)]
    [InlineData("http://mirror.test/python?key=1", false)]
    public void An_address_for_python_that_the_pool_would_not_start_with_is_refused(string address, bool accepted)
    {
        var parameter = PoolWorkload().Env.Should().ContainSingle(env => env.Name == PythonRuntime.SourceVariable).Subject.From["parameter:".Length..];
        var values = new Dictionary<string, string?> { [parameter] = address };

        PoolWorkload().Parameters.Should().Contain(offered => offered.Name == parameter);
        (ApplicationParameterRules.Refusal(PluginPoolApplication.TypeId, values) is null).Should().Be(accepted);
        ApplicationParameterRules.Refusal("matter-bridge", values).Should().BeNull();
    }

    [Fact]
    public void The_readiness_probe_asks_the_health_port_the_pool_is_told_to_serve_and_there_is_no_liveness_probe()
    {
        var workload = PoolWorkload();
        var healthPort = workload.Env.Should().ContainSingle(env => env.Name == "REEVE_POOL_HEALTH_PORT").Subject.From;

        workload.Health.Mode.Should().Be(WorkloadHealthMode.Http);
        var probe = workload.Health.Http.Should().NotBeNull().And.Subject.As<WorkloadHttpProbe>();
        probe.ReadinessPath.Should().NotBeNullOrEmpty();
        probe.LivenessPath.Should().BeNull();
        healthPort.Should().Be($"literal:{probe.Port}");
        workload.Network!.Ports.Should().Contain(port => port.Port == probe.Port);
    }

    [Theory]
    [MemberData(nameof(ProviderNames))]
    public void The_update_from_the_previous_manifest_needs_no_new_consent_and_no_privileged_install(string name)
    {
        var provider = Provider(name);
        var consented = ConsentedRequirements(PreviousPoolWorkload(), provider);
        var required = UpdateRequirements(PoolWorkload(), provider);

        consented.Covers(required, out var violations).Should().BeTrue(string.Join("; ", violations));
        PrivilegedWideningJudge.Widens(required).Should().BeFalse();
    }
}
