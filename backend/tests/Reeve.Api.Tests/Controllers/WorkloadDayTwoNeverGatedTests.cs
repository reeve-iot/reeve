using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads.ProviderSwitch;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadDayTwoNeverGatedTests
{
    private readonly Dictionary<Type, object> registered = [];
    private readonly IWorkloadProviderSwitchGate gate;

    public WorkloadDayTwoNeverGatedTests()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Managed:WorkloadOrchestrator:Provider"] = "kubernetes",
            ["Managed:WorkloadProviders:Kubernetes:Namespace"] = "reeve",
        }).Build();
        var settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = WorkloadProviderId.Parse("docker"),
            AutoDetected = false,
            Providers = [],
        });
        var status = Substitute.For<IAppliedSnapshotStatusReader>();
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AppliedSnapshotFeatureStatus>>([]));
        gate = new WorkloadProviderSwitchGate(configuration, ManagedOrchestrator(), settings, status);
        registered[typeof(IWorkloadProviderSwitchGate)] = gate;
        registered[typeof(IDeploymentCapabilities)] = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All;

        var managedProviders = Substitute.For<IFeatureConfig<WorkloadProvidersConfig>>();
        managedProviders.IsManaged.Returns(true);
        managedProviders.When(feature => feature.EnsureWritable()).Do(_ => throw new FeatureManagedException("workload-providers"));
        var managedOrchestrator = Substitute.For<IFeatureConfig<WorkloadOrchestratorConfig>>();
        managedOrchestrator.IsManaged.Returns(true);
        managedOrchestrator.When(feature => feature.EnsureWritable()).Do(_ => throw new FeatureManagedException("workload-orchestrator"));
        registered[typeof(IFeatureConfig<WorkloadProvidersConfig>)] = managedProviders;
        registered[typeof(IFeatureConfig<WorkloadOrchestratorConfig>)] = managedOrchestrator;
    }

    private static Reeve.Infrastructure.Workloads.Managed.IManagedWorkloadSettings ManagedOrchestrator()
    {
        var managed = Substitute.For<Reeve.Infrastructure.Workloads.Managed.IManagedWorkloadSettings>();
        managed.OrchestratorManaged.Returns(true);
        return managed;
    }

    private T Controller<T>() where T : ControllerBase
    {
        var controller = ActivatorUtilities.CreateInstance<T>(new Substituting(registered));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private async Task AssertSwitchPending() =>
        (await gate.ReadAsync(CancellationToken.None)).Should().NotBeNull("the scenario holds a pending provider switch");

    [Fact]
    public async Task A_per_instance_day_two_command_works_while_a_switch_is_pending_and_both_features_are_managed()
    {
        await AssertSwitchPending();
        var id = Guid.NewGuid();
        var operations = Substitute.For<IWorkloadOperationsService>();
        operations.RestartAsync(id, Arg.Any<CancellationToken>()).Returns(WorkloadOperationResult.Success(WorkloadInstanceState.Deploying));
        registered[typeof(IWorkloadOperationsService)] = operations;

        var result = await Controller<WorkloadsController>().Restart(id, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        await operations.Received(1).RestartAsync(id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_retained_volume_purge_and_mark_handled_work_while_a_switch_is_pending_and_both_features_are_managed()
    {
        await AssertSwitchPending();
        var id = Guid.NewGuid();
        var volumes = Substitute.For<IRetainedVolumeService>();
        volumes.TryPurgeAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(RetainedVolumePurgeResult.Purged(DateTimeOffset.UnixEpoch));
        volumes.TryMarkReattachedAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(true);
        registered[typeof(IRetainedVolumeService)] = volumes;
        var controller = Controller<WorkloadRetainedVolumesController>();

        var purged = await controller.Purge(id, CancellationToken.None);
        var handled = await controller.Reattach(id, CancellationToken.None);

        purged.Result.Should().BeOfType<OkObjectResult>();
        handled.Should().BeOfType<NoContentResult>();
    }

    private sealed class Substituting(Dictionary<Type, object> registered) : IServiceProvider
    {
        private readonly Dictionary<Type, object> made = [];

        public object? GetService(Type serviceType)
        {
            if (registered.TryGetValue(serviceType, out var known)) return known;
            if (made.TryGetValue(serviceType, out var existing)) return existing;
            if (!serviceType.IsInterface && !serviceType.IsAbstract && serviceType.IsClass && serviceType.IsSealed) return null;
            return made[serviceType] = Substitute.For([serviceType], []);
        }
    }
}
