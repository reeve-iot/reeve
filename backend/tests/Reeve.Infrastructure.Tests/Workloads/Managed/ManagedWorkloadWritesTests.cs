using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.Managed;

public sealed class ManagedWorkloadWritesTests
{
    private static IManagedWorkloadSettings Managed(bool providers, bool orchestrator)
    {
        var managed = Substitute.For<IManagedWorkloadSettings>();
        managed.ProvidersManaged.Returns(providers);
        managed.OrchestratorManaged.Returns(orchestrator);
        return managed;
    }

    private static readonly WorkloadOrchestratorSettings Served = Doc(
        """{ "provider": "docker", "providers": { "docker": {}, "manual": {} }, "mirrors": [ { "matchRegistry": "a", "mirrorRegistry": "b" } ] }""")
        with { ConfiguredProviders = [DockerProvider.Id, ManualProvider.Id] };

    private static readonly WorkloadOrchestratorSettings Proposed = Doc(
        """{ "provider": "kubernetes", "providers": { "kubernetes": {} }, "allowUnpinnedImages": true }""");

    [Fact]
    public void A_selection_written_beside_a_managed_list_is_judged_against_the_served_list_and_its_configured_ids()
    {
        var judged = ManagedWorkloadWrites.Judged(Proposed, Served, Managed(providers: true, orchestrator: false));

        judged.Provider.Should().Be(KubernetesProvider.Id);
        judged.AllowUnpinnedImages.Should().BeTrue();
        judged.Providers.Keys.Should().BeEquivalentTo([DockerProvider.Id, ManualProvider.Id]);
        judged.ConfiguredProviders.Should().BeEquivalentTo([DockerProvider.Id, ManualProvider.Id]);
    }

    [Fact]
    public void A_provider_entry_written_beside_a_managed_selection_is_judged_against_the_served_selection()
    {
        var judged = ManagedWorkloadWrites.Judged(Proposed, Served, Managed(providers: false, orchestrator: true));

        judged.Provider.Should().Be(DockerProvider.Id);
        judged.AllowUnpinnedImages.Should().BeFalse();
        judged.Mirrors.Should().ContainSingle();
        judged.Providers.Keys.Should().BeEquivalentTo([KubernetesProvider.Id]);
        judged.ConfiguredProviders.Should().BeNull();
    }

    [Theory]
    [InlineData(false, false, WorkloadSettingsParts.All)]
    [InlineData(true, false, WorkloadSettingsParts.Selection)]
    [InlineData(false, true, WorkloadSettingsParts.Providers)]
    [InlineData(true, true, WorkloadSettingsParts.None)]
    public void Only_the_feature_that_is_not_managed_is_written_to_the_rows(bool providers, bool orchestrator, WorkloadSettingsParts expected) =>
        ManagedWorkloadWrites.Writable(Managed(providers, orchestrator)).Should().Be(expected);

    [Fact]
    public void A_target_outside_the_declared_list_is_refused_as_not_declared_and_a_declared_one_as_a_plain_validation_error()
    {
        var notConfigured = (WorkloadProviderId provider) => new WorkloadSettingsVerdict
        {
            Blocks = [new WorkloadSettingsBlock { Code = WorkloadSettingsBlockCodes.TargetNotConfigured, Provider = provider, Reason = "no" }],
        };
        var declared = new[] { DockerProvider.Id, ManualProvider.Id };

        var undeclared = () => WorkloadSettingsRefusal.ThrowIfRefused(notConfigured(KubernetesProvider.Id), declared);
        var clusteredDocker = () => WorkloadSettingsRefusal.ThrowIfRefused(notConfigured(DockerProvider.Id), declared);
        var withoutList = () => WorkloadSettingsRefusal.ThrowIfRefused(notConfigured(KubernetesProvider.Id));

        undeclared.Should().Throw<WorkloadProviderNotDeclaredException>().Which.Provider.Should().Be(KubernetesProvider.Id);
        clusteredDocker.Should().Throw<WorkloadOrchestratorSettingsValidationException>();
        withoutList.Should().Throw<WorkloadOrchestratorSettingsValidationException>();
    }

    [Fact]
    public async Task An_undeclared_target_is_refused_as_not_declared_even_while_instances_block_a_switch()
    {
        var served = Doc("""{ "provider": "docker", "providers": { "docker": {} } }""") with { ConfiguredProviders = [DockerProvider.Id] };
        var judge = Judge(served, [InstanceOn(DockerProvider.Id)]);
        var proposed = served with { Provider = KubernetesProvider.Id };

        var verdict = await judge.JudgeAsync(proposed, WorkloadHostFactsFactory.For(false), CancellationToken.None);
        var act = () => WorkloadSettingsRefusal.ThrowIfRefused(verdict, served.ConfiguredProviders);

        verdict.Blocks.Select(block => block.Code).Should().Contain(WorkloadSettingsBlockCodes.ProviderSwitchBlocked);
        act.Should().Throw<WorkloadProviderNotDeclaredException>();
    }
}
