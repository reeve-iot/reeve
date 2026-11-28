using System.Collections.Concurrent;
using System.Diagnostics;

namespace Reeve.Tests.Shared;

public sealed class RoundTripCounter : IDisposable
{
    public const string NpgsqlSourceName = "Npgsql";

    private const string StatementTag = "db.query.text";

    private const string ScopeSourceName = "Reeve.Tests.RoundTripScope";

    private static readonly ActivitySource ScopeSource = new(ScopeSourceName);

    private readonly ConcurrentQueue<string> _statements = new();
    private readonly ActivityListener _listener;
    private readonly Activity _scope;
    private readonly Activity? _previous;

    private RoundTripCounter(string sourceName)
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName || source.Name == ScopeSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = Record,
        };
        ActivitySource.AddActivityListener(_listener);
        _previous = Activity.Current;
        Activity.Current = null;
        _scope = ScopeSource.StartActivity("round-trip scope", ActivityKind.Internal)
            ?? throw new InvalidOperationException("The round-trip scope activity was not sampled.");
    }

    public int Count => _statements.Count;

    public IReadOnlyList<string> Statements => [.. _statements];

    public static RoundTripCounter Start(string sourceName = NpgsqlSourceName) => new(sourceName);

    public static async Task<IReadOnlyList<string>> MeasureAsync(Func<Task> operation, string sourceName = NpgsqlSourceName)
    {
        using var counter = Start(sourceName);
        await operation();
        return counter.Statements;
    }

    public void Dispose()
    {
        _scope.Dispose();
        Activity.Current = _previous;
        _listener.Dispose();
    }

    private void Record(Activity activity)
    {
        if (activity.Kind == ActivityKind.Client && activity.TraceId == _scope.TraceId
            && activity.GetTagItem(StatementTag) is string text)
            _statements.Enqueue(text);
    }
}
