#pragma warning disable RWMACHINE001

using Reeve.Contracts.Household;
using Reeve.Contracts.Devices;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Bootstrap;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Debug;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class WorkflowHostSeamRegistrationTests
{
    private static IServiceCollection Collection(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
            ["Workflow:Engine:ReplicaId"] = $"seam-{Guid.NewGuid():N}",
        };
        foreach (var (key, value) in settings)
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostApplicationLifetime>(new StubLifetime());
        services.AddSingleton<IRecoveryReplicaIdentity>(new RecoveryReplicaIdentity("seam"));
        services.AddSingleton(Substitute.For<IBabyMonitorMessageSender>());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddPoolClusterStore();
        services.AddClusterServices(configuration);
        services.AddClusterLibraryStandIns();
        services.AddSingleton(Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>());
        services.AddSingleton(Substitute.For<Reeve.Application.BabyMonitor.IBabyMonitorMessageSender>());
        return services;
    }

    private static ServiceProvider Container() => Collection().BuildServiceProvider();

    private static ServiceDescriptor Effective(IServiceCollection services, Type seam) =>
        services.LastOrDefault(d => d.ServiceType == seam)
        ?? throw new InvalidOperationException($"Nothing at all is registered for {seam.Name}.");

    [Fact]
    public async Task Every_service_forwarded_to_the_backend_silo_resolves_from_the_host()
    {
        await using var provider = Container();

        var forwards = provider.GetServices<Reeve.Infrastructure.BackendCluster.BackendSiloForward>()
            .Select(forward => forward.ServiceType)
            .ToList();

        forwards.Should().Contain(
        [
            typeof(IMachineRunStore), typeof(Reeve.Infrastructure.Workflows.Grains.WorkflowAdmissionRecorder),
            typeof(Reeve.Infrastructure.Workflows.Grains.IWorkflowRunKernels),
        ]);
        forwards.Select(provider.GetRequiredService).Should().NotContainNulls();
    }

    [Fact]
    public async Task The_run_grain_compiles_its_programs_from_the_stored_versions_of_the_production_composition()
    {
        await using var provider = Container();

        provider.GetRequiredService<ReeveWorkflow.Machine.Kernel.IMachineProgramSource>()
            .Should().BeOfType<Reeve.Infrastructure.Workflows.Grains.WorkflowRunProgramSource>();
        provider.GetRequiredService<Reeve.Infrastructure.Workflows.Grains.WorkflowPrograms>().Should().NotBeNull();
        provider.GetRequiredService<ReeveWorkflow.Machine.MachineLeafRunner>().Should().NotBeNull();
    }

    [Fact]
    public async Task The_front_door_resolves_in_the_production_composition_and_captures_no_scoped_service()
    {
        var services = Collection();
        services.AddSingleton(Substitute.For<Reeve.Infrastructure.BackendCluster.IBackendCluster>());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        provider.GetRequiredService<Reeve.Infrastructure.Workflows.Starts.IWorkflowStarts>().Should().NotBeNull();
    }

    [Theory]
    [InlineData(typeof(IWorkflowMetrics), typeof(ReeveWorkflowMetrics), ServiceLifetime.Singleton)]
    [InlineData(typeof(IWorkflowDebugNotifier), typeof(ReeveWorkflowDebugNotifier), ServiceLifetime.Singleton)]
    [InlineData(typeof(IWorkflowAuditSink), typeof(ReeveWorkflowAuditSink), ServiceLifetime.Scoped)]
    [InlineData(typeof(IWorkflowAuthorization), typeof(ReeveWorkflowAuthorization), ServiceLifetime.Scoped)]
    [InlineData(typeof(IWorkflowDebugBlobStore), typeof(ReeveWorkflowDebugBlobStore), ServiceLifetime.Singleton)]
    public void The_registration_a_resolve_would_use_is_Reeves(Type seam, Type expected, ServiceLifetime lifetime)
    {
        var descriptor = Effective(Collection(), seam);

        descriptor.ImplementationType.Should().Be(expected);
        descriptor.Lifetime.Should().Be(lifetime);
    }

    [Theory]
    [InlineData(typeof(IWorkflowRunStateStore), typeof(Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore))]
    [InlineData(typeof(IWorkflowBlockSandbox), typeof(ReeveWorkflowBlockSandbox))]
    [InlineData(typeof(IWorkflowSuspensionStore), typeof(ReeveWorkflowSuspensionStore))]
    public async Task A_seam_built_by_hand_resolves_to_Reeves_implementation(Type seam, Type expected)
    {
        await using var provider = Container();

        provider.GetRequiredService(seam).Should().BeOfType(expected);
    }

    [Fact]
    public async Task The_engine_s_recovery_store_is_Reeves_and_is_not_held_by_the_boot()
    {
        await using var provider = Container();

        provider.GetRequiredService<IWorkflowRunRecoveryStore>().Should().BeOfType<Reeve.Infrastructure.Workflows.ReeveWorkflowRunRecoveryStore>();
    }

    [Fact]
    public void The_run_state_seam_is_the_store_the_rest_of_Reeve_writes_through_and_not_a_second_one()
    {
        using var provider = Container();

        provider.GetRequiredService<IWorkflowRunStateStore>().Should().BeSameAs(
            provider.GetRequiredService<Reeve.Application.Workflows.IWorkflowExecutionStateStore>());
    }

    [Fact]
    public void The_node_observer_seam_is_the_live_notifier_itself_and_not_a_copy_of_it()
    {
        var services = Collection();
        services.AddSingleton<Reeve.Application.Automations.IWorkflowExecutionNotifier, StubLiveNotifier>();
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IWorkflowNodeObserver>().Should().BeSameAs(
            provider.GetRequiredService<Reeve.Application.Automations.IWorkflowExecutionNotifier>());
        Effective(services, typeof(IWorkflowNodeObserver)).Lifetime.Should().Be(
            ServiceLifetime.Singleton,
            "the engine is a singleton and captures this, so a scoped observer refuses to start the host");
    }

    private sealed class StubLiveNotifier : Reeve.Application.Automations.IWorkflowExecutionNotifier
    {
        public Task NotifyNodeStartedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyNodeCompletedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, IReadOnlyDictionary<string, object?> outputs, long durationMs, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyNodeFailedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, string error, long durationMs, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public void Every_cross_replica_nudge_the_engine_sends_travels_on_one_transport()
    {
        using var provider = Container();

        provider.GetRequiredService<IWorkflowClusterSignal>().Should().NotBeNull(
            "Reeve fills this seam with UseRedis(), and an unfilled one degrades every channel silently");
    }

    [Fact]
    public void Every_signal_the_engine_sends_travels_on_the_channels_Reeve_already_publishes_on()
    {
        using var provider = Container();
        var channels = provider.GetRequiredService<WorkflowClusterSignalChannels>();

        channels.RestartCancel.Should().Be(Reeve.Application.Abstractions.ClusterChannels.WorkflowRestartCancel);
        channels.DebugCommands.Should().Be(Reeve.Application.Abstractions.ClusterChannels.WorkflowDebugCommands);
        channels.DebugBreakpoints.Should().Be(Reeve.Application.Abstractions.ClusterChannels.WorkflowDebugBreakpoints);
        channels.DebugCommandAcks.Should().Be(Reeve.Application.Abstractions.ClusterChannels.WorkflowDebugCommandAcks);
        Reeve.Application.Abstractions.ClusterChannels.All.Should().Contain(Reeve.Application.Abstractions.ClusterChannels.WorkflowDebugCommandAcks);
    }

    [Fact]
    public void The_run_lock_is_the_cluster_mutex_and_the_leader_gate_is_derived_from_it()
    {
        using var provider = Container();

        provider.GetRequiredService<IWorkflowRunLockProvider>().Should().BeOfType<ClusterWorkflowRunLockProvider>();
        provider.GetRequiredService<IWorkflowLeaderGate>()
            .Should().BeOfType<ReeveWorkflow.Core.Hosting.Defaults.LockedLeaderGate>();
    }

    [Fact]
    public async Task The_seams_the_library_keeps_are_the_librarys_own()
    {
        await using var provider = Container();
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<IWorkflowRunScopeFactory>()
            .Should().BeOfType<ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunScopeFactory>();
        scope.ServiceProvider.GetRequiredService<IWorkflowRunJournal>()
            .Should().BeOfType<ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunJournal>();
        scope.ServiceProvider.GetRequiredService<ReeveWorkflow.Core.Catalog.IWorkflowCatalog>()
            .Should().BeOfType<ReeveWorkflow.EntityFrameworkCore.WorkflowCatalog>();
    }

    [Fact]
    public void The_read_side_is_registered_once_and_by_the_library()
    {
        Collection().Where(d => d.ServiceType == typeof(ReeveWorkflow.Core.Catalog.IWorkflowCatalog))
            .Should().ContainSingle();
    }

    [Fact]
    public void One_implementation_answers_the_run_state_seam()
    {
        Collection().Where(d => d.ServiceType == typeof(IWorkflowRunStateStore))
            .Should().ContainSingle();

        using var provider = Container();
        provider.GetRequiredService<IWorkflowRunStateStore>().Should()
            .BeOfType<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>();
    }

    [Fact]
    public void The_run_log_contributor_is_the_same_object_the_blocks_write_into()
    {
        using var provider = Container();
        using var scope = provider.CreateScope();

        var recorder = scope.ServiceProvider
            .GetRequiredService<Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder>();

        scope.ServiceProvider.GetServices<IWorkflowRunLogContributor>()
            .Should().ContainSingle().Which.Should().BeSameAs(recorder);
    }

    [Fact]
    public void No_workflow_seam_Reeve_owns_is_left_on_a_library_default()
    {
        var services = Collection();
        var reeveOwns = new[]
        {
            typeof(IWorkflowMetrics), typeof(IWorkflowNodeObserver),
            typeof(IWorkflowAuditSink), typeof(IWorkflowAuthorization),
            typeof(IWorkflowRunStateStore),
            typeof(ReeveWorkflow.Core.Execution.IWorkflowBlocks),
            typeof(IWorkflowDebugNotifier), typeof(IWorkflowDebugBlobStore),
            typeof(IWorkflowRunLockProvider),
            typeof(IWorkflowClusterSignal),
        };

        var reeveAssembly = typeof(ReeveWorkflowMetrics).Assembly;
        var notReeves = reeveOwns
            .Select(seam => (Seam: seam, From: DeclaringAssembly(Effective(services, seam))))
            .Where(x => x.From != reeveAssembly)
            .Select(x => $"{x.Seam.Name} <- {x.From?.GetName().Name ?? "unknown"}")
            .ToArray();

        notReeves.Should().BeEmpty(
            "a seam that fell back to the library's own answer stops doing what this host needs, and the "
            + "authorization one stops it by denying every capability without an error anywhere");
    }

    [Fact]
    public void Reeves_record_types_are_in_the_served_port_type_vocabulary()
    {
        using var provider = Container();

        var types = provider.GetRequiredService<CompilationOptions>().Vocabulary.Types
            .Where(t => t.Owner == "host").ToDictionary(t => t.Name);

        string[] subtypes = [.. Enum.GetNames<Reeve.Contracts.Devices.Canonical.DeviceType>().Where(name => name != "Unknown").Select(name => name + "Device")];

        string[] channelAtoms = ["OutletChannel", "SwitchChannel"];

        types.Keys.Should().BeEquivalentTo(["Device", "Room", "Scene", .. subtypes, .. channelAtoms],
            "the editor's port-type registry is seeded from this vocabulary; DeviceCapability is no longer a type");
        types["Device"].ClrType.Should().Be<Reeve.Contracts.Devices.DeviceRef>();
        types["Room"].ClrType.Should().Be<Reeve.Contracts.Household.RoomRef>();
        types["Scene"].ClrType.Should().Be<Guid>();
        foreach (var plain in new[] { "Device", "Room", "Scene" })
        {
            types[plain].Aliases.Should().BeEmpty($"{plain} has no alias");
            types[plain].WidensTo.Should().BeEmpty($"{plain} has no row");
        }

        foreach (var name in subtypes)
        {
            types[name].ClrType.Should().Be<Reeve.Contracts.Devices.DeviceRef>($"{name} has Device's CLR type and so its one JSON form");
            types[name].WidensTo.Should().Equal(["Device"], $"{name} has one row, to Device");
            types[name].Aliases.Should().BeEmpty($"{name} has no alias");
        }

        foreach (var name in channelAtoms)
        {
            types[name].ClrType.Should().Be<Application.Automations.PropertyRef>($"{name} is a Property<Boolean> site and has Property's one JSON form");
            types[name].WidensTo.Should().Equal(["Property<Boolean>"], $"{name} has one row, to Property<Boolean>");
            types[name].Aliases.Should().BeEmpty($"{name} has no alias");
        }
    }

    [Fact]
    public void The_compilation_sweep_timer_stays_off_on_a_serving_replica()
    {
        var services = Collection();

        var sweepTimers = services.Where(d =>
            d.ServiceType == typeof(IHostedService)
            && d.ImplementationFactory is not null
            && d.ImplementationFactory.Method.ReturnType == typeof(WorkflowCompilationSweepService));

        sweepTimers.Should().BeEmpty(
            "CompilationSweep.Enabled must stay false; the --compilation-sweep operator command runs it on demand instead");
    }

    [Fact]
    public async Task The_engine_the_container_hands_out_is_the_librarys_composition_over_those_seams()
    {
        var services = Collection();
        services.AddSingleton<Reeve.Application.Automations.IWorkflowExecutionNotifier>(new StubNotifier());
        await using var provider = services.BuildServiceProvider();

        var engine = provider.GetRequiredService<ReeveWorkflow.Abstractions.IWorkflowEngine>();

        engine.Should().BeOfType<WorkflowEngine>(
            "the composition is AddWorkflowEngine's, and a Reeve type here means a second engine won the slot");
        engine.Should().BeSameAs(provider.GetRequiredService<WorkflowEngine>());

        provider.GetService<IWorkflowSuspensionStore>().Should().NotBeNull();
        provider.GetService<IWorkflowDebugSessions>().Should().NotBeNull();
        provider.GetService<IWorkflowBlocks>().Should().NotBeNull();
    }

    [Fact]
    public async Task The_resolved_engine_exposes_the_librarys_run_reentry_contract()
    {
        var services = Collection();
        services.AddSingleton<Reeve.Application.Automations.IWorkflowExecutionNotifier>(new StubNotifier());
        await using var provider = services.BuildServiceProvider();

        var reentry = typeof(WorkflowEngine).Assembly
            .GetType("ReeveWorkflow.Core.Execution.IWorkflowRunReentry", throwOnError: true)!;
        reentry.IsInstanceOfType(provider.GetRequiredService<IWorkflowEngine>()).Should().BeTrue(
            "the recovery sweep re-enters persisted runs through the resolved engine");
    }

    [Fact]
    public async Task A_host_starts_because_every_cluster_seam_is_answered()
    {
        await using var provider = Collection().BuildServiceProvider();

        provider.GetRequiredService<IWorkflowRunSlotGate>()
            .Should().BeOfType<Reeve.Infrastructure.Automations.Seams.ReeveRunSlotGate>();
        provider.GetRequiredService<ReeveWorkflow.Core.Execution.IWorkflowFireDedup>()
            .Should().BeOfType<Reeve.Infrastructure.Automations.Seams.EveryFireIsNew>();
        provider.GetRequiredService<IWorkflowRunLockProvider>()
            .GetType().Assembly.Should().BeSameAs(typeof(ReeveWorkflowMetrics).Assembly);
    }

    [Fact]
    public void Each_kind_of_parked_row_has_exactly_one_waker()
    {
        using var provider = Collection().BuildServiceProvider();
        var waker = provider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions>().Waker;

        waker.Enabled.Should().BeTrue("nothing else wakes a parked sleep, with or without the park threshold");
        waker.Kinds.Should().BeEquivalentTo(
            Enum.GetValues<ReeveWorkflow.Core.Model.WorkflowSuspensionKind>(),
            "the list is this host's statement of which kinds it hands over, and one the library has added "
            + "since is a kind nothing on this host wakes at all");
    }

    [Fact]
    public void The_waker_looks_at_the_cadence_this_estate_set_and_not_the_packages()
    {
        using var provider = Collection(settings: [("Workflow:WaitPollIntervalSeconds", "23")]).BuildServiceProvider();

        provider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions>().Waker.PollInterval
            .Should().Be(TimeSpan.FromSeconds(23));
    }

    [Fact]
    public void A_take_nobody_re_entered_is_taken_over_on_the_same_window_an_abandoned_run_is()
    {
        using var provider = Container();
        var engine = provider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions>();

        (engine.Waker.RetakeAbandonedTakesAfter ?? engine.Recovery.AbandonedAfter)
            .Should().Be(Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore.AbandonedAfter,
                "two notions of abandonment over one table is a row one of them calls live and the other dead");
    }

    [Fact]
    public void The_trigger_kind_the_waker_took_has_a_wake_source_to_be_answered_from()
    {
        using var provider = Container();

        provider.GetRequiredService<IWorkflowSuspensionWakeSource>().Should().BeOfType<ReeveWorkflowWakeSource>(
            "without it every wait on a trigger in this host would leave its run on the timeout branch, "
            + "at the hour its own config named, with nothing logged anywhere");
    }

    [Fact]
    public void A_stopping_replica_leaves_its_run_for_the_sweep_that_claims_it()
    {
        using var provider = Collection().BuildServiceProvider();
        var engine = provider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions>();

        engine.HandOverRunsOnStop.Should().BeTrue(
            "a drained replica's run is left Running with no owner for the sweep to replay; ended Cancelled it "
            + "would be replayed by nothing and lost for the length of the deploy");
        engine.Recovery.Enabled.Should().BeTrue(
            "and with the handover on and no sweep at all a released row would sit Running for ever");
    }

    [Fact]
    public void The_sweep_reads_the_four_numbers_the_runner_it_replaced_read()
    {
        using var provider = Collection(
            settings:
            [
                ("Workflow:Engine:RefusedReplayGiveUpAfterSeconds", "900"),
                ("Workflow:Engine:ResumeMaxBatch", "17"),
                ("Workflow:Engine:ResumeIntervalSeconds", "11"),
            ]).BuildServiceProvider();
        var reeve = provider
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<Reeve.Infrastructure.Configuration.WorkflowOptions>>()
            .Value.Engine;
        var recovery = provider
            .GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions>().Recovery;

        reeve.RefusedReplayGiveUpAfterSeconds.Should().Be(900, "the override reached WorkflowOptions at all");
        recovery.GiveUpOnRefusalAfter.Should().Be(TimeSpan.FromSeconds(900),
            "past it a run whose replay admission keeps refusing is ended not_admitted, which is what the "
            + "option has meant since before the sweep existed");
        recovery.BatchSize.Should().Be(17,
            "and a failover moves at the pace this estate chose, not at the library's twenty");
        recovery.SweepInterval.Should().Be(TimeSpan.FromSeconds(11),
            "under the option the runner's owned unit ticked on");
        recovery.AbandonedAfter.Should().Be(
            Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore.AbandonedAfter,
            "and how old a row must be before it is anybody's is one number for this table: Reeve's own claim "
            + "still makes it for the rows a trigger waits on, and two notions of abandonment over one table "
            + "is one sweep taking rows the other calls live");
    }

    [Fact]
    public void The_row_carries_a_checkpoint_before_every_root_block_and_a_beat_between_the_writes()
    {
        using var provider = Collection().BuildServiceProvider();
        var engine = provider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions>();

        var packageDefaults = new ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions();
        engine.RunStateWriteMode.Kind.Should().Be(RunStateWriteModeKind.EveryBlock,
            "every root block writes its position, so a replica that dies inside one costs that block; under "
            + "a narrower mode the row can be blocks behind and Reeve's runner replays from further back");
        engine.RunStateWriteMode.Should().Be(packageDefaults.RunStateWriteMode);
        engine.RunHeartbeatInterval.Should().Be(packageDefaults.RunHeartbeatInterval,
            "the beat is what tells a slow replica from a dead one between two writes, and it is also how "
            + "often a running Restart run looks for a newer trigger waiting for it");
        engine.RunHeartbeatInterval.Should().NotBeNull("null turns the beat off, and nothing else fences the gap");

        engine.Recovery.Enabled.Should().BeTrue();
    }

    [Fact]
    public void Exactly_one_service_sweeps_the_table_a_crashed_replica_s_run_waits_in()
    {
        var collection = Collection();
        var hosted = collection
            .Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationFactory?.Method.ReturnType ?? d.ImplementationType)
            .ToArray();

        hosted.Should().Contain(typeof(ReeveWorkflow.EntityFrameworkCore.WorkflowRunRecoveryService),
            "something still has to replay a run whose replica went away, and the option alone does not: "
            + "Recovery.Enabled without the hosted service is a sweep nothing ever calls");
        collection.Should().NotContain(
            d => d.ServiceType.Name == "WorkflowExecutionResumeRunner",
            "and the runner it replaced may not be registered beside it — the claim is not leader-elected, so "
            + "a second sweep is not a second chance but a second dispatch of the same row");
    }

    [Fact]
    public async Task Every_hosted_service_the_library_registers_can_actually_be_built()
    {
        var collection = Collection();
        collection.AddSingleton<Reeve.Application.Automations.IWorkflowExecutionNotifier>(new StubNotifier());
        await using var provider = collection.BuildServiceProvider();

        var libraryServices = collection
            .Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationFactory is not null)
            .Where(d => d.ImplementationFactory!.Method.ReturnType.Assembly.GetName().Name
                ?.StartsWith("ReeveWorkflow", StringComparison.Ordinal) == true)
            .ToArray();

        libraryServices.Should().NotBeEmpty("the library's sweep and waker are hosted services, and this reads them");

        foreach (var descriptor in libraryServices)
        {
            var build = () => descriptor.ImplementationFactory!(provider);
            build.Should().NotThrow(
                $"{descriptor.ImplementationFactory!.Method.ReturnType.Name} refusing in its factory is a "
                + "top-level boot failure, and the descriptor list says nothing about it");
        }
    }

    [Fact]
    public async Task A_signal_reaches_a_peer_and_never_the_replica_that_published_it()
    {
        await using var publisher = Collection().BuildServiceProvider();
        await using var peer = Collection().BuildServiceProvider();
        var channel = $"workflow_debug_commands_test_{Guid.NewGuid():N}";
        var ownEcho = 0;
        var heard = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var mine = publisher.GetRequiredService<IWorkflowClusterSignal>().Subscribe(
            channel, (_, _, _) => { Interlocked.Increment(ref ownEcho); return Task.CompletedTask; });
        using var theirs = peer.GetRequiredService<IWorkflowClusterSignal>().Subscribe(
            channel, (_, payload, _) => { heard.TrySetResult(payload); return Task.CompletedTask; });

        var published = 0;
        while (!heard.Task.IsCompleted && published < 50)
        {
            await publisher.GetRequiredService<IWorkflowClusterSignal>()
                .PublishAsync(channel, Guid.NewGuid(), "Resume");
            published++;
            await Task.WhenAny(heard.Task, Task.Delay(100));
        }

        (await heard.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be("Resume");
        ownEcho.Should().Be(0, "every one of those {0} publishes was this replica's own", published);
    }

    [Fact]
    public async Task Every_workflow_channel_is_still_counted_on_the_two_bus_counters()
    {
        var published = new List<string>();
        var received = new List<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == DomainMetrics.MeterName
                    && instrument.Name is "reeve_cluster_bus_published_total" or "reeve_cluster_bus_received_total")
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            var channel = tags.ToArray().FirstOrDefault(t => t.Key == "channel").Value?.ToString() ?? "";
            (instrument.Name.EndsWith("published_total", StringComparison.Ordinal) ? published : received).Add(channel);
        });
        listener.Start();

        await using var publisher = Collection().BuildServiceProvider();
        await using var peer = Collection().BuildServiceProvider();
        var channel = $"workflow_restart_cancel_test_{Guid.NewGuid():N}";
        var landed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var theirs = peer.GetRequiredService<IWorkflowClusterSignal>().Subscribe(
            channel, (_, _, _) => { landed.TrySetResult(); return Task.CompletedTask; });

        var giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (!landed.Task.IsCompleted && DateTimeOffset.UtcNow < giveUp)
        {
            await publisher.GetRequiredService<IWorkflowClusterSignal>().PublishAsync(channel, Guid.NewGuid())
                .WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAny(landed.Task, Task.Delay(100));
        }

        await landed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        published.Should().Contain(channel);
        received.Should().Contain(channel, "counted after the transport drops this replica's own echo, "
            + "which is where the cluster bus counted it too");
    }

    private sealed class StubNotifier : Reeve.Application.Automations.IWorkflowExecutionNotifier
    {
        public Task NotifyNodeStartedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task NotifyNodeCompletedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, IReadOnlyDictionary<string, object?> outputs,
            long durationMs, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task NotifyNodeFailedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, string error, long durationMs,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static System.Reflection.Assembly? DeclaringAssembly(ServiceDescriptor descriptor) =>
        descriptor.ImplementationType?.Assembly
        ?? descriptor.ImplementationInstance?.GetType().Assembly
        ?? descriptor.ImplementationFactory?.Method.DeclaringType?.Assembly;

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
    }
}
