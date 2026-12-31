using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Serialization;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Tests.Configuration.Live;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.BackendCluster.Fleet;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Tests.Cameras.MediaPlane;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.Infrastructure.Tests.BackendCluster.Fleet;

public sealed class ReplicaReportBuilderTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 8, 0, 0, TimeSpan.Zero);
    private readonly IPluginFaultSnapshot plugins = Substitute.For<IPluginFaultSnapshot>();
    private readonly PluginStartupState startup = new();
    private readonly ISecretProviderRegistry registry = Substitute.For<ISecretProviderRegistry>();
    private readonly SecretProviderHealthSnapshot providers = new();
    private readonly SecretDiagnosticsSnapshot diagnostics = new();
    private readonly FixedMediaPlaneSettings mediaPlane = FixedMediaPlaneSettings.Of(new MediaPlaneSettings());
    private readonly Reeve.Infrastructure.Configuration.Managed.ManagedConfigurationReporter configurationErrors = new(TimeProvider.System);
    private readonly ReplicaProcessIdentity process;
    private PoolClientFaultStatus[] poolClientFaults = [];
    private readonly FixedPoolAssignments assignments = new();
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider time = new(DateTimeOffset.Parse("2026-11-05T21:33:00Z"));
    private readonly Dictionary<string, IPluginFactory> factories = new(StringComparer.Ordinal);

    public ReplicaReportBuilderTests()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("reeve-0");
        process = new ReplicaProcessIdentity(replica);
        plugins.StandingFaults().Returns([]);
        plugins.WaitingForSecret().Returns([]);
        plugins.HealthAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<PluginInstanceHealthStatus>());
    }

    private readonly List<IConfigSnapshot> snapshots = [];

    private Task<ReplicaStatusReport> ReportAsync() => new ReplicaReportBuilder(
            new FakeBackendReplicas("reeve-0"), process, plugins, startup, registry, providers, diagnostics, configurationErrors,
            new PoolAbsenceRule(new PluginRegistry(factories, new DiscoveryMatcherIndex([])), assignments, () => new Reeve.Tests.Shared.NoPoolClients()),
            new Reeve.Tests.Shared.FixedPoolClientFaults(poolClientFaults), mediaPlane, snapshots, time)
        .BuildAsync(CancellationToken.None);

    private ScriptedLoads Group(ConfigGroup group, out IConfigSnapshot snapshot)
    {
        var loads = new ScriptedLoads();
        snapshot = loads.Snapshot(group, time);
        snapshots.Add(snapshot);
        return loads;
    }

    private static async Task LoadAsync(ScriptedLoads loads, IConfigSnapshot snapshot, bool succeeds)
    {
        var reload = snapshot.ReloadAsync(CancellationToken.None);
        var load = await loads.NextAsync();
        if (succeeds)
        {
            load.SetResult([1]);
        }
        else
        {
            load.SetException(new InvalidOperationException("no database"));
        }

        await reload.ContinueWith(_ => { }, TaskScheduler.Default).Guarded();
    }

    [Fact]
    public async Task The_report_names_a_group_only_from_the_second_failed_load_in_a_row_until_a_good_one()
    {
        var access = Group(ConfigGroup.Access, out var accessSnapshot);
        var helpers = Group(ConfigGroup.Helpers, out var helperSnapshot);
        await LoadAsync(helpers, helperSnapshot, succeeds: true);

        await LoadAsync(access, accessSnapshot, succeeds: false);
        var once = await ReportAsync();
        once.FailingConfigurationGroups.Should().NotBeNull().And.BeEmpty();
        once.UndecidedConfigurationGroups.Should().Equal("Access");

        await LoadAsync(access, accessSnapshot, succeeds: false);
        await LoadAsync(helpers, helperSnapshot, succeeds: false);
        var twice = await ReportAsync();
        twice.FailingConfigurationGroups.Should().Equal("Access");
        twice.UndecidedConfigurationGroups.Should().Equal("Helpers");

        await LoadAsync(access, accessSnapshot, succeeds: true);
        await LoadAsync(helpers, helperSnapshot, succeeds: true);
        var recovered = await ReportAsync();
        recovered.FailingConfigurationGroups.Should().NotBeNull().And.BeEmpty();
        recovered.UndecidedConfigurationGroups.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task An_answer_without_the_failing_groups_reads_as_unknown_and_a_reader_skips_members_it_does_not_know()
    {
        var wire = JsonSerializer.SerializeToNode(await ReportAsync(), JsonSerializerOptionsDefaults.CanonicalWire)!.AsObject();
        wire.Remove("failingConfigurationGroups").Should().BeTrue();
        wire.Remove("undecidedConfigurationGroups").Should().BeTrue();
        wire["aMemberOfAnotherBuild"] = 1;

        var read = wire.Deserialize<ReplicaStatusReport>(JsonSerializerOptionsDefaults.CanonicalWire)!;

        read.FailingConfigurationGroups.Should().BeNull();
        read.ReplicaId.Should().Be("reeve-0");
    }

    [Fact]
    public async Task The_report_carries_what_this_replica_sees_of_the_gateways_of_a_pool()
    {
        poolClientFaults = [new PoolClientFaultStatus("garage", PoolClientFaultKind.GatewayUnreachable, Start, ["10.0.0.7:30000"], new string('x', 500))];

        var values = await ReportAsync();

        var fault = values.PoolClientFaults.Should().ContainSingle().Which;
        fault.PoolId.Should().Be("garage");
        fault.Gateways.Should().Equal("10.0.0.7:30000");
        fault.Reason.Should().HaveLength(ReplicaReportBuilder.TextLength);
    }

    [Fact]
    public async Task A_replica_without_pool_client_faults_reports_the_member_as_known_and_empty()
    {
        (await ReportAsync()).PoolClientFaults.Should().BeEmpty();
    }

    [Fact]
    public async Task The_report_names_the_replica_its_build_its_process_and_its_time()
    {
        var report = await ReportAsync();

        report.ReplicaId.Should().Be("reeve-0");
        report.BuildVersion.Should().Be("test");
        report.ProcessId.Should().Be(process.Local.ProcessId);
        report.ReportedAtUtc.Should().Be(time.GetUtcNow());
    }

    [Fact]
    public async Task Only_a_replica_that_serves_the_media_plane_ingest_reports_its_address()
    {
        (await ReportAsync()).MediaPlaneIngestAddress.Should().BeNull();

        mediaPlane.Current = new MediaPlaneSettings
        {
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
            Password = "plane-password",
            IngestAddress = new Uri("http://reeve-0.invalid:8080/"),
            IngestSecret = "a-secret-of-this-installation",
        };

        (await ReportAsync()).MediaPlaneIngestAddress.Should().Be("http://reeve-0.invalid:8080/");
    }

    [Fact]
    public async Task The_report_carries_what_the_replica_holds_back()
    {
        var instance = Guid.NewGuid();
        plugins.StandingFaults().Returns([new StandingPluginFault(instance, "matter", "no module", null)]);
        providers.Set("vault", "degraded", "timed out", Start.AddSeconds(-20));
        providers.Set("file", "healthy", null, Start.AddSeconds(-20));
        diagnostics.RecordScan(2, Start.AddMinutes(-1));

        var values = await ReportAsync();

        values.ProcessId.Should().Be(process.Local.ProcessId);
        values.FaultedPlugins.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
        values.SecretProviders.Select(p => (p.ProviderId, p.IsUnhealthy)).Should().Equal(("file", false), ("vault", true));
        values.UnresolvedSecretReferences.Should().Be(2);
        values.UnresolvedSecretReferencesScannedAtUtc.Should().Be(Start.AddMinutes(-1));
    }

    [Fact]
    public async Task Each_running_plugins_own_health_is_in_the_report_and_a_long_message_is_cut()
    {
        var instance = Guid.NewGuid();
        plugins.HealthAsync(Arg.Any<CancellationToken>()).Returns([new PluginInstanceHealthStatus(instance, "Healthy", new string('x', 400))]);

        var report = await ReportAsync();

        var health = report.PluginHealth.Should().ContainSingle().Subject;
        health.InstanceId.Should().Be(instance);
        health.Status.Should().Be("Healthy");
        health.Message!.Length.Should().BeLessThan(400);
    }

    [Fact]
    public async Task A_reference_scan_that_has_not_completed_is_reported_as_unknown_not_as_zero()
    {
        (await ReportAsync()).UnresolvedSecretReferences.Should().BeNull();
    }

    [Fact]
    public async Task Plugin_faults_are_not_known_until_the_boot_start_of_the_instances_has_settled()
    {
        (await ReportAsync()).PluginFaultsKnown.Should().BeFalse();

        startup.MarkSettled();
        (await ReportAsync()).PluginFaultsKnown.Should().BeTrue();
    }

    [Fact]
    public async Task Provider_health_is_not_known_until_every_registered_provider_has_been_checked()
    {
        var vault = Substitute.For<ISecretProvider>();
        vault.Id.Returns("vault");
        var file = Substitute.For<ISecretProvider>();
        file.Id.Returns("file");
        registry.Providers.Returns([vault, file]);
        (await ReportAsync()).SecretProvidersKnown.Should().BeFalse();

        providers.Set("vault", "healthy", null, Start);
        (await ReportAsync()).SecretProvidersKnown.Should().BeFalse("one provider is still unchecked");

        providers.Set("file", "healthy", null, Start);
        (await ReportAsync()).SecretProvidersKnown.Should().BeTrue();
    }

    [Fact]
    public async Task A_replica_with_no_secret_provider_has_nothing_unknown_about_provider_health()
    {
        registry.Providers.Returns([]);

        (await ReportAsync()).SecretProvidersKnown.Should().BeTrue();
    }

    [Fact]
    public async Task A_nul_in_a_reason_is_replaced()
    {
        plugins.StandingFaults().Returns([new StandingPluginFault(Guid.NewGuid(), "matter", "no\0module", null)]);

        var values = await ReportAsync();

        values.FaultedPlugins.Single().Message.Should().NotContain("\0");
    }

    [Fact]
    public async Task A_long_reason_is_cut_so_a_report_stays_small()
    {
        plugins.StandingFaults().Returns([new StandingPluginFault(Guid.NewGuid(), "matter", new string('m', 5000), null)]);

        var values = await ReportAsync();

        values.FaultedPlugins.Single().Message.Length.Should().Be(ReplicaReportBuilder.TextLength);
    }

    [Fact]
    public async Task The_open_managed_configuration_errors_are_reported_and_an_empty_list_means_none()
    {
        (await ReportAsync()).ManagedConfigurationErrors.Should().BeEmpty();

        configurationErrors.Invalid("egress", new string('x', 5000));
        var values = await ReportAsync();

        var error = values.ManagedConfigurationErrors!.Should().ContainSingle().Subject;
        error.Feature.Should().Be("egress");
        error.Reason.Length.Should().Be(ReplicaReportBuilder.SingleReasonLength);
    }

    [Fact]
    public async Task A_declaration_waiting_for_a_restart_reaches_the_report_and_an_empty_list_means_none()
    {
        (await ReportAsync()).ManagedConfigurationAwaitingRestart.Should().BeEmpty();

        configurationErrors.RestartNeeded("capabilities", "Managed:Capabilities changed after the start; it applies at the next restart");

        var waiting = (await ReportAsync()).ManagedConfigurationAwaitingRestart!.Should().ContainSingle().Subject;
        waiting.Feature.Should().Be("capabilities");
        waiting.Reason.Should().Contain("Managed:Capabilities");
    }

    [Fact]
    public async Task The_guidance_at_the_end_of_a_configuration_error_is_kept()
    {
        const string Guidance = " Restart this replica to try again.";
        configurationErrors.Invalid("egress", new string('x', 400) + Guidance);

        (await ReportAsync()).ManagedConfigurationErrors!.Single().Reason.Should().EndWith(Guidance);
    }

    [Fact]
    public async Task A_fault_that_names_the_pool_of_its_type_is_no_faulted_plugin_and_is_no_pool_entry()
    {
        PooledType("acme.pooled", "garage");
        plugins.StandingFaults().Returns([Away("acme.pooled", "garage")]);

        var values = await ReportAsync();

        values.FaultedPlugins.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fault_that_names_another_pool_than_the_pool_of_its_type_stays_a_faulted_plugin()
    {
        PooledType("acme.pooled", "garage");
        plugins.StandingFaults().Returns([Away("acme.pooled", "attic")]);

        var values = await ReportAsync();

        values.FaultedPlugins.Should().ContainSingle();
    }

    private static StandingPluginFault Away(string pluginTypeId, string poolId) =>
        new(Guid.NewGuid(), pluginTypeId, $"The plugin type '{pluginTypeId}' cannot start while the pool '{poolId}' is not connected (pool_not_running).", poolId);

    private void PooledType(string pluginTypeId, string poolId)
    {
        assignments.Assign(pluginTypeId, poolId);
        factories[pluginTypeId] = PooledFactories.Of(
            new PluginTypeDescriptor(
                pluginTypeId,
                new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [], [], [], false),
                new PluginPartsDescriptor([], [])),
            PoolFixtureAssemblies.PathOf("PluginForPool"),
            new PooledBindings(),
            TimeProvider.System,
            PooledEgressParts.WithoutGates,
            NullLoggerFactory.Instance,
            TimeSpan.FromSeconds(3),
            PooledTestBudgets.Defaults,
            new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance),
            10_000,
            assignments: assignments);
    }
}
