using System.Collections.Concurrent;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans.Runtime;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Clock;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Clock;

[Collection("InfrastructureIntegration")]
public sealed class AutomationClockClusterTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    private readonly FakeTimeProvider time = new(ClockSeed.Noon);
    private readonly ConcurrentQueue<(string Silo, AutomationFire Fire)> fired = new();
    private readonly ConcurrentQueue<Guid> evaluated = new();
    private readonly ChangeableAutomations automations = new();
    private readonly SwitchedPlugins plugins = new();
    private readonly FakeConfigView<HelperState> helpers = new();
    private readonly FakeConfigView<DeviceState> devices = new();
    private readonly IHelperWaitingRuns waitingRuns = Substitute.For<IHelperWaitingRuns>();
    private readonly ConcurrentQueue<Guid[]> askedForWaitingRuns = new();

    private volatile bool reachesHelpers = true;
    private ReeveDbContext db = null!;
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        db = await TestDbContextFactory.CreateAsync();
        waitingRuns.AskAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            askedForWaitingRuns.Enqueue([.. call.Arg<IReadOnlyCollection<Guid>>()]);
            return Task.CompletedTask;
        });
        cluster = await BackendTestCluster.StartAsync(0, Compose);
    }

    public async ValueTask DisposeAsync()
    {
        await cluster.DisposeAsync();
        await db.DisposeAsync();
    }

    [Fact]
    public async Task A_schedule_that_falls_due_after_its_silo_stopped_starts_once_on_another_silo()
    {
        var trigger = await ClockSeed.CronAsync(db, "5 12 * * *");
        await StartSilosAsync();
        var holder = await HolderAsync();
        await cluster.StopAsync(holder);
        await cluster.EnsureRunningAsync<IAutomationClock>();

        time.Advance(TimeSpan.FromMinutes(6));
        await Spin.UntilAsync(() => !fired.IsEmpty, Generous, "no silo started the automation");
        time.Advance(TimeSpan.FromMinutes(2));
        await TickedAsync();

        var (silo, fire) = fired.Should().ContainSingle().Subject;
        silo.Should().NotBe(holder.Name);
        fire.TriggerId.Should().Be(trigger.Id);
        fire.OccurredAtUtc.Should().Be(ClockSeed.Noon.AddMinutes(5));
    }

    [Fact]
    public async Task A_schedule_that_falls_due_while_its_replica_stops_is_left_to_the_next_one()
    {
        await ClockSeed.CronAsync(db, "5 12 * * *");
        await StartSilosAsync();
        var holder = await HolderAsync();
        holder.Main.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        time.Advance(TimeSpan.FromMinutes(6));
        await TickedAsync();
        fired.Should().BeEmpty("a stopping replica starts no runs");

        await cluster.StopAsync(holder);
        await cluster.EnsureRunningAsync<IAutomationClock>();
        await Spin.UntilAsync(() => !fired.IsEmpty, Generous, "no silo started the automation");
        fired.Should().ContainSingle().Which.Silo.Should().NotBe(holder.Name);
    }

    [Fact]
    public async Task A_schedule_waits_for_the_plugins_after_a_start()
    {
        plugins.AreReady = false;
        var trigger = await ClockSeed.CronAsync(db, "0 12 * * *");
        await StartSilosAsync();
        await TickedAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        await TickedAsync();
        fired.Should().BeEmpty("a plugin is not ready yet");

        plugins.AreReady = true;

        await Spin.UntilAsync(() => !fired.IsEmpty, Generous, "the schedule was not caught up");
        fired.Should().ContainSingle().Which.Fire.TriggerId.Should().Be(trigger.Id);
    }

    [Fact]
    public async Task A_schedule_waits_for_the_adapters_when_every_replica_has_just_started()
    {
        plugins.AreAdaptersConnected = false;
        await ClockSeed.CronAsync(db, "0 12 * * *");
        await StartSilosAsync();
        await TickedAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        await TickedAsync();
        fired.Should().BeEmpty("an adapter is not connected yet");

        plugins.AreAdaptersConnected = true;

        await Spin.UntilAsync(() => !fired.IsEmpty, Generous, "the schedule was not caught up");
    }

    [Fact]
    public async Task A_schedule_does_not_wait_for_the_adapters_when_the_replicas_have_run_for_a_while()
    {
        plugins.AreAdaptersConnected = false;
        await ClockSeed.CronAsync(db, "0 12 * * *");
        time.SetUtcNow(NoonLongAfterTheSilosStart());

        await StartSilosAsync();

        await Spin.UntilAsync(() => !fired.IsEmpty, Generous, "the clock waits for the adapters");
    }

    [Fact]
    public async Task A_clock_that_moved_waits_for_the_adapters_only_until_a_replica_has_run_for_two_minutes()
    {
        plugins.AreAdaptersConnected = false;
        await ClockSeed.CronAsync(db, "* * * * *");
        time.SetUtcNow(TimeProvider.System.GetUtcNow().AddSeconds(90));
        await StartSilosAsync();
        await TickedAsync();
        fired.Should().BeEmpty("every replica has just started");

        time.Advance(AutomationClockGrain.LongestWaitForPlugins - TimeSpan.FromSeconds(10));

        await Spin.UntilAsync(() => !fired.IsEmpty, Generous, "the clock counts the two minutes from its own start");
    }

    [Fact]
    public async Task A_plugin_that_never_runs_holds_the_schedules_up_for_two_minutes_at_most()
    {
        plugins.AreReady = false;
        await ClockSeed.CronAsync(db, "0 12 * * *");
        await StartSilosAsync();
        await TickedAsync();

        time.Advance(AutomationClockGrain.LongestWaitForPlugins);

        await Spin.UntilAsync(() => !fired.IsEmpty, Generous, "the schedule was not caught up");
    }

    [Fact]
    public async Task A_changed_automation_is_read_at_once()
    {
        await StartSilosAsync();
        await TickedAsync();
        var trigger = await ClockSeed.CronAsync(db, "0 12 * * *");

        automations.Change();

        await Spin.UntilAsync(() => !fired.IsEmpty, Generous, "the changed automation was not read");
        fired.Should().ContainSingle().Which.Fire.TriggerId.Should().Be(trigger.Id);
    }

    [Fact]
    public async Task Helpers_with_a_dependency_are_evaluated_at_the_start_and_when_a_replica_leaves()
    {
        await StartSilosAsync();
        await TickedAsync();
        evaluated.Should().BeEmpty("the configuration is not loaded yet");
        var dependent = Guid.NewGuid();
        devices.Publish(DeviceState.Load([]));
        helpers.Publish(HelperState.Load(
            [new HelperRow(dependent, "status", null), new HelperRow(Guid.NewGuid(), "alone", null)],
            [(dependent, "device:Lamp:Light:state")]));
        await Spin.UntilAsync(() => evaluated.Count == 1, Generous, "the start did not evaluate the helper");
        var holder = await HolderAsync();
        var leaving = cluster.Silos.First(silo => silo != holder);

        await cluster.StopAsync(leaving);

        await Spin.UntilAsync(() => evaluated.Count == 2, Generous, "the replica that left did not evaluate the helper again");
        evaluated.Should().AllBeEquivalentTo(dependent);
    }

    [Fact]
    public async Task The_runs_waiting_on_any_helper_are_asked_at_the_start_and_when_a_replica_leaves()
    {
        await StartSilosAsync();
        await TickedAsync();
        askedForWaitingRuns.Should().BeEmpty("the configuration is not loaded yet");
        Guid[] all = [Guid.NewGuid(), Guid.NewGuid()];
        devices.Publish(DeviceState.Load([]));
        helpers.Publish(HelperState.Load(
            [new HelperRow(all[0], "status", null), new HelperRow(all[1], "alone", null)],
            [(all[0], "device:Lamp:Light:state")]));
        await Spin.UntilAsync(() => askedForWaitingRuns.Count == 1, Generous, "the start did not ask the waiting runs");
        var holder = await HolderAsync();

        await cluster.StopAsync(cluster.Silos.First(silo => silo != holder));

        await Spin.UntilAsync(() => askedForWaitingRuns.Count == 2, Generous, "the replica that left did not ask the waiting runs");
        askedForWaitingRuns.Should().AllSatisfy(asked => asked.Should().BeEquivalentTo(all));
    }

    [Fact]
    public async Task Helpers_that_were_not_reached_are_asked_again()
    {
        reachesHelpers = false;
        PublishHelper();
        await cluster.AddSiloAsync();
        await Spin.UntilAsync(() => !evaluated.IsEmpty, Generous, "the start did not ask for the helper");
        var asked = evaluated.Count;
        reachesHelpers = true;

        await Spin.UntilAsync(() => evaluated.Count > asked, Generous, "the helper was not asked for again");
    }

    [Fact]
    public async Task Helpers_are_not_asked_for_before_their_replica_has_started()
    {
        PublishHelper();
        var askedBeforeStart = -1;

        await cluster.AddSiloAsync(new SiloSetup
        {
            Services = services =>
            {
                Compose(services);
                services.AddSingleton<IHostedService>(provider => new StartStep(async () =>
                {
                    var starting = provider.GetRequiredService<IBackendCluster>().Grains.GetGrain<IAutomationClock>(0);
                    await Spin.UntilAsync(
                        async () => (await starting.Report()).Any(work => work.Name == AutomationClockGrain.StaleHelpers && work.LastSuccess is not null),
                        Generous,
                        "the clock did not tick");
                    askedBeforeStart = evaluated.Count;
                }));
            },
        });

        askedBeforeStart.Should().Be(0);
        await Spin.UntilAsync(() => !evaluated.IsEmpty, Generous, "the start did not ask for the helper");
    }

    private void PublishHelper()
    {
        var dependent = Guid.NewGuid();
        devices.Publish(DeviceState.Load([]));
        helpers.Publish(HelperState.Load([new HelperRow(dependent, "status", null)], [(dependent, "device:Lamp:Light:state")]));
    }

    private void Compose(IServiceCollection services)
    {
        var connectionString = db.Database.GetConnectionString()!;
        var home = HomeConfigs.Provider(new HomeConfig("Home", 52.23, 21.01, 100, "UTC", null, null));
        var requests = Substitute.For<IHelperEvaluationRequests>();
        requests.RequestAsync(Arg.Any<Guid>()).Returns(call =>
        {
            evaluated.Enqueue(call.Arg<Guid>());
            return reachesHelpers;
        });
        var openAlerts = Substitute.For<IOpenAlertReader>();
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);

        services.AddSingleton<TimeProvider>(time);
        services.AddDbContext<ReeveDbContext>(options => options.UseNpgsql(connectionString).UseTimescaleDb());
        services.AddTriggerMarks();
        services.AddSingleton<IAutomationFires>(provider => new RecordedFires(provider.GetRequiredService<BackendSiloName>().Format(), fired));
        services.AddSingleton(home);
        services.AddSingleton<IConfigView<AutomationState>>(automations);
        services.AddSingleton(requests);
        services.AddSingleton<IConfigView<HelperState>>(helpers);
        services.AddSingleton(waitingRuns);
        services.AddSingleton(new HelperGraphs(
            helpers, devices, requests, NullLogger<HelperGraphs>.Instance));
        services.AddSingleton(Options.Create(new HelpersOptions { TimeTickIntervalSeconds = 0 }));
        services.AddSingleton(new TriggerArmAlerts(
            Substitute.For<ITriggerArmAlertFacts>(), Substitute.For<IAlertRegistry>(), openAlerts, Substitute.For<ISystemClock>(),
            NullLogger<TriggerArmAlerts>.Instance));
        services.AddSingleton(Substitute.For<IAlertRegistry>());
        services.AddSingleton<IEnabledPlugins>(plugins);
        services.AddAutomationClock();
    }

    private async Task StartSilosAsync()
    {
        for (var index = 0; index < 3; index++)
        {
            await cluster.AddSiloAsync();
        }
    }

    private async Task<ClusterSilo> HolderAsync()
    {
        await TickedAsync();
        var grains = cluster.Silos[0].Grains;
        var address = await grains.GetGrain<IManagementGrain>(0).GetActivationAddress(Clock());
        return cluster.Silos.Single(silo => silo.Address.Equals(address));
    }

    // The start of a silo is read from the real clock.
    private static DateTimeOffset NoonLongAfterTheSilosStart() =>
        new(TimeProvider.System.GetUtcNow().UtcDateTime.Date.AddDays(2).AddHours(12), TimeSpan.Zero);

    private Task TickedAsync()
    {
        var now = time.GetUtcNow();
        return Spin.UntilAsync(
            async () => (await Clock().Report()).Any(work => work.Name == AutomationClockGrain.Schedules && work.LastSuccess >= now),
            Generous,
            "the clock did not tick");
    }

    private IAutomationClock Clock() => cluster.Silos[0].Grains.GetGrain<IAutomationClock>(0);

    private sealed class RecordedFires(string silo, ConcurrentQueue<(string Silo, AutomationFire Fire)> fired) : IAutomationFires
    {
        public void Enqueue(AutomationFire fire) => throw new NotSupportedException();

        public Task<AutomationFireResult> FireAsync(AutomationFire fire, CancellationToken cancellationToken)
        {
            fired.Enqueue((silo, fire));
            return Task.FromResult(AutomationFireResult.Started);
        }
    }

    private sealed class StartStep(Func<Task> step) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => step();

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class SwitchedPlugins : IEnabledPlugins
    {
        public bool AreReady { get; set; } = true;

        public bool AreAdaptersConnected { get; set; } = true;

        public Task<bool> AreReadyAsync(bool withAdapters, CancellationToken cancellationToken) =>
            Task.FromResult(AreReady && (!withAdapters || AreAdaptersConnected));
    }

    private sealed class ChangeableAutomations : IConfigView<AutomationState>
    {
        public event Action? Changed;

        public AutomationState? TryGet() => null;

        public void Change() => Changed?.Invoke();
    }
}
