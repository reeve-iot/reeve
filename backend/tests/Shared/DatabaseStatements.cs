using System.Collections.Concurrent;
using System.Diagnostics;

namespace Reeve.Tests.Shared;

public sealed class DatabaseStatements : IDisposable
{
    private readonly ConcurrentQueue<string> texts = new();
    private readonly ActivityListener listener;

    public DatabaseStatements(string database)
    {
        listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == RoundTripCounter.NpgsqlSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TagObjects.Any(tag => Equals(tag.Value, database))
                    && activity.TagObjects.FirstOrDefault(tag => tag.Key is "db.query.text" or "db.statement").Value is string text)
                {
                    texts.Enqueue(text);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
    }

    public IReadOnlyList<string> Taken()
    {
        var taken = new List<string>();
        while (texts.TryDequeue(out var text))
        {
            taken.Add(text);
        }

        return taken;
    }

    public void Dispose() => listener.Dispose();
}
