using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.IntegrationTests;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginHostedServiceCancellationTests
{
    [Fact]
    public async Task Stopping_during_a_boot_start_does_not_log_error_or_warning()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = await StartAsync((_, token) =>
        {
            started.TrySetResult();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            throw new OperationCanceledException(token);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await host.Service.StopAsync(CancellationToken.None);

        host.Logger.Entries.Where(entry => entry.Level is LogLevel.Error or LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancellation_the_host_did_not_ask_for_still_logs_error()
    {
        var host = await StartAsync((_, _) => throw new OperationCanceledException());
        await host.Startup.WaitSettledAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        host.Logger.Entries.Count(entry => entry.Level == LogLevel.Error).Should().Be(1);
    }

    [Fact]
    public async Task Ordinary_start_failure_still_logs_error()
    {
        var host = await StartAsync((_, _) => throw new InvalidOperationException());
        await host.Startup.WaitSettledAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        host.Logger.Entries.Count(entry => entry.Level == LogLevel.Error).Should().Be(1);
    }

    [Fact]
    public async Task A_boot_start_that_tried_every_enabled_instance_settles_the_plugin_start_even_when_one_failed()
    {
        var host = await StartAsync((_, _) => throw new InvalidOperationException());

        await host.Startup.WaitSettledAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        host.Startup.IsSettled.Should().BeTrue();
    }

    [Fact]
    public async Task A_boot_start_that_is_stopped_part_way_does_not_settle_the_plugin_start()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = await StartAsync((_, token) =>
        {
            started.TrySetResult();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            throw new OperationCanceledException(token);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await host.Service.StopAsync(CancellationToken.None);

        host.Startup.IsSettled.Should().BeFalse();
    }

    private sealed record Hosted(PluginHostedService Service, RecordingLogger<PluginHostedService> Logger, PluginStartupState Startup);

    private static async Task<Hosted> StartAsync(Action<Guid, CancellationToken> start)
    {
        var startup = new PluginStartupState();
        var db = TestDbContextFactory.Create($"plugin-host-cancel-{Guid.NewGuid():N}");
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "test.plugin", "Test", true, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ =>
        {
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(db);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            return scope;
        });
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.StartInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                start(instanceId, call.Arg<CancellationToken>());
                return Task.CompletedTask;
            });

        var logger = new RecordingLogger<PluginHostedService>();
        var service = new PluginHostedService(
            instanceManager, new TablePluginInstanceRowStore(scopes), startup, new ServingReplicaPhase(), logger);

        await service.StartAsync(CancellationToken.None);
        return new Hosted(service, logger, startup);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add(new LogEntry(logLevel));

        public sealed record LogEntry(LogLevel Level);
    }
}
