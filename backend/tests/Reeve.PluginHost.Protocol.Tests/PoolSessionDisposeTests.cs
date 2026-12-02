using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolSessionDisposeTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Dispose_returns_after_the_drain_timeout_when_a_handler_never_ends()
    {
        var pair = new SessionPair();
        var entered = NewSignal();
        var release = NewSignal();
        pair.A.Handle("stuck", async (_, payload, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return payload;
        });
        await pair.StartAsync();
        _ = pair.B.CallAsync("stuck", Json("null")).ContinueWith(task => task.Exception, TaskScheduler.Default);
        await entered.Task.WaitAsync(HangGuard);

        var dispose = pair.A.DisposeAsync().AsTask();

        dispose.IsCompleted.Should().BeFalse();
        pair.TimeA.Advance(TimeSpan.FromSeconds(5));
        await dispose.WaitAsync(HangGuard);
        release.SetResult();
        var teardown = pair.DisposeAsync().AsTask();
        while (!teardown.IsCompleted)
        {
            pair.TimeA.Advance(TimeSpan.FromSeconds(5));
            await Task.Yield();
        }

        await teardown;
    }

    [Fact]
    public async Task Dispose_returns_at_once_when_handlers_end_on_cancellation()
    {
        await using var pair = new SessionPair();
        var entered = NewSignal();
        pair.A.Handle("wait", async (_, payload, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return payload;
        });
        await pair.StartAsync();
        _ = pair.B.CallAsync("wait", Json("null")).ContinueWith(task => task.Exception, TaskScheduler.Default);
        await entered.Task.WaitAsync(HangGuard);

        await pair.A.DisposeAsync().AsTask().WaitAsync(HangGuard);
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
