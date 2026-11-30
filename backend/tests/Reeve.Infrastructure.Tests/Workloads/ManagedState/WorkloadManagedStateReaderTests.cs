using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.ReplicaStatus;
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

    private readonly IAppliedSnapshotDeclarations declarations = Substitute.For<IAppliedSnapshotDeclarations>();
    private readonly IAppliedSnapshotStatusReader statusReader = Substitute.For<IAppliedSnapshotStatusReader>();
    private readonly IManagedWorkloadSettings source = Substitute.For<IManagedWorkloadSettings>();
    private readonly IWorkloadProviderSwitchGate gate = Substitute.For<IWorkloadProviderSwitchGate>();
    private IReadOnlyList<DeclaredSnapshotStatus> declared = [];
    private IReadOnlyList<AppliedSnapshotFeatureStatus> heads = [];
    private WorkloadOrchestratorSettings served = new();

    public WorkloadManagedStateReaderTests()
    {
        declarations.Current().Returns(_ => declared);
        statusReader.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(heads));
        source.ServedAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(served));
        gate.ReadAsync(Arg.Any<CancellationToken>()).Returns((WorkloadProviderSwitchPending?)null);
        source.NotServedReason(Arg.Any<string>()).Returns((string?)null);
    }

    private Task<WorkloadManagedState?> Read(params (string Key, string Value)[] settings)
    {
        source.ProvidersManaged.Returns(settings.Any(pair => pair.Key.StartsWith("Managed:WorkloadProviders", StringComparison.Ordinal)));
        source.OrchestratorManaged.Returns(settings.Any(pair => pair.Key.StartsWith("Managed:WorkloadOrchestrator", StringComparison.Ordinal)));
        return ReadWith(settings);
    }

    private Task<WorkloadManagedState?> ReadWith(params (string Key, string Value)[] settings) =>
        new WorkloadManagedStateReader(
                new ConfigurationBuilder().AddInMemoryCollection(settings.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value))).Build(),
                declarations, statusReader, source, gate)
            .ReadAsync(CancellationToken.None);

    [Fact]
    public async Task Nothing_is_reported_when_neither_feature_is_managed()
    {
        (await Read(("Workloads:DefaultStorageClassName", "fast"))).Should().BeNull();
    }

    [Fact]
    public async Task A_managed_orchestrator_reports_its_declaration_active_version_and_pending_head_and_leaves_the_providers_to_the_database()
    {
        declared = [new DeclaredSnapshotStatus("workload-orchestrator", "declared-sha", null, [])];
        heads =
        [
            new AppliedSnapshotFeatureStatus(
                "workload-orchestrator", new AppliedSnapshotActiveVersion(3, "active-sha", At), "pending-sha",
                "provider_switch_blocked", "Instances still run on docker.", At.AddMinutes(5), null, null, null, null),
        ];

        var state = await Read(("Managed:WorkloadOrchestrator:Provider", "kubernetes"));

        state!.Providers.Should().BeNull();
        state.Orchestrator.Should().BeEquivalentTo(new WorkloadManagedFeatureState
        {
            Feature = "workload-orchestrator",
            DeclaredSha = "declared-sha",
            Active = new WorkloadManagedActiveVersion { Version = 3, Sha = "active-sha", ActivatedAtUtc = At },
            Pending = new WorkloadManagedPending { Code = "provider_switch_blocked", Reason = "Instances still run on docker.", SinceUtc = At.AddMinutes(5) },
        });
        state.Secrets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_feature_still_on_database_rows_has_no_active_version()
    {
        declared = [new DeclaredSnapshotStatus("workload-providers", "declared-sha", null, [])];

        var state = await Read(("Managed:WorkloadProviders:Manual:ExternalGatewayUrl", "ws://gw:8080"));

        state!.Providers!.Active.Should().BeNull();
        state.Providers.Pending.Should().BeNull();
        state.Providers.DeclaredSha.Should().Be("declared-sha");
    }

    [Fact]
    public async Task A_declaration_that_does_not_parse_or_cannot_resolve_its_references_reports_the_error()
    {
        declared =
        [
            new DeclaredSnapshotStatus("workload-orchestrator", null, "Provider is not a compiled-in provider", []),
            new DeclaredSnapshotStatus("workload-providers", null, null, [new UnresolvedSnapshotReference("Kubernetes:Kubeconfig", "ref:vault/kube")]),
        ];

        var state = await Read(
            ("Managed:WorkloadOrchestrator:Provider", "nonsense"),
            ("Managed:WorkloadProviders:Kubernetes:Namespace", "reeve"));

        state!.Orchestrator!.DeclarationError.Should().Be("Provider is not a compiled-in provider");
        state.Providers!.DeclarationError.Should().Contain("Kubernetes:Kubeconfig").And.Contain("ref:vault/kube");
        state.Providers.DeclaredSha.Should().BeNull();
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
    public async Task A_pending_switch_is_carried_with_the_head_reason()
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
    public async Task A_managed_feature_that_is_not_served_carries_the_reason_and_the_other_feature_does_not()
    {
        const string reason = "The active snapshot is not served: cannot resolve Kubernetes:Kubeconfig (ref:vault/kube).";
        source.NotServedReason("workload-providers").Returns(reason);

        var state = await Read(
            ("Managed:WorkloadProviders:Kubernetes:Namespace", "reeve"),
            ("Managed:WorkloadOrchestrator:Provider", "kubernetes"));

        state!.Providers!.NotServedReason.Should().Be(reason);
        state.Orchestrator!.NotServedReason.Should().BeNull();
    }

    [Fact]
    public async Task The_configured_providers_are_unknown_not_empty_while_the_list_is_managed_but_not_served_here()
    {
        source.NotServedReason("workload-providers").Returns("The active snapshot is not served.");
        served = new WorkloadOrchestratorSettings { ConfiguredProviders = [] };

        var state = await Read(("Managed:WorkloadProviders:Manual:ExternalGatewayUrl", "ws://gw:8080"));

        state!.ConfiguredProviders.Should().BeNull();
    }

    [Fact]
    public async Task Managed_is_decided_by_the_boot_time_flags_not_by_the_live_configuration()
    {
        source.ProvidersManaged.Returns(true);
        source.OrchestratorManaged.Returns(false);

        var state = await ReadWith();

        state!.Providers.Should().NotBeNull();
        state.Orchestrator.Should().BeNull();
    }
}
