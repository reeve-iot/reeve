using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Api.Configuration;

namespace Reeve.Api.Tests.Configuration;

public sealed class HostRunTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly StringWriter error = new();

    [Fact]
    public async Task A_background_service_failing_after_the_start_is_a_fault()
    {
        var host = BuildHost(services => services.AddHostedService<FailsAfterStart>());

        var run = () => HostRun.RunAsync(host, error).WaitAsync(Timeout);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage(FailsAfterStart.Message);
        error.ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_that_fails_to_start_throws()
    {
        var host = BuildHost(services => services.AddHostedService<FailsToStart>());

        var run = () => HostRun.RunAsync(host, error).WaitAsync(Timeout);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage(FailsToStart.Message);
    }

    [Fact]
    public async Task A_requested_stop_ends_without_a_fault()
    {
        var host = BuildHost(services => services.AddHostedService<StopsTheHost>());

        await HostRun.RunAsync(host, error).WaitAsync(Timeout);

        error.ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task A_service_failing_to_stop_is_named_and_leaves_a_requested_stop_a_stop()
    {
        var host = BuildHost(services => services.AddHostedService<FailsToStop>().AddHostedService<StopsTheHost>());

        await HostRun.RunAsync(host, error).WaitAsync(Timeout);

        error.ToString().Should().Be($"[stop] InvalidOperationException: {FailsToStop.Message}{Environment.NewLine}");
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

    private sealed class FailsToStop : IHostedService
    {
        public const string Message = "failed to stop";

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => throw new InvalidOperationException(Message);
    }

    private sealed class StopsTheHost(IHostApplicationLifetime lifetime) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            lifetime.ApplicationStarted.Register(lifetime.StopApplication);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
