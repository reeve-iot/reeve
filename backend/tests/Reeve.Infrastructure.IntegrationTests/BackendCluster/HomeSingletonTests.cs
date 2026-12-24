using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Orleans;
using Orleans.Hosting;
using Orleans.Reminders;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class HomeSingletonTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    private readonly HomeSingletonRecorder recorder = new();
    private readonly FakeTimeProvider applicationTime = new(DateTimeOffset.UtcNow);

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(3, new SiloSetup
        {
            Services = services =>
            {
                services.AddSingleton<TimeProvider>(applicationTime);
                services.AddSingleton(recorder);
                services.AddBackendSiloService<HomeSingletonRecorder>();
                services.AddHomeSingleton<IHomeSingletonProbeGrain>();
            },
            Silo = RemindOnApplicationTime,
        });

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task A_registered_singleton_runs_on_exactly_one_of_three_silos()
    {
        var running = await RunningAsync();

        var answers = await Task.WhenAll(cluster.Silos.Select(silo => Singleton(silo).WhereAsync()));

        answers.Should().HaveCount(3).And.AllBeEquivalentTo(running);
        recorder.Activations.Should().ContainSingle();
    }

    [Fact]
    public async Task After_a_graceful_stop_of_its_silo_a_singleton_has_ended_its_work_and_runs_on_another_one_by_its_reminder()
    {
        var before = await RunningAsync();
        var silo = SiloOf(before);

        await cluster.StopAsync(silo);

        recorder.StepsOf(before).TakeLast(2).Should().Equal(HomeSingletonStep.EndlessEnded, HomeSingletonStep.Stopping);
        var after = await RunningAsync(except: before);
        after.Silo.Should().NotBe(before.Silo);
    }

    [Fact]
    public async Task After_the_death_of_its_silo_a_singleton_runs_on_another_one_by_its_reminder()
    {
        var before = await RunningAsync();
        var silo = SiloOf(before);

        await cluster.KillAsync(silo);

        var after = await RunningAsync(except: before);
        after.Silo.Should().NotBe(before.Silo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_singleton_moves_to_the_last_silo_by_its_reminder_although_the_leaving_one_still_answers(bool graceful)
    {
        var before = await RunningAsync();
        var holder = SiloOf(before);
        await cluster.StopAsync(cluster.Silos.First(silo => silo != holder));

        await (graceful ? cluster.StopAsync(holder) : cluster.KillAsync(holder));

        var after = await RunningAsync(except: before);
        after.Silo.Should().Be(cluster.Silos.Single().Name);
    }

    [Fact]
    public async Task A_failing_piece_of_work_is_reported_and_runs_again()
    {
        const string fault = "the bridge does not answer";
        var running = await RunningAsync();
        var singleton = Singleton(cluster.Silos.First(silo => silo.Name != running.Silo));
        var succeeded = applicationTime.GetUtcNow();
        await Spin.UntilAsync(async () => (await QuickAsync(singleton)).LastSuccess == succeeded, Generous);

        recorder.Fault = fault;

        await Spin.UntilAsync(async () => (await QuickAsync(singleton)).LastError is not null, Generous);
        (await QuickAsync(singleton)).Should().Be(new HomeSingletonWork(HomeSingletonProbeGrain.Quick, succeeded, fault));

        applicationTime.Advance(TimeSpan.FromMinutes(1));
        recorder.Fault = null;

        await Spin.UntilAsync(async () => (await QuickAsync(singleton)).LastError is null, Generous);
        (await QuickAsync(singleton)).Should().Be(new HomeSingletonWork(HomeSingletonProbeGrain.Quick, applicationTime.GetUtcNow(), null));
        recorder.Activations.Should().ContainSingle();
    }

    [Fact]
    public async Task A_piece_of_work_that_does_not_end_never_overlaps_with_itself_and_holds_up_neither_calls_nor_other_work()
    {
        var running = await RunningAsync();
        await Spin.UntilAsync(() => recorder.Count(running, HomeSingletonStep.EndlessBegan) == 1, Generous);
        var before = recorder.Count(running, HomeSingletonStep.Quick);

        await Singleton(cluster.Silos[0]).EnsureRunning();
        await Spin.UntilAsync(() => recorder.Count(running, HomeSingletonStep.Quick) >= before + 5, Generous);

        recorder.Count(running, HomeSingletonStep.EndlessBegan).Should().Be(1);
        (await Singleton(cluster.Silos[0]).Report()).Should().ContainEquivalentOf(new HomeSingletonWork(HomeSingletonProbeGrain.Endless, null, null));
    }

    [Fact]
    public async Task Ensuring_that_a_singleton_runs_restores_its_deleted_reminder()
    {
        await RunningAsync();
        await Spin.UntilAsync(async () =>
        {
            await DeleteRemindersAsync();
            return await cluster.StoredReminderCountAsync("alive") == 0;
        });

        await Singleton(cluster.Silos[0]).EnsureRunning();

        (await cluster.StoredReminderCountAsync("alive")).Should().Be(1);
    }

    [Fact]
    public async Task A_singleton_is_never_collected_as_idle()
    {
        var running = await RunningAsync();
        var silo = cluster.Silos[0];
        var ordinary = silo.Grains.GetGrain<ILocalProbeGrain>("ordinary");
        var collected = await ordinary.WhereAsync();

        await silo.Grains.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero);

        (await ordinary.WhereAsync()).Should().NotBe(collected);
        (await Singleton(silo).WhereAsync()).Should().Be(running);
    }

    private void RemindOnApplicationTime(ISiloBuilder silo)
    {
        silo.Services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, applicationTime);
        silo.Configure<ReminderOptions>(options => options.ReminderLoadingWindow = TimeSpan.FromDays(366));
    }

    private static IHomeSingletonProbeGrain Singleton(ClusterSilo silo) => silo.Grains.GetGrain<IHomeSingletonProbeGrain>(0);

    private static async Task<HomeSingletonWork> QuickAsync(IHomeSingletonProbeGrain singleton) =>
        (await singleton.Report()).Single(work => work.Name == HomeSingletonProbeGrain.Quick);

    private async Task<LocalProbeAnswer> RunningAsync(LocalProbeAnswer? except = null)
    {
        LocalProbeAnswer? running = null;
        await Spin.UntilAsync(
            () =>
            {
                applicationTime.Advance(HomeSingletonStarter.RetryDelay);
                running = recorder.Activations.LastOrDefault(activation => activation != except);
                return running is not null
                    && recorder.Count(running, HomeSingletonStep.Quick) > 0
                    && recorder.Count(running, HomeSingletonStep.EndlessBegan) > 0
                    && cluster.Silos.All(StarterHasEnded);
            },
            Generous,
            "no silo runs the singleton, or a starter has not ended");
        return running!;
    }

    private static bool StarterHasEnded(ClusterSilo silo) =>
        silo.Main.GetServices<IHostedService>().OfType<HomeSingletonStarter>().Single().ExecuteTask is { IsCompleted: true };

    private ClusterSilo SiloOf(LocalProbeAnswer activation) => cluster.Silos.Single(silo => silo.Name == activation.Silo);

    private async Task DeleteRemindersAsync()
    {
        await using var connection = new NpgsqlConnection(cluster.StoreConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("DELETE FROM orleansreminderstable WHERE remindername = 'alive'", connection);
        await command.ExecuteNonQueryAsync();
    }
}
