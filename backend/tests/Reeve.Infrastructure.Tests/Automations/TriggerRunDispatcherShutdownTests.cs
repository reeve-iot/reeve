using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerRunDispatcherShutdownTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task A_fire_after_stop_is_requested_but_before_the_triggers_stop_is_accepted_and_runs()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.Configure<TriggerRunOptions>(options => { });
        builder.Services.AddSingleton(new DomainMetrics(new UnsharedMeterFactory()));
        builder.Services.AddSingleton<TriggerRunDispatcher>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<TriggerRunDispatcher>());
        builder.Services.AddSingleton<LateFiringTriggerHost>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<LateFiringTriggerHost>());
        using var host = builder.Build();
        var dispatcher = host.Services.GetRequiredService<TriggerRunDispatcher>();
        var triggers = host.Services.GetRequiredService<LateFiringTriggerHost>();

        await host.StartAsync();
        var inFlight = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), async token =>
        {
            inFlight.TrySetResult(token);
            await Task.Delay(Timeout.Infinite, token);
        }).Should().BeTrue();
        triggers.InFlightToken = await inFlight.Task.WaitAsync(Patience);

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await host.WaitForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30));

        triggers.InFlightWasCancelledWhenTriggersStopped.Should().BeFalse(
            "a run is cancelled when the dispatcher stops, not when the host announces it is stopping");
        triggers.LateFireAccepted.Should().BeTrue("the trigger was still armed when it fired");
        triggers.LateFireRan.Should().BeTrue("an accepted fire runs");
    }

    private sealed class LateFiringTriggerHost(TriggerRunDispatcher dispatcher) : IHostedService
    {
        public CancellationToken InFlightToken { get; set; }

        public bool InFlightWasCancelledWhenTriggersStopped { get; private set; }

        public bool LateFireAccepted { get; private set; }

        public bool LateFireRan { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            InFlightWasCancelledWhenTriggersStopped = InFlightToken.IsCancellationRequested;

            var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LateFireAccepted = dispatcher.TryEnqueue(Guid.NewGuid(), Guid.NewGuid(), _ =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            });

            LateFireRan = await ran.Task.WaitAsync(Patience, TestContext.Current.CancellationToken).ContinueWith(
                done => done.IsCompletedSuccessfully, TaskScheduler.Default);
        }
    }

    private sealed class UnsharedMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options.Name, options.Version);

        public void Dispose()
        {
        }
    }
}
