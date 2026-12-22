using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Infrastructure.Workloads.ManagedState;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.ManagedState;

public sealed class WorkloadManagedStateReaderTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 13, 9, 0, 0, TimeSpan.Zero);

    private readonly IOpenAlertReader alerts = Substitute.For<IOpenAlertReader>();
    private readonly IWorkloadOrchestratorSettingsSource source = Substitute.For<IWorkloadOrchestratorSettingsSource>();
    private readonly IWorkloadProviderSwitchGate gate = Substitute.For<IWorkloadProviderSwitchGate>();
    private IReadOnlyList<OpenAlertRef> open = [];
    private WorkloadOrchestratorSettings served = new();

    public WorkloadManagedStateReaderTests()
    {
        alerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(_ => open);
        source.GetAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(served));
        gate.ReadAsync(Arg.Any<CancellationToken>()).Returns((WorkloadProviderSwitchPending?)null);
    }

    private static OpenAlertRef Alert(string feature, string? metadata, string? replica = null)
    {
        var parameters = new Dictionary<string, string> { ["feature"] = feature };
        if (replica is not null) parameters["replica"] = replica;
        return new OpenAlertRef($"{feature}-{replica}", "configuration.pending", parameters, metadata);
    }

    private Task<WorkloadManagedState?> Read(params (string Key, string Value)[] settings) =>
        ReadWith(
            new ManagedWorkloadSettings(
                settings.Any(pair => pair.Key.StartsWith("Managed:WorkloadProviders", StringComparison.Ordinal)),
                settings.Any(pair => pair.Key.StartsWith("Managed:WorkloadOrchestrator", StringComparison.Ordinal))),
            settings);

    private Task<WorkloadManagedState?> ReadWith(ManagedWorkloadSettings managed, params (string Key, string Value)[] settings) =>
        new WorkloadManagedStateReader(
                new ConfigurationBuilder().AddInMemoryCollection(settings.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value))).Build(),
                alerts, managed, source, gate)
            .ReadAsync(CancellationToken.None);

    [Fact]
    public async Task Nothing_is_reported_when_neither_feature_is_managed()
    {
        (await Read(("Workloads:DefaultStorageClassName", "fast"))).Should().BeNull();
    }

    [Fact]
    public async Task A_declaration_that_waits_carries_the_code_the_reason_and_the_start_of_its_open_alert()
    {
        open =
        [
            Alert("workload-orchestrator", """{"code":"provider_switch_blocked","reason":"Instances still run on docker.","pendingSinceUtc":"2026-11-13T09:05:00Z"}"""),
            Alert("workload-providers", """{"replica":"r1"}""", replica: "r1"),
        ];

        var state = await Read(
            ("Managed:WorkloadOrchestrator:Provider", "kubernetes"),
            ("Managed:WorkloadProviders:Kubernetes:Namespace", "reeve"));

        state!.Orchestrator.Should().BeEquivalentTo(new WorkloadManagedFeatureState
        {
            Feature = "workload-orchestrator",
            Pending = new WorkloadManagedPending { Code = "provider_switch_blocked", Reason = "Instances still run on docker.", SinceUtc = At.AddMinutes(5) },
        });
        state.Providers.Should().BeEquivalentTo(new WorkloadManagedFeatureState { Feature = "workload-providers" });
    }

    [Fact]
    public async Task A_feature_that_is_not_declared_has_no_state_even_with_an_alert_left_open()
    {
        open = [Alert("workload-providers", """{"code":"provider_in_use","reason":"r","pendingSinceUtc":"2026-11-13T09:05:00Z"}""")];

        var state = await Read(("Managed:WorkloadOrchestrator:Provider", "kubernetes"));

        state!.Providers.Should().BeNull();
    }

    [Fact]
    public async Task The_configured_providers_come_from_the_served_list_sorted_and_stay_null_when_every_provider_is_configured()
    {
        served = new WorkloadOrchestratorSettings { ConfiguredProviders = [WorkloadProviderId.Parse("kubernetes"), WorkloadProviderId.Parse("docker")] };
        var listed = await Read(("Managed:WorkloadProviders:Manual:ExternalGatewayUrl", "ws://gw:8080"));
        served = new WorkloadOrchestratorSettings();
        var unlisted = await Read(("Managed:WorkloadOrchestrator:Provider", "docker"));

        listed!.ConfiguredProviders.Should().Equal("docker", "kubernetes");
        unlisted!.ConfiguredProviders.Should().BeNull();
    }

    [Fact]
    public async Task A_pending_switch_is_carried_with_its_reason()
    {
        gate.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(new WorkloadProviderSwitchPending("kubernetes", "docker", "provider_switch_blocked", "Instances still run on docker.", At));

        var state = await Read(("Managed:WorkloadOrchestrator:Provider", "kubernetes"));

        state!.SwitchPending.Should().BeEquivalentTo(new WorkloadProviderSwitchPendingState
        {
            DeclaredTarget = "kubernetes",
            ActiveProvider = "docker",
            Code = "provider_switch_blocked",
            Reason = "Instances still run on docker.",
            SinceUtc = At,
        });
    }

    [Fact]
    public async Task Declared_secrets_are_reported_by_form_and_never_by_value()
    {
        const string inlineToken = "inline-token-value";
        const string inlineKubeconfig = "inline-kubeconfig-value";

        var state = await Read(
            ("Managed:WorkloadProviders:Docker:RegistryCredentials:0:HostPattern", "ghcr.io"),
            ("Managed:WorkloadProviders:Docker:RegistryCredentials:0:Token", inlineToken),
            ("Managed:WorkloadProviders:Docker:RegistryCredentials:1:HostPattern", "registry.example"),
            ("Managed:WorkloadProviders:Docker:RegistryCredentials:1:Token_FILE", "/run/secrets/registry-token"),
            ("Managed:WorkloadProviders:Docker:RegistryCredentials:2:HostPattern", "quay.io"),
            ("Managed:WorkloadProviders:Docker:RegistryCredentials:2:Token_REF", "ref:vault/quay#token"),
            ("Managed:WorkloadProviders:Kubernetes:Kubeconfig", inlineKubeconfig));

        state!.Secrets.Select(secret => (secret.Field, secret.Form, secret.Reference)).Should().Equal(
            ("Docker:RegistryCredentials:0:Token", "inline", null),
            ("Docker:RegistryCredentials:1:Token", "file", "/run/secrets/registry-token"),
            ("Docker:RegistryCredentials:2:Token", "reference", "ref:vault/quay#token"),
            ("Kubernetes:Kubeconfig", "inline", null));
        state.Secrets.Should().NotBeEmpty().And.OnlyContain(secret => secret.Feature == "workload-providers");
        var wire = JsonSerializer.Serialize(state);
        wire.Should().NotContain(inlineToken).And.NotContain(inlineKubeconfig);
    }

    [Fact]
    public async Task A_credential_without_a_declared_token_reports_no_secret()
    {
        var state = await Read(("Managed:WorkloadProviders:Docker:RegistryCredentials:0:HostPattern", "ghcr.io"));

        state!.Secrets.Should().BeEmpty();
    }

    [Fact]
    public async Task Secrets_of_a_feature_that_is_not_declared_are_not_reported()
    {
        var state = await Read(
            ("Managed:WorkloadOrchestrator:Provider", "docker"),
            ("Workloads:Kubernetes:Kubeconfig", "ignored"));

        state!.Secrets.Should().BeEmpty();
    }

    [Fact]
    public async Task Managed_is_decided_by_the_boot_time_flags_not_by_the_live_configuration()
    {
        var state = await ReadWith(new ManagedWorkloadSettings(ProvidersManaged: true, OrchestratorManaged: false));

        state!.Providers.Should().NotBeNull();
        state.Orchestrator.Should().BeNull();
    }
}
