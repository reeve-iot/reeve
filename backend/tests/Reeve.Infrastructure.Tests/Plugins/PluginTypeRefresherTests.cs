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

        public bool Unfinished { get; set; }

        public Task RefreshAsync(CancellationToken cancellationToken)
        {
            Refreshed.Release();
            return Fault is { } fault ? Task.FromException(fault) : Task.CompletedTask;
        }
    }

    [Fact]
    public async Task The_types_are_read_at_the_start_and_with_every_change_of_the_configuration()
    {
        using var refresher = new PluginTypeRefresher(types, config, time, NullLogger<PluginTypeRefresher>.Instance);
        await refresher.StartAsync(CancellationToken.None);
        (await types.Refreshed.WaitAsync(Bound)).Should().BeTrue();

        config.Publish();
        (await types.Refreshed.WaitAsync(Bound)).Should().BeTrue();

        await refresher.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refresh_that_failed_or_left_a_type_out_is_repeated_without_a_change(bool unreadable)
    {
        types.Fault = unreadable ? new InvalidOperationException("database unreachable") : null;
        types.Unfinished = !unreadable;
        using var refresher = new PluginTypeRefresher(types, config, time, NullLogger<PluginTypeRefresher>.Instance);
        await refresher.StartAsync(CancellationToken.None);
        (await types.Refreshed.WaitAsync(Bound)).Should().BeTrue();

        using var limit = new CancellationTokenSource(Bound);
        while (types.Refreshed.CurrentCount == 0)
        {
            time.Advance(PluginTypeRefresher.Pauses[0]);
            await Task.Delay(10, limit.Token);
        }

        await refresher.StopAsync(CancellationToken.None);
    }
}
