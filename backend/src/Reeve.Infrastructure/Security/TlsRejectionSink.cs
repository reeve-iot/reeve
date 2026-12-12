using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Egress;

namespace Reeve.Infrastructure.Security;

public interface ITlsRejectionSink
{
    void Report(string subsystem, string host, TlsRejection rejection);

    bool HasOpenRejections { get; }

    void Accepted(string subsystem, string host);
}

internal sealed class TlsRejectionLogLimiter(TimeProvider time)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private const int MaxTracked = 1024;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string), long> _last = new();

    public TlsRejectionLogLimiter() : this(TimeProvider.System)
    {
    }

    public bool ShouldLog(string subsystem, string host)
    {
        var now = time.GetTimestamp();
        var key = (subsystem, host);
        if (_last.Count >= MaxTracked) EvictExpired(now);

        while (true)
        {
            if (!_last.TryGetValue(key, out var previous))
            {
                if (_last.TryAdd(key, now)) return true;
                continue;
            }

            if (time.GetElapsedTime(previous, now) < Interval) return false;
            if (_last.TryUpdate(key, now, previous)) return true;
        }
    }

    private void EvictExpired(long now)
    {
        foreach (var entry in _last)
        {
            if (time.GetElapsedTime(entry.Value, now) >= Interval) _last.TryRemove(entry);
        }
    }
}

internal static partial class TlsRejectionLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "{Subsystem} refused the certificate of {Host}: {Reason}. Presented leaf subject '{Subject}', issuer '{Issuer}', "
        + "not before {NotBefore:o}, not after {NotAfter:o}, SHA-256 thumbprint {Thumbprint}.")]
    private static partial void Write(ILogger logger, string subsystem, string host, string reason, string? subject, string issuer,
        DateTimeOffset? notBefore, DateTimeOffset? notAfter, string? thumbprint);

    public static void Rejected(ILogger logger, string subsystem, string host, TlsRejection rejection) =>
        Write(logger, subsystem, host, rejection.Reason, rejection.Subject, rejection.Issuer, rejection.NotBefore, rejection.NotAfter, rejection.ThumbprintSha256);
}

public sealed class LoggedTlsRejectionSink(ILogger<LoggedTlsRejectionSink> logger) : ITlsRejectionSink
{
    private readonly TlsRejectionLogLimiter _limiter = new();

    public bool HasOpenRejections => false;

    public void Report(string subsystem, string host, TlsRejection rejection)
    {
        if (_limiter.ShouldLog(subsystem, host)) TlsRejectionLog.Rejected(logger, subsystem, host, rejection);
    }

    public void Accepted(string subsystem, string host)
    {
    }
}

public sealed class AlertTlsRejectionSink(IAlertRegistry alerts, OpenTlsRejections open, ISystemClock clock, ILogger<AlertTlsRejectionSink> logger) : ITlsRejectionSink
{
    private readonly TlsRejectionLogLimiter _limiter = new();

    public bool HasOpenRejections => open.Any;

    public void Report(string subsystem, string host, TlsRejection rejection)
    {
        if (_limiter.ShouldLog(subsystem, host)) TlsRejectionLog.Rejected(logger, subsystem, host, rejection);
        var kind = AlertKindCatalog.All["tls.certificate_rejected"];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?>
        {
            ["subsystem"] = subsystem,
            ["host"] = host,
            ["issuer"] = rejection.Issuer,
        });
        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
        {
            ["subsystem"] = subsystem,
            ["host"] = host,
            ["issuer"] = rejection.Issuer,
            ["reason"] = rejection.Reason,
        });
        open.MarkOpen(subsystem, host, fingerprint.Hash);
        var raised = alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error,
            new AlertPayload(message, null, null, null, rejection.MetadataJson()), clock.UtcNow));
        if (raised.IsCompletedSuccessfully) return;
        _ = raised.ContinueWith(task => logger.LogWarning(task.Exception, "The certificate rejection of {Host} could not be raised as an alert.", host),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    public void Accepted(string subsystem, string host) => open.HandshakeAccepted(subsystem, host, clock.UtcNow);
}
