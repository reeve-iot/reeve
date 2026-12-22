using System.Collections.Concurrent;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Clock;

[Collection("InfrastructureIntegration")]
public sealed class AutomationClockClusterTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    private readonly FakeTimeProvider time = new(ClockSeed.Noon);
    private readonly ConcurrentQueue<(string Silo, AutomationFire Fire)> fired = new();
    private readonly ConcurrentQueue<Guid> evaluated = new();
    private readonly ChangeableAutomations automations = new();
    private readonly FakeGenerationStore generations = new();
    private readonly Dictionary<ClusterSilo, HomeSingletonStarter> starters = [];

    private ReeveDbContext db = null!;
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        db = await TestDbContextFactory.CreateAsync();
        cluster = await BackendTestCluster.StartAsync(0, new SiloSetup(Compose, [typeof(AutomationClockGrain).Assembly]));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var silo in starters.Keys.ToList())
        {
            await StopStarterAsync(silo);
        }

        await cluster.DisposeAsync();
        await db.DisposeAsync();
    }

    [Fact]
    public async Task A_schedule_that_falls_due_after_its_silo_stopped_starts_once_on_another_silo()
    {
        var trigger = await ClockSeed.CronAsync(db, "5 12 * * *");
        await StartSilosAsync();
        var holder = await HolderAsync();
        await StopStarterAsync(holder);
        await cluster.StopGracefullyAsync(holder);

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
        generations.Publish(
            (HelperReconciler.Type, HelperState.Load(
                [new HelperRow(dependent, "status", null), new HelperRow(Guid.NewGuid(), "alone", null)],
                [(dependent, "device:Lamp:Light:state")])),
            (DeviceReconciler.Type, DeviceState.Load([], 1, 0)));
        await Spin.UntilAsync(() => evaluated.Count == 1, Generous, "the start did not evaluate the helper");
        var holder = await HolderAsync();
        var leaving = cluster.Silos.First(silo => silo != holder);
        await StopStarterAsync(leaving);

        await cluster.StopGracefullyAsync(leaving);

        await Spin.UntilAsync(() => evaluated.Count == 2, Generous, "the replica that left did not evaluate the helper again");
        evaluated.Should().AllBeEquivalentTo(dependent);
    }

    private void Compose(IServiceCollection services, string silo)
    {
        var connectionString = db.Database.GetConnectionString()!;
        var home = new HomeConfigProvider();
        home.Install(new HomeConfig("Home", 52.23, 21.01, 100, "UTC", null, null));
        var queue = Substitute.For<IHelperEvaluationQueue>();
        queue.When(target => target.Enqueue(Arg.Any<HelperEvaluationRequest>()))
            .Do(call => evaluated.Enqueue(call.Arg<HelperEvaluationRequest>().HelperId));
        var openAlerts = Substitute.For<IOpenAlertReader>();
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);

        services.AddSingleton<TimeProvider>(time);
        services.AddDbContext<ReeveDbContext>(options => options.UseNpgsql(connectionString).UseTimescaleDb());
        services.AddTriggerMarks();
        services.AddSingleton<IAutomationFires>(new RecordedFires(silo, fired));
        services.AddSingleton(home);
        services.AddSingleton<IConfigView<AutomationState>>(automations);
        services.AddSingleton<IConfigActionRunner>(new InlineRunner());
        services.AddSingleton(queue);
        services.AddSingleton(new HelperGraphView(
            generations, new HelperGraphs(queue, Substitute.For<ISystemClock>(), NullLogger<HelperGraphs>.Instance)));
        services.AddSingleton(Options.Create(new HelpersOptions { TimeTickIntervalSeconds = 0 }));
        services.AddSingleton(new TriggerArmAlerts(
            Substitute.For<ITriggerArmAlertFacts>(), Substitute.For<IAlertRegistry>(), openAlerts, Substitute.For<ISystemClock>(),
            NullLogger<TriggerArmAlerts>.Instance));
        services.AddSingleton(Substitute.For<IAlertRegistry>());
        services.AddAutomationClock();
    }

    private async Task StartSilosAsync()
    {
        for (var index = 0; index < 3; index++)
        {
            await cluster.AddSiloAsync();
        }

        foreach (var silo in cluster.Silos)
        {
            var starter = ActivatorUtilities.CreateInstance<HomeSingletonStarter>(silo.Main, TimeProvider.System);
            starters.Add(silo, starter);
            await starter.StartAsync(CancellationToken.None);
        }
    }

    private async Task StopStarterAsync(ClusterSilo silo)
    {
        starters.Remove(silo, out var starter);
        await starter!.StopAsync(CancellationToken.None);
        starter.Dispose();
    }

    private async Task<ClusterSilo> HolderAsync()
    {
        await TickedAsync();
        var grains = cluster.Silos[0].Grains;
        var address = await grains.GetGrain<IManagementGrain>(0).GetActivationAddress(Clock());
        return cluster.Silos.Single(silo => silo.Address.Equals(address));
    }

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

    private sealed class ChangeableAutomations : IConfigView<AutomationState>
    {
        public event Action? Changed;

        public AutomationState? TryGet() => null;

        public void Change() => Changed?.Invoke();
    }

    private sealed class InlineRunner : IConfigActionRunner
    {
        public async Task<bool> TryRunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
        {
            await action(cancellationToken);
            return true;
        }
    }
}
