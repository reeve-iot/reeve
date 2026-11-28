using System.Globalization;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Reeve.Api.Configuration;

internal sealed class PostgresStartupWaitExpiredException(string message, Exception inner)
    : Exception(message, inner);

internal static class PostgresStartupWait
{
    public const string SettingKey = "Database:StartupWaitSeconds";
    internal const int DefaultSeconds = 90;
    internal const int MaximumSeconds = 600;

    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    public static TimeSpan ReadWait(IConfiguration configuration)
    {
        var raw = configuration[SettingKey];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return TimeSpan.FromSeconds(DefaultSeconds);
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            || seconds < 0 || seconds > MaximumSeconds)
        {
            throw new InvalidOperationException(
                $"{SettingKey} is '{raw}'; it must be a whole number of seconds from 0 to {MaximumSeconds}.");
        }

        return TimeSpan.FromSeconds(seconds);
    }

    public static Task WaitAsync(string connectionString, TimeSpan wait, TextWriter log, TimeProvider time)
        => WaitAsync(
            async cancellationToken =>
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            },
            (delay, cancellationToken) => Task.Delay(delay, time, cancellationToken),
            wait,
            log,
            time,
            CancellationToken.None);

    internal static async Task WaitAsync(
        Func<CancellationToken, Task> openOnce,
        Func<TimeSpan, CancellationToken, Task> delay,
        TimeSpan wait,
        TextWriter log,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await openOnce(cancellationToken).ConfigureAwait(false);
                if (attempt > 1)
                {
                    log.WriteLine($"[startup] Postgres answered after {attempt} attempt(s).");
                }
                return;
            }
            catch (Exception ex) when (!IsTransient(ex) && !cancellationToken.IsCancellationRequested)
            {
                if (attempt > 1)
                {
                    log.WriteLine(
                        $"[startup] Postgres answered after {attempt} attempt(s), with an error the database steps report: "
                        + $"{ex.GetType().Name}: {ex.Message}");
                }
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var elapsed = time.GetElapsedTime(started);
                var reason = $"{ex.GetType().Name}: {ex.Message}";
                if (elapsed >= wait)
                {
                    throw new PostgresStartupWaitExpiredException(
                        $"Postgres still could not be reached after {attempt} attempt(s) over {elapsed.TotalSeconds:0} s "
                        + $"({SettingKey}): {reason}",
                        ex);
                }

                log.WriteLine(
                    $"[startup] Postgres could not be reached (attempt {attempt}, {elapsed.TotalSeconds:0} s of "
                    + $"{wait.TotalSeconds:0} s): {reason}. Retrying.");
            }

            await delay(RetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static bool IsTransient(Exception ex) => ex switch
    {
        PostgresException pg => pg.SqlState.StartsWith("08", StringComparison.Ordinal)
            || pg.SqlState is PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown
                or PostgresErrorCodes.CannotConnectNow or PostgresErrorCodes.TooManyConnections,
        NpgsqlException npgsql => npgsql.IsTransient,
        System.Net.Sockets.SocketException or TimeoutException or IOException => true,
        _ => false,
    };
}
