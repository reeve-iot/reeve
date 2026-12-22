using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class MaintenanceGrainTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    private readonly StepJournal journal = new();
    private readonly IOpenAlertReader openAlerts = Substitute.For<IOpenAlertReader>();
    private readonly IAlertRegistry alerts = Substitute.For<IAlertRegistry>();

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        openAlerts.ListOpenAsync(default!, default).ReturnsForAnyArgs([
            new OpenAlertRef("removed", MaintenanceStepAlert.KindCode, new Dictionary<string, string> { ["step"] = "a-step-of-an-older-build" }, null),
            new OpenAlertRef("kept", MaintenanceStepAlert.KindCode, new Dictionary<string, string> { ["step"] = "failing" }, null),
        ]);
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup(ConfigureMain, BackendSilo.GrainAssemblies));
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task Every_step_runs_by_itself_and_a_failing_one_does_not_stop_the_others()
    {
        var grain = Maintenance(cluster.Silos[0]);
        await grain.EnsureRunning();

        await Spin.UntilAsync(
            async () => (await grain.GetStatusAsync()) is [{ Name: "failing", LastError: "no space left" }, _, { Name: "tidy", LastSuccess: not null }],
            Generous,
            "the steps did not run by themselves");
    }

    [Fact]
    public async Task A_press_answers_with_the_result_of_its_run_from_any_replica()
    {
        (await Maintenance(cluster.Silos[0]).RunNowAsync("tidy")).Should().Be(new StepRun.Completed("tidied"));
        (await Maintenance(cluster.Silos[1]).RunNowAsync("failing")).Should().Be(new StepRun.Failed("no space left"));
        (await Maintenance(cluster.Silos[1]).RunNowAsync("nothing")).Should().Be(new StepRun.UnknownStep());
        await Maintenance(cluster.Silos[1]).Awaiting(grain => grain.StartNowAsync("nothing")).Should().ThrowAsync<ArgumentException>();
        journal.Silos.Distinct().Should().ContainSingle("the home has one maintenance grain");
    }

    [Fact]
    public async Task A_slow_step_delays_neither_another_step_nor_the_status()
    {
        var grain = Maintenance(cluster.Silos[0]);
        await grain.StartNowAsync("slow");
        await journal.SlowStarted.WaitAsync(Generous);

        (await grain.RunNowAsync("tidy")).Should().BeOfType<StepRun.Completed>();
        (await grain.GetStatusAsync()).Single(status => status.Name == "slow").Running.Should().BeTrue();
    }

    [Fact]
    public async Task The_stop_of_the_process_cancels_a_running_step()
    {
        var grain = Maintenance(cluster.Silos[0]);
        await grain.StartNowAsync("slow");
        var owner = await journal.SlowStarted.WaitAsync(Generous);

        await cluster.Silos.Single(silo => silo.Name == owner).Main.GetRequiredService<StoppableLifetime>().StopAsync();

        await journal.SlowCancelled.WaitAsync(Generous);
    }

    [Fact]
    public async Task The_steps_go_on_at_another_replica_when_theirs_is_gone()
    {
        await Maintenance(cluster.Silos[0]).RunNowAsync("tidy");
        var owner = journal.Silos.First();
        await cluster.StopUngracefullyAsync(cluster.Silos.Single(silo => silo.Name == owner));

        var survivor = cluster.Silos.Single();
        await Spin.UntilAsync(
            async () =>
            {
                try
                {
                    await Maintenance(survivor).RunNowAsync("tidy");
                    return journal.Silos.Contains(survivor.Name);
                }
                catch (Exception)
                {
                    return false;
                }
            },
            Generous,
            "the steps did not move to the other replica");
    }

    [Fact]
    public async Task The_alert_of_a_step_that_no_longer_exists_is_cleared()
    {
        var grain = Maintenance(cluster.Silos[0]);
        await grain.EnsureRunning();

        await Spin.UntilAsync(
            () => Task.FromResult(alerts.ReceivedCalls().Any(call => Equals(call.GetArguments()[0], "removed"))),
            Generous,
            "the alert of the removed step was not cleared");
        alerts.ReceivedCalls().Should().NotContain(call => Equals(call.GetArguments()[0], "kept"));
    }

    private static IMaintenanceGrain Maintenance(ClusterSilo silo) => silo.Grains.GetGrain<IMaintenanceGrain>(0);

    private void ConfigureMain(IServiceCollection services, string silo)
    {
        services.AddSingleton(journal);
        services.AddSingleton(new SiloLabel(silo));
        services.AddSingleton(alerts);
        services.AddSingleton(openAlerts);
        services.AddScoped<MaintenanceStepAlert>();
        services.AddSingleton<StoppableLifetime>();
        services.AddSingleton<IHostApplicationLifetime>(provider => provider.GetRequiredService<StoppableLifetime>());
        services.AddMaintenanceStep<TidyStep>("tidy", TimeSpan.FromHours(1));
        services.AddMaintenanceStep<FailingStep>("failing", TimeSpan.FromHours(1));
        services.AddMaintenanceStep<SlowStep>("slow", TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
    }

    private sealed record SiloLabel(string Name);

    private sealed class StepJournal
    {
        private readonly TaskCompletionSource<string> slowStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource slowCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> silos = [];

        public Task<string> SlowStarted => slowStarted.Task;

        public Task SlowCancelled => slowCancelled.Task;

        public IReadOnlyList<string> Silos
        {
            get
            {
                lock (silos)
                {
                    return [.. silos];
                }
            }
        }

        public void Ran(string silo)
        {
            lock (silos)
            {
                silos.Add(silo);
            }
        }

        public void StartedSlow(string silo) => slowStarted.TrySetResult(silo);

        public void CancelledSlow() => slowCancelled.TrySetResult();
    }

    private sealed class TidyStep(StepJournal journal, SiloLabel silo) : IMaintenanceStep
    {
        public Task<StepOutcome> RunAsync(CancellationToken stop)
        {
            journal.Ran(silo.Name);
            return Task.FromResult<StepOutcome>(new StepOutcome.Done("tidied"));
        }
    }

    private sealed class FailingStep : IMaintenanceStep
    {
        public Task<StepOutcome> RunAsync(CancellationToken stop) => throw new InvalidOperationException("no space left");
    }

    private sealed class SlowStep(StepJournal journal, SiloLabel silo) : IMaintenanceStep
    {
        public async Task<StepOutcome> RunAsync(CancellationToken stop)
        {
            journal.StartedSlow(silo.Name);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stop);
            }
            catch (OperationCanceledException)
            {
                journal.CancelledSlow();
                throw;
            }

            return new StepOutcome.Done();
        }
    }

    private sealed class StoppableLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public Task StopAsync() => stopping.CancelAsync();

        public void StopApplication() => stopping.Cancel();

        public void Dispose() => stopping.Dispose();
    }
}
