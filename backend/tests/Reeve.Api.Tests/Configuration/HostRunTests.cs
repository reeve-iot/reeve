using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Api.Configuration;

namespace Reeve.Api.Tests.Configuration;

public sealed class HostRunTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_background_service_failing_after_start_stops_the_host_without_a_boot_failure()
    {
        var host = BuildHost(services => services.AddHostedService<FailsAfterStart>());

        var run = () => HostRun.RunAsync(host).WaitAsync(Timeout);

        await run.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_background_service_failure_rethrown_by_the_host_stop_is_returned_not_thrown()
    {
        var host = new RethrowsBackgroundServiceFaults(BuildHost(services => services.AddHostedService<FailsAfterStart>()));

        var fault = await HostRun.RunAsync(host).WaitAsync(Timeout);

        fault.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be(FailsAfterStart.Message);
        host.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_host_that_fails_to_start_throws()
    {
        var host = BuildHost(services => services.AddHostedService<FailsToStart>());

        var run = () => HostRun.RunAsync(host).WaitAsync(Timeout);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage(FailsToStart.Message);
    }

    private static IHost BuildHost(Action<IServiceCollection> configure)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        configure(builder.Services);
        return builder.Build();
    }

    private sealed class FailsAfterStart(IHostApplicationLifetime lifetime) : BackgroundService
    {
        public const string Message = "failed after start";

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            {
                await started.Task.WaitAsync(stoppingToken);
            }
            throw new InvalidOperationException(Message);
        }
    }

    private sealed class FailsToStart : IHostedService
    {
        public const string Message = "failed to start";

        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException(Message);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RethrowsBackgroundServiceFaults(IHost inner) : IHost
    {
        public bool Disposed { get; private set; }

        public IServiceProvider Services => inner.Services;

        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            await inner.StopAsync(cancellationToken);
            var fault = inner.Services.GetServices<IHostedService>().OfType<BackgroundService>()
                .Select(service => service.ExecuteTask?.Exception?.InnerException)
                .FirstOrDefault(exception => exception is not null);
            if (fault is not null)
            {
                throw fault;
            }
        }

        public void Dispose()
        {
            Disposed = true;
            inner.Dispose();
        }
    }
}
