using AwesomeAssertions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using NSubstitute;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Xunit;
using static Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings.HostSettingsHarness;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadSettingsWriterTests
{
    private static readonly Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId K = Reeve.Workloads.Providers.Kubernetes.KubernetesProvider.Id;

    private static readonly Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId M = Reeve.Workloads.Providers.Manual.ManualProvider.Id;

    private static readonly Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId D = Reeve.Workloads.Providers.Docker.DockerProvider.Id;

    private static readonly GatewaySettingsRow Urls = new("ws://docker", "ws://kubernetes", null, "ws://manual");

    [Fact]
    public async Task A_refused_write_leaves_the_rows_untouched()
    {
        await using var db = await TestDbContextFactory.CreateAsync("workload_writer_refused");
        var harness = new HostSettingsHarness(db);
        await harness.Store.SaveAsync(GatewayUrlsInDocument.With(Installation(), Urls));
        var rows = await harness.HostRowsTextAsync();
        harness.JudgeAnswers(K, D, SwitchBlock(K));

        var act = async () => await harness.OrchestratorWriter().UpdateAsync(
            GatewayUrlsInDocument.With(Installation(provider: "docker"), Urls), default);

        await act.Should().ThrowAsync<WorkloadSettingsBlockedException>();
        (await harness.HostRowsTextAsync()).Should().Be(rows);
    }

    [Fact]
    public async Task The_storage_class_seed_writes_the_host_rows_on_a_fresh_installation()
    {
        await using var db = await TestDbContextFactory.CreateAsync("workload_writer_seed");
        var harness = new HostSettingsHarness(db);

        await harness.OrchestratorWriter().SeedIfNeverSavedAsync(Installation(), default);

        Equivalent(GatewayUrlsInDocument.Strip((await harness.Store.LoadAsync())!), Installation()).Should().BeTrue();
    }

    [Fact]
    public async Task The_storage_class_seed_does_not_overwrite_saved_settings()
    {
        await using var db = await TestDbContextFactory.CreateAsync("workload_writer_seed_keeps");
        var harness = new HostSettingsHarness(db);
        var saved = Installation(dockerToken: "saved");
        await harness.OrchestratorWriter().UpdateAsync(GatewayUrlsInDocument.With(saved, Urls), default);

        await harness.OrchestratorWriter().SeedIfNeverSavedAsync(Installation(dockerToken: "seeded"), default);

        Equivalent(GatewayUrlsInDocument.Strip((await harness.Store.LoadAsync())!), saved).Should().BeTrue();
    }

    [Fact]
    public async Task A_refused_switch_reports_the_providers_the_judge_resolved_and_names_the_instance_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync("workload_writer_refused_providers");
        var harness = new HostSettingsHarness(db);
        await harness.Store.SaveAsync(GatewayUrlsInDocument.With(Installation(), Urls));
        harness.JudgeAnswers(M, D, SwitchBlock(M));

        var act = async () => await harness.OrchestratorWriter().UpdateAsync(
            GatewayUrlsInDocument.With(Installation() with { Provider = null }, Urls), default);

        var refusal = (await act.Should().ThrowAsync<WorkloadSettingsBlockedException>()).Which;
        refusal.CurrentProvider.Should().Be(M);
        refusal.RequestedProvider.Should().Be(D);
        refusal.BlockingInstances.Should().ContainSingle();
    }

    private static Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance InstanceOn(Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId provider)
    {
        var instance = Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.Create(
            Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "controller", DateTimeOffset.UtcNow);
        instance.SetProvider(provider, DateTimeOffset.UtcNow);
        return instance;
    }

    private static async Task<HostSettingsHarness> ServingKubernetesAsync(string database, params Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance[] instances)
    {
        var db = await TestDbContextFactory.CreateAsync(database);
        var harness = new HostSettingsHarness(db);
        await harness.Store.SaveAsync(GatewayUrlsInDocument.With(Installation(provider: "kubernetes"), Urls));
        harness.UseRealJudge(instances);
        await harness.Settings.ReloadAsync(CancellationToken.None);
        return harness;
    }

    [Fact]
    public async Task A_save_that_keeps_the_provider_is_accepted_while_an_instance_stays_bound_to_another_one()
    {
        var harness = await ServingKubernetesAsync("workload_writer_keeps_provider", InstanceOn(D));

        await harness.OrchestratorWriter().UpdateAsync(
            GatewayUrlsInDocument.With(Installation(provider: "kubernetes", paused: true), Urls), default);

        (await harness.Store.LoadAsync())!.ReconciliationPaused.Should().BeTrue();
    }

    [Fact]
    public async Task A_switch_is_accepted_when_the_only_instances_are_bound_to_a_third_provider()
    {
        var harness = await ServingKubernetesAsync("workload_writer_third_provider", InstanceOn(D));

        await harness.OrchestratorWriter().UpdateAsync(
            GatewayUrlsInDocument.With(Installation(provider: "manual"), Urls), default);

        (await harness.Store.LoadAsync())!.Provider.Should().Be(M);
    }

    [Fact]
    public async Task A_switch_is_refused_when_an_instance_is_bound_to_the_provider_in_force()
    {
        var harness = await ServingKubernetesAsync("workload_writer_bound_to_active", InstanceOn(K));

        var act = async () => await harness.OrchestratorWriter().UpdateAsync(
            GatewayUrlsInDocument.With(Installation(provider: "manual"), Urls), default);

        var refusal = (await act.Should().ThrowAsync<WorkloadSettingsBlockedException>()).Which;
        refusal.CurrentProvider.Should().Be(K);
        refusal.RequestedProvider.Should().Be(M);
        refusal.BlockingInstances.Should().ContainSingle();
    }

    [Fact]
    public async Task The_judge_sees_a_provider_another_replica_committed_after_this_replica_loaded_its_snapshot()
    {
        var harness = await ServingKubernetesAsync("workload_writer_stale_snapshot", InstanceOn(D));
        await using (var other = await TestDbContextFactory.CreateAsync("workload_writer_stale_snapshot", ensureFresh: false))
        {
            await new HostSettingsHarness(other).OrchestratorWriter().UpdateAsync(
                GatewayUrlsInDocument.With(Installation(provider: "docker"), Urls), default);
        }

        var act = async () => await harness.OrchestratorWriter().UpdateAsync(
            GatewayUrlsInDocument.With(Installation(provider: "manual"), Urls), default);

        var refusal = (await act.Should().ThrowAsync<WorkloadSettingsBlockedException>()).Which;
        refusal.CurrentProvider.Should().Be(D);
    }

    [Fact]
    public async Task A_gateway_replacement_does_not_block_the_storage_class_seed_on_a_fresh_installation()
    {
        await using var db = await TestDbContextFactory.CreateAsync("workload_writer_gateway_then_seed");
        var harness = new HostSettingsHarness(db);

        await harness.GatewayWriter().ReplaceAsync(Urls, default);
        var seeded = await harness.OrchestratorWriter().SeedIfNeverSavedAsync(Installation(), default);

        seeded.Should().BeTrue();
        var loaded = (await harness.Store.LoadAsync())!;
        Equivalent(GatewayUrlsInDocument.Strip(loaded), Installation()).Should().BeTrue();
        GatewayUrlsInDocument.Read(loaded).DockerGatewayUrl.Should().Be(Urls.DockerGatewayUrl);
    }
}
