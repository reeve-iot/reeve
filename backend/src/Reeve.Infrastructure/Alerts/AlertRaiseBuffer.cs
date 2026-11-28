using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Npgsql;
using Reeve.Application.Alerts;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Alerts;

public sealed class AlertRaiseBuffer(ILogger<AlertRaiseBuffer> logger)
{
    public const int MaxAttempts = 5;

    private readonly ConcurrentDictionary<string, BufferedRaise> pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim flushGate = new(1, 1);

    public void Add(AlertRaiseRequest request, int countDelta)
    {
        if (countDelta < 1) throw new ArgumentOutOfRangeException(nameof(countDelta));
        pending.AddOrUpdate(request.Fingerprint.Hash,
            _ => new BufferedRaise(request, countDelta, 0),
            (_, current) => Merge(current, new BufferedRaise(request, countDelta, current.Attempts)));
    }

    public async Task<int> FlushAsync(Func<AlertRaiseRequest, int, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        await flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var flushed = 0;
            List<Exception>? failures = null;
            foreach (var pair in pending.ToArray())
            {
                if (!pending.TryRemove(pair)) continue;
                var exception = await TryWriteAsync(pair.Key, pair.Value, write, cancellationToken).ConfigureAwait(false);
                if (exception is null) flushed++;
                else if (exception != Dropped) (failures ??= []).Add(exception);
            }

            if (failures is not null) throw new AggregateException(failures);
            return flushed;
        }
        finally
        {
            flushGate.Release();
        }
    }

    public async Task FlushFingerprintAsync(string fingerprint, Func<AlertRaiseRequest, int, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        await flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!pending.TryRemove(fingerprint, out var item)) return;
            var exception = await TryWriteAsync(fingerprint, item, write, cancellationToken).ConfigureAwait(false);
            if (exception is not null && exception != Dropped) throw exception;
        }
        finally
        {
            flushGate.Release();
        }
    }

    private static readonly Exception Dropped = new();

    private async Task<Exception?> TryWriteAsync(string key, BufferedRaise item, Func<AlertRaiseRequest, int, CancellationToken, Task> write,
        CancellationToken cancellationToken)
    {
        try
        {
            await write(item.Request, item.CountDelta, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Restore(key, item);
            throw;
        }
        catch (Exception exception)
        {
            if (IsPermanentFailure(exception))
            {
                logger.LogError(exception, "Dropped {Count} buffered raise(s) of alert {Fingerprint}: the store refused them permanently.", item.CountDelta, key);
                return Dropped;
            }

            var attempts = item.Attempts + 1;
            if (attempts >= MaxAttempts)
            {
                logger.LogError(exception, "Dropped {Count} buffered raise(s) of alert {Fingerprint} after {Attempts} failed writes.", item.CountDelta, key, attempts);
                return Dropped;
            }

            Restore(key, item with { Attempts = attempts });
            return exception;
        }
    }

    private void Restore(string key, BufferedRaise failed) =>
        pending.AddOrUpdate(key, failed, (_, current) => Merge(failed, current with { Attempts = failed.Attempts }));

    private static BufferedRaise Merge(BufferedRaise older, BufferedRaise newer) =>
        new(newer.Request with
        {
            Severity = (IssueSeverity)Math.Max((int)older.Request.Severity, (int)newer.Request.Severity),
            RaisedAtUtc = older.Request.RaisedAtUtc > newer.Request.RaisedAtUtc ? older.Request.RaisedAtUtc : newer.Request.RaisedAtUtc
        }, checked(older.CountDelta + newer.CountDelta), newer.Attempts);

    internal static bool IsPermanentFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case PostgresException { SqlState: { } state }:
                    return state.StartsWith("22", StringComparison.Ordinal) ||
                           (state.StartsWith("23", StringComparison.Ordinal) && state != PostgresErrorCodes.UniqueViolation);
                case ArgumentException:
                    return true;
            }
        }

        return false;
    }

    private sealed record BufferedRaise(AlertRaiseRequest Request, int CountDelta, int Attempts);
}
