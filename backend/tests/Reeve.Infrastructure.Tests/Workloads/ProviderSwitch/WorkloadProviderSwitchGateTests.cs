using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Alerts;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Infrastructure.Workloads.ProviderSwitch;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.ProviderSwitch;

public sealed class WorkloadProviderSwitchGateTests
{
    private readonly IWorkloadOrchestratorSettingsService settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
    private readonly IOpenAlertReader alerts = Substitute.For<IOpenAlertReader>();

    public WorkloadProviderSwitchGateTests()
    {
        alerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);
    }

    private WorkloadProviderSwitchGate Gate(string? declaredProvider) =>
        new(
            new ConfigurationBuilder().AddInMemoryCollection(declaredProvider is null
                ? []
                : [new KeyValuePair<string, string?>("Managed:WorkloadOrchestrator:Provider", declaredProvider)]).Build(),
            Managed(declaredProvider is not null),
            settings,
            alerts);

    private static ManagedWorkloadSettings Managed(bool orchestrator) => new(ProvidersManaged: false, orchestrator);

    [Fact]
    public async Task A_pending_switch_carries_the_reason_of_the_open_alert_and_is_refused()
    {
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = WorkloadProviderId.Parse("docker"),
            AutoDetected = false,
            Providers = [],
        });
        alerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(
        [
            new OpenAlertRef(
                "hash", "configuration.pending", new Dictionary<string, string> { ["feature"] = "workload-orchestrator" },
                """{"code":"provider_switch_blocked","reason":"Instances still run on docker.","pendingSinceUtc":"2026-11-13T09:05:00Z"}"""),
        ]);
        var gate = Gate("kubernetes");

        var pending = await gate.ReadAsync(CancellationToken.None);
        var ensure = async () => await gate.EnsureNoneAsync(CancellationToken.None);

        pending.Should().Be(new WorkloadProviderSwitchPending(
            "kubernetes", "docker", "provider_switch_blocked", "Instances still run on docker.", new DateTimeOffset(2026, 11, 13, 9, 5, 0, TimeSpan.Zero)));
        await ensure.Should().ThrowAsync<WorkloadProviderSwitchPendingException>();
    }

    [Fact]
    public async Task A_deployment_that_does_not_declare_the_orchestrator_never_reads_the_settings_and_stays_open()
    {
        settings.GetAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("unread"));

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
        var gate = new WorkloadProviderSwitchGate(new ConfigurationBuilder().Build(), Managed(true), settings, alerts);

        (await gate.ReadAsync(CancellationToken.None)).Should().BeNull();
    }
}
