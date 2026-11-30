using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRetentionHoldTests
{
    private readonly IClusterMutexProvider _locks = Substitute.For<IClusterMutexProvider>();
    private readonly LevelLog<PluginRetentionHoldTests> _log = new();

    [Fact]
    public async Task A_provider_that_was_disposed_at_shutdown_ends_the_wait_without_a_warning()
    {
        _locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IClusterMutex?>(_ => throw new ObjectDisposedException("lock provider"));

        var act = () => PluginRetentionHold.AcquireAsync(
            _locks, "key", Stopwatch.StartNew(), TimeSpan.FromSeconds(30), _log, default);

        await act.Should().ThrowAsync<ObjectDisposedException>();
        _log.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
        await _locks.ReceivedWithAnyArgs(1).TryAcquireAsync(default!, default);
    }

    [Fact]
    public async Task A_provider_that_faults_is_retried_inside_the_budget_and_the_fault_is_reported()
    {
        var attempts = 0;
        _locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IClusterMutex?>(_ => ++attempts == 1
                ? throw new InvalidOperationException("provider unreachable")
                : Substitute.For<IClusterMutex>());

        var handle = await PluginRetentionHold.AcquireAsync(
            _locks, "key", Stopwatch.StartNew(), TimeSpan.FromSeconds(30), _log, default);

        handle.Should().NotBeNull();
        _log.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }
}
