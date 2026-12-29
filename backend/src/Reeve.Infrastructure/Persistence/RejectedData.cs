using Npgsql;

namespace Reeve.Infrastructure.Persistence;

internal static class RejectedData
{
    public static bool In(Exception error) => Flatten(error).Any(IsRejected);

    public static List<Exception> Flatten(Exception error)
    {
        var all = new List<Exception>();
        var pending = new Stack<Exception>();
        pending.Push(error);
        while (pending.Count > 0 && all.Count < 32)
        {
            var e = pending.Pop();
            all.Add(e);
            if (e is AggregateException aggregate) foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
            else if (e.InnerException is { } next) pending.Push(next);
        }
        return all;
    }

    private static bool IsRejected(Exception e) =>
        e is PostgresException { SqlState: { Length: 5 } state }
        && (state.StartsWith("22", StringComparison.Ordinal) || state.StartsWith("23", StringComparison.Ordinal));
}
