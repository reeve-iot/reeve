using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;
using static Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings.HostSettingsHarness;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings;

[Collection("InfrastructureIntegration")]
public sealed class SettingsRoutesTests
{
    private static readonly WorkloadProviderId K = Reeve.Workloads.Providers.Kubernetes.KubernetesProvider.Id;

    private static readonly RegistryMirror Mirror = new() { MatchRegistry = "ghcr.io", MirrorRegistry = "other.test" };

    private static readonly WorkloadProviderId M = Reeve.Workloads.Providers.Manual.ManualProvider.Id;

    private static readonly WorkloadProviderId D = Reeve.Workloads.Providers.Docker.DockerProvider.Id;

    private static readonly GatewaySettingsRow Urls = new("ws://docker", "ws://kubernetes", null, "ws://manual");

    private static JsonElement Json(string json) => JsonElement.Parse(json);

    private static WorkloadInstance InstanceOn(WorkloadProviderId provider)
    {
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "controller", DateTimeOffset.UtcNow);
        instance.SetProvider(provider, DateTimeOffset.UtcNow);
        return instance;
    }

    private static Task<HostSettingsHarness> ServingDockerAsync(string database, params WorkloadInstance[] instances) =>
        ServingAsync(database, Installation(provider: "docker"), instances);

    private static Task<HostSettingsHarness> ServingAsync(string database, string provider, params WorkloadInstance[] instances) =>
        ServingAsync(database, Installation(provider: provider), instances);

    private static async Task<HostSettingsHarness> ServingAsync(
        string database, WorkloadOrchestratorSettings installation, params WorkloadInstance[] instances)
    {
        var db = await TestDbContextFactory.CreateAsync(database);
        var harness = new HostSettingsHarness(db);
        await harness.Store.SaveAsync(GatewayUrlsInDocument.With(installation, Urls));
        harness.UseRealJudge(instances);
        await harness.Source.RefreshAsync();
        return harness;
    }

    [Fact]
    public async Task A_namespace_relocation_of_the_active_entry_with_a_running_instance_is_refused_naming_it_and_accepted_after_the_uninstall()
    {
        var running = InstanceOn(K);
        var harness = await ServingAsync("workload_routes_relocation", "kubernetes", running);

        var refused = async () => await harness.OrchestratorWriter().SaveProviderEntryAsync(K, Json("""{"namespace":"elsewhere"}"""));

        var refusal = (await refused.Should().ThrowAsync<WorkloadProviderInUseException>()).Which;
        refusal.Blocks.Single().Instances.Should().ContainSingle().Which.Id.Should().Be(running.Id);
        refusal.Message.Should().Contain("acme.zwave/controller");
        GatewayUrlsInDocument.Strip((await harness.Store.LoadAsync())!).Entry(K).GetProperty("namespace").GetString().Should().Be("reeve");

        harness.UseRealJudge();
        await harness.OrchestratorWriter().SaveProviderEntryAsync(K, Json("""{"namespace":"elsewhere"}"""));

        (await harness.Store.LoadAsync())!.Entry(K).GetProperty("namespace").GetString().Should().Be("elsewhere");
    }

    [Fact]
    public async Task An_empty_active_entry_relocates()
    {
        var harness = await ServingAsync("workload_routes_empty_active", "kubernetes");

        await harness.OrchestratorWriter().SaveProviderEntryAsync(K, Json("""{"namespace":"elsewhere"}"""));

        (await harness.Store.LoadAsync())!.Entry(K).GetProperty("namespace").GetString().Should().Be("elsewhere");
    }

    [Fact]
    public async Task Each_route_saves_only_its_own_part()
    {
        var harness = await ServingDockerAsync("workload_routes_own_part");
        var writer = harness.OrchestratorWriter();
        var before = (await harness.Store.LoadAsync())!;

        await writer.SaveSelectionAsync(new WorkloadOrchestratorConfig { Provider = D, Mirrors = [Mirror] });
        var afterSelection = (await harness.Store.LoadAsync())!;
        afterSelection.Mirrors.Should().ContainSingle().Which.MirrorRegistry.Should().Be("other.test");
        afterSelection.Entry(D).GetProperty("registryCredentials")[0].GetProperty("token").GetString().Should().Be(DockerToken);
        afterSelection.ReconciliationPaused.Should().Be(before.ReconciliationPaused);

        await writer.SaveProviderEntryAsync(D, Json("""{"socketUri":"unix:///other.sock","gatewayUrl":"ws://docker-new"}"""));
        var afterEntry = (await harness.Store.LoadAsync())!;
        afterEntry.Entry(D).GetProperty("socketUri").GetString().Should().Be("unix:///other.sock");
        afterEntry.Entry(D).GetProperty("registryCredentials")[0].GetProperty("token").GetString().Should().Be(DockerToken);
        GatewayUrlsInDocument.Read(afterEntry).DockerGatewayUrl.Should().Be("ws://docker-new");

        await writer.SetReconciliationPausedAsync(true);
        var afterPause = (await harness.Store.LoadAsync())!;
        afterPause.ReconciliationPaused.Should().BeTrue();
    }

    [Fact]
    public async Task A_selection_only_save_leaves_the_providers_row_untouched_and_a_provider_only_save_leaves_the_selection_row()
    {
        var harness = await ServingDockerAsync("workload_routes_rows_untouched");
        var writer = harness.OrchestratorWriter();
        await writer.SaveSelectionAsync(new WorkloadOrchestratorConfig { Provider = D });
        harness.Clock.UtcNow += TimeSpan.FromHours(1);
        var providersBefore = await harness.HostRowStateAsync(WorkloadSettingsFeatures.Providers);
        var selectionBefore = await harness.HostRowStateAsync(WorkloadSettingsFeatures.Selection);
        harness.Clock.UtcNow += TimeSpan.FromHours(1);

        await writer.SaveSelectionAsync(new WorkloadOrchestratorConfig { Provider = D, Mirrors = [Mirror] });

        (await harness.HostRowStateAsync(WorkloadSettingsFeatures.Providers)).Should().Be(providersBefore);
        var selectionAfter = await harness.HostRowStateAsync(WorkloadSettingsFeatures.Selection);
        selectionAfter.Should().NotBe(selectionBefore);
        harness.Clock.UtcNow += TimeSpan.FromHours(1);

        await writer.SaveProviderEntryAsync(D, Json("""{"socketUri":"unix:///other.sock"}"""));

        (await harness.HostRowStateAsync(WorkloadSettingsFeatures.Selection)).Should().Be(selectionAfter);
        (await harness.HostRowStateAsync(WorkloadSettingsFeatures.Providers)).Should().NotBe(providersBefore);
        var saved = (await harness.Store.LoadAsync())!;
        saved.Entry(D).GetProperty("socketUri").GetString().Should().Be("unix:///other.sock");
    }

    [Fact]
    public async Task The_pause_is_saved_while_the_judge_refuses_everything_else()
    {
        var harness = await ServingDockerAsync("workload_routes_pause", InstanceOn(K), InstanceOn(D));
        var writer = harness.OrchestratorWriter();

        var refused = async () => await writer.SaveSelectionAsync(new WorkloadOrchestratorConfig { Provider = M });
        await refused.Should().ThrowAsync<WorkloadSettingsBlockedException>();
        await writer.SetReconciliationPausedAsync(true);

        (await harness.Store.LoadAsync())!.ReconciliationPaused.Should().BeTrue();
    }

    [Fact]
    public async Task A_provider_that_is_not_compiled_in_is_refused_and_nothing_is_saved()
    {
        var harness = await ServingDockerAsync("workload_routes_unknown_provider");
        var providersBefore = await harness.HostRowStateAsync(WorkloadSettingsFeatures.Providers);

        var refused = async () => await harness.OrchestratorWriter()
            .SaveProviderEntryAsync(WorkloadProviderId.Parse("foo"), Json("""{"anything":1}"""));

        await refused.Should().ThrowAsync<Reeve.Workloads.Abstractions.WorkloadOrchestratorSettingsValidationException>();
        (await harness.HostRowStateAsync(WorkloadSettingsFeatures.Providers)).Should().Be(providersBefore);
    }

    [Fact]
    public async Task A_masked_secret_and_an_omitted_secret_are_kept_through_the_provider_route()
    {
        var harness = await ServingAsync("workload_routes_secrets", Installation(provider: "docker", secondRegistry: true));
        var writer = harness.OrchestratorWriter();

        await writer.SaveProviderEntryAsync(D, Json(
            """{"registryCredentials":[{"hostPattern":"registry.test","username":"deploy","token":"***"},{"hostPattern":"mirror.test","username":"other"}]}"""));

        var credentials = (await harness.Store.LoadAsync())!.Entry(D).GetProperty("registryCredentials");
        credentials[0].GetProperty("token").GetString().Should().Be(DockerToken);
        credentials[1].GetProperty("token").GetString().Should().Be($"second-{DockerToken}");
    }

    [Fact]
    public async Task A_selection_naming_a_target_the_host_cannot_run_is_refused_as_a_bad_request()
    {
        var harness = await ServingDockerAsync("workload_routes_clustered");
        var clustered = harness.OrchestratorWriter(clustered: true);

        var refused = async () => await clustered.SaveSelectionAsync(new WorkloadOrchestratorConfig { Provider = D });

        (await refused.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("clustered");
    }
}
