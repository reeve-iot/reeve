using Reeve.Application.BabyMonitor;
using Reeve.Contracts;

namespace Reeve.Api.IntegrationTests;

public sealed class RecordingBabyMonitorMessageSender : IBabyMonitorMessageSender
{
    private readonly object _gate = new();
    private readonly List<(Guid UserId, BabyMonitorMessage Message)> _messages = [];
    private TaskCompletionSource _changed = NewSignal();

    public Task SendAsync(Guid userId, BabyMonitorMessage message, CancellationToken cancellationToken)
    {
        TaskCompletionSource changed;
        lock (_gate)
        {
            _messages.Add((userId, message));
            changed = _changed;
            _changed = NewSignal();
        }
        changed.TrySetResult();
        return Task.CompletedTask;
    }

    public IReadOnlyList<(Guid UserId, BabyMonitorMessage Message)> Matching(Func<(Guid UserId, BabyMonitorMessage Message), bool> predicate)
    {
        lock (_gate) return _messages.Where(predicate).ToArray();
    }

    public async Task<IReadOnlyList<(Guid UserId, BabyMonitorMessage Message)>> WaitForAsync(
        Func<(Guid UserId, BabyMonitorMessage Message), bool> predicate, int count, TimeSpan within)
    {
        using var timeout = new CancellationTokenSource(within);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                var matches = _messages.Where(predicate).ToArray();
                if (matches.Length >= count) return matches;
                changed = _changed.Task;
            }
            try { await changed.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw new TimeoutException($"Expected {count} baby monitor message(s) within {within}.");
            }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
