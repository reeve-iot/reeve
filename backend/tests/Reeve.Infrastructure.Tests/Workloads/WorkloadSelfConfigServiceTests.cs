using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;

using Reeve.Workloads.Domain;
using Reeve.PluginDeployment;
namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadSelfConfigServiceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private const string MaskedSecret = "***";
    private const string ModuleId = "acme.zwave";
    private const string WorkloadId = "controller";

    private readonly IWorkloadInstanceRepository repository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadReconcileInputsProvider inputsProvider = Substitute.For<IWorkloadReconcileInputsProvider>();

    private readonly RecordingDeploymentConsentStore consentStore = new();

    private readonly RecordingLogger<WorkloadSelfConfigService> logger = new();

    private WorkloadSelfConfigService CreateService() => new(repository, inputsProvider, consentStore, logger);

    private static WorkloadInstance Instance(
        WorkloadInstanceState state = WorkloadInstanceState.Healthy,
        Guid? id = null,
        Guid? pluginInstanceId = null,
        string workloadId = WorkloadId)
    {
        var instance = WorkloadInstance.Create(
            id ?? Guid.NewGuid(), pluginInstanceId ?? Guid.NewGuid(), ModuleId, workloadId, Now);
        instance.SetProvider(KubernetesProvider.Id, Now);
        instance.SetDesiredSpecHash("spec-hash-abc", Now);

        if (state == WorkloadInstanceState.Terminating)
        {
            instance.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, Now);
        }
        else if (state != WorkloadInstanceState.PendingConfiguration)
        {
            instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, Now);
            if (state == WorkloadInstanceState.Healthy)
            {
                instance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, Now);
            }
        }

        return instance;
    }

    private static WorkloadManifest Manifest(string workloadId = WorkloadId) => new()
    {
        Id = workloadId,
        DisplayName = "Z-Wave",
        Image = new WorkloadImage { Ref = "ghcr.io/reeve-iot/zwave", Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.SingleNode,
        Health = new WorkloadHealth { Mode = new WorkloadHealthMode("adapter-session"), HeartbeatSeconds = 30 },
        Parameters = new[]
        {
            new WorkloadParameter { Name = "logLevel", Type = WorkloadParameterType.Text },
            new WorkloadParameter { Name = "apiPassword", Type = WorkloadParameterType.Password },
        },
    };

    private WorkloadReconcileInputsResult Inputs(
        bool callsBackendRest,
        string? installedVersion = "1.2.3",
        string? gatewayUrl = "ws://reeve-backend.reeve.svc.cluster.local",
        WorkloadManifest? manifest = null)
    {
        Consent(callsBackendRest);
        return WorkloadReconcileInputsResult.Declared(new()
        {
            WorkloadManifest = manifest ?? Manifest(),
            ResolvedParameters = new Dictionary<string, string?>(),
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = KubernetesProvider.Descriptor,
            Namer = DefaultWorkloadResourceNamer.Instance,
            InstalledGroupVersion = installedVersion,
            Bootstrap = new WorkloadBootstrapContext
            {
                InstanceId = Guid.NewGuid(),
                SecretName = "reeve-wl-secret",
                AppVersion = installedVersion,
                Values = ReeveBootstrapValueProvider.Resolve(new ReeveBootstrapInputs { InstanceId = Guid.NewGuid(), GatewayBaseUrl = gatewayUrl, BackendBaseUrl = gatewayUrl }),
            },
        });
    }

    private void Consent(bool callsBackendRest)
        => consentStore.SeedEffectiveGrant(ModuleId, new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            [WorkloadId] = new() { Kind = WorkloadKind.SingleNode, CallsBackendRest = callsBackendRest },
        });

    [Fact]
    public async Task Unknown_instance_returns_not_found()
    {
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((WorkloadInstance?)null);

        var result = await CreateService().GetSelfAsync(Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkloadSelfConfigOutcome.NotFound);
        result.Response.Should().BeNull();
    }

    [Fact]
    public async Task Terminating_instance_returns_not_found_fail_closed()
    {
        var instance = Instance(WorkloadInstanceState.Terminating);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);

        var result = await CreateService().GetSelfAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadSelfConfigOutcome.NotFound);
        await inputsProvider.DidNotReceive().GetInputsAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Instance_without_consented_calls_backend_rest_returns_not_consented()
    {
        var instance = Instance();
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        repository.ListByPluginInstanceAsync(instance.GroupInstanceId, Arg.Any<CancellationToken>())
            .Returns(new[] { instance });
        inputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(Inputs(callsBackendRest: false));

        var result = await CreateService().GetSelfAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadSelfConfigOutcome.NotConsented);
        result.Response.Should().BeNull();
    }

    [Fact]
    public async Task An_undeclared_workload_is_denied_quietly_even_with_consent()
    {
        var instance = Instance();
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        Consent(callsBackendRest: true);
        inputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(WorkloadReconcileInputsResult.NotDeclared);

        var result = await CreateService().GetSelfAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadSelfConfigOutcome.NotConsented);
        result.Response.Should().BeNull();
        logger.Warnings.Should().BeEmpty("a workload that is gone is nothing wrong");
    }

    [Fact]
    public async Task A_workload_the_host_refuses_is_denied_even_with_consent_and_the_reason_is_logged()
    {
        var instance = Instance();
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        Consent(callsBackendRest: true);
        inputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(WorkloadReconcileInputsResult.HostRefused("the manual gateway URL is invalid (test)"));

        var result = await CreateService().GetSelfAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadSelfConfigOutcome.NotConsented);
        result.Response.Should().BeNull();
        logger.Warnings.Should().ContainSingle().Which.Should()
            .Contain("the manual gateway URL is invalid (test)").And.Contain(instance.Id.ToString());
    }

    [Fact]
    public async Task Consented_instance_returns_success_with_projection()
    {
        var instance = Instance();
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        repository.ListByPluginInstanceAsync(instance.GroupInstanceId, Arg.Any<CancellationToken>())
            .Returns(new[] { instance });
        inputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(Inputs(callsBackendRest: true));

        var result = await CreateService().GetSelfAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadSelfConfigOutcome.Success);
        var body = result.Response!;
        body.InstanceId.Should().Be(instance.Id);
        body.ModuleId.Should().Be(ModuleId);
        body.WorkloadId.Should().Be(WorkloadId);
        body.SpecHash.Should().Be("spec-hash-abc");
        body.AppVersion.Should().Be("1.2.3");
        body.GatewayUrl.Should().Be("ws://reeve-backend.reeve.svc.cluster.local");
        body.BackendBaseUrl.Should().Be("ws://reeve-backend.reeve.svc.cluster.local");
    }

    [Fact]
    public async Task Secret_parameter_is_masked_and_non_secret_rides_verbatim()
    {
        var instance = Instance();
        instance.SetResolvedParameters(
            new Dictionary<string, string?> { ["logLevel"] = "debug", ["apiPassword"] = "s3cr3t" }, Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        repository.ListByPluginInstanceAsync(instance.GroupInstanceId, Arg.Any<CancellationToken>())
            .Returns(new[] { instance });
        inputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(Inputs(callsBackendRest: true));

        var result = await CreateService().GetSelfAsync(instance.Id, CancellationToken.None);

        var parameters = result.Response!.Parameters;
        parameters.Should().ContainKey("logLevel").WhoseValue.Should().Be("debug");
        parameters.Should().ContainKey("apiPassword").WhoseValue.Should().Be(MaskedSecret);
        parameters["apiPassword"].Should().NotBe("s3cr3t");
    }

    [Fact]
    public async Task Parameter_not_declared_by_the_manifest_is_masked_default_deny()
    {
        var instance = Instance();
        instance.SetResolvedParameters(
            new Dictionary<string, string?> { ["ghostParam"] = "leak-me" }, Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        repository.ListByPluginInstanceAsync(instance.GroupInstanceId, Arg.Any<CancellationToken>())
            .Returns(new[] { instance });
        inputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(Inputs(callsBackendRest: true));

        var result = await CreateService().GetSelfAsync(instance.Id, CancellationToken.None);

        result.Response!.Parameters.Should().ContainKey("ghostParam").WhoseValue.Should().Be(MaskedSecret);
    }

    [Fact]
    public async Task Reserved_network_mode_rides_verbatim_because_it_is_not_a_secret()
    {
        var instance = Instance();
        instance.SetResolvedParameters(
            new Dictionary<string, string?> { ["network.mode"] = "hostNetwork", ["logLevel"] = "debug" }, Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        repository.ListByPluginInstanceAsync(instance.GroupInstanceId, Arg.Any<CancellationToken>())
            .Returns(new[] { instance });
        inputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(Inputs(callsBackendRest: true, manifest: HostNetworkManifest()));

        var result = await CreateService().GetSelfAsync(instance.Id, CancellationToken.None);

        result.Response!.Parameters["network.mode"].Should().Be("hostNetwork");
    }

    private static WorkloadManifest HostNetworkManifest() => Manifest() with
    {
        Network = new WorkloadNetwork { HostNetwork = true },
    };

    [Fact]
    public async Task Projection_targets_only_the_requested_instance_and_excludes_self_from_sibling_hosts()
    {
        var pluginInstanceId = Guid.NewGuid();
        var self = Instance(id: Guid.NewGuid(), pluginInstanceId: pluginInstanceId, workloadId: "controller");
        var sibling = Instance(id: Guid.NewGuid(), pluginInstanceId: pluginInstanceId, workloadId: "frontend");

        repository.GetByIdAsync(self.Id, Arg.Any<CancellationToken>()).Returns(self);
        repository.ListByPluginInstanceAsync(pluginInstanceId, Arg.Any<CancellationToken>())
            .Returns(new[] { self, sibling });
        inputsProvider.GetInputsAsync(self, Arg.Any<CancellationToken>())
            .Returns(Inputs(callsBackendRest: true));

        var result = await CreateService().GetSelfAsync(self.Id, CancellationToken.None);

        var body = result.Response!;
        body.InstanceId.Should().Be(self.Id);
        body.SiblingWorkloadHosts.Should().ContainKey("frontend");
        body.SiblingWorkloadHosts.Should().NotContainKey("controller");
        body.SiblingWorkloadHosts["frontend"].Should()
            .Be(DefaultWorkloadResourceNamer.Instance.ObjectName(new WorkloadNamingSubject { GroupId = ModuleId, WorkloadId = "frontend", Inst8 = sibling.Inst8 }));
    }
}
