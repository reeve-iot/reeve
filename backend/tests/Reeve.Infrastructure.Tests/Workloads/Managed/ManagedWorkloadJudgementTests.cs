using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.Managed;

public sealed class ManagedWorkloadJudgementTests
{
    private static readonly WorkloadOrchestratorSettings ServedOnKubernetes =
        Doc("""{ "provider": "kubernetes", "providers": { "docker": {}, "kubernetes": {} } }""");

    private static ManagedWorkloadJudgement Judgement(
        WorkloadOrchestratorSettings served, IReadOnlyList<WorkloadInstance>? instances = null,
        IReadOnlyList<RetainedVolume>? volumes = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Judge(served, instances ?? []));
        services.AddScoped(_ => Repository(instances ?? []));
        services.AddScoped(_ => Volumes(volumes));
        services.AddSingleton(Catalog());
        services.AddScoped(_ => Rules());
        var source = Substitute.For<IWorkloadOrchestratorSettingsSource>();
        source.GetAsync(Arg.Any<CancellationToken>()).Returns(served);
        return new ManagedWorkloadJudgement(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), source);
    }

    private static DeclaredWorkloadOrchestrator Selection(string provider) => new() { Provider = provider };

    [Fact]
    public async Task A_selection_is_judged_against_the_list_the_other_feature_serves()
    {
        var served = ServedOnKubernetes with { ConfiguredProviders = [KubernetesProvider.Id] };
        var judgement = Judgement(served);

        var undeclared = await judgement.JudgeSelectionAsync(Selection("docker"), CancellationToken.None);
        var declared = await judgement.JudgeSelectionAsync(Selection("kubernetes"), CancellationToken.None);

        ManagedWorkloadJudgement.RefusalOf(undeclared)!.Code.Should().Be(WorkloadSettingsBlockCodes.TargetNotConfigured);
        declared.IsApplicable.Should().BeTrue();
    }

    [Fact]
    public async Task A_selection_that_moves_the_provider_is_blocked_while_workloads_run_on_the_served_one()
    {
        var judgement = Judgement(ServedOnKubernetes, [InstanceOn(KubernetesProvider.Id, "acme.zwave", "controller")]);

        var switching = await judgement.JudgeSelectionAsync(Selection("docker"), CancellationToken.None);
        var staying = await judgement.JudgeSelectionAsync(Selection("kubernetes"), CancellationToken.None);

        ManagedWorkloadJudgement.RefusalOf(switching)!.Code.Should().Be(WorkloadSettingsBlockCodes.ProviderSwitchBlocked);
        ManagedWorkloadJudgement.RefusalOf(switching)!.Reason.Should().Contain("acme.zwave/controller");
        staying.IsApplicable.Should().BeTrue();
    }

    [Fact]
    public async Task A_list_is_judged_with_the_selection_the_other_feature_serves()
    {
        var judgement = Judgement(ServedOnKubernetes, [InstanceOn(KubernetesProvider.Id)]);
        var droppingTheServedProvider = new DeclaredWorkloadProviders { Docker = new DeclaredDockerProvider() };

        var dropped = await judgement.JudgeProvidersAsync(droppingTheServedProvider, CancellationToken.None);
        var kept = await judgement.JudgeProvidersAsync(
            new DeclaredWorkloadProviders { Docker = new DeclaredDockerProvider(), Kubernetes = new DeclaredKubernetesProvider() }, CancellationToken.None);

        ManagedWorkloadJudgement.RefusalOf(dropped)!.Code.Should().Be(WorkloadSettingsBlockCodes.ProviderInUse);
        ManagedWorkloadJudgement.RefusalOf(dropped)!.Reason.Should().Contain("kubernetes");
        kept.IsApplicable.Should().BeTrue();
    }

    [Fact]
    public async Task A_list_leaving_out_the_active_provider_that_has_no_stored_entry_stays_pending()
    {
        var served = Doc("""{ "provider": "docker", "providers": {} }""");
        var judgement = Judgement(served, [InstanceOn(DockerProvider.Id)]);

        var verdict = await judgement.JudgeProvidersAsync(
            new DeclaredWorkloadProviders { Kubernetes = new DeclaredKubernetesProvider { ConnectionMode = DeclaredKubernetesConnectionMode.InCluster } },
            CancellationToken.None);

        verdict.IsApplicable.Should().BeFalse();
        ManagedWorkloadJudgement.RefusalOf(verdict)!.Code.Should().Be(WorkloadSettingsBlockCodes.ProviderInUse);
        ManagedWorkloadJudgement.RefusalOf(verdict)!.Reason.Should().Contain("docker");
    }

    [Fact]
    public async Task A_list_leaving_out_the_active_provider_is_pending_even_with_no_instances()
    {
        var served = Doc("""{ "provider": "docker", "providers": {} }""");

        var verdict = await Judgement(served).JudgeProvidersAsync(
            new DeclaredWorkloadProviders { Manual = new DeclaredManualProvider { ExternalGatewayUrl = "" } }, CancellationToken.None);

        ManagedWorkloadJudgement.RefusalOf(verdict)!.Code.Should().Be(WorkloadSettingsBlockCodes.ProviderInUse);
    }

    [Fact]
    public async Task A_list_dropping_a_configured_provider_that_only_terminating_instances_use_stays_pending()
    {
        var served = Doc("""{ "provider": "manual", "providers": {} }""") with { ConfiguredProviders = null };
        var terminating = InstanceOn(KubernetesProvider.Id);
        terminating.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, DateTimeOffset.UtcNow);

        var verdict = await Judgement(served, [terminating]).JudgeProvidersAsync(
            new DeclaredWorkloadProviders { Manual = new DeclaredManualProvider { ExternalGatewayUrl = "" } }, CancellationToken.None);

        ManagedWorkloadJudgement.RefusalOf(verdict)!.Code.Should().Be(WorkloadSettingsBlockCodes.ProviderInUse);
        ManagedWorkloadJudgement.RefusalOf(verdict)!.Reason.Should().Contain("kubernetes");
    }

    [Fact]
    public async Task A_list_dropping_a_configured_provider_nothing_uses_is_applicable()
    {
        var served = Doc("""{ "provider": "manual", "providers": {} }""");

        var verdict = await Judgement(served).JudgeProvidersAsync(
            new DeclaredWorkloadProviders { Manual = new DeclaredManualProvider { ExternalGatewayUrl = "" } }, CancellationToken.None);

        verdict.IsApplicable.Should().BeTrue();
    }

    [Fact]
    public async Task An_automatic_selection_is_resolved_over_the_candidate_list_not_the_served_one()
    {
        var served = Doc("""{ "providers": { "docker": {} } }""") with { ConfiguredProviders = [DockerProvider.Id] };
        var judgement = Judgement(served, [InstanceOn(DockerProvider.Id)]);

        var verdict = await judgement.JudgeProvidersAsync(
            new DeclaredWorkloadProviders { Manual = new DeclaredManualProvider { ExternalGatewayUrl = "" } }, CancellationToken.None);

        ManagedWorkloadJudgement.RefusalOf(verdict)!.Code.Should().Be(WorkloadSettingsBlockCodes.ProviderSwitchBlocked);
    }

    [Fact]
    public async Task Docker_can_be_the_selected_target()
    {
        var verdict = await Judgement(ServedOnKubernetes).JudgeSelectionAsync(Selection("docker"), CancellationToken.None);

        verdict.IsApplicable.Should().BeTrue();
    }

    [Fact]
    public async Task A_kubeconfig_the_library_rejects_makes_the_declaration_invalid_without_quoting_it()
    {
        var declared = new DeclaredWorkloadProviders
        {
            Kubernetes = new DeclaredKubernetesProvider
            {
                ConnectionMode = DeclaredKubernetesConnectionMode.RemoteKubeconfig,
                Kubeconfig = "super-secret-not-a-kubeconfig",
            },
        };

        var verdict = await Judgement(ServedOnKubernetes).JudgeProvidersAsync(declared, CancellationToken.None);

        ManagedWorkloadJudgement.RefusalOf(verdict)!.Code.Should().Be(DeclarationRefusal.InvalidCode);
        ManagedWorkloadJudgement.RefusalOf(verdict)!.Reason.Should().NotContain("super-secret-not-a-kubeconfig");
    }

    [Fact]
    public void A_verdict_with_several_rules_is_reported_under_the_most_blocking_one_with_every_reason_of_that_rule()
    {
        var verdict = new WorkloadSettingsVerdict
        {
            Blocks =
            [
                new WorkloadSettingsBlock { Code = WorkloadSettingsBlockCodes.ProviderSwitchBlocked, Reason = "switch", Provider = KubernetesProvider.Id },
                new WorkloadSettingsBlock { Code = WorkloadSettingsBlockCodes.ProviderInUse, Reason = "first entry", Provider = DockerProvider.Id },
                new WorkloadSettingsBlock { Code = WorkloadSettingsBlockCodes.ProviderInUse, Reason = "second entry", Provider = KubernetesProvider.Id },
            ],
        };

        var refusal = ManagedWorkloadJudgement.RefusalOf(verdict)!;

        refusal.Code.Should().Be(WorkloadSettingsBlockCodes.ProviderSwitchBlocked);
        refusal.Reason.Should().Be("switch");
        ManagedWorkloadJudgement.RefusalOf(new WorkloadSettingsVerdict()).Should().BeNull();
    }

    [Fact]
    public void A_target_that_is_not_configured_is_reported_before_the_instances_and_entries_that_also_block()
    {
        var verdict = new WorkloadSettingsVerdict
        {
            Blocks =
            [
                new WorkloadSettingsBlock { Code = WorkloadSettingsBlockCodes.ProviderSwitchBlocked, Reason = "switch", Provider = KubernetesProvider.Id },
                new WorkloadSettingsBlock { Code = WorkloadSettingsBlockCodes.ProviderInUse, Reason = "entry", Provider = KubernetesProvider.Id },
                new WorkloadSettingsBlock { Code = WorkloadSettingsBlockCodes.TargetNotConfigured, Reason = "target", Provider = DockerProvider.Id },
            ],
        };

        var refusal = ManagedWorkloadJudgement.RefusalOf(verdict)!;

        refusal.Code.Should().Be(WorkloadSettingsBlockCodes.TargetNotConfigured);
        refusal.Reason.Should().Be("target");
    }

    [Fact]
    public async Task A_switch_to_a_provider_the_list_does_not_configure_waits_on_the_configuration_while_instances_still_run_on_the_served_one()
    {
        var served = ServedOnKubernetes with { ConfiguredProviders = [KubernetesProvider.Id] };
        var judgement = Judgement(served, [InstanceOn(KubernetesProvider.Id, "acme.zwave", "controller")]);

        var verdict = await judgement.JudgeSelectionAsync(Selection("docker"), CancellationToken.None);

        ManagedWorkloadJudgement.RefusalOf(verdict)!.Code.Should().Be(WorkloadSettingsBlockCodes.TargetNotConfigured);
        ManagedWorkloadJudgement.RefusalOf(verdict)!.Reason.Should().Contain("'docker'").And.NotContain("acme.zwave/controller");
    }

    private static RetainedVolume RetainedOn(WorkloadProviderId provider) => RetainedVolume.Record(
        Guid.NewGuid(), "zwave", "zwave-js", "state", "reeve-wl-zwave-state", "1Gi", VolumeCriticality.Critical, null, provider,
        RetainedVolumeSchemeId.Kubernetes, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);

    private static readonly DeclaredWorkloadProviders ManualOnly =
        new() { Manual = new DeclaredManualProvider { ExternalGatewayUrl = "" } };

    [Fact]
    public async Task A_list_dropping_a_provider_that_only_a_retained_volume_stands_on_stays_pending()
    {
        var served = Doc("""{ "provider": "manual", "providers": {} }""");

        var verdict = await Judgement(served, volumes: [RetainedOn(KubernetesProvider.Id)]).JudgeProvidersAsync(ManualOnly, CancellationToken.None);

        ManagedWorkloadJudgement.RefusalOf(verdict)!.Code.Should().Be(WorkloadSettingsBlockCodes.ProviderInUse);
    }

    [Fact]
    public async Task A_retained_volume_on_a_provider_that_stays_in_the_list_blocks_nothing()
    {
        var served = Doc("""{ "provider": "manual", "providers": {} }""");

        var verdict = await Judgement(served, volumes: [RetainedOn(ManualProviderId)]).JudgeProvidersAsync(ManualOnly, CancellationToken.None);

        verdict.IsApplicable.Should().BeTrue();
    }

    private static WorkloadProviderId ManualProviderId => Reeve.Workloads.Providers.Manual.ManualProvider.Id;

    [Fact]
    public async Task A_provider_outside_the_served_configured_set_is_not_a_drop_even_when_instances_are_bound_to_it()
    {
        var served = Doc("""{ "provider": "manual", "providers": {} }""") with { ConfiguredProviders = [ManualProviderId, DockerProvider.Id] };

        var verdict = await Judgement(served, [InstanceOn(KubernetesProvider.Id)]).JudgeProvidersAsync(ManualOnly, CancellationToken.None);

        verdict.IsApplicable.Should().BeTrue();
    }

    [Fact]
    public async Task A_provider_in_the_served_configured_set_that_the_list_drops_while_instances_are_bound_stays_pending()
    {
        var served = Doc("""{ "provider": "manual", "providers": {} }""") with { ConfiguredProviders = [ManualProviderId, KubernetesProvider.Id] };

        var verdict = await Judgement(served, [InstanceOn(KubernetesProvider.Id)]).JudgeProvidersAsync(ManualOnly, CancellationToken.None);

        ManagedWorkloadJudgement.RefusalOf(verdict)!.Code.Should().Be(WorkloadSettingsBlockCodes.ProviderInUse);
    }

    [Fact]
    public void A_block_with_a_code_this_build_does_not_rank_is_reported_under_its_own_code()
    {
        var verdict = new WorkloadSettingsVerdict
        {
            Blocks = [new WorkloadSettingsBlock { Code = "future_rule", Reason = "later", Provider = DockerProvider.Id }],
        };

        ManagedWorkloadJudgement.RefusalOf(verdict)!.Code.Should().Be("future_rule");
    }

    [Fact]
    public async Task A_selection_is_not_held_over_a_stored_entry_whose_secret_is_not_set()
    {
        var served = Doc(
            """{ "provider": "kubernetes", "providers": { "kubernetes": { "namespace": "reeve", "connectionMode": "remoteKubeconfig" } } }""");

        var verdict = await Judgement(served).JudgeSelectionAsync(Selection("kubernetes"), CancellationToken.None);

        verdict.IsApplicable.Should().BeTrue();
    }
}
