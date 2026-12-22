using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

public sealed class WorkloadSettingsFeatureConfigTests
{
    private readonly IWorkloadSettingsStore store = Substitute.For<IWorkloadSettingsStore>();
    private readonly DatabaseWorkloadSettingsSource source;
    private readonly IFeatureConfig<WorkloadProvidersConfig> providers;
    private readonly IFeatureConfig<WorkloadOrchestratorConfig> orchestrator;

    public WorkloadSettingsFeatureConfigTests()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => store);
        source = new DatabaseWorkloadSettingsSource(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        providers = new WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>(
            FeatureKeys.WorkloadProviders, source, false, WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>.Providers);
        orchestrator = new WorkloadSettingsFeatureConfig<WorkloadOrchestratorConfig>(
            FeatureKeys.WorkloadOrchestrator, source, false, WorkloadSettingsFeatureConfig<WorkloadOrchestratorConfig>.Orchestrator);
    }

    [Fact]
    public async Task Both_features_read_the_database_rows_and_are_never_managed()
    {
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns(
            GatewayUrlsInDocument.With(Installation(), new GatewaySettingsRow("ws://docker", null, null, null)));
        await source.GetAsync();

        var entries = providers.TryGet()!.Providers;
        var selection = orchestrator.TryGet()!;

        providers.Feature.Should().Be("workload-providers");
        orchestrator.Feature.Should().Be("workload-orchestrator");
        providers.IsManaged.Should().BeFalse();
        orchestrator.IsManaged.Should().BeFalse();
        entries.Keys.Should().BeEquivalentTo([DockerProvider.Id, KubernetesProvider.Id]);
        entries[DockerProvider.Id].GetProperty("gatewayUrl").GetString().Should().Be("ws://docker");
        selection.Provider.Should().Be(KubernetesProvider.Id);
        selection.Mirrors.Should().ContainSingle().Which.MirrorRegistry.Should().Be("mirror.test");
    }

    [Fact]
    public void Nothing_is_answered_before_the_rows_are_first_read()
    {
        providers.TryGet().Should().BeNull();
        orchestrator.TryGet().Should().BeNull();
    }

    [Fact]
    public async Task Settings_never_saved_answer_the_defaults()
    {
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns((Reeve.Workloads.Abstractions.Contracts.WorkloadOrchestratorSettings?)null);
        await source.GetAsync();

        providers.TryGet()!.Providers.Should().BeEmpty();
        orchestrator.TryGet().Should().BeEquivalentTo(new WorkloadOrchestratorConfig());
    }

    [Fact]
    public void A_declared_feature_refuses_the_panel_by_name()
    {
        var declared = new WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>(
            FeatureKeys.WorkloadProviders, source, true, WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>.Providers);

        var act = declared.EnsureWritable;

        act.Should().Throw<FeatureManagedException>().Which.Feature.Should().Be("workload-providers");
    }

    [Fact]
    public async Task A_feature_that_is_not_declared_is_writable()
    {
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns(Installation());
        await source.RefreshAsync();

        var act = () => { providers.EnsureWritable(); orchestrator.EnsureWritable(); };

        act.Should().NotThrow();
    }
}
