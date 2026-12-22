using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginTypeRefresherTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly SignallingView types = new();
    private readonly FakePluginConfigView config = new();
    private readonly FakeTimeProvider time = new();

    private sealed class SignallingView : IPluginTypeView
    {
        public SemaphoreSlim Refreshed { get; } = new(0);

        public Exception? Fault { get; set; }

        public Task RefreshAsync(CancellationToken cancellationToken)
        {
            Refreshed.Release();
            return Fault is { } fault ? Task.FromException(fault) : Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_change_of_the_configuration_refreshes_the_types_also_after_a_refresh_that_failed()
    {
        using var refresher = new PluginTypeRefresher(types, config, time, NullLogger<PluginTypeRefresher>.Instance);
        await refresher.StartAsync(CancellationToken.None);
        types.Fault = new InvalidOperationException("database unreachable");

        config.Publish();
        (await types.Refreshed.WaitAsync(Bound)).Should().BeTrue();
        config.Publish();
        (await types.Refreshed.WaitAsync(Bound)).Should().BeTrue();

        await refresher.StopAsync(CancellationToken.None);
    }
}
