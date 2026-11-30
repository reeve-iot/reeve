using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.Managed;

public sealed class ManagedWorkloadSettingsSourceTests
{
    private readonly ManagedWorkloadKit kit = new();

    private async Task RowsAsync(bool paused = false) =>
        await kit.StoreRowsAsync(Installation(paused: paused));

    [Fact]
    public async Task A_feature_with_no_active_snapshot_serves_the_database_rows_unchanged()
    {
        await RowsAsync();

        var served = await kit.Source.GetAsync();

        served.Provider.Should().Be(KubernetesProvider.Id);
        served.Providers.Keys.Should().BeEquivalentTo([DockerProvider.Id, KubernetesProvider.Id]);
        served.Entry(KubernetesProvider.Id).GetProperty("defaultStorageClassName").GetString().Should().Be("fast");
        served.ConfiguredProviders.Should().BeNull();
    }

    [Fact]
    public async Task An_active_list_replaces_the_providers_and_declares_the_configured_ids_while_the_selection_stays_in_the_rows()
    {
        await RowsAsync();
        kit.Serve(FeatureKeys.WorkloadProviders, new DeclaredWorkloadProviders { Manual = new DeclaredManualProvider { ExternalGatewayUrl = "wss://manual.test" } });

        var snapshot = await kit.Source.SnapshotAsync();

        snapshot.Library.Providers.Keys.Should().BeEquivalentTo([ManualProvider.Id]);
        snapshot.Library.ConfiguredProviders.Should().BeEquivalentTo([ManualProvider.Id]);
        snapshot.Library.Provider.Should().Be(KubernetesProvider.Id);
        snapshot.Gateway.ManualExternalGatewayUrl.Should().Be("wss://manual.test");
    }

    [Fact]
    public async Task The_gateway_urls_of_an_active_list_are_read_from_the_snapshot_and_kept_out_of_the_library_document()
    {
        await RowsAsync();
        kit.Serve(FeatureKeys.WorkloadProviders, ManagedWorkloadKit.Providers(gatewayUrl: "ws://declared.test", socket: "unix:///declared.sock"));

        var snapshot = await kit.Source.SnapshotAsync();

        snapshot.Gateway.DockerGatewayUrl.Should().Be("ws://declared.test");
        snapshot.Library.Entry(DockerProvider.Id).TryGetProperty("gatewayUrl", out _).Should().BeFalse();
        snapshot.Library.Entry(DockerProvider.Id).GetProperty("socketUri").GetString().Should().Be("unix:///declared.sock");
    }

    [Fact]
    public async Task An_active_selection_replaces_the_selection_and_leaves_the_providers_and_the_pause_to_the_rows()
    {
        await RowsAsync(paused: true);
        kit.Serve(
            FeatureKeys.WorkloadOrchestrator,
            new DeclaredWorkloadOrchestrator
            {
                Provider = "docker",
                AllowUnpinnedImages = false,
                Mirrors = [new DeclaredRegistryMirror { MatchRegistry = "ghcr.io", MirrorRegistry = "mirror.declared" }],
            });

        var served = await kit.Source.GetAsync();

        served.Provider.Should().Be(DockerProvider.Id);
        served.AllowUnpinnedImages.Should().BeFalse();
        served.Mirrors.Should().ContainSingle().Which.MirrorRegistry.Should().Be("mirror.declared");
        served.Providers.Keys.Should().BeEquivalentTo([DockerProvider.Id, KubernetesProvider.Id]);
        served.ConfiguredProviders.Should().BeNull();
        served.ReconciliationPaused.Should().BeTrue();
    }

    [Fact]
    public async Task The_pause_is_the_database_state_even_while_both_features_are_managed()
    {
        await RowsAsync(paused: true);
        kit.Serve(FeatureKeys.WorkloadProviders, ManagedWorkloadKit.Providers());
        kit.Serve(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection());

        (await kit.Source.GetAsync()).ReconciliationPaused.Should().BeTrue();
    }

    [Fact]
    public async Task A_managed_feature_whose_active_snapshot_this_replica_cannot_serve_makes_the_source_throw_naming_the_feature()
    {
        await RowsAsync();
        kit.Serve(FeatureKeys.WorkloadProviders, null, problem: "a reference does not resolve");

        var read = async () => await kit.Source.GetAsync();

        (await read.Should().ThrowAsync<ManagedWorkloadSettingsNotServedException>()).Which.Feature.Should().Be(FeatureKeys.WorkloadProviders);
        kit.Source.Loaded.Should().BeNull();
    }

    [Fact]
    public async Task A_page_read_serves_an_unserved_feature_as_empty_and_names_why_while_the_other_feature_stays_served()
    {
        await RowsAsync();
        kit.Serve(FeatureKeys.WorkloadProviders, null, problem: "a reference does not resolve");
        kit.Serve(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection());

        WorkloadOrchestratorSettings served;
        using (kit.Source.ServeUnservedAsDefaults())
        {
            served = await kit.Source.GetAsync();
        }

        served.Providers.Should().BeEmpty();
        served.ConfiguredProviders.Should().BeEmpty();
        kit.Source.NotServedReason(FeatureKeys.WorkloadProviders).Should().StartWith("The active snapshot is not served").And.Contain("a reference does not resolve");
        kit.Source.NotServedReason(FeatureKeys.WorkloadOrchestrator).Should().BeNull();
        var afterwards = async () => await kit.Source.GetAsync();
        await afterwards.Should().ThrowAsync<ManagedWorkloadSettingsNotServedException>();
    }

    [Fact]
    public async Task Nothing_is_served_before_this_replica_knows_which_snapshots_are_active()
    {
        await RowsAsync();
        kit.View.State = null;

        var read = async () => await kit.Source.GetAsync();

        await read.Should().ThrowAsync<ManagedWorkloadSettingsNotServedException>();
    }

    [Fact]
    public async Task Known_active_snapshots_are_served_before_the_view_loads_and_a_feature_without_one_runs_on_its_rows()
    {
        await RowsAsync();
        kit.View.State = null;
        var known = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>
        {
            [FeatureKeys.WorkloadOrchestrator] = new(FeatureKeys.WorkloadOrchestrator, 2, "sha-2", ManagedWorkloadKit.Selection("manual"), [], null),
        });

        WorkloadOrchestratorSettings served;
        using (kit.Source.ServeActiveSnapshots(known))
        {
            served = await kit.Source.GetAsync();
        }

        served.Provider.Should().Be(ManualProvider.Id);
        served.Providers.Keys.Should().BeEquivalentTo([DockerProvider.Id, KubernetesProvider.Id]);
        served.ConfiguredProviders.Should().BeNull();
        var afterwards = async () => await kit.Source.GetAsync();
        await afterwards.Should().ThrowAsync<ManagedWorkloadSettingsNotServedException>();
    }

    [Fact]
    public async Task A_known_active_snapshot_of_a_feature_this_replica_no_longer_declares_replaces_its_rows()
    {
        var unmanaged = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: false);
        await unmanaged.StoreRowsAsync(Installation());
        var known = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>
        {
            [FeatureKeys.WorkloadOrchestrator] = new(FeatureKeys.WorkloadOrchestrator, 1, "sha-1", ManagedWorkloadKit.Selection("docker"), [], null),
        });

        using (unmanaged.Source.ServeActiveSnapshots(known))
        {
            (await unmanaged.Source.GetAsync()).Provider.Should().Be(DockerProvider.Id);
        }

        (await unmanaged.Source.GetAsync()).Provider.Should().Be(KubernetesProvider.Id);
    }

    [Fact]
    public async Task A_known_active_snapshot_that_cannot_be_read_is_not_served()
    {
        await RowsAsync();
        kit.View.State = null;
        var known = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>
        {
            [FeatureKeys.WorkloadProviders] = new(FeatureKeys.WorkloadProviders, 1, "sha-1", null, [], "a reference does not resolve"),
        });

        using (kit.Source.ServeActiveSnapshots(known))
        {
            var read = async () => await kit.Source.GetAsync();
            (await read.Should().ThrowAsync<ManagedWorkloadSettingsNotServedException>()).Which.Feature.Should().Be(FeatureKeys.WorkloadProviders);
        }
    }

    [Fact]
    public async Task A_feature_that_is_not_managed_runs_on_its_rows_while_no_snapshot_of_it_is_active()
    {
        var unmanaged = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: false);
        await unmanaged.StoreRowsAsync(Installation());
        unmanaged.View.State = null;

        var served = await unmanaged.Source.GetAsync();

        served.Provider.Should().Be(KubernetesProvider.Id);
    }

    [Fact]
    public async Task A_feature_this_replica_does_not_declare_follows_the_view_while_its_snapshot_stays_active_and_the_seeded_rows_once_it_is_released()
    {
        var unmanaged = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: false);
        await unmanaged.StoreRowsAsync(Installation());
        unmanaged.Serve(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("docker"));
        var whileActive = await unmanaged.Source.GetAsync();
        unmanaged.Serve(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("kubernetes", allowUnpinned: false), version: 2);
        var afterAPeerActivatedTheNextVersion = await unmanaged.Source.GetAsync();

        unmanaged.Store.LoadAsync(Arg.Any<CancellationToken>()).Returns(Installation() with { AllowUnpinnedImages = false, Provider = ManualProvider.Id });
        unmanaged.View.State = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>())
        {
            Released = new Dictionary<string, DateTimeOffset> { [FeatureKeys.WorkloadOrchestrator] = DateTimeOffset.UnixEpoch },
        };
        var afterTheRelease = await unmanaged.Source.GetAsync();

        whileActive.Provider.Should().Be(DockerProvider.Id, "the snapshot stays in force until a replica releases it");
        afterAPeerActivatedTheNextVersion.AllowUnpinnedImages.Should().BeFalse("the replica follows the head, not the snapshot it read at boot");
        afterTheRelease.Provider.Should().Be(ManualProvider.Id, "the rows seeded by the release are read, not the ones loaded before it");
        unmanaged.Source.HeldBySnapshot(FeatureKeys.WorkloadOrchestrator).Should().BeFalse();
    }

    [Fact]
    public async Task A_feature_this_replica_does_not_declare_is_held_by_its_snapshot_while_it_stays_active()
    {
        var unmanaged = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: false);
        await unmanaged.StoreRowsAsync(Installation());
        unmanaged.Serve(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("docker"));

        unmanaged.Source.HeldBySnapshot(FeatureKeys.WorkloadOrchestrator).Should().BeTrue();
        unmanaged.Source.HeldBySnapshot(FeatureKeys.WorkloadProviders).Should().BeFalse("no snapshot of the list is active");
        kit.Serve(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("docker"));
        kit.Source.HeldBySnapshot(FeatureKeys.WorkloadOrchestrator).Should().BeFalse("a declared feature is refused as managed, not as held");
    }

    [Fact]
    public async Task A_feature_held_by_its_snapshot_refuses_the_writes_of_both_workload_features_naming_the_held_one()
    {
        var unmanaged = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: false);
        await unmanaged.StoreRowsAsync(Installation());
        unmanaged.Serve(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("docker"));
        var held = new Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsFeatureConfig<WorkloadOrchestratorConfig>(
            FeatureKeys.WorkloadOrchestrator, unmanaged.Source, false,
            Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsFeatureConfig<WorkloadOrchestratorConfig>.Orchestrator);
        var free = new Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>(
            FeatureKeys.WorkloadProviders, unmanaged.Source, false,
            Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>.Providers);

        var refused = () => held.EnsureWritable();
        var allowed = () => free.EnsureWritable();

        refused.Should().Throw<FeatureManagedException>().Which.Feature.Should().Be(FeatureKeys.WorkloadOrchestrator);
        allowed.Should().Throw<FeatureManagedException>("a write to the other feature would be judged against stale rows")
            .Which.Feature.Should().Be(FeatureKeys.WorkloadOrchestrator);
        var nothingHeld = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: false);
        await nothingHeld.StoreRowsAsync(Installation());
        var plain = new Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>(
            FeatureKeys.WorkloadProviders, nothingHeld.Source, false,
            Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsFeatureConfig<WorkloadProvidersConfig>.Providers);
        var plainWrite = () => plain.EnsureWritable();
        plainWrite.Should().NotThrow();
    }

    [Fact]
    public async Task A_replica_whose_view_is_lost_keeps_the_last_snapshots_it_served_for_the_features_it_does_not_declare()
    {
        var unmanaged = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: false);
        await unmanaged.StoreRowsAsync(Installation());
        unmanaged.Serve(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("docker"));
        await unmanaged.Source.GetAsync();

        unmanaged.View.State = null;

        (await unmanaged.Source.GetAsync()).Provider.Should().Be(DockerProvider.Id);
        unmanaged.Source.Loaded!.Library.Provider.Should().Be(DockerProvider.Id);
    }

    [Fact]
    public async Task A_replica_restarted_without_a_section_runs_its_active_snapshot_until_its_un_manage_step_ends_and_then_the_seeded_rows()
    {
        var unmanaging = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: false, unmanageEnded: false);
        await unmanaging.StoreRowsAsync(Installation() with { Provider = DockerProvider.Id });
        unmanaging.View.State = null;
        unmanaging.Active = ManagedWorkloadKit.Holding(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("kubernetes"));

        var beforeTheSeed = await unmanaging.Source.GetAsync();
        unmanaging.Store.LoadAsync(Arg.Any<CancellationToken>()).Returns(Installation() with { AllowUnpinnedImages = false, Provider = ManualProvider.Id });
        unmanaging.Active = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>());
        unmanaging.Unmanage.MarkEnded();
        var afterTheSeed = await unmanaging.Source.GetAsync();

        beforeTheSeed.Provider.Should().Be(KubernetesProvider.Id, "the rows still name the provider from before the feature was managed");
        beforeTheSeed.AllowUnpinnedImages.Should().BeTrue();
        afterTheSeed.Provider.Should().Be(ManualProvider.Id);
        afterTheSeed.AllowUnpinnedImages.Should().BeFalse("the rows the un-manage step seeded are read, not the ones loaded before it");
    }

    [Fact]
    public async Task A_replica_whose_un_manage_step_could_not_release_a_snapshot_keeps_running_it()
    {
        var unmanaging = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: false, unmanageEnded: false);
        await unmanaging.StoreRowsAsync(Installation() with { Provider = DockerProvider.Id });
        unmanaging.View.State = null;
        unmanaging.Active = ManagedWorkloadKit.Holding(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("kubernetes"));
        await unmanaging.Source.GetAsync();

        unmanaging.Unmanage.MarkEnded();
        var beforeTheView = await unmanaging.Source.GetAsync();
        unmanaging.View.State = ManagedWorkloadKit.Holding(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("kubernetes"));
        var withTheView = await unmanaging.Source.GetAsync();

        beforeTheView.Provider.Should().Be(KubernetesProvider.Id);
        withTheView.Provider.Should().Be(KubernetesProvider.Id);
        unmanaging.Source.HeldBySnapshot(FeatureKeys.WorkloadOrchestrator).Should().BeTrue();
    }

    [Fact]
    public async Task A_replica_whose_un_manage_step_has_not_ended_serves_no_rows_it_has_not_judged()
    {
        var unmanaging = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: false, unmanageEnded: false);
        await unmanaging.StoreRowsAsync(Installation() with { Provider = DockerProvider.Id });
        unmanaging.View.State = null;
        unmanaging.Active = ManagedWorkloadKit.Holding(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("kubernetes"));

        unmanaging.Source.Loaded.Should().BeNull("which snapshots are still active is not known yet");
        await unmanaging.Source.GetAsync();
        unmanaging.Source.Loaded!.Library.Provider.Should().Be(KubernetesProvider.Id);
    }

    [Fact]
    public async Task A_replica_that_still_declares_a_feature_another_replica_released_reads_the_seeded_rows_not_the_ones_it_loaded_before()
    {
        await kit.StoreRowsAsync(Installation() with { Provider = DockerProvider.Id });
        kit.Serve(FeatureKeys.WorkloadOrchestrator, ManagedWorkloadKit.Selection("kubernetes"));
        (await kit.Source.GetAsync()).Provider.Should().Be(KubernetesProvider.Id);

        kit.Store.LoadAsync(Arg.Any<CancellationToken>()).Returns(Installation());
        kit.View.State = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>())
        {
            Released = new Dictionary<string, DateTimeOffset> { [FeatureKeys.WorkloadOrchestrator] = DateTimeOffset.UnixEpoch },
        };

        kit.Source.Loaded.Should().BeNull("the rows were loaded before the release");
        (await kit.Source.GetAsync()).Provider.Should().Be(KubernetesProvider.Id);
        kit.Source.Loaded!.Library.Provider.Should().Be(KubernetesProvider.Id);
    }

    [Fact]
    public async Task The_gateway_reader_reads_through_the_served_list()
    {
        await RowsAsync();
        kit.Serve(FeatureKeys.WorkloadProviders, ManagedWorkloadKit.Providers(gatewayUrl: "ws://declared.test"));

        var row = await new WorkloadGatewaySettingsReader(kit.Source).ReadAsync();

        row.DockerGatewayUrl.Should().Be("ws://declared.test");
    }

    [Fact]
    public void A_replica_serves_an_activated_version_by_its_version_and_sha_whatever_the_resolved_content()
    {
        kit.Serve(FeatureKeys.WorkloadProviders, ManagedWorkloadKit.Providers(gatewayUrl: "ws://rotated.test"), version: 3);

        kit.Source.Serves(FeatureKeys.WorkloadProviders, new AppliedSnapshotVersionIdentity(3, "sha-3")).Should().BeTrue();
        kit.Source.Serves(FeatureKeys.WorkloadProviders, new AppliedSnapshotVersionIdentity(2, "sha-3")).Should().BeFalse();
        kit.Source.Serves(FeatureKeys.WorkloadProviders, new AppliedSnapshotVersionIdentity(3, "sha-other")).Should().BeFalse();
        kit.Source.Serves(FeatureKeys.WorkloadOrchestrator, new AppliedSnapshotVersionIdentity(3, "sha-3")).Should().BeFalse();
    }

    [Fact]
    public void A_replica_that_cannot_read_the_installed_record_does_not_serve_it()
    {
        kit.Serve(FeatureKeys.WorkloadProviders, null, problem: "a reference does not resolve", version: 3);

        kit.Source.Serves(FeatureKeys.WorkloadProviders, new AppliedSnapshotVersionIdentity(3, "sha-3")).Should().BeFalse();
    }

    [Fact]
    public async Task The_feature_configs_expose_the_served_part_and_refuse_writes_only_for_a_managed_feature()
    {
        await RowsAsync();
        kit.Serve(FeatureKeys.WorkloadProviders, ManagedWorkloadKit.Providers(gatewayUrl: "ws://declared.test"));
        var managedList = new Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsFeatureConfig<Reeve.Contracts.Workloads.WorkloadProvidersConfig>(
            FeatureKeys.WorkloadProviders, kit.Source, true,
            Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsFeatureConfig<Reeve.Contracts.Workloads.WorkloadProvidersConfig>.Providers);
        var rowsSelection = new Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsFeatureConfig<Reeve.Contracts.Workloads.WorkloadOrchestratorConfig>(
            FeatureKeys.WorkloadOrchestrator, kit.Source, false,
            Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsFeatureConfig<Reeve.Contracts.Workloads.WorkloadOrchestratorConfig>.Orchestrator);

        managedList.TryGet()!.Providers[DockerProvider.Id].GetProperty("gatewayUrl").GetString().Should().Be("ws://declared.test");
        managedList.IsManaged.Should().BeTrue();
        var refusal = () => managedList.EnsureWritable();
        refusal.Should().Throw<FeatureManagedException>();
        rowsSelection.IsManaged.Should().BeFalse();
        rowsSelection.EnsureWritable();
        rowsSelection.TryGet()!.Provider.Should().Be(KubernetesProvider.Id);
    }
}
