using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadDefaultedPortsLoggerTests
{
    private static readonly Type[] EveryDefaultedPort =
    [
        typeof(IWorkloadClock),
        typeof(IWorkloadLockProvider),
        typeof(IWorkloadLeaderElection),
        typeof(IWorkloadAuditSink),
    ];

    [Fact]
    public async Task Missing_cluster_ports_warn_about_the_lock_provider_and_the_election()
    {
        var warnings = (await Boot(EveryDefaultedPort)).Messages(LogLevel.Warning);

        warnings.Should().HaveCount(2);

        warnings.Should().ContainSingle(m => m.Contains(nameof(IWorkloadLockProvider), StringComparison.Ordinal))
            .Which.Should().Contain("register Reeve's own");
        warnings.Should().ContainSingle(m => m.Contains(nameof(IWorkloadLeaderElection), StringComparison.Ordinal))
            .Which.Should().Contain("register Reeve's own");
        warnings.Should().NotContain(m => m.Contains(nameof(IWorkloadClock), StringComparison.Ordinal));
        warnings.Should().NotContain(m => m.Contains(nameof(IWorkloadAuditSink), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_port_left_on_a_library_default_is_named_at_Information()
    {
        var log = await Boot(EveryDefaultedPort);
        var named = log.Messages(LogLevel.Information);

        named.Should().HaveCount(EveryDefaultedPort.Length);
        foreach (var port in EveryDefaultedPort)
        {
            named.Should().ContainSingle(
                m => m.Contains(port.Name, StringComparison.Ordinal),
                "{0} is answered by the library and the boot should say so", port.Name);
        }

        named.Should().NotBeEmpty().And.OnlyContain(m => m.Contains("library", StringComparison.Ordinal));
        named.Should().NotBeEmpty().And.OnlyContain(m => m.Contains("override", StringComparison.Ordinal));
        log.Entries.Should().NotContain(
            entry => entry.Message.Contains("supplies no implementation", StringComparison.Ordinal),
            "a port the library answers on purpose is an arrangement, and naming it a gap is what trains "
            + "an operator to skim the line");
    }

    [Fact]
    public async Task A_port_the_host_overrode_is_named_at_neither_level()
    {
        var log = new CapturingLogger();
        var report = new WorkloadDefaultedPortsReport
        {
            Defaulted = [typeof(IWorkloadClock), typeof(IWorkloadLockProvider)],
            OnLibraryDefaults = [typeof(IWorkloadClock)],
        };

        await new WorkloadDefaultedPortsLogger(report, log)
            .StartAsync(CancellationToken.None);

        log.Entries.Should().NotContain(entry => entry.Message.Contains(nameof(IWorkloadLockProvider), StringComparison.Ordinal));
        log.Entries.Should().ContainSingle()
            .Which.Level.Should().Be(LogLevel.Information);
    }

    [Fact]
    public async Task A_host_that_overrides_everything_logs_nothing()
    {
        var log = await Boot([]);

        log.Entries.Should().BeEmpty();
    }

    private static async Task<CapturingLogger> Boot(Type[] onLibraryDefaults)
    {
        var log = new CapturingLogger();
        var report = new WorkloadDefaultedPortsReport
        {
            Defaulted = onLibraryDefaults,
            OnLibraryDefaults = onLibraryDefaults,
        };

        await new WorkloadDefaultedPortsLogger(report, log)
            .StartAsync(CancellationToken.None);

        return log;
    }

    private sealed class CapturingLogger : ILogger<WorkloadDefaultedPortsLogger>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IReadOnlyList<string> Messages(LogLevel level)
            => Entries.Where(entry => entry.Level == level).Select(entry => entry.Message).ToList();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
