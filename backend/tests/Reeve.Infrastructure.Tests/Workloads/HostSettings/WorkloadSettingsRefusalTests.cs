using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

public sealed class WorkloadSettingsRefusalTests
{
    private readonly IWorkloadOrchestratorSettingsRules rules = Rules();

    private static WorkloadOrchestratorSettings Served() => Doc("""{"provider":"docker","providers":{"kubernetes":{"namespace":"reeve"}}}""");

    private static WorkloadOrchestratorSettings ServedActiveKubernetes() => Doc("""{"provider":"kubernetes","providers":{"kubernetes":{"namespace":"reeve"}}}""");

    private async Task<WorkloadSettingsVerdict> JudgeNamespaceMoveAsync(params WorkloadInstance[] instances)
    {
        var served = ServedActiveKubernetes();
        var proposed = WorkloadSettingsChange.ReplaceProviderEntry(
            rules, served, KubernetesProvider.Id, JsonDocument.Parse("""{"namespace":"elsewhere"}""").RootElement);
        return await Judge(served, instances).JudgeAsync(proposed, new WorkloadSettingsHostFacts());
    }

    [Fact]
    public async Task A_namespace_relocation_with_a_running_instance_is_refused_and_names_the_instance()
    {
        var instance = InstanceOn(KubernetesProvider.Id);

        var verdict = await JudgeNamespaceMoveAsync(instance);

        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict);
        var refusal = act.Should().Throw<WorkloadProviderInUseException>().Which;
        refusal.Message.Should().Contain("acme.zwave/controller").And.Contain("namespace");
        refusal.Blocks.Should().ContainSingle().Which.Instances.Should().ContainSingle().Which.Id.Should().Be(instance.Id);
    }

    [Fact]
    public async Task The_same_relocation_is_accepted_once_the_instance_is_uninstalled()
    {
        var verdict = await JudgeNamespaceMoveAsync();

        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict);
        act.Should().NotThrow();
    }

    [Fact]
    public async Task A_relocation_is_refused_while_a_retained_volume_holds_the_entry()
    {
        var served = ServedActiveKubernetes();
        var volume = RetainedVolume.Record(
            Guid.NewGuid(), "acme.zwave", "controller", "data", "reeve-wl-controller-data", "1Gi", VolumeCriticality.Critical, null,
            KubernetesProvider.Id, RetainedVolumeSchemeId.Kubernetes, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var proposed = WorkloadSettingsChange.ReplaceProviderEntry(
            rules, served, KubernetesProvider.Id, JsonDocument.Parse("""{"namespace":"elsewhere"}""").RootElement);

        var verdict = await Judge(served, [], [volume]).JudgeAsync(proposed, new WorkloadSettingsHostFacts());

        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict);
        act.Should().Throw<WorkloadProviderInUseException>().Which.Blocks.Single().Volumes.Should().ContainSingle().Which.VolumeId.Should().Be("data");
    }

    [Fact]
    public async Task An_empty_active_providers_entry_can_be_relocated()
    {
        var verdict = await JudgeNamespaceMoveAsync();

        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict);
        act.Should().NotThrow();
    }

    [Fact]
    public void A_block_code_the_host_does_not_know_is_refused_carrying_its_code_and_reason()
    {
        var verdict = new WorkloadSettingsVerdict
        {
            Blocks = [new WorkloadSettingsBlock { Code = "some_later_rule", Provider = DockerProvider.Id, Reason = "a later rule says no" }],
        };

        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict);

        var refusal = act.Should().Throw<WorkloadSettingsRefusedException>().Which;
        refusal.Code.Should().Be("some_later_rule");
        refusal.Message.Should().Be("a later rule says no");
    }

    [Fact]
    public async Task A_provider_switch_with_an_instance_on_the_current_provider_is_refused_as_a_switch()
    {
        var served = Served();
        var proposed = WorkloadSettingsChange.ReplaceSelection(rules, served, new WorkloadOrchestratorConfig { Provider = ManualProvider.Id });

        var verdict = await Judge(served, [InstanceOn(DockerProvider.Id)]).JudgeAsync(proposed, new WorkloadSettingsHostFacts());

        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict);
        var refusal = act.Should().Throw<WorkloadSettingsBlockedException>().Which;
        refusal.CurrentProvider.Should().Be(DockerProvider.Id);
        refusal.RequestedProvider.Should().Be(ManualProvider.Id);
        refusal.BlockingInstances.Should().ContainSingle();
    }

    [Fact]
    public async Task A_provider_switch_is_immediate_when_the_only_instances_are_bound_to_a_third_provider()
    {
        var served = Served();
        var proposed = WorkloadSettingsChange.ReplaceSelection(rules, served, new WorkloadOrchestratorConfig { Provider = ManualProvider.Id });

        var verdict = await Judge(served, [InstanceOn(KubernetesProvider.Id)]).JudgeAsync(proposed, new WorkloadSettingsHostFacts());

        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict);
        act.Should().NotThrow();
    }

    [Fact]
    public async Task A_target_the_host_cannot_run_is_refused_as_a_bad_request_naming_the_reason()
    {
        var served = Doc("""{"provider":"kubernetes"}""");
        var proposed = WorkloadSettingsChange.ReplaceSelection(rules, served, new WorkloadOrchestratorConfig { Provider = DockerProvider.Id });
        var facts = new WorkloadSettingsHostFacts
        {
            UnavailableTargets = new Dictionary<WorkloadProviderId, string> { [DockerProvider.Id] = "this backend is clustered." },
        };

        var verdict = await Judge(served, []).JudgeAsync(proposed, facts);

        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict);
        act.Should().Throw<ArgumentException>().WithMessage("*docker*clustered*");
    }

    [Fact]
    public async Task A_switch_refusal_wins_over_an_in_use_refusal()
    {
        var served = Served();
        var proposed = WorkloadSettingsChange.ReplaceSelection(rules, served, new WorkloadOrchestratorConfig { Provider = ManualProvider.Id });
        proposed = WorkloadSettingsChange.ReplaceProviderEntry(
            rules, proposed, KubernetesProvider.Id, JsonDocument.Parse("""{"namespace":"elsewhere"}""").RootElement);

        var verdict = await Judge(served, [InstanceOn(DockerProvider.Id), InstanceOn(KubernetesProvider.Id)])
            .JudgeAsync(proposed, new WorkloadSettingsHostFacts());

        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict);
        act.Should().Throw<WorkloadSettingsBlockedException>();
    }

    [Fact]
    public async Task A_target_the_host_cannot_run_wins_over_a_switch_refusal()
    {
        var served = Served();
        var proposed = WorkloadSettingsChange.ReplaceSelection(rules, served, new WorkloadOrchestratorConfig { Provider = KubernetesProvider.Id });
        var facts = new WorkloadSettingsHostFacts
        {
            UnavailableTargets = new Dictionary<WorkloadProviderId, string> { [KubernetesProvider.Id] = "the cluster is unreachable." },
        };

        var verdict = await Judge(served, [InstanceOn(DockerProvider.Id)]).JudgeAsync(proposed, facts);

        verdict.Blocks.Select(block => block.Code).Should().Contain(WorkloadSettingsBlockCodes.TargetNotConfigured)
            .And.Contain(code => code != WorkloadSettingsBlockCodes.TargetNotConfigured);
        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict);
        act.Should().Throw<ArgumentException>().WithMessage("*unreachable*");
    }
}
