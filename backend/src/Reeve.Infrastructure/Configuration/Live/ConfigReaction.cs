using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Configuration.Live;

public sealed class ConfigWorkUnfinishedException(string message) : Exception(message);

public sealed partial class ConfigReaction<TState>(
    IConfigView<TState> view,
    Func<TState, CancellationToken, Task> react,
    TimeProvider time,
    ILogger<ConfigReaction<TState>> logger) : BackgroundService
    where TState : class
{
    private static readonly TimeSpan[] Pauses =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)];

    private CancellationTokenSource newer = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        view.Changed += () => _ = Interlocked.Exchange(ref newer, new CancellationTokenSource()).CancelAsync();
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            using var superseded = CancellationTokenSource.CreateLinkedTokenSource(Volatile.Read(ref newer).Token, stoppingToken);
            var pause = Timeout.InfiniteTimeSpan;
            try
            {
                await react(view.Current, superseded.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (!superseded.IsCancellationRequested)
                {
                    pause = Pauses[Math.Min(failures++, Pauses.Length - 1)];
                    if (exception is not ConfigWorkUnfinishedException)
                    {
                        LogFailed(logger, exception, typeof(TState).Name, pause);
                    }
                }
            }

            await Task.Delay(pause, time, superseded.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            failures = superseded.IsCancellationRequested ? 0 : failures;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The work that follows a change of {State} failed; it is repeated in {Pause}.")]
    private static partial void LogFailed(ILogger logger, Exception exception, string state, TimeSpan pause);
}
