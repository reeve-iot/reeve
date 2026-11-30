using AwesomeAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class PluginRollFleetConfigurationTests
{
    private readonly IOwnershipCoordinationMode _coordination = Substitute.For<IOwnershipCoordinationMode>();
    private readonly CapturingLogger _logger = new();

    private PluginRollFleetConfiguration Create(int? fleetSize, bool clustered)
    {
        _coordination.IsClustered.Returns(clustered);
        return new PluginRollFleetConfiguration(
            Options.Create(new PluginRollOptions { FleetSize = fleetSize }), _coordination, _logger);
    }

    [Fact]
    public async Task A_clustered_host_without_a_fleet_size_warns_at_startup_and_reports_degraded()
    {
        var configuration = Create(null, clustered: true);

        await configuration.StartAsync(CancellationToken.None);
        var health = await configuration.CheckHealthAsync(new HealthCheckContext());

        _logger.Warnings.Should().ContainSingle().Which.Should().Contain("Workloads:PluginRoll:FleetSize");
        health.Status.Should().Be(HealthStatus.Degraded);
        health.Description.Should().Contain("Workloads:PluginRoll:FleetSize");
        configuration.TryRefuse(out var refusal).Should().BeTrue();
        refusal.Should().Contain("Workloads:PluginRoll:FleetSize").And.Contain("Nothing was changed");
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(null, false)]
    [InlineData(3, false)]
    public async Task A_host_whose_fleet_size_is_usable_is_quiet_healthy_and_not_refused(int? fleetSize, bool clustered)
    {
        var configuration = Create(fleetSize, clustered);

        await configuration.StartAsync(CancellationToken.None);
        var health = await configuration.CheckHealthAsync(new HealthCheckContext());

        _logger.Warnings.Should().BeEmpty();
        health.Status.Should().Be(HealthStatus.Healthy);
        configuration.TryRefuse(out _).Should().BeFalse();
    }

    private sealed class CapturingLogger : ILogger<PluginRollFleetConfiguration>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
