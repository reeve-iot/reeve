using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.HealthChecks;

public sealed class RedisStartupValidator : IHostedLifecycleService
{
    internal static readonly Version MinimumServerVersion = new(8, 4);

    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly IConnectionMultiplexer redis;
    private readonly TimeSpan wait;
    private readonly ILogger<RedisStartupValidator> logger;
    private readonly TimeProvider time;

    public RedisStartupValidator(
        IConnectionMultiplexer redis,
        IOptions<RedisOptions> options,
        ILogger<RedisStartupValidator> logger,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(redis);
        this.redis = redis;
        wait = TimeSpan.FromSeconds(options.Value.StartupWaitSeconds);
        this.logger = logger;
        this.time = time;
    }

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await PingUntilAnsweredAsync(cancellationToken).ConfigureAwait(false);

        var tooOld = redis.GetServers()
            .Where(server => server.IsConnected && server.Version < MinimumServerVersion)
            .Select(server => $"{server.EndPoint} reports {server.Version}")
            .ToArray();
        if (tooOld.Length > 0)
        {
            throw new InvalidOperationException(
                $"Reeve needs Redis {MinimumServerVersion} or newer for native compare-and-set (SET … IFEQ, DELEX): " +
                $"{string.Join(", ", tooOld)}. Upgrade the Redis server or use the image Reeve ships.");
        }

        logger.LogInformation("Startup check passed: Redis is reachable.");
    }

    private async Task PingUntilAnsweredAsync(CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await redis.GetDatabase().PingAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var elapsed = time.GetElapsedTime(started);
                if (elapsed >= wait)
                {
                    throw new InvalidOperationException(
                        "A reachable Redis is mandatory on every Reeve deployment, single replica included: it holds " +
                        "sessions, sign-in challenges, rate-limit counters, cluster coordination and the SignalR backplane. " +
                        $"The Redis PING still failed after {attempt} attempt(s) over {elapsed.TotalSeconds:0} s " +
                        "(Redis:StartupWaitSeconds). Point Redis:ConnectionString at a reachable Redis.",
                        ex);
                }

                logger.LogWarning(
                    "Redis did not answer PING at startup (attempt {Attempt}, {ElapsedSeconds:0} s of {WaitSeconds:0} s): {Reason}. Retrying.",
                    attempt, elapsed.TotalSeconds, wait.TotalSeconds, $"{ex.GetType().Name}: {ex.Message}");
            }

            await Task.Delay(RetryDelay, time, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
