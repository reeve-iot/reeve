using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledMenuTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly InstanceCapabilities WithMenu = new(
        [InstanceContracts.Views, InstanceContracts.Navigation, InstanceContracts.Actions],
        new InstanceFacts(null, null, null, null, null, null));

    [Fact]
    public async Task A_menu_read_returns_the_last_menu_and_refreshes_once()
    {
        var first = MenuOf("first");
        var second = MenuOf("second");
        await using var rig = await Rig.StartAsync(WithMenu, first);
        rig.Caller.ParkMenu();

        var read = rig.Plugin.Menu.Read();
        var readAgain = rig.Plugin.Menu.Read();
        await rig.Caller.MenuCallStarted.WaitAsync(HangGuard);

        read.Should().BeSameAs(first);
        readAgain.Should().BeSameAs(first);
        rig.Caller.MenuCalls.Should().Be(1);

        rig.Caller.AnswerMenu(second);
        await rig.Plugin.Menu.Settled.WaitAsync(HangGuard);

        rig.Plugin.Menu.Read().Should().BeSameAs(second);
        await rig.Plugin.Menu.Settled.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_refresh_that_fails_keeps_the_last_menu()
    {
        var first = MenuOf("first");
        await using var rig = await Rig.StartAsync(WithMenu, first);
        rig.Caller.FailMenu();

        var read = rig.Plugin.Menu.Read();
        await rig.Plugin.Menu.Settled.WaitAsync(HangGuard);

        read.Should().BeSameAs(first);
        rig.Plugin.Menu.Current.Should().BeSameAs(first);
        rig.Caller.MenuCalls.Should().Be(1);
    }

    [Fact]
    public async Task An_instance_without_a_menu_contract_is_never_asked_for_its_menu()
    {
        await using var rig = await Rig.StartAsync(new InstanceCapabilities([InstanceContracts.Input], new InstanceFacts(null, null, null, null, null, null)), new InstanceMenu(null, null, null, []));

        var first = rig.Plugin.Menu.Read();
        var second = rig.Plugin.Menu.Read();
        await rig.Plugin.Menu.Settled.WaitAsync(HangGuard);

        first.Views.Should().BeNull();
        second.Failures.Should().BeEmpty();
        rig.Caller.MenuCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_restarted_copy_starts_from_its_own_start_answer()
    {
        var first = MenuOf("first");
        var refreshed = MenuOf("refreshed");
        var restarted = MenuOf("restarted");
        await using var rig = await Rig.StartAsync(WithMenu, first);
        rig.Caller.AnswerMenu(refreshed);
        _ = rig.Plugin.Menu.Read();
        await rig.Plugin.Menu.Settled.WaitAsync(HangGuard);
        rig.Plugin.Menu.Current.Should().BeSameAs(refreshed);

        await using var copy = await rig.StartCopyAsync(restarted);

        copy.Plugin.Menu.Current.Should().BeSameAs(restarted);
        rig.Plugin.Menu.Current.Should().BeSameAs(refreshed);
    }

    [Fact]
    public async Task A_menu_failure_is_logged_with_the_member_and_the_exception_type()
    {
        var failing = new InstanceMenu(null, [new MenuNavEntry("Status", "status", null)], null, [new MenuFailure(MenuFailure.Views, nameof(InvalidOperationException))]);
        await using var rig = await Rig.StartAsync(WithMenu, MenuOf("first"));
        rig.Caller.AnswerMenu(failing);

        _ = rig.Plugin.Menu.Read();
        await rig.Plugin.Menu.Settled.WaitAsync(HangGuard);

        var warning = rig.LogEntries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Message.Should().Contain("views").And.Contain(nameof(InvalidOperationException)).And.Contain(rig.Plugin.InstanceId.ToString("N"));
        rig.Plugin.Menu.Current.Views.Should().BeNull();
    }

    [Fact]
    public async Task A_create_answer_with_an_unknown_contract_name_is_refused()
    {
        await using var rig = await Rig.CreateAsync(new InstanceCapabilities([InstanceContracts.Input, "teleport"], new InstanceFacts(null, null, null, null, null, null)), MenuOf("first"));

        var start = () => rig.Plugin.StartAsync(CancellationToken.None);

        var failure = await start.Should().ThrowAsync<PooledPluginCallException>().WaitAsync(HangGuard);
        failure.Which.Code.Should().Be(PoolCallCodes.MalformedResponse);
        failure.Which.Message.Should().NotContain("teleport");
        rig.Plugin.Has(InstanceContracts.Input).Should().BeFalse();
        rig.Caller.Targets.Should().Contain(LifecycleTargets.Dispose).And.NotContain(LifecycleTargets.Start);
    }

    [Fact]
    public async Task A_create_answer_with_a_contract_name_twice_is_refused()
    {
        await using var rig = await Rig.CreateAsync(new InstanceCapabilities([InstanceContracts.Input, InstanceContracts.Input], new InstanceFacts(null, null, null, null, null, null)), MenuOf("first"));

        var start = () => rig.Plugin.StartAsync(CancellationToken.None);

        var failure = await start.Should().ThrowAsync<PooledPluginCallException>().WaitAsync(HangGuard);
        failure.Which.Code.Should().Be(PoolCallCodes.MalformedResponse);
    }

    [Fact]
    public async Task The_facts_of_the_create_answer_are_kept_and_cut_to_the_limit()
    {
        var oversized = new string('k', 100_000);
        await using var rig = await Rig.StartAsync(new InstanceCapabilities([InstanceContracts.Discovery], new InstanceFacts("mdns", oversized, "Matter", null, null, oversized)), new InstanceMenu(null, null, null, []));

        rig.Plugin.Facts.DiscoveryProviderType.Should().Be("mdns");
        rig.Plugin.Facts.OnboardingKind.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
        rig.Plugin.Facts.OnboardingDisplayName.Should().Be("Matter");
        rig.Plugin.Facts.PluginVersion.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
        rig.Plugin.Has(InstanceContracts.Discovery).Should().BeTrue();
        rig.Plugin.Has(InstanceContracts.Views).Should().BeFalse();
    }

    [Theory]
    [InlineData(InstanceContracts.Discovery, null, "kind", "name", null)]
    [InlineData(InstanceContracts.Onboarding, "mdns", null, "name", null)]
    [InlineData(InstanceContracts.Onboarding, "mdns", "kind", null, null)]
    [InlineData(InstanceContracts.Observation, null, null, null, "both-missing")]
    [InlineData(InstanceContracts.Observation, null, null, null, "kinds-missing")]
    [InlineData(InstanceContracts.Observation, null, null, null, "telemetry-missing")]
    [InlineData(InstanceContracts.Observation, null, null, null, "null-kind")]
    [InlineData(InstanceContracts.Observation, null, null, null, "oversized-kind")]
    public async Task A_create_answer_that_lists_a_contract_without_its_fact_is_refused(string contract, string? providerType, string? kind, string? displayName, string? observation)
    {
        var facts = new InstanceFacts(providerType, kind, displayName, ObservedKindsFor(observation), ObservedTelemetryFor(observation), null);
        await using var rig = await Rig.CreateAsync(new InstanceCapabilities([contract], facts), MenuOf("first"));

        var start = () => rig.Plugin.StartAsync(CancellationToken.None);

        var failure = await start.Should().ThrowAsync<PooledPluginCallException>().WaitAsync(HangGuard);
        failure.Which.Code.Should().Be(PoolCallCodes.MalformedResponse);
        rig.Plugin.Has(contract).Should().BeFalse();
        rig.Caller.Targets.Should().Contain(LifecycleTargets.Dispose).And.NotContain(LifecycleTargets.Start);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(64)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task A_telemetry_fact_with_an_undefined_bit_is_refused(int telemetry)
    {
        var facts = new InstanceFacts(null, null, null, [], telemetry, null);
        await using var rig = await Rig.CreateAsync(new InstanceCapabilities([InstanceContracts.Observation], facts), MenuOf("first"));

        var start = () => rig.Plugin.StartAsync(CancellationToken.None);

        var failure = await start.Should().ThrowAsync<PooledPluginCallException>().WaitAsync(HangGuard);
        failure.Which.Code.Should().Be(PoolCallCodes.MalformedResponse);
        rig.Plugin.Has(InstanceContracts.Observation).Should().BeFalse();
        rig.Caller.Targets.Should().NotContain(LifecycleTargets.Start);
    }

    [Fact]
    public async Task Every_combination_of_the_sdk_s_telemetry_flags_round_trips_through_the_fact()
    {
        var defined = Enum.GetValues<ObservedTelemetry>().Where(flag => flag != ObservedTelemetry.None).ToList();
        for (var mask = 0; mask < 1 << defined.Count; mask++)
        {
            var combination = defined.Where((_, index) => (mask & (1 << index)) != 0).Aggregate(ObservedTelemetry.None, (all, flag) => all | flag);
            var facts = new InstanceFacts(null, null, null, ["alpha", "beta"], (int)combination, null);
            await using var rig = await Rig.StartAsync(new InstanceCapabilities([InstanceContracts.Observation], facts), MenuOf("first"));

            ((ObservedTelemetry)rig.Plugin.Facts.ObservedTelemetry!.Value).Should().Be(combination);
            rig.Plugin.Facts.ObservedDataKinds.Should().Equal("alpha", "beta");
            rig.Plugin.Has(InstanceContracts.Observation).Should().BeTrue();
        }
    }

    [Fact]
    public async Task A_fact_without_its_contract_is_not_an_error()
    {
        await using var rig = await Rig.StartAsync(new InstanceCapabilities([InstanceContracts.Views], new InstanceFacts(null, null, null, null, null, null)), MenuOf("first"));

        rig.Plugin.Has(InstanceContracts.Views).Should().BeTrue();
    }

    private static IReadOnlyList<string>? ObservedKindsFor(string? observation) => observation switch
    {
        "both-missing" or "kinds-missing" => null,
        "null-kind" => [null!],
        "oversized-kind" => [new string('k', PoolCallLimits.MaxErrorMessageLength + 1)],
        _ => [],
    };

    private static int? ObservedTelemetryFor(string? observation) =>
        observation is "both-missing" or "telemetry-missing" ? null : 0;

    private static InstanceMenu MenuOf(string label) =>
        new([new PluginViewDescriptor("status", label)], [new MenuNavEntry(label, "status", null)], [new ActionFlowEntry("pair", label, null)], []);

    [Fact]
    public async Task The_opt_in_of_a_pooled_instance_hashes_the_plugin_s_own_version()
    {
        static InstanceCapabilities Observing(string version) => new(
            [InstanceContracts.Observation],
            new InstanceFacts(null, null, null, ["reading"], (int)ObservedTelemetry.State, version));
        await using var older = await Rig.StartAsync(Observing("1.0.0"), new InstanceMenu(null, null, null, []));
        await using var newer = await Rig.StartAsync(Observing("2.0.0"), new InstanceMenu(null, null, null, []));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedPlugin(older.Plugin.InstanceId).Returns(older.Plugin);
        manager.GetLoadedPlugin(newer.Plugin.InstanceId).Returns(newer.Plugin);
        var instance = Guid.NewGuid();
        var targets = Substitute.For<IWorkloadDeviceIngestionResolver>();
        var owner = older.Plugin.InstanceId;
        targets.ResolveTargetAsync(instance, Arg.Any<CancellationToken>()).Returns(_ => new ValueTask<WorkloadIngestionTarget?>(
            new WorkloadIngestionTarget(Substitute.For<IDeviceEventSink>(), owner, "acme/adapter", "wl-1")));
        var resolver = new ObservationOptInResolver(ObservationReplicationTestMode.Create(true), targets, new PluginDataFrameRouter(manager, () => FixedPoolHostRefusals.Never()), NullLogger<ObservationOptInResolver>.Instance);

        var first = await resolver.ResolveAsync(instance, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        owner = newer.Plugin.InstanceId;
        var second = await resolver.ResolveAsync(instance, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        var backend = typeof(PluginDataFrameRouter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var kinds = new HashSet<string> { "reading" };
        first.Opt.Should().Be(ObservationOptIn.From(kinds, ObservedTelemetry.State, "acme/adapter", "1.0.0").Opt);
        second.Opt.Should().Be(ObservationOptIn.From(kinds, ObservedTelemetry.State, "acme/adapter", "2.0.0").Opt);
        first.Opt.Should().NotBe(second.Opt);
        first.Opt.Should().NotBe(ObservationOptIn.From(kinds, ObservedTelemetry.State, "acme/adapter", backend).Opt);
        second.Opt.Should().NotBe(ObservationOptIn.From(kinds, ObservedTelemetry.State, "acme/adapter", backend).Opt);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly RecordingLoggerProvider logs;
        private readonly ILoggerFactory loggerFactory;
        private readonly FixedReplicas replicas;

        private Rig(InstanceCapabilities capabilities, InstanceMenu startMenu)
        {
            Caller = new MenuCaller(capabilities, startMenu);
            logs = new RecordingLoggerProvider();
            loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
            replicas = new FixedReplicas(new PoolReplica(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, Caller, CancellationToken.None));
            Plugin = NewPlugin();
        }

        public MenuCaller Caller { get; }

        public PooledPlugin Plugin { get; }

        public IReadOnlyList<(LogLevel Level, string Message)> LogEntries => logs.Entries;

        public static Task<Rig> CreateAsync(InstanceCapabilities capabilities, InstanceMenu startMenu) =>
            Task.FromResult(new Rig(capabilities, startMenu));

        public static async Task<Rig> StartAsync(InstanceCapabilities capabilities, InstanceMenu startMenu)
        {
            var rig = new Rig(capabilities, startMenu);
            await rig.Plugin.StartAsync(CancellationToken.None);
            return rig;
        }

        public async Task<Copy> StartCopyAsync(InstanceMenu startMenu)
        {
            Caller.StartMenu = startMenu;
            var copy = NewPlugin();
            await copy.StartAsync(CancellationToken.None);
            return new Copy(copy);
        }

        public async ValueTask DisposeAsync()
        {
            await Plugin.DisposeAsync();
            loggerFactory.Dispose();
        }

        private PooledPlugin NewPlugin() =>
            new(
                Guid.NewGuid(),
                "pool-fixture",
                PoolFixtureAssemblies.PathOf("PluginForPool"),
                null,
                PooledFactories.MinimalDeclaration,
                InertTypeVerification.Instance,
                PooledFactories.Hashes,
                InertFileOffers.Instance,
                new Dictionary<string, string>(),
                PoolHostFakes.Create().Host,
                replicas,
                FixedPoolAssignments.Placing("pool-fixture"),
                new PoolCalls(() => replicas, TestPoolLaunches.Child()),
                new PooledBindings(),
                TimeProvider.System,
                PooledEgressParts.WithoutGates,
                loggerFactory,
                TimeSpan.FromSeconds(3),
                PooledTestBudgets.Defaults,
                new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance),
                10_000);
    }

    private sealed class Copy(PooledPlugin plugin) : IAsyncDisposable
    {
        public PooledPlugin Plugin => plugin;

        public ValueTask DisposeAsync() => plugin.DisposeAsync();
    }

    private sealed class MenuCaller(InstanceCapabilities capabilities, InstanceMenu startMenu) : IPoolCaller
    {
        private readonly object gate = new();
        private readonly List<string> targets = [];
        private readonly SemaphoreSlim menuCallStarted = new(0);
        private TaskCompletionSource<InstanceMenu>? parked;
        private InstanceMenu? answer;
        private bool failing;
        private int menuCalls;

        public InstanceMenu StartMenu { get; set; } = startMenu;

        public int MenuCalls => Volatile.Read(ref menuCalls);

        public Task MenuCallStarted => menuCallStarted.WaitAsync(HangGuard);

        public IReadOnlyList<string> Targets
        {
            get
            {
                lock (gate)
                {
                    return [.. targets];
                }
            }
        }

        public void ParkMenu()
        {
            lock (gate)
            {
                parked = new TaskCompletionSource<InstanceMenu>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void AnswerMenu(InstanceMenu menu)
        {
            TaskCompletionSource<InstanceMenu>? release;
            lock (gate)
            {
                answer = menu;
                release = parked;
                parked = null;
            }

            release?.SetResult(menu);
        }

        public void FailMenu()
        {
            lock (gate)
            {
                failing = true;
            }
        }

        public async Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                targets.Add(target);
            }

            object reply = target switch
            {
                LifecycleTargets.Create => new CreateInstanceResponse(capabilities),
                LifecycleTargets.Start => new StartInstanceResponse(new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), StartMenu),
                LifecycleTargets.Menu => await MenuAsync().ConfigureAwait(false),
                _ => new PoolEmpty(),
            };
            return (TResponse)reply;
        }

        private async Task<InstanceMenu> MenuAsync()
        {
            Interlocked.Increment(ref menuCalls);
            TaskCompletionSource<InstanceMenu>? wait;
            InstanceMenu? ready;
            bool fail;
            lock (gate)
            {
                wait = parked;
                ready = answer;
                fail = failing;
            }

            menuCallStarted.Release();
            if (fail)
            {
                throw new PoolCallException(PluginCallCodes.PluginFailed, "menu refused");
            }

            return wait is not null ? await wait.Task.ConfigureAwait(false) : ready ?? throw new InvalidOperationException("The scripted caller has no menu to answer.");
        }
    }

    private sealed class FixedReplicas(PoolReplica replica) : IPoolReplicas
    {
        public void Abandon(PoolReplicaId replicaId, string reason)
        {
        }

        public PoolReplica? TryGetLocal(string poolId) => replica;

        public PoolReplica? Find(PoolReplicaId replicaId) =>
            replica.ReplicaId == replicaId && !replica.Lost.IsCancellationRequested ? replica : null;

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) => Task.FromResult(replica);
    }
}
