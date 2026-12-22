using System.Diagnostics;

namespace Reeve.Failure.IntegrationTests;

internal sealed class Scenario(Action<string> write)
{
    private const string NotYet = "not yet";
    private static readonly TimeSpan BetweenProbes = TimeSpan.FromMilliseconds(500);

    public void Report(string line) => write($"{DateTimeOffset.UtcNow:HH:mm:ss} {line}");

    public Task WaitFor(
        string what, TimeSpan limit, Func<CancellationToken, Task<bool>> happened, Stopwatch? since = null) =>
        WaitFor<object>(what, limit, async cancellationToken => await happened(cancellationToken) ? what : null, since);

    public async Task<T> WaitFor<T>(
        string what, TimeSpan limit, Func<CancellationToken, Task<T?>> read, Stopwatch? since = null)
        where T : class
    {
        var elapsed = since ?? Stopwatch.StartNew();
        var left = limit - elapsed.Elapsed;
        using var deadline = new CancellationTokenSource(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        var lastAnswer = NotYet;
        while (!deadline.IsCancellationRequested)
        {
            try
            {
                if (await read(deadline.Token) is { } value)
                {
                    Report($"{what}: {elapsed.Elapsed.TotalSeconds:F1} s (limit {limit.TotalSeconds:F0} s)");
                    return value;
                }

                lastAnswer = NotYet;
            }
            catch (Exception exception) when (exception is HttpRequestException or TimeoutException)
            {
                lastAnswer = exception.Message;
            }
            catch (OperationCanceledException)
            {
                lastAnswer = "the last request got no answer";
            }

            await Task.WhenAny(Task.Delay(BetweenProbes, deadline.Token));
        }

        throw new TimeoutException($"{what}: not within {limit.TotalSeconds:F0} s, last answer: {lastAnswer}");
    }
}
