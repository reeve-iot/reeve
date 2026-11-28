using System.Collections.Concurrent;
using System.Diagnostics;
using Reeve.EntityFrameworkCore.AdvisoryLocks;

namespace Reeve.Infrastructure.IntegrationTests.Locks;

public sealed class AdvisoryLockWatch : IDisposable
{
    private const string ScopeSourceName = "Reeve.Tests.AdvisoryLockWatch";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private static readonly ActivitySource ScopeSource = new(ScopeSourceName);

    private readonly ConcurrentQueue<AdvisoryLockKey> asked = new();
    private readonly ConcurrentQueue<AdvisoryLockKey> acquired = new();
    private readonly TaskCompletionSource parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<AdvisoryLockKey, bool>? parkOn;
    private readonly int parkNth;
    private readonly Func<Task>? afterFirstAcquired;
    private readonly ActivityListener listener;
    private readonly Activity scope;
    private readonly string seenKey = $"advisory-lock-watch-{Guid.NewGuid():N}";
    private int matched;
    private int fired;

    public AdvisoryLockWatch(Func<AdvisoryLockKey, bool>? parkOn = null, int parkNth = 1, Func<Task>? afterFirstAcquired = null)
    {
        this.parkOn = parkOn;
        this.parkNth = parkNth;
        this.afterFirstAcquired = afterFirstAcquired;
        listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AdvisoryLockTelemetry.ActivitySourceName || source.Name == ScopeSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = OnStarted,
            ActivityStopped = OnStopped,
        };
        ActivitySource.AddActivityListener(listener);
        var previous = Activity.Current;
        Activity.Current = null;
        scope = ScopeSource.StartActivity("advisory-lock scope", ActivityKind.Internal)
            ?? throw new InvalidOperationException("The advisory-lock scope activity was not sampled.");
        Activity.Current = previous;
    }

    public Task Parked => parked.Task;

    public void Release() => released.TrySetResult();

    public IReadOnlyList<AdvisoryLockKey> Asked => [.. asked];

    public IReadOnlyList<AdvisoryLockKey> Acquired => [.. acquired];

    public Task RunAsync(Func<Task> operation) => Task.Run(() =>
    {
        Activity.Current = scope;
        return operation();
    });

    public Task<T> RunAsync<T>(Func<Task<T>> operation) => Task.Run(() =>
    {
        Activity.Current = scope;
        return operation();
    });

    public void Dispose()
    {
        released.TrySetResult();
        scope.Dispose();
        listener.Dispose();
    }

    private bool IsOurs(Activity activity) =>
        activity.Source.Name == AdvisoryLockTelemetry.ActivitySourceName && activity.TraceId == scope.TraceId;

    private void OnStarted(Activity activity)
    {
        if (!IsOurs(activity) || activity.GetCustomProperty(seenKey) is not null) return;
        activity.SetCustomProperty(seenKey, seenKey);
        var key = KeyOf(activity);
        asked.Enqueue(key);
        if (parkOn is null || !parkOn(key) || Interlocked.Increment(ref matched) != parkNth) return;
        parked.TrySetResult();
        if (!released.Task.Wait(Bound)) throw new TimeoutException($"The parked call was not released within {Bound}.");
    }

    private void OnStopped(Activity activity)
    {
        if (!IsOurs(activity) || activity.GetTagItem("advisory_lock.outcome") as string != "acquired") return;
        acquired.Enqueue(KeyOf(activity));
        if (afterFirstAcquired is null || Interlocked.Exchange(ref fired, 1) != 0) return;
        var action = Task.Run(() =>
        {
            Activity.Current = null;
            return afterFirstAcquired();
        });
        if (!action.Wait(Bound)) throw new TimeoutException($"The action after the first lock did not finish within {Bound}.");
    }

    private static AdvisoryLockKey KeyOf(Activity activity) => activity.GetTagItem("advisory_lock.key.form") switch
    {
        "raw" => AdvisoryLockKey.FromRaw(Convert.ToInt64(activity.GetTagItem("advisory_lock.key.id"))),
        "hashed_text" => AdvisoryLockKey.FromHashedText((string)activity.GetTagItem("advisory_lock.key.text")!),
        var form => throw new NotSupportedException($"The host takes no advisory lock of key form '{form}'."),
    };
}
