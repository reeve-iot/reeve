using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

public sealed class WorkloadSettingsBlockedExceptionTests
{
    private static readonly WorkloadProviderSwitchBlocker Instance = new()
    {
        Id = Guid.Parse("11111111-1111-4111-8111-111111111111"), GroupId = "acme.zwave", WorkloadId = "controller",
    };

    private static WorkloadSettingsBlock SwitchBlock(WorkloadProviderId provider, string reason, params WorkloadProviderSwitchBlocker[] instances) => new()
    {
        Code = WorkloadSettingsBlockCodes.ProviderSwitchBlocked,
        Provider = provider,
        Reason = reason,
        Instances = instances.Length == 0 ? [Instance] : instances,
    };

    private static WorkloadSettingsVerdict Verdict(WorkloadProviderId active, WorkloadProviderId requested, params WorkloadSettingsBlock[] blocks) => new()
    {
        ActiveProvider = active, RequestedProvider = requested, Blocks = blocks,
    };

    [Fact]
    public void The_refusal_reports_the_providers_the_verdict_resolved()
    {
        var verdict = Verdict(KubernetesProvider.Id, DockerProvider.Id, SwitchBlock(KubernetesProvider.Id, "still running"));

        var refusal = WorkloadSettingsBlockedException.FromSwitchBlocks(verdict);

        refusal.Should().NotBeNull();
        refusal!.CurrentProvider.Should().Be(KubernetesProvider.Id);
        refusal.RequestedProvider.Should().Be(DockerProvider.Id);
    }

    [Fact]
    public void The_message_says_the_switch_once_and_names_the_instance_once()
    {
        const string Reason = "Cannot switch the workload provider from 'kubernetes' to 'manual': acme.zwave/controller still runs on it.";
        var verdict = Verdict(KubernetesProvider.Id, ManualProvider.Id, SwitchBlock(KubernetesProvider.Id, Reason));

        var refusal = WorkloadSettingsBlockedException.FromSwitchBlocks(verdict)!;

        refusal.Message.Should().Be(Reason);
        refusal.Message.Split("Cannot switch").Length.Should().Be(2);
        refusal.Message.Split("acme.zwave/controller").Length.Should().Be(2);
        refusal.BlockingInstances.Should().ContainSingle().Which.Should().Be(Instance);
    }

    [Fact]
    public void Several_blocks_name_every_instance_once()
    {
        var other = Instance with { Id = Guid.NewGuid(), WorkloadId = "bridge" };
        var verdict = Verdict(
            KubernetesProvider.Id,
            ManualProvider.Id,
            SwitchBlock(KubernetesProvider.Id, "first", Instance),
            SwitchBlock(KubernetesProvider.Id, "second", Instance, other));

        var refusal = WorkloadSettingsBlockedException.FromSwitchBlocks(verdict)!;

        refusal.BlockingInstances.Should().BeEquivalentTo([Instance, other]);
        refusal.Message.Should().Contain("first").And.Contain("second");
    }

    [Theory]
    [InlineData(WorkloadSettingsBlockCodes.ProviderInUse)]
    [InlineData(WorkloadSettingsBlockCodes.TargetNotConfigured)]
    public void Only_a_blocked_switch_refuses_the_write_here(string code)
    {
        var verdict = Verdict(
            KubernetesProvider.Id,
            ManualProvider.Id,
            new WorkloadSettingsBlock { Code = code, Provider = DockerProvider.Id, Reason = "other rule" });

        WorkloadSettingsBlockedException.FromSwitchBlocks(verdict).Should().BeNull();
    }

    [Fact]
    public void A_mixed_verdict_still_refuses_on_its_blocked_switch()
    {
        var verdict = Verdict(
            KubernetesProvider.Id,
            ManualProvider.Id,
            new WorkloadSettingsBlock { Code = WorkloadSettingsBlockCodes.ProviderInUse, Provider = DockerProvider.Id, Reason = "in use" },
            SwitchBlock(KubernetesProvider.Id, "still running"));

        WorkloadSettingsBlockedException.FromSwitchBlocks(verdict).Should().NotBeNull();
    }

    [Fact]
    public void A_block_is_enforced_whatever_providers_the_verdict_resolved()
    {
        WorkloadSettingsBlockedException.FromSwitchBlocks(Verdict(KubernetesProvider.Id, KubernetesProvider.Id, SwitchBlock(KubernetesProvider.Id, "still running")))
            .Should().NotBeNull();
        WorkloadSettingsBlockedException.FromSwitchBlocks(Verdict(KubernetesProvider.Id, ManualProvider.Id, SwitchBlock(DockerProvider.Id, "still running")))
            .Should().NotBeNull();
    }

    [Fact]
    public void A_verdict_without_a_blocked_switch_refuses_nothing_whichever_providers_it_resolved()
    {
        WorkloadSettingsBlockedException.FromSwitchBlocks(Verdict(KubernetesProvider.Id, ManualProvider.Id)).Should().BeNull();
        WorkloadSettingsBlockedException.FromSwitchBlocks(Verdict(KubernetesProvider.Id, KubernetesProvider.Id)).Should().BeNull();
    }
}
