using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Infrastructure.Workloads.ProviderSwitch;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.ProviderSwitch;

public sealed class WorkloadProviderSwitchGateTests
{
    private const string NotServed = "The active snapshot is not served: cannot resolve Kubernetes:Kubeconfig (ref:vault/kube).";

    private readonly IWorkloadOrchestratorSettingsService settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
    private readonly IAppliedSnapshotStatusReader statusReader = Substitute.For<IAppliedSnapshotStatusReader>();

    public WorkloadProviderSwitchGateTests()
    {
        statusReader.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AppliedSnapshotFeatureStatus>>([]));
    }

    private WorkloadProviderSwitchGate Gate(string? declaredProvider) =>
        new(
            new ConfigurationBuilder().AddInMemoryCollection(declaredProvider is null
                ? []
                : [new KeyValuePair<string, string?>("Managed:WorkloadOrchestrator:Provider", declaredProvider)]).Build(),
            Managed(declaredProvider is not null),
            settings,
            statusReader);

    private static IManagedWorkloadSettings Managed(bool orchestrator)
    {
        var managed = Substitute.For<IManagedWorkloadSettings>();
        managed.OrchestratorManaged.Returns(orchestrator);
        return managed;
    }

    [Fact]
    public async Task A_declared_orchestrator_that_is_not_served_keeps_the_gate_closed_with_the_reason_instead_of_failing()
    {
        settings.GetAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new ManagedWorkloadSettingsNotServedException("workload-orchestrator", NotServed));
        var gate = Gate("kubernetes");

        var pending = await gate.ReadAsync(CancellationToken.None);
        var ensure = async () => await gate.EnsureNoneAsync(CancellationToken.None);

        pending.Should().NotBeNull();
        pending!.DeclaredTarget.Should().Be("kubernetes");
        pending.ActiveProvider.Should().BeNull();
        pending.Reason.Should().Be(NotServed);
        await ensure.Should().ThrowAsync<WorkloadProviderSwitchPendingException>();
    }

    [Fact]
    public async Task A_deployment_that_does_not_declare_the_orchestrator_never_reads_the_settings_and_stays_open()
    {
        settings.GetAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new ManagedWorkloadSettingsNotServedException("workload-providers", NotServed));

        (await Gate(null).ReadAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_declared_provider_with_trailing_whitespace_still_holds_the_switch()
    {
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = WorkloadProviderId.Parse("docker"),
            AutoDetected = false,
            Providers = [],
        });

        (await Gate("kubernetes ").ReadAsync(CancellationToken.None))!.DeclaredTarget.Should().Be("kubernetes");
    }

    [Fact]
    public async Task A_managed_orchestrator_with_no_live_declared_provider_has_no_target_to_hold()
    {
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = WorkloadProviderId.Parse("docker"),
            AutoDetected = false,
            Providers = [],
        });
        var gate = new WorkloadProviderSwitchGate(new ConfigurationBuilder().Build(), Managed(true), settings, statusReader);

        (await gate.ReadAsync(CancellationToken.None)).Should().BeNull();
    }
}
