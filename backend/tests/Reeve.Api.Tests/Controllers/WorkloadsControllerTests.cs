using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Api.Tests.Workloads;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Testing;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Xunit;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Domain;

using Reeve.Workloads.Domain.DesiredSpec;
namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadsControllerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private readonly IWorkloadInstanceRepository repository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadProviderRegistry providerRegistry = Substitute.For<IWorkloadProviderRegistry>();
    private readonly IWorkloadOperationsService operations = Substitute.For<IWorkloadOperationsService>();
    private readonly IWorkloadParameterEditGate parameterEdit = Substitute.For<IWorkloadParameterEditGate>();
    private readonly IWorkloadReferenceRolloutService referenceRolloutService = Substitute.For<IWorkloadReferenceRolloutService>();
    private readonly Reeve.Workloads.Core.IWorkloadProviderSwitchService providerSwitch =
        Substitute.For<Reeve.Workloads.Core.IWorkloadProviderSwitchService>();
    private readonly IActiveWorkloadIntentProvider intentProvider = Substitute.For<IActiveWorkloadIntentProvider>();
    private readonly IWorkloadTokenService tokenService = Substitute.For<IWorkloadTokenService>();
    private readonly IWorkloadArtifactService artifactService = Substitute.For<IWorkloadArtifactService>();
    private readonly IWorkloadSessionDiagnosticsReader sessionDiagnosticsReader = Substitute.For<IWorkloadSessionDiagnosticsReader>();
    private readonly IWorkloadGatewaySettingsReader gatewaySettings =
        GatewaySettingsDoubles.Answering(GatewaySettingsRow.Empty);
    private readonly IWorkloadDeploymentContextSource deploymentContextSource = Substitute.For<IWorkloadDeploymentContextSource>();
    private readonly IWorkloadVolumeStatusReader volumeStatusReader = Substitute.For<IWorkloadVolumeStatusReader>();
    private readonly IWorkloadVolumeResizeService volumeResizeService = Substitute.For<IWorkloadVolumeResizeService>();
    private readonly IWorkloadResourceLimitsService resourceLimitsService = Substitute.For<IWorkloadResourceLimitsService>();
    private readonly Microsoft.AspNetCore.Authorization.IAuthorizationService authorizationService =
        Substitute.For<Microsoft.AspNetCore.Authorization.IAuthorizationService>();

    private IDeploymentCapabilities capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All;

    private WorkloadsController CreateController(string held = Reeve.Domain.Permissions.PermissionCodes.IntegrationsManage)
    {
        var controller = new WorkloadsController(repository, providerRegistry, operations, parameterEdit, referenceRolloutService, providerSwitch, intentProvider, tokenService, artifactService, sessionDiagnosticsReader, gatewaySettings, deploymentContextSource, volumeStatusReader, volumeResizeService, resourceLimitsService, authorizationService,
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IPinnedNetworkDriftReader>(), capabilities);
        var identity = new System.Security.Claims.ClaimsIdentity(
            new[]
            {
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, ActorUserId.ToString()),
                new System.Security.Claims.Claim(Reeve.Contracts.AuthenticationConstants.PermissionsClaim, held),
            },
            authenticationType: "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new System.Security.Claims.ClaimsPrincipal(identity) },
        };
        return controller;
    }

    private static readonly Guid ActorUserId = Guid.NewGuid();

    [Fact]
    public async Task GetPendingReferenceRollouts_maps_states_and_never_returns_secret_values()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        referenceRolloutService.GetPendingAsync(instance.Id, Arg.Any<CancellationToken>()).Returns([
            new WorkloadReferenceRolloutStatus("database.password", "secret://db/password", WorkloadReferenceRolloutState.AwaitingApproval),
            new WorkloadReferenceRolloutStatus("cache.password", "secret://cache/password", WorkloadReferenceRolloutState.ApprovalStateUnavailable),
            new WorkloadReferenceRolloutStatus("smtp.password", "secret://smtp/password", WorkloadReferenceRolloutState.ResolutionFailed),
        ]);

        var result = await CreateController().GetPendingReferenceRollouts(instance.Id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<WorkloadReferenceRolloutPendingResponse>().Subject;
        body.Items.Select(item => item.State).Should().Equal(
            "AwaitingApproval", "ApprovalStateUnavailable", "ResolutionFailed");
        body.Items.Select(item => item.ParameterName).Should().Equal(
            "database.password", "cache.password", "smtp.password");
        body.Items.Should().NotBeEmpty().And.OnlyContain(item => item.Reference != null
            && item.Reference.StartsWith("secret://", StringComparison.Ordinal));
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(body));
        foreach (var item in json.RootElement.GetProperty("items").EnumerateArray())
        {
            item.EnumerateObject().Select(property => property.Name)
                .ToHashSet(StringComparer.Ordinal)
                .Should().BeEquivalentTo(new[] { "parameterName", "reference", "state" });
        }
    }

    [Fact]
    public async Task GetPendingReferenceRollouts_returns_not_found_without_querying_rollout_service()
    {
        var id = Guid.NewGuid();
        repository.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns((WorkloadInstance?)null);

        var result = await CreateController().GetPendingReferenceRollouts(id, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
        await referenceRolloutService.DidNotReceive().GetPendingAsync(id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ApproveReferenceRollouts_maps_unavailable_inputs_to_conflict()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        referenceRolloutService.ApproveCurrentAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("Approval inputs are unavailable."));

        var result = await CreateController().ApproveCurrentSecretReferences(instance.Id, CancellationToken.None);

        result.Should().BeOfType<ConflictObjectResult>().Which.StatusCode.Should().Be(409);
    }

    [Fact]
    public async Task ApproveReferenceRollouts_maps_missing_inputs_to_not_found()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        referenceRolloutService.ApproveCurrentAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new KeyNotFoundException("A referenced input is missing."));

        var result = await CreateController().ApproveCurrentSecretReferences(instance.Id, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>().Which.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task ApproveReferenceRollouts_maps_resolution_failure_to_unprocessable_problem()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        referenceRolloutService.ApproveCurrentAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new Reeve.Workloads.Core.WorkloadParameterReferenceResolutionException(
                "password", "ref:vault:home/key#password", WorkloadReferenceFailureKind.Unavailable, "Provider unavailable."));

        var result = await CreateController().ApproveCurrentSecretReferences(instance.Id, CancellationToken.None);

        result.Should().BeOfType<UnprocessableEntityObjectResult>().Which.StatusCode.Should().Be(422);
    }

    private void GrantApprove(bool granted)
        => authorizationService
            .AuthorizeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<object?>(), PermissionCodes.WorkloadsApprove)
            .Returns(granted ? AuthorizationResult.Success() : AuthorizationResult.Failed());

    private static WorkloadInstance Instance(
        WorkloadInstanceState state,
        Guid? id = null,
        Guid? pluginInstanceId = null,
        WorkloadProviderId? provider = null)
    {
        var instance = WorkloadInstance.Create(id ?? Guid.NewGuid(), pluginInstanceId ?? Guid.NewGuid(), "acme.zwave", "controller", Now);
        instance.SetProvider(provider ?? KubernetesProvider.Id, Now);

        if (state != WorkloadInstanceState.PendingConfiguration)
        {
            instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, Now);
            if (state == WorkloadInstanceState.Healthy)
            {
                instance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, Now);
            }
            else if (state == WorkloadInstanceState.Failed)
            {
                instance.TransitionTo(WorkloadInstanceState.Failed, WorkloadStateReason.HealthLost, null, Now);
            }
            else if (state == WorkloadInstanceState.Suspended)
            {
                instance.TransitionTo(WorkloadInstanceState.Suspended, WorkloadStateReason.OperatorPaused, null, Now);
            }
        }

        return instance;
    }

    [Fact]
    public void No_controller_action_relaxes_the_gate_with_allow_anonymous()
    {
        typeof(WorkloadsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task List_returns_summaries_and_per_plugin_aggregate_health()
    {
        var plugin = Guid.NewGuid();
        var failed = Instance(WorkloadInstanceState.Failed, pluginInstanceId: plugin);
        var suspended = Instance(WorkloadInstanceState.Suspended, pluginInstanceId: plugin);
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { failed, suspended });

        var result = await CreateController().List(pluginInstanceId: null, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceListResponse>().Subject;
        body.Instances.Should().HaveCount(2);
        var health = body.PluginHealth.Should().ContainSingle().Subject;
        health.GroupInstanceId.Should().Be(plugin);
        health.AggregateState.Should().Be(nameof(WorkloadInstanceState.Failed));
        health.AnySuspended.Should().BeTrue();
    }

    [Fact]
    public async Task List_carries_the_degradations_the_instance_recorded()
    {
        var degraded = Instance(WorkloadInstanceState.Healthy, provider: DockerProvider.Id);
        degraded.RecordDegradations(
            new WorkloadDesiredSpec
            {
                GroupInstanceId = degraded.GroupInstanceId,
                GroupId = "acme.zwave",
                WorkloadId = "controller",
                InstanceId = degraded.Id,
                Inst8 = "abcdef12",
                Provider = DockerProvider.Id,
                ResourceName = "controller",
                SecretName = "controller",
                Labels = new Dictionary<string, string>(),
                Image = "registry.example/zwave@sha256:" + new string('a', 64),
                Kind = WorkloadKind.Service,
                Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
                SpecHash = "sha256:spec",
                Degradations =
                [
                    new WorkloadFeatureDegradation
                    {
                        Feature = WorkloadFeature.HttpHealth,
                        Reason = WorkloadDegradationReason.ProviderUnsupported,
                        Message = "The workload declares http health; health follows the container's state.",
                    },
                ],
            },
            Now);
        var plain = Instance(WorkloadInstanceState.Healthy);
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { degraded, plain });

        var result = await CreateController().List(pluginInstanceId: null, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceListResponse>().Subject;
        var degradation = body.Instances.Single(i => i.Id == degraded.Id).Degradations.Should().ContainSingle().Subject;
        degradation.Feature.Should().Be(WorkloadFeature.HttpHealth);
        degradation.Weight.Should().Be(WorkloadFeatureWeight.None);
        degradation.Message.Should().Contain("container's state");
        body.Instances.Single(i => i.Id == plain.Id).Degradations.Should().BeEmpty();
    }

    [Fact]
    public async Task List_filters_by_plugin_instance_id_when_supplied()
    {
        var plugin = Guid.NewGuid();
        var instance = Instance(WorkloadInstanceState.Healthy, pluginInstanceId: plugin);
        repository.ListByPluginInstanceAsync(plugin, Arg.Any<CancellationToken>()).Returns(new[] { instance });

        var result = await CreateController().List(pluginInstanceId: plugin, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceListResponse>().Subject;
        body.Instances.Should().ContainSingle().Which.GroupInstanceId.Should().Be(plugin);
        await repository.Received(1).ListByPluginInstanceAsync(plugin, Arg.Any<CancellationToken>());
        await repository.DidNotReceive().ListAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_aggregate_is_null_for_a_plugin_with_only_suspended_instances()
    {
        var plugin = Guid.NewGuid();
        var suspended = Instance(WorkloadInstanceState.Suspended, pluginInstanceId: plugin);
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { suspended });

        var result = await CreateController().List(pluginInstanceId: null, CancellationToken.None);

        var health = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceListResponse>().Subject
            .PluginHealth.Should().ContainSingle().Subject;
        health.AggregateState.Should().BeNull();
        health.AnySuspended.Should().BeTrue();
    }

    [Fact]
    public async Task Get_unknown_instance_returns_404()
    {
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((WorkloadInstance?)null);

        var result = await CreateController().Get(Guid.NewGuid(), CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Get_includes_provider_status_snapshot_when_a_provider_is_resolvable()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        var provider = Substitute.For<IWorkloadProvider>();
        provider.GetStatusAsync(Arg.Any<WorkloadRef>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadStatus { Phase = WorkloadProviderPhase.Ready, ProviderReady = true, RestartCount = 2, Message = "1/1 ready" });
        providerRegistry.TryResolve(KubernetesProvider.Id).Returns(provider);

        var result = await CreateController().Get(instance.Id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject;
        body.Status.Should().NotBeNull();
        body.Status!.Phase.Should().Be(nameof(WorkloadProviderPhase.Ready));
        body.Status.ProviderReady.Should().BeTrue();
        body.Status.RestartCount.Should().Be(2);
    }

    [Fact]
    public async Task Get_falls_back_to_db_state_when_no_provider_is_resolvable()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providerRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);

        var result = await CreateController().Get(instance.Id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject;
        body.Status.Should().BeNull();
        body.Instance.State.Should().Be(nameof(WorkloadInstanceState.Healthy));
        body.RecentEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task A_viewer_gets_the_events_and_status_of_an_instance_without_their_texts()
    {
        var instance = Instance(WorkloadInstanceState.Failed);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        var provider = Substitute.For<IWorkloadProvider>();
        provider.GetStatusAsync(Arg.Any<WorkloadRef>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadStatus
            {
                Phase = WorkloadProviderPhase.Failed,
                ProviderReady = false,
                RestartCount = 5,
                Message = "pull from registry.local failed",
                ObservedImage = "registry.local/broker",
                RecentEvents =
                [
                    new WorkloadProviderEvent
                    {
                        AtUtc = Now,
                        Reason = "BackOff",
                        Message = "node-1.local is full",
                        Severity = WorkloadEventSeverity.Warning,
                    },
                ],
            });
        providerRegistry.TryResolve(KubernetesProvider.Id).Returns(provider);

        var result = await CreateController(Reeve.Domain.Permissions.PermissionCodes.IntegrationsView)
            .Get(instance.Id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject;
        body.Status!.RestartCount.Should().Be(5);
        body.Status.Message.Should().BeNull();
        body.Status.ObservedImage.Should().BeNull();
        var recorded = body.RecentEvents.Should().ContainSingle().Which;
        recorded.Reason.Should().Be("BackOff");
        recorded.Message.Should().BeEmpty();
    }

    [Fact]
    public async Task Get_projects_provider_recent_events_for_the_deployment_tab()
    {
        var instance = Instance(WorkloadInstanceState.Failed);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        var provider = Substitute.For<IWorkloadProvider>();
        provider.GetStatusAsync(Arg.Any<WorkloadRef>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadStatus
            {
                Phase = WorkloadProviderPhase.Failed,
                ProviderReady = false,
                RestartCount = 5,
                Message = "CrashLoopBackOff",
                RecentEvents = new[]
                {
                    new WorkloadProviderEvent
                    {
                        AtUtc = Now,
                        Reason = "FailedScheduling",
                        Message = "0/3 nodes are available",
                        Severity = WorkloadEventSeverity.Warning,
                    },
                    new WorkloadProviderEvent
                    {
                        AtUtc = Now.AddMinutes(1),
                        Reason = "BackOff",
                        Message = "Back-off restarting failed container",
                        Severity = WorkloadEventSeverity.Warning,
                    },
                },
            });
        providerRegistry.TryResolve(KubernetesProvider.Id).Returns(provider);

        var result = await CreateController().Get(instance.Id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject;
        body.RecentEvents.Should().HaveCount(2);
        body.RecentEvents[0].Reason.Should().Be("FailedScheduling");
        body.RecentEvents[0].Type.Should().Be(nameof(WorkloadEventSeverity.Warning));
        body.RecentEvents[0].TimestampUtc.Should().Be(Now);
        body.RecentEvents[0].Message.Should().Be("0/3 nodes are available");
        body.RecentEvents[1].Reason.Should().Be("BackOff");
    }

    [Fact]
    public async Task Get_caps_provider_recent_events_at_twenty()
    {
        var instance = Instance(WorkloadInstanceState.Failed);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        var events = Enumerable.Range(0, 25)
            .Select(i => new WorkloadProviderEvent
            {
                AtUtc = Now.AddSeconds(i),
                Reason = "Evt" + i,
                Message = "m" + i,
                Severity = WorkloadEventSeverity.Normal,
            })
            .ToArray();
        var provider = Substitute.For<IWorkloadProvider>();
        provider.GetStatusAsync(Arg.Any<WorkloadRef>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadStatus
            {
                Phase = WorkloadProviderPhase.Failed,
                ProviderReady = false,
                RecentEvents = events,
            });
        providerRegistry.TryResolve(KubernetesProvider.Id).Returns(provider);

        var result = await CreateController().Get(instance.Id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject;
        body.RecentEvents.Should().HaveCount(20);
        body.RecentEvents[0].Reason.Should().Be("Evt5");
        body.RecentEvents[^1].Reason.Should().Be("Evt24");
    }

    private const string MaskedSecret = "***";

    private static WorkloadDeploymentContext DeploymentContextWithPasswordParam(string workloadId)
        => new()
        {
            GroupId = "acme.zwave",
            Deployment = new DeploymentManifest
            {
                SchemaVersion = 1,
                Workloads = new[]
                {
                    new WorkloadManifest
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
                    },
                },
            },
        };

    private static WorkloadDeploymentContext DeploymentContextWithHostNetwork(string workloadId)
        => new()
        {
            GroupId = "acme.matterish",
            Deployment = new DeploymentManifest
            {
                SchemaVersion = 1,
                Workloads = new[]
                {
                    new WorkloadManifest
                    {
                        Id = workloadId,
                        DisplayName = "Matter-ish adapter",
                        Image = new WorkloadImage { Ref = "ghcr.io/reeve-iot/matterish", Digest = "sha256:" + new string('b', 64) },
                        Kind = WorkloadKind.SingleNode,
                        Health = new WorkloadHealth { Mode = new WorkloadHealthMode("adapter-session"), HeartbeatSeconds = 30 },
                        Network = new WorkloadNetwork { HostNetwork = true },
                        Parameters = new[] { new WorkloadParameter { Name = "radioUrl", Type = WorkloadParameterType.Text } },
                    },
                },
            },
        };

    [Fact]
    public async Task Get_carries_the_reserved_network_descriptors_so_the_posture_is_editable_after_install()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        deploymentContextSource
            .GetForGroupAsync(instance.GroupId, Arg.Any<CancellationToken>())
            .Returns(DeploymentContextWithHostNetwork(instance.WorkloadId));

        var body = (await CreateController().Get(instance.Id, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject;

        var mode = body.ReservedParameters.Should()
            .ContainSingle(d => d.Name == "network.mode").Subject;
        mode.Renderable.Should().BeTrue();
        mode.EnumValues.Should().BeEquivalentTo(["cluster", "hostNetwork", "operatorNetwork"]);
        mode.Default.Should().Be(
            "hostNetwork",
            "the control must open on the posture the workload already has, not on a mode nobody chose");
    }

    [Fact]
    public async Task Get_offers_no_replica_count_for_a_service_workload_on_kubernetes()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providerRegistry.Describe(KubernetesProvider.Id).Returns(KubernetesProvider.Descriptor);
        var context = DeploymentContextWithHostNetwork(instance.WorkloadId);
        var service = context.Deployment.Workloads[0] with { Kind = WorkloadKind.Service, Network = null };
        deploymentContextSource
            .GetForGroupAsync(instance.GroupId, Arg.Any<CancellationToken>())
            .Returns(context with { Deployment = context.Deployment with { Workloads = [service] } });

        var body = (await CreateController().Get(instance.Id, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject;

        body.ReservedParameters.Select(d => d.Name).Should().NotContain(WorkloadParameterResolver.ReplicasParameterName)
            .And.Contain(WorkloadParameterResolver.NodeSelectorParameterName);
    }

    [Fact]
    public async Task Get_returns_no_reserved_descriptors_when_the_deployment_context_is_unreadable()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        deploymentContextSource
            .GetForGroupAsync(instance.GroupId, Arg.Any<CancellationToken>())
            .Returns((WorkloadDeploymentContext?)null);

        var body = (await CreateController().Get(instance.Id, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject;

        body.ReservedParameters.Should().BeEmpty();
    }

    [Fact]
    public async Task Get_exposes_resolved_parameters_with_password_params_masked()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.SetResolvedParameters(
            new Dictionary<string, string?> { ["logLevel"] = "debug", ["apiPassword"] = "s3cr3t" }, Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providerRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);
        deploymentContextSource
            .GetForGroupAsync(instance.GroupId, Arg.Any<CancellationToken>())
            .Returns(DeploymentContextWithPasswordParam(instance.WorkloadId));

        var result = await CreateController().Get(instance.Id, CancellationToken.None);

        var summary = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject
            .Instance;
        summary.ResolvedParameters.Should().ContainKey("logLevel").WhoseValue.Should().Be("debug");
        summary.ResolvedParameters.Should().ContainKey("apiPassword").WhoseValue.Should().Be(MaskedSecret);
        summary.ResolvedParameters["apiPassword"].Should().NotBe("s3cr3t");
    }

    [Fact]
    public async Task A_viewer_gets_an_instance_without_its_parameter_values()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.SetResolvedParameters(
            new Dictionary<string, string?> { ["broker"] = "mqtt.example.test", ["apiPassword"] = "s3cr3t" }, Now);
        instance.TransitionTo(WorkloadInstanceState.Degraded, WorkloadStateReason.HealthObserved, "mqtt.example.test refused the connection", Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        deploymentContextSource
            .GetForGroupAsync(instance.GroupId, Arg.Any<CancellationToken>())
            .Returns(DeploymentContextWithPasswordParam(instance.WorkloadId));

        var result = await CreateController(Reeve.Domain.Permissions.PermissionCodes.IntegrationsView)
            .Get(instance.Id, CancellationToken.None);

        var summary = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject
            .Instance;
        summary.Id.Should().Be(instance.Id);
        summary.State.Should().Be(nameof(WorkloadInstanceState.Degraded));
        summary.ResolvedParameters.Should().BeEmpty();
        summary.StateMessage.Should().BeNull();
    }

    [Fact]
    public async Task List_exposes_resolved_parameters_per_instance_with_passwords_masked()
    {
        var plugin = Guid.NewGuid();
        var instance = Instance(WorkloadInstanceState.Healthy, pluginInstanceId: plugin);
        instance.SetResolvedParameters(
            new Dictionary<string, string?> { ["logLevel"] = "info", ["apiPassword"] = "hunter2" }, Now);
        repository.ListByPluginInstanceAsync(plugin, Arg.Any<CancellationToken>()).Returns(new[] { instance });
        deploymentContextSource
            .GetForGroupAsync(instance.GroupId, Arg.Any<CancellationToken>())
            .Returns(DeploymentContextWithPasswordParam(instance.WorkloadId));

        var result = await CreateController().List(pluginInstanceId: plugin, CancellationToken.None);

        var summary = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceListResponse>().Subject
            .Instances.Should().ContainSingle().Subject;
        summary.ResolvedParameters.Should().ContainKey("logLevel").WhoseValue.Should().Be("info");
        summary.ResolvedParameters.Should().ContainKey("apiPassword").WhoseValue.Should().Be(MaskedSecret);
    }

    [Fact]
    public async Task List_and_Get_carry_the_kind_the_installed_manifest_declares_for_the_workload()
    {
        var plugin = Guid.NewGuid();
        var instance = Instance(WorkloadInstanceState.Healthy, pluginInstanceId: plugin);
        repository.ListByPluginInstanceAsync(plugin, Arg.Any<CancellationToken>()).Returns(new[] { instance });
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        deploymentContextSource
            .GetForGroupAsync(instance.GroupId, Arg.Any<CancellationToken>())
            .Returns(DeploymentContextWithPasswordParam(instance.WorkloadId));

        var listed = (await CreateController().List(pluginInstanceId: plugin, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceListResponse>().Subject
            .Instances.Should().ContainSingle().Subject;
        var detail = (await CreateController().Get(instance.Id, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject;

        listed.Kind.Should().Be(WorkloadKind.SingleNode);
        detail.Instance.Kind.Should().Be(WorkloadKind.SingleNode);
    }

    [Fact]
    public async Task The_kind_is_null_when_the_manifest_is_unreadable_or_no_longer_declares_the_workload()
    {
        var unreadable = Instance(WorkloadInstanceState.Healthy, pluginInstanceId: Guid.NewGuid());
        var undeclared = Instance(WorkloadInstanceState.Healthy, pluginInstanceId: Guid.NewGuid());
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { unreadable, undeclared });
        deploymentContextSource
            .GetForGroupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((WorkloadDeploymentContext?)null, DeploymentContextWithPasswordParam("some-other-workload"));

        var instances = (await CreateController().List(pluginInstanceId: null, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceListResponse>().Subject
            .Instances;

        instances.Should().HaveCount(2).And.OnlyContain(summary => summary.Kind == null);
    }

    [Fact]
    public async Task Get_resolved_parameters_are_ALL_masked_when_no_deployment_context()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.SetResolvedParameters(
            new Dictionary<string, string?> { ["logLevel"] = "warn", ["apiPassword"] = "s3cr3t" }, Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providerRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);
        deploymentContextSource
            .GetForGroupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((WorkloadDeploymentContext?)null);

        var result = await CreateController().Get(instance.Id, CancellationToken.None);

        var summary = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject
            .Instance;
        summary.ResolvedParameters.Should().ContainKey("apiPassword").WhoseValue.Should().Be(MaskedSecret);
        summary.ResolvedParameters["apiPassword"].Should().NotBe("s3cr3t");
        summary.ResolvedParameters.Should().ContainKey("logLevel").WhoseValue.Should().Be(MaskedSecret);
    }

    [Fact]
    public async Task Get_masks_stored_password_when_deployment_context_FAULTS()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.SetResolvedParameters(
            new Dictionary<string, string?> { ["apiPassword"] = "s3cr3t", ["s2Key"] = "aa11bb22" }, Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providerRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);
        deploymentContextSource
            .GetForGroupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<WorkloadDeploymentContext?>(_ => throw new InvalidOperationException("manifest scan blew up"));

        var result = await CreateController().Get(instance.Id, CancellationToken.None);

        var summary = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject
            .Instance;
        summary.ResolvedParameters["apiPassword"].Should().Be(MaskedSecret);
        summary.ResolvedParameters["apiPassword"].Should().NotBe("s3cr3t");
        summary.ResolvedParameters["s2Key"].Should().Be(MaskedSecret);
        summary.ResolvedParameters["s2Key"].Should().NotBe("aa11bb22");
    }

    [Fact]
    public async Task Get_masks_a_param_the_manifest_no_longer_declares()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.SetResolvedParameters(
            new Dictionary<string, string?> { ["logLevel"] = "debug", ["unlistedSecret"] = "still-here" }, Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providerRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);
        deploymentContextSource
            .GetForGroupAsync(instance.GroupId, Arg.Any<CancellationToken>())
            .Returns(DeploymentContextWithPasswordParam(instance.WorkloadId));

        var result = await CreateController().Get(instance.Id, CancellationToken.None);

        var summary = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject
            .Instance;
        summary.ResolvedParameters["logLevel"].Should().Be("debug");
        summary.ResolvedParameters["unlistedSecret"].Should().Be(MaskedSecret);
        summary.ResolvedParameters["unlistedSecret"].Should().NotBe("still-here");
    }

    [Fact]
    public async Task Get_propagates_OperationCanceled_from_the_deployment_context_source()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.SetResolvedParameters(new Dictionary<string, string?> { ["apiPassword"] = "s3cr3t" }, Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providerRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);
        deploymentContextSource
            .GetForGroupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<WorkloadDeploymentContext?>(_ => throw new OperationCanceledException());

        var act = async () => await CreateController().Get(instance.Id, CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Get_rides_the_reserved_network_mode_verbatim_because_it_is_not_a_secret()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.SetResolvedParameters(
            new Dictionary<string, string?>
            {
                ["network.mode"] = "hostNetwork",
                ["radioUrl"] = "192.0.2.51:6638",
            },
            Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providerRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);
        deploymentContextSource
            .GetForGroupAsync(instance.GroupId, Arg.Any<CancellationToken>())
            .Returns(DeploymentContextWithHostNetwork(instance.WorkloadId));

        var summary = (await CreateController().Get(instance.Id, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject
            .Instance;

        summary.ResolvedParameters["network.mode"].Should().Be("hostNetwork");
        summary.ResolvedParameters["radioUrl"].Should().Be("192.0.2.51:6638");
    }

    [Fact]
    public async Task Get_projection_posted_back_UNCHANGED_still_resolves()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.SetResolvedParameters(
            new Dictionary<string, string?> { ["network.mode"] = "hostNetwork", ["radioUrl"] = "10.0.0.5:6638" },
            Now);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providerRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);
        var context = DeploymentContextWithHostNetwork(instance.WorkloadId);
        deploymentContextSource
            .GetForGroupAsync(instance.GroupId, Arg.Any<CancellationToken>())
            .Returns(context);

        var projection = (await CreateController().Get(instance.Id, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceDetailResponse>().Subject
            .Instance.ResolvedParameters;

        var workload = context.Deployment.Workloads.Single(w => w.Id == instance.WorkloadId);
        var resolve = () => WorkloadParameterResolver.Resolve(
            workload, projection, KubernetesProvider.Descriptor);

        resolve.Should().NotThrow(
            "the read projection is re-posted verbatim by the update wizard, so it must be a legal write payload");
        resolve().Should().ContainKey("network.mode").WhoseValue.Should().Be("hostNetwork");
    }

    [Fact]
    public async Task GetLogs_returns_provider_lines_when_a_provider_is_resolvable()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        var provider = Substitute.For<IWorkloadProvider>();
        provider.GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadLogs
            {
                Lines = new[] { WorkloadLogLine.Line("hello", Now), WorkloadLogLine.RestartMarker("--- restarted ---", Now) },
                Truncated = true,
            });
        providerRegistry.TryResolve(KubernetesProvider.Id).Returns(provider);

        var result = await CreateController().GetLogs(instance.Id, tailLines: 50, previous: false, replica: null, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadLogsResponse>().Subject;
        body.ProviderAvailable.Should().BeTrue();
        body.Lines.Should().HaveCount(2);
        body.Lines[1].IsRestartMarker.Should().BeTrue();
        body.Truncated.Should().BeTrue();
    }

    private async Task<WorkloadLogsResponse> ReadLogsOfReplica(string? replica)
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        var provider = Substitute.For<IWorkloadProvider>();
        provider.GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<string?>(3) switch
            {
                "pool-b" => new WorkloadLogs { Lines = [WorkloadLogLine.Line("from pool-b", Now)], Replica = "pool-b" },
                null => new WorkloadLogs { Lines = [WorkloadLogLine.Line("from any", Now)] },
                _ => new WorkloadLogs { Lines = [] },
            });
        providerRegistry.TryResolve(KubernetesProvider.Id).Returns(provider);

        var result = await CreateController().GetLogs(instance.Id, tailLines: null, previous: false, replica, CancellationToken.None);

        return result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadLogsResponse>().Subject;
    }

    [Fact]
    public async Task GetLogs_returns_the_lines_of_the_named_replica()
    {
        var body = await ReadLogsOfReplica("pool-b");

        body.Lines.Should().ContainSingle().Which.Text.Should().Be("from pool-b");
        body.Replica.Should().Be("pool-b");
        body.Message.Should().BeNull();
    }

    [Fact]
    public async Task GetLogs_says_that_no_log_of_an_unknown_replica_can_be_read()
    {
        var body = await ReadLogsOfReplica("pool-z");

        body.ProviderAvailable.Should().BeTrue();
        body.Lines.Should().BeEmpty();
        body.Replica.Should().BeNull();
        body.Message.Should().Be("No log of this replica can be read. It may be gone.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task GetLogs_without_a_replica_returns_the_lines_the_provider_picks(string? replica)
    {
        var body = await ReadLogsOfReplica(replica);

        body.Lines.Should().ContainSingle().Which.Text.Should().Be("from any");
        body.Message.Should().BeNull();
    }

    [Fact]
    public async Task GetLogs_returns_200_empty_when_no_provider_is_resolvable()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providerRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);

        var result = await CreateController().GetLogs(instance.Id, tailLines: null, previous: false, replica: null, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadLogsResponse>().Subject;
        body.ProviderAvailable.Should().BeFalse();
        body.Lines.Should().BeEmpty();
        body.Message.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task GetLogs_unknown_instance_returns_404()
    {
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((WorkloadInstance?)null);

        var result = await CreateController().GetLogs(Guid.NewGuid(), tailLines: null, previous: false, replica: null, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Restart_success_returns_200_with_the_resulting_state()
    {
        var id = Guid.NewGuid();
        operations.RestartAsync(id, Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.Success(WorkloadInstanceState.Deploying));

        var result = await CreateController().Restart(id, CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceCommandResponse>().Subject;
        body.WorkloadInstanceId.Should().Be(id);
        body.State.Should().Be(nameof(WorkloadInstanceState.Deploying));
        await operations.Received(1).RestartAsync(id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Command_not_found_returns_404()
    {
        var id = Guid.NewGuid();
        operations.PauseAsync(id, Arg.Any<CancellationToken>()).Returns(WorkloadOperationResult.NotFound());

        var result = await CreateController().Pause(id, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Command_conflict_returns_409_with_the_active_intent_id_in_the_body()
    {
        var id = Guid.NewGuid();
        var intentId = Guid.NewGuid();
        operations.RedeployAsync(id, Arg.Any<CancellationToken>()).Returns(WorkloadOperationResult.Conflict(intentId));

        var result = await CreateController().Redeploy(id, CancellationToken.None);

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        var body = conflict.Value.Should().BeOfType<WorkloadCommandConflictResponse>().Subject;
        body.WorkloadInstanceId.Should().Be(id);
        body.ActiveIntentId.Should().Be(intentId);
    }

    [Fact]
    public async Task Command_not_mutable_returns_409_naming_the_blocking_state()
    {
        var id = Guid.NewGuid();
        operations.ResumeAsync(id, Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.NotMutable(WorkloadInstanceState.Terminating));

        var result = await CreateController().Resume(id, CancellationToken.None);

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        var problem = conflict.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Contain(nameof(WorkloadInstanceState.Terminating));
    }

    [Fact]
    public async Task Scan_success_returns_200_with_the_command_response()
    {
        var id = Guid.NewGuid();
        operations.ScanAsync(id, Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.Success(WorkloadInstanceState.Healthy));

        var result = await CreateController().Scan(id, CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceCommandResponse>().Subject;
        body.WorkloadInstanceId.Should().Be(id);
        body.State.Should().Be(nameof(WorkloadInstanceState.Healthy));
        await operations.Received(1).ScanAsync(id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Scan_already_in_progress_maps_to_a_distinct_409()
    {
        var id = Guid.NewGuid();
        operations.ScanAsync(id, Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.ScanAlreadyInProgress());

        var result = await CreateController().Scan(id, CancellationToken.None);

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        var problem = conflict.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Contain("already in progress");
    }

    [Fact]
    public async Task Scan_no_targets_maps_to_a_distinct_200_no_targets_response()
    {
        var id = Guid.NewGuid();
        operations.ScanAsync(id, Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.NoTargets());

        var result = await CreateController().Scan(id, CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceCommandResponse>().Subject;
        body.WorkloadInstanceId.Should().Be(id);
        body.State.Should().Be(nameof(WorkloadOperationOutcome.NoTargets));
        body.Message.Should().Be("no eligible nodes scanned");
    }

    [Fact]
    public async Task Scan_not_found_returns_404()
    {
        var id = Guid.NewGuid();
        operations.ScanAsync(id, Arg.Any<CancellationToken>()).Returns(WorkloadOperationResult.NotFound());

        var result = await CreateController().Scan(id, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Scan_nodes_unreadable_maps_to_a_422_with_the_cluster_role_guidance()
    {
        var id = Guid.NewGuid();
        operations.ScanAsync(id, Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.NodesUnreadable());

        var result = await CreateController().Scan(id, CancellationToken.None);

        var unprocessable = result.Should().BeOfType<UnprocessableEntityObjectResult>().Subject;
        unprocessable.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        var problem = unprocessable.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Contain("ClusterRole");
    }

    [Fact]
    public async Task Scan_provider_cannot_scan_maps_to_a_422_naming_the_provider()
    {
        var id = Guid.NewGuid();
        var refused = WorkloadOperationResult.ProviderCannotScan("Manual");
        operations.ScanAsync(id, Arg.Any<CancellationToken>()).Returns(refused);

        var result = await CreateController().Scan(id, CancellationToken.None);

        var unprocessable = result.Should().BeOfType<UnprocessableEntityObjectResult>().Subject;
        unprocessable.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        var problem = unprocessable.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Contain(refused.Error!);
    }

    [Fact]
    public async Task Pause_on_a_provider_that_cannot_control_the_runtime_maps_to_a_422_with_the_library_text()
    {
        var id = Guid.NewGuid();
        var refused = WorkloadOperationResult.ProviderCannotControlRuntime("Manual", "pause");
        operations.PauseAsync(id, Arg.Any<CancellationToken>()).Returns(refused);

        var result = await CreateController().Pause(id, CancellationToken.None);

        var unprocessable = result.Should().BeOfType<UnprocessableEntityObjectResult>().Subject;
        unprocessable.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        unprocessable.Value.Should().BeOfType<ProblemDetails>().Subject.Detail.Should().Be(refused.Error);
    }

    private readonly IWorkloadInstanceRepository scanRepository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IActiveWorkloadIntentProvider scanIntentProvider = Substitute.For<IActiveWorkloadIntentProvider>();
    private readonly IWorkloadClusterBus scanClusterBus = Substitute.For<IWorkloadClusterBus>();
    private readonly IWorkloadClock scanClock = Substitute.For<IWorkloadClock>();
    private readonly IWorkloadReconcileInputsProvider scanInputsProvider = Substitute.For<IWorkloadReconcileInputsProvider>();
    private readonly IWorkloadProviderRegistry scanProviderRegistry = Substitute.For<IWorkloadProviderRegistry>();
    private readonly IWorkloadProvider scanProvider = Substitute.For<IWorkloadProvider>();

    private IWorkloadOperationsService CreateOperationsService()
    {
        scanClock.UtcNow.Returns(Now);
        scanIntentProvider.GetActiveIntentIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((Guid?)null);
        scanProviderRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns(scanProvider);
        scanProviderRegistry.Describe(Arg.Any<WorkloadProviderId>()).Returns(KubernetesProvider.Descriptor);

        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddWorkloadEngineForTest(configuration);

        services.AddSingleton<IWorkloadInstanceRepository>(scanRepository);
        services.AddSingleton<IActiveWorkloadIntentProvider>(scanIntentProvider);
        services.AddSingleton<IWorkloadClusterBus>(scanClusterBus);
        services.AddSingleton<IWorkloadClock>(scanClock);
        services.AddSingleton<IWorkloadReconcileInputsProvider>(scanInputsProvider);
        services.AddSingleton<IWorkloadProviderRegistry>(scanProviderRegistry);

        return services.BuildServiceProvider().GetRequiredService<IWorkloadOperationsService>();
    }

    private static WorkloadReconcileInputs ScanInputs(WorkloadKind kind) => new()
    {
        WorkloadManifest = new WorkloadManifest
        {
            Id = "controller",
            DisplayName = "Discovery host",
            Image = new WorkloadImage { Ref = "registry.example/discovery", Digest = "sha256:" + new string('a', 64) },
            Kind = kind,
            Health = new WorkloadHealth { Mode = new WorkloadHealthMode("adapter-session"), HeartbeatSeconds = 30 },
        },
        ResolvedParameters = new Dictionary<string, string?>(),
        Settings = new WorkloadOrchestratorSettings(),
        Namer = DefaultWorkloadResourceNamer.Instance,
        Bootstrap = new WorkloadBootstrapContext { InstanceId = Guid.NewGuid(), SecretName = "reeve-wl-secret" },
        EffectiveProvider = KubernetesProvider.Descriptor,
        InstallationId = "install-1",
    };

    private void StubScanInstance(WorkloadInstance instance)
        => scanRepository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);

    private void StubProviderStatus(WorkloadProviderPhase phase)
        => scanProvider.GetStatusAsync(Arg.Any<WorkloadRef>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadStatus { Phase = phase, ProviderReady = phase == WorkloadProviderPhase.Ready });

    private void StubPreflight(params string[]? readyNodes)
        => scanProvider.PreflightAsync(Arg.Any<Reeve.Workloads.Abstractions.Domain.DesiredSpec.WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadPreflightResult.Ok() with { ReadyNodeNames = readyNodes });

    [Fact]
    public async Task ScanAsync_happy_path_mints_sets_marker_and_nudges_without_clearing_applied_hash()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.SetAppliedSpecHash("applied-hash", Now);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(ScanInputs(WorkloadKind.ScanPerNode)));
        StubProviderStatus(WorkloadProviderPhase.Ready);
        StubPreflight("node-a", "node-b");

        var result = await CreateOperationsService().ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.Success);
        instance.HasPendingScanRun.Should().BeTrue();
        instance.PendingScanRunId.Should().NotBeNullOrWhiteSpace();
        instance.AppliedSpecHash.Should().Be("applied-hash");
        await scanRepository.Received(1).UpdateAsync(instance, Arg.Any<CancellationToken>());
        await scanClusterBus.Received(1).PublishAsync(
            Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScanAsync_refuses_when_a_run_is_in_flight_and_mints_no_second_marker()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(ScanInputs(WorkloadKind.ScanPerNode)));
        StubProviderStatus(WorkloadProviderPhase.Running);

        var result = await CreateOperationsService().ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.ScanAlreadyInProgress);
        instance.HasPendingScanRun.Should().BeFalse();
        await scanProvider.DidNotReceive().PreflightAsync(
            Arg.Any<Reeve.Workloads.Abstractions.Domain.DesiredSpec.WorkloadDesiredSpec>(), Arg.Any<CancellationToken>());
        await scanClusterBus.DidNotReceive().PublishAsync(
            Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
        await scanRepository.DidNotReceive().UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScanAsync_refuses_when_the_marker_is_already_pending()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.BeginScanRun("existing-run", Now);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(ScanInputs(WorkloadKind.ScanPerNode)));

        var result = await CreateOperationsService().ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.ScanAlreadyInProgress);
        instance.PendingScanRunId.Should().Be("existing-run");
        await scanClusterBus.DidNotReceive().PublishAsync(
            Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
        await scanRepository.DidNotReceive().UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScanAsync_returns_no_targets_without_setting_the_marker_when_zero_eligible_nodes()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(ScanInputs(WorkloadKind.ScanPerNode)));
        StubProviderStatus(WorkloadProviderPhase.Ready);
        StubPreflight(readyNodes: null);

        var result = await CreateOperationsService().ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.NoTargets);
        instance.HasPendingScanRun.Should().BeFalse();
        await scanClusterBus.DidNotReceive().PublishAsync(
            Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScanAsync_rejects_a_non_scan_kind_instance_without_enumerating()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(ScanInputs(WorkloadKind.SingleNode)));

        var result = await CreateOperationsService().ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.NotMutable);
        instance.HasPendingScanRun.Should().BeFalse();
        await scanProvider.DidNotReceive().PreflightAsync(
            Arg.Any<Reeve.Workloads.Abstractions.Domain.DesiredSpec.WorkloadDesiredSpec>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScanAsync_fails_loud_with_a_typed_nodes_unreadable_outcome_when_the_preflight_has_a_blocking_error()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(ScanInputs(WorkloadKind.ScanPerNode)));
        StubProviderStatus(WorkloadProviderPhase.Ready);
        scanProvider.PreflightAsync(Arg.Any<Reeve.Workloads.Abstractions.Domain.DesiredSpec.WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadPreflightResult
            {
                Checks = new[]
                {
                    PreflightCheck.Fail("scan-nodes-readable", PreflightSeverity.Error, "Cluster nodes could not be enumerated (403)."),
                },
            });

        var ops = CreateOperationsService();

        var result = await ops.ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.NodesUnreadable);
        instance.HasPendingScanRun.Should().BeFalse();
        await scanRepository.DidNotReceive().UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
        await scanClusterBus.DidNotReceive().PublishAsync(
            Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("api-reachable", "The Kubernetes API server is unreachable.")]
    [InlineData("psa-enforcement", "The target namespace's restricted Pod Security Admission rejects the NET_RAW scan pod.")]
    [InlineData("resourcequota-requests", "A ResourceQuota requires requests.cpu/requests.memory the scan pod does not set.")]
    [InlineData("arch-affinity", "No Ready node matches the scan pod's kubernetes.io/arch affinity.")]
    public async Task ScanAsync_maps_a_non_nodes_blocking_preflight_error_to_PreflightFailed_carrying_the_real_check(
        string checkId, string message)
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(ScanInputs(WorkloadKind.ScanPerNode)));
        StubProviderStatus(WorkloadProviderPhase.Ready);
        scanProvider.PreflightAsync(Arg.Any<Reeve.Workloads.Abstractions.Domain.DesiredSpec.WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadPreflightResult
            {
                Checks = new[]
                {
                    PreflightCheck.Fail(checkId, PreflightSeverity.Error, message, fixSnippet: "kubectl fix --do-it"),
                },
            });

        var result = await CreateOperationsService().ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.PreflightFailed);
        result.Outcome.Should().NotBe(WorkloadOperationOutcome.NodesUnreadable);
        result.PreflightFailureMessage.Should().Be(message);
        result.PreflightFixSnippet.Should().Be("kubectl fix --do-it");
        instance.HasPendingScanRun.Should().BeFalse();
        await scanRepository.DidNotReceive().UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
        await scanClusterBus.DidNotReceive().PublishAsync(
            Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScanAsync_still_maps_a_blocking_nodes_readable_error_to_NodesUnreadable_even_alongside_other_errors()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(ScanInputs(WorkloadKind.ScanPerNode)));
        StubProviderStatus(WorkloadProviderPhase.Ready);
        scanProvider.PreflightAsync(Arg.Any<Reeve.Workloads.Abstractions.Domain.DesiredSpec.WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadPreflightResult
            {
                Checks = new[]
                {
                    PreflightCheck.Fail("psa-enforcement", PreflightSeverity.Error, "PSA would reject the pod."),
                    PreflightCheck.Fail("scan-nodes-readable", PreflightSeverity.Error, "Cluster nodes could not be enumerated (403)."),
                },
            });

        var result = await CreateOperationsService().ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.NodesUnreadable);
        instance.HasPendingScanRun.Should().BeFalse();
    }

    [Fact]
    public async Task ScanAsync_returns_not_mutable_without_enumerating_when_no_provider_is_resolvable()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(ScanInputs(WorkloadKind.ScanPerNode)));

        var ops = CreateOperationsService();
        scanProviderRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);

        var result = await ops.ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.NotMutable);
        instance.HasPendingScanRun.Should().BeFalse();
        await scanProvider.DidNotReceive().PreflightAsync(
            Arg.Any<Reeve.Workloads.Abstractions.Domain.DesiredSpec.WorkloadDesiredSpec>(), Arg.Any<CancellationToken>());
        await scanRepository.DidNotReceive().UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
        await scanClusterBus.DidNotReceive().PublishAsync(
            Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScanAsync_returns_not_mutable_without_minting_a_marker_when_the_workload_is_not_declared()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        StubProviderStatus(WorkloadProviderPhase.Ready);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(WorkloadReconcileInputsResult.NotDeclared);

        var result = await CreateOperationsService().ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.NotMutable);
        instance.HasPendingScanRun.Should().BeFalse();
        await scanProvider.DidNotReceive().PreflightAsync(
            Arg.Any<Reeve.Workloads.Abstractions.Domain.DesiredSpec.WorkloadDesiredSpec>(), Arg.Any<CancellationToken>());
        await scanRepository.DidNotReceive().UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
        await scanClusterBus.DidNotReceive().PublishAsync(
            Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScanAsync_propagates_OperationCanceled_from_the_desired_spec_compute_instead_of_swallowing_it()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(ScanInputs(WorkloadKind.ScanPerNode)));
        StubProviderStatus(WorkloadProviderPhase.Ready);
        var canceled = new CancellationToken(canceled: true);

        var act = async () => await CreateOperationsService().ScanAsync(instance.Id, canceled);

        await act.Should().ThrowAsync<OperationCanceledException>();
        instance.HasPendingScanRun.Should().BeFalse();
        await scanRepository.DidNotReceive().UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScanAsync_returns_not_mutable_when_a_stored_path_param_violates_policy_instead_of_throwing()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(WorkloadReconcileInputsResult.Declared(PoisonedScanInputs()));
        StubProviderStatus(WorkloadProviderPhase.Ready);

        var result = await CreateOperationsService().ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.NotMutable);
        instance.HasPendingScanRun.Should().BeFalse();
        await scanProvider.DidNotReceive().PreflightAsync(
            Arg.Any<Reeve.Workloads.Abstractions.Domain.DesiredSpec.WorkloadDesiredSpec>(), Arg.Any<CancellationToken>());
        await scanClusterBus.DidNotReceive().PublishAsync(
            Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
        await scanRepository.DidNotReceive().UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScanAsync_returns_not_mutable_when_the_scan_image_cannot_be_resolved_instead_of_throwing()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        StubScanInstance(instance);
        scanInputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>())
            .Returns(WorkloadReconcileInputsResult.Declared(UnresolvableImageScanInputs()));
        StubProviderStatus(WorkloadProviderPhase.Ready);

        var result = await CreateOperationsService().ScanAsync(instance.Id, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadOperationOutcome.NotMutable);
        instance.HasPendingScanRun.Should().BeFalse();
        await scanProvider.DidNotReceive().PreflightAsync(
            Arg.Any<Reeve.Workloads.Abstractions.Domain.DesiredSpec.WorkloadDesiredSpec>(), Arg.Any<CancellationToken>());
        await scanClusterBus.DidNotReceive().PublishAsync(
            Arg.Any<string>(), Arg.Any<WorkloadReconcileRequestMessage>(), Arg.Any<CancellationToken>());
        await scanRepository.DidNotReceive().UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
    }

    private static WorkloadReconcileInputs UnresolvableImageScanInputs()
    {
        var baseInputs = ScanInputs(WorkloadKind.ScanPerNode);
        return baseInputs with
        {
            WorkloadManifest = baseInputs.WorkloadManifest with
            {
                Image = new WorkloadImage { Component = "no-such-product-component" },
            },
        };
    }

    private static WorkloadReconcileInputs PoisonedScanInputs()
    {
        var baseInputs = ScanInputs(WorkloadKind.ScanPerNode);
        return baseInputs with
        {
            WorkloadManifest = baseInputs.WorkloadManifest with
            {
                Parameters = new[]
                {
                    new WorkloadParameter
                    {
                        Name = "inspectPath",
                        Type = WorkloadParameterType.Text,
                        Default = "/etc/secrets",
                    },
                },
                Privileges = new WorkloadPrivileges
                {
                    HostPaths = new[]
                    {
                        new WorkloadHostPath { Parameter = "inspectPath", MountPath = "/host/etc" },
                    },
                },
            },
        };
    }

    [Fact]
    public async Task SetObserveOnly_success_returns_200_with_the_unchanged_state()
    {
        var id = Guid.NewGuid();
        operations.SetObserveOnlyAsync(id, true, Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.Success(WorkloadInstanceState.Healthy));

        var result = await CreateController().SetObserveOnly(
            id, new SetWorkloadObserveOnlyRequest { ObserveOnly = true }, CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceCommandResponse>().Subject;
        body.WorkloadInstanceId.Should().Be(id);
        body.State.Should().Be(nameof(WorkloadInstanceState.Healthy));
        await operations.Received(1).SetObserveOnlyAsync(id, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetObserveOnly_threads_the_requested_flag_value_to_the_service()
    {
        var id = Guid.NewGuid();
        operations.SetObserveOnlyAsync(id, false, Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.Success(WorkloadInstanceState.Healthy));

        await CreateController().SetObserveOnly(
            id, new SetWorkloadObserveOnlyRequest { ObserveOnly = false }, CancellationToken.None);

        await operations.Received(1).SetObserveOnlyAsync(id, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetObserveOnly_not_found_returns_404()
    {
        var id = Guid.NewGuid();
        operations.SetObserveOnlyAsync(id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.NotFound());

        var result = await CreateController().SetObserveOnly(
            id, new SetWorkloadObserveOnlyRequest { ObserveOnly = true }, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task SetObserveOnly_conflict_returns_409_with_the_active_intent_id()
    {
        var id = Guid.NewGuid();
        var intentId = Guid.NewGuid();
        operations.SetObserveOnlyAsync(id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.Conflict(intentId));

        var result = await CreateController().SetObserveOnly(
            id, new SetWorkloadObserveOnlyRequest { ObserveOnly = true }, CancellationToken.None);

        var body = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadCommandConflictResponse>().Subject;
        body.ActiveIntentId.Should().Be(intentId);
    }

    private static WorkloadParameterEditRequest EditRequest()
        => new() { Parameters = new Dictionary<string, string?> { ["logLevel"] = "debug" } };

    private static WorkloadParameterEditGateResult Edit(WorkloadParameterEditGateOutcome outcome) => new(outcome);

    [Fact]
    public async Task UpdateParameters_precondition_failed_returns_412_and_says_nothing_was_written()
    {
        var id = Guid.NewGuid();
        parameterEdit.UpdateParametersAsync(id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(Edit(WorkloadParameterEditGateOutcome.PreconditionFailed));

        var result = await CreateController().UpdateParameters(id, EditRequest(), CancellationToken.None);

        var obj = result.Should().BeOfType<ObjectResult>().Subject;
        obj.StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);
        obj.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Contain("nothing was written");
    }

    [Fact]
    public async Task UpdateParameters_with_an_unrecorded_consent_answers_the_gates_reason()
    {
        var id = Guid.NewGuid();
        parameterEdit.UpdateParametersAsync(id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadParameterEditGateResult(
                WorkloadParameterEditGateOutcome.ConsentNotRecorded, Error: "consent not stored (test)"));

        var result = await CreateController().UpdateParameters(id, EditRequest(), CancellationToken.None);

        var obj = result.Should().BeOfType<ObjectResult>().Subject;
        obj.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        obj.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be("consent not stored (test)");
    }

    [Fact]
    public async Task SwitchToManual_without_workloads_approve_is_403_and_never_reaches_the_service()
    {
        GrantApprove(false);

        var result = await CreateController().SwitchToManual(Guid.NewGuid(), CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await providerSwitch.DidNotReceiveWithAnyArgs().SwitchToManualAsync(default, default, default);
    }

    [Fact]
    public async Task SwitchToManual_with_workloads_approve_switches_as_the_authenticated_actor()
    {
        GrantApprove(true);
        var id = Guid.NewGuid();
        providerSwitch.SwitchToManualAsync(id, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Reeve.Workloads.Core.WorkloadProviderSwitchResult.Success());

        var result = await CreateController().SwitchToManual(id, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        await providerSwitch.Received(1).SwitchToManualAsync(id, ActorUserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateParameters_success_returns_200()
    {
        var id = Guid.NewGuid();
        parameterEdit.UpdateParametersAsync(id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(Edit(WorkloadParameterEditGateOutcome.Success));

        var result = await CreateController().UpdateParameters(id, EditRequest(), CancellationToken.None);

        result.Should().BeOfType<OkResult>();
    }

    [Fact]
    public async Task UpdateParameters_not_found_returns_404()
    {
        var id = Guid.NewGuid();
        parameterEdit.UpdateParametersAsync(id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(Edit(WorkloadParameterEditGateOutcome.NotFound));

        var result = await CreateController().UpdateParameters(id, EditRequest(), CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task UpdateParameters_validation_failure_returns_400_with_the_reason()
    {
        var id = Guid.NewGuid();
        parameterEdit.UpdateParametersAsync(id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadParameterEditGateResult(WorkloadParameterEditGateOutcome.ValidationFailed, Error: "device path must be under /dev/**"));

        var result = await CreateController().UpdateParameters(id, EditRequest(), CancellationToken.None);

        var problem = result.Should().BeOfType<BadRequestObjectResult>().Subject
            .Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Contain("/dev/**");
    }

    [Fact]
    public async Task UpdateParameters_approval_required_returns_403()
    {
        var id = Guid.NewGuid();
        parameterEdit.UpdateParametersAsync(id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(Edit(WorkloadParameterEditGateOutcome.ApprovalRequired));

        var result = await CreateController().UpdateParameters(id, EditRequest(), CancellationToken.None);

        var obj = result.Should().BeOfType<ObjectResult>().Subject;
        obj.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task UpdateParameters_conflict_returns_409_with_the_active_intent_id()
    {
        var id = Guid.NewGuid();
        var intentId = Guid.NewGuid();
        parameterEdit.UpdateParametersAsync(id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadParameterEditGateResult(WorkloadParameterEditGateOutcome.Conflict, ActiveIntentId: intentId));

        var result = await CreateController().UpdateParameters(id, EditRequest(), CancellationToken.None);

        var body = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadCommandConflictResponse>().Subject;
        body.WorkloadInstanceId.Should().Be(id);
        body.ActiveIntentId.Should().Be(intentId);
    }

    [Fact]
    public async Task UpdateParameters_threads_the_authenticated_principal_as_the_actor()
    {
        var id = Guid.NewGuid();
        Guid? capturedActor = null;
        parameterEdit.UpdateParametersAsync(
                id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(Edit(WorkloadParameterEditGateOutcome.Success))
            .AndDoes(ci => capturedActor = ci.ArgAt<Guid?>(2));

        await CreateController().UpdateParameters(id, EditRequest(), CancellationToken.None);

        capturedActor.Should().Be(ActorUserId,
            "the controller resolves the authenticated principal into the actor arg, not a null/constant.");
    }

    [Fact]
    public async Task UpdateParameters_approve_delegate_consults_authorization_for_WorkloadsApprove()
    {
        var id = Guid.NewGuid();
        Func<Task<bool>>? capturedApprove = null;
        parameterEdit.UpdateParametersAsync(
                id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(Edit(WorkloadParameterEditGateOutcome.Success))
            .AndDoes(ci => capturedApprove = ci.ArgAt<Func<Task<bool>>>(3));

        authorizationService
            .AuthorizeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<object?>(), PermissionCodes.WorkloadsApprove)
            .Returns(AuthorizationResult.Failed());

        var controller = CreateController();
        await controller.UpdateParameters(id, EditRequest(), CancellationToken.None);

        capturedApprove.Should().NotBeNull("the controller must supply the lazy approve delegate to the service.");

        var deniedVerdict = await capturedApprove!();
        deniedVerdict.Should().BeFalse("the delegate returns the WorkloadsApprove authorization result, not a constant true.");

        await authorizationService.Received().AuthorizeAsync(
            controller.User, Arg.Any<object?>(), PermissionCodes.WorkloadsApprove);

        authorizationService.ClearReceivedCalls();
        authorizationService
            .AuthorizeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<object?>(), PermissionCodes.WorkloadsApprove)
            .Returns(AuthorizationResult.Success());
        (await capturedApprove!()).Should().BeTrue("a granted WorkloadsApprove policy makes the delegate return true.");
    }

    [Fact]
    public async Task RotateToken_threads_the_authenticated_principal_as_the_actor()
    {
        GrantApprove(true);
        var plugin = Guid.NewGuid();
        var instance = Instance(WorkloadInstanceState.Healthy, pluginInstanceId: plugin);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        intentProvider.GetActiveIntentIdAsync(plugin, Arg.Any<CancellationToken>()).Returns((Guid?)null);
        var info = new WorkloadTokenInfo(Guid.NewGuid(), instance.Id, "rwt_abcd", Now, null, null, IsActive: true);
        Guid? capturedActor = null;
        tokenService.RotateAsync(instance.Id, Arg.Any<Guid?>(), null, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new WorkloadTokenMintResult("rwt_freshsecret", info))
            .AndDoes(ci => capturedActor = ci.ArgAt<Guid?>(1));

        await CreateController().RotateToken(instance.Id, CancellationToken.None);

        capturedActor.Should().Be(ActorUserId,
            "the controller resolves the authenticated principal into the rotate actor arg.");
    }

    [Fact]
    public async Task RotateToken_unknown_instance_returns_404_and_does_not_rotate()
    {
        GrantApprove(true);
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((WorkloadInstance?)null);

        var result = await CreateController().RotateToken(Guid.NewGuid(), CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        await tokenService.DidNotReceive().RotateAsync(Arg.Any<Guid>(), Arg.Any<Guid?>(), Arg.Any<DateTimeOffset?>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateToken_is_rejected_with_409_while_an_intent_is_active_and_never_rotates()
    {
        GrantApprove(true);
        var plugin = Guid.NewGuid();
        var instance = Instance(WorkloadInstanceState.Healthy, pluginInstanceId: plugin);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        var intentId = Guid.NewGuid();
        intentProvider.GetActiveIntentIdAsync(plugin, Arg.Any<CancellationToken>()).Returns(intentId);

        var result = await CreateController().RotateToken(instance.Id, CancellationToken.None);

        var body = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadCommandConflictResponse>().Subject;
        body.ActiveIntentId.Should().Be(intentId);
        await tokenService.DidNotReceive().RotateAsync(Arg.Any<Guid>(), Arg.Any<Guid?>(), Arg.Any<DateTimeOffset?>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateToken_success_returns_the_fresh_raw_token_once()
    {
        GrantApprove(true);
        var plugin = Guid.NewGuid();
        var instance = Instance(WorkloadInstanceState.Healthy, pluginInstanceId: plugin);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        intentProvider.GetActiveIntentIdAsync(plugin, Arg.Any<CancellationToken>()).Returns((Guid?)null);
        var info = new WorkloadTokenInfo(Guid.NewGuid(), instance.Id, "rwt_abcd", Now, null, null, IsActive: true);
        tokenService.RotateAsync(instance.Id, Arg.Any<Guid?>(), null, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new WorkloadTokenMintResult("rwt_freshsecret", info));

        var result = await CreateController().RotateToken(instance.Id, CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadTokenRotateResponse>().Subject;
        body.RawToken.Should().Be("rwt_freshsecret");
        body.Token.Id.Should().Be(info.Id);
        await tokenService.Received(1).RotateAsync(instance.Id, Arg.Any<Guid?>(), null, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetVolumes_unknown_instance_is_404()
    {
        var id = Guid.NewGuid();
        volumeStatusReader.ReadVolumeStatusAsync(id, Arg.Any<CancellationToken>())
            .Returns((WorkloadVolumeStatusResult?)null);

        var result = await CreateController().GetVolumes(id, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task GetVolumes_maps_an_applicable_result_to_the_wire_response()
    {
        var id = Guid.NewGuid();
        volumeStatusReader.ReadVolumeStatusAsync(id, Arg.Any<CancellationToken>())
            .Returns(WorkloadVolumeStatusResult.Applicable(new[]
            {
                new WorkloadVolumeStatus
                {
                    VolumeId = "state",
                    MountPath = "/data",
                    RequestedSize = "2Gi",
                    ActualCapacity = "1Gi",
                    StorageClassName = "local-path",
                    ResizeState = WorkloadVolumeResizeState.Resizing,
                    ResizeMessage = "expanding",
                },
            }));

        var result = await CreateController().GetVolumes(id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadVolumeStatusResponse>().Subject;
        body.ProviderAvailable.Should().BeTrue();
        body.Volumes.Should().ContainSingle().Which.ResizeState.Should().Be(WorkloadVolumeResizeState.Resizing);
    }

    [Fact]
    public async Task GetVolumes_maps_a_non_applicable_result_to_provider_unavailable_never_500()
    {
        var id = Guid.NewGuid();
        volumeStatusReader.ReadVolumeStatusAsync(id, Arg.Any<CancellationToken>())
            .Returns(WorkloadVolumeStatusResult.NotApplicable("Volume live-status is available for Kubernetes-provider workloads only."));

        var result = await CreateController().GetVolumes(id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadVolumeStatusResponse>().Subject;
        body.ProviderAvailable.Should().BeFalse();
        body.Volumes.Should().BeEmpty();
        body.Message.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task ResizeVolume_maps_a_successful_upward_resize_to_200_applied()
    {
        var id = Guid.NewGuid();
        volumeResizeService.RequestResizeAsync(id, "state", "2Gi", Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadVolumeResizeResult.Success("2Gi"));

        var result = await CreateController().ResizeVolume(id, "state", new SetWorkloadVolumeSizeRequest { Size = "2Gi" }, CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WorkloadVolumeResizeResponse>().Subject;
        body.VolumeId.Should().Be("state");
        body.RequestedSize.Should().Be("2Gi");
        body.Applied.Should().BeTrue();
    }

    [Fact]
    public async Task ResizeVolume_maps_an_equal_size_no_op_to_200_not_applied()
    {
        var id = Guid.NewGuid();
        volumeResizeService.RequestResizeAsync(id, "state", "512Mi", Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadVolumeResizeResult.NoChange("512Mi"));

        var result = await CreateController().ResizeVolume(id, "state", new SetWorkloadVolumeSizeRequest { Size = "512Mi" }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<WorkloadVolumeResizeResponse>()
            .Subject.Applied.Should().BeFalse();
    }

    [Fact]
    public async Task ResizeVolume_maps_a_rejected_shrink_to_400()
    {
        var id = Guid.NewGuid();
        volumeResizeService.RequestResizeAsync(id, "state", "1Mi", Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadVolumeResizeResult.Rejected("A volume can only be resized UP."));

        var result = await CreateController().ResizeVolume(id, "state", new SetWorkloadVolumeSizeRequest { Size = "1Mi" }, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task ResizeVolume_maps_a_docker_not_applicable_to_409_never_500()
    {
        var id = Guid.NewGuid();
        volumeResizeService.RequestResizeAsync(id, "state", "2Gi", Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadVolumeResizeResult.NotApplicable("Volume resize is available for Kubernetes-provider workloads only (the effective provider is Docker)."));

        var result = await CreateController().ResizeVolume(id, "state", new SetWorkloadVolumeSizeRequest { Size = "2Gi" }, CancellationToken.None);

        result.Should().BeOfType<ConflictObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task ResizeVolume_maps_an_active_intent_conflict_to_409_with_the_intent_id()
    {
        var id = Guid.NewGuid();
        var intent = Guid.NewGuid();
        volumeResizeService.RequestResizeAsync(id, "state", "2Gi", Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadVolumeResizeResult.Conflict(intent));

        var result = await CreateController().ResizeVolume(id, "state", new SetWorkloadVolumeSizeRequest { Size = "2Gi" }, CancellationToken.None);

        var body = result.Should().BeOfType<ConflictObjectResult>().Subject.Value.Should().BeOfType<WorkloadCommandConflictResponse>().Subject;
        body.ActiveIntentId.Should().Be(intent);
    }

    [Fact]
    public async Task ResizeVolume_maps_an_unknown_volume_to_404()
    {
        var id = Guid.NewGuid();
        volumeResizeService.RequestResizeAsync(id, "nope", "2Gi", Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadVolumeResizeResult.VolumeNotFound("The workload does not declare a volume with id 'nope'."));

        var result = await CreateController().ResizeVolume(id, "nope", new SetWorkloadVolumeSizeRequest { Size = "2Gi" }, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task ResizeVolume_rejects_a_blank_size_with_400_without_calling_the_service()
    {
        var id = Guid.NewGuid();

        var result = await CreateController().ResizeVolume(id, "state", new SetWorkloadVolumeSizeRequest { Size = "  " }, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        await volumeResizeService.DidNotReceive().RequestResizeAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void WorkloadVolumeStatusResponse_round_trips_through_json_with_camelCase_enum_names()
    {
        var response = new WorkloadVolumeStatusResponse
        {
            ProviderAvailable = true,
            Volumes = new[]
            {
                new WorkloadVolumeStatus
                {
                    VolumeId = "state",
                    MountPath = "/data",
                    RequestedSize = "2Gi",
                    ActualCapacity = "1Gi",
                    StorageClassName = "local-path",
                    ResizeState = WorkloadVolumeResizeState.FileSystemResizePending,
                    ResizeMessage = "node FS resize pending",
                },
            },
        };

        var json = System.Text.Json.JsonSerializer.Serialize(response);
        json.Should().Contain("\"resizeState\":\"fileSystemResizePending\"",
            "the resize state rides the wire as its camelCase string name, never the ordinal");

        var back = System.Text.Json.JsonSerializer.Deserialize<WorkloadVolumeStatusResponse>(json);
        back.Should().NotBeNull();
        var vol = back!.Volumes.Should().ContainSingle().Subject;
        vol.VolumeId.Should().Be("state");
        vol.RequestedSize.Should().Be("2Gi");
        vol.ActualCapacity.Should().Be("1Gi");
        vol.ResizeState.Should().Be(WorkloadVolumeResizeState.FileSystemResizePending);
        vol.ResizeMessage.Should().Be("node FS resize pending");
    }

    private const string Refusal = "The manual externalGatewayUrl is cluster-internal.";

    private static void ShouldBeTheRefusal(IActionResult result)
    {
        var unprocessable = result.Should().BeOfType<UnprocessableEntityObjectResult>().Subject;
        unprocessable.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        unprocessable.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(Refusal);
    }

    public static TheoryData<string> Commands => new("restart", "redeploy", "scan", "pause", "resume", "observe-only");

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task A_command_the_host_refused_answers_422_with_the_reason(string command)
    {
        var id = Guid.NewGuid();
        var refused = WorkloadOperationResult.HostRefused(Refusal);
        operations.RestartAsync(id, Arg.Any<CancellationToken>()).Returns(refused);
        operations.RedeployAsync(id, Arg.Any<CancellationToken>()).Returns(refused);
        operations.ScanAsync(id, Arg.Any<CancellationToken>()).Returns(refused);
        operations.PauseAsync(id, Arg.Any<CancellationToken>()).Returns(refused);
        operations.ResumeAsync(id, Arg.Any<CancellationToken>()).Returns(refused);
        operations.SetObserveOnlyAsync(id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(refused);
        var controller = CreateController();

        var result = command switch
        {
            "restart" => await controller.Restart(id, CancellationToken.None),
            "redeploy" => await controller.Redeploy(id, CancellationToken.None),
            "scan" => await controller.Scan(id, CancellationToken.None),
            "pause" => await controller.Pause(id, CancellationToken.None),
            "resume" => await controller.Resume(id, CancellationToken.None),
            "observe-only" => await controller.SetObserveOnly(
                id, new SetWorkloadObserveOnlyRequest { ObserveOnly = true }, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };

        ShouldBeTheRefusal(result);
    }

    [Fact]
    public async Task A_volume_resize_the_host_refused_answers_422_with_the_reason()
    {
        var id = Guid.NewGuid();
        volumeResizeService.RequestResizeAsync(id, "state", "2Gi", Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadVolumeResizeResult.HostRefused(Refusal));

        var result = await CreateController().ResizeVolume(
            id, "state", new SetWorkloadVolumeSizeRequest { Size = "2Gi" }, CancellationToken.None);

        ShouldBeTheRefusal(result);
    }

    [Fact]
    public async Task A_resource_change_the_host_refused_answers_422_with_the_reason()
    {
        var id = Guid.NewGuid();
        resourceLimitsService.SetAsync(id, Arg.Any<SetWorkloadResourcesRequest>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadResourceLimitsResult.HostRefused(Refusal));

        var result = await CreateController().SetResources(
            id, new SetWorkloadResourcesRequest { LimitsMemory = "256Mi" }, CancellationToken.None);

        ShouldBeTheRefusal(result);
    }

    [Fact]
    public async Task A_parameter_edit_the_host_refused_answers_422_with_the_reason()
    {
        var id = Guid.NewGuid();
        parameterEdit.UpdateParametersAsync(id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadParameterEditGateResult(WorkloadParameterEditGateOutcome.HostRefused, Error: Refusal));

        var result = await CreateController().UpdateParameters(id, EditRequest(), CancellationToken.None);

        ShouldBeTheRefusal(result);
    }

    [Fact]
    public async Task A_parameter_edit_that_keeps_losing_the_write_race_answers_409_with_a_problem_body()
    {
        var id = Guid.NewGuid();
        parameterEdit.UpdateParametersAsync(id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<Guid?>(), Arg.Any<Func<Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadParameterEditGateResult(WorkloadParameterEditGateOutcome.ConcurrentWrite));

        var result = await CreateController().UpdateParameters(id, EditRequest(), CancellationToken.None);

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        conflict.Value.Should().BeOfType<ProblemDetails>().Which.Status.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task A_running_version_behind_instance_is_listed_with_the_stored_reason_RunningVersionBehind()
    {
        var instance = Instance(WorkloadInstanceState.Healthy);
        instance.TransitionTo(WorkloadInstanceState.Failed, WorkloadStateReason.RunningVersionBehind, "behind", Now);
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { instance });

        var result = await CreateController().List(pluginInstanceId: null, CancellationToken.None);

        var summary = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadInstanceListResponse>().Subject.Instances.Should().ContainSingle().Subject;
        summary.StateReason.Should().Be("RunningVersionBehind");
    }
    private static async Task<IActionResult> RunRefusableCommandAsync(WorkloadsController controller, string command, Guid id)
        => command switch
        {
            "volume-size" => await controller.ResizeVolume(id, "state", new SetWorkloadVolumeSizeRequest { Size = "2Gi" }, CancellationToken.None),
            "resources" => await controller.SetResources(id, new SetWorkloadResourcesRequest(), CancellationToken.None),
            "observe-only" => await controller.SetObserveOnly(id, new SetWorkloadObserveOnlyRequest { ObserveOnly = true }, CancellationToken.None),
            "references-approve" => await controller.ApproveCurrentSecretReferences(id, CancellationToken.None),
            "switch-to-manual" => await controller.SwitchToManual(id, CancellationToken.None),
            "restart" => await controller.Restart(id, CancellationToken.None),
            "redeploy" => await controller.Redeploy(id, CancellationToken.None),
            "scan" => await controller.Scan(id, CancellationToken.None),
            "pause" => await controller.Pause(id, CancellationToken.None),
            "resume" => await controller.Resume(id, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(command), command, null),
        };

    [Theory]
    [InlineData("volume-size")]
    [InlineData("resources")]
    [InlineData("observe-only")]
    [InlineData("references-approve")]
    [InlineData("switch-to-manual")]
    [InlineData("restart")]
    [InlineData("redeploy")]
    [InlineData("scan")]
    [InlineData("pause")]
    [InlineData("resume")]
    public async Task A_workload_command_is_refused_before_the_library_is_called_while_workload_operations_is_switched_off(string command)
    {
        capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(CapabilitySwitches.WorkloadOperations);
        var id = Guid.NewGuid();
        GrantApprove(true);

        var act = () => RunRefusableCommandAsync(CreateController(), command, id);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("workload-operations");
        await volumeResizeService.DidNotReceiveWithAnyArgs().RequestResizeAsync(default, default!, default!, default, default);
        await resourceLimitsService.DidNotReceiveWithAnyArgs().SetAsync(default, default!, default, default);
        await operations.DidNotReceiveWithAnyArgs().SetObserveOnlyAsync(default, default, default);
        await referenceRolloutService.DidNotReceiveWithAnyArgs().ApproveCurrentAsync(default, default);
        await providerSwitch.DidNotReceiveWithAnyArgs().SwitchToManualAsync(default, default, default);
        operations.ReceivedCalls().Should().BeEmpty();
        repository.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_workload_command_reaches_the_library_while_workload_operations_is_on()
    {
        var id = Guid.NewGuid();
        operations.SetObserveOnlyAsync(id, true, Arg.Any<CancellationToken>())
            .Returns(WorkloadOperationResult.Success(WorkloadInstanceState.Healthy));

        var result = await RunRefusableCommandAsync(CreateController(), "observe-only", id);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Theory]
    [InlineData("volume-size")]
    [InlineData("resources")]
    [InlineData("references-approve")]
    [InlineData("switch-to-manual")]
    public async Task A_gated_command_family_is_not_refused_while_workload_operations_is_on(string command)
    {
        var id = Guid.NewGuid();
        GrantApprove(true);
        repository.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Instance(WorkloadInstanceState.Healthy));

        var act = () => RunRefusableCommandAsync(CreateController(), command, id);

        await act.Should().NotThrowAsync<CapabilitySwitchedOffException>();
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("redeploy")]
    [InlineData("scan")]
    [InlineData("pause")]
    [InlineData("resume")]
    public async Task A_lifecycle_command_reaches_the_library_while_workload_operations_is_on(string command)
    {
        var id = Guid.NewGuid();
        var success = WorkloadOperationResult.Success(WorkloadInstanceState.Healthy);
        operations.RestartAsync(id, Arg.Any<CancellationToken>()).Returns(success);
        operations.RedeployAsync(id, Arg.Any<CancellationToken>()).Returns(success);
        operations.ScanAsync(id, Arg.Any<CancellationToken>()).Returns(success);
        operations.PauseAsync(id, Arg.Any<CancellationToken>()).Returns(success);
        operations.ResumeAsync(id, Arg.Any<CancellationToken>()).Returns(success);

        var result = await RunRefusableCommandAsync(CreateController(), command, id);

        result.Should().BeOfType<OkObjectResult>();
        operations.ReceivedCalls().Should().ContainSingle();
    }
}
