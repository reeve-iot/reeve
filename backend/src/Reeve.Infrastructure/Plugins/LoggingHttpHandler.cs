using System.Diagnostics;
using Reeve.Egress;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Plugins;

public sealed class LoggingHttpHandler : DelegatingHandler
{
    private readonly IHttpCallSink _sink;
    private readonly HttpCallPathPolicy _pathPolicy;
    private readonly bool _recordUnanswered;

    public const string NoResponseError = "no response";

    public LoggingHttpHandler(
        IHttpCallSink sink, HttpCallPathPolicy pathPolicy = HttpCallPathPolicy.Redacted, bool recordUnanswered = false)
    {
        _recordUnanswered = recordUnanswered;
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _pathPolicy = pathPolicy;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri;
        var method = request.Method.Method;
        var host = uri?.Host ?? string.Empty;
        var redacted = EgressPathRedaction.Redact(request);
        request.Options.Set(EgressPathRedaction.RecordedPathKey, redacted);
        var path = _pathPolicy == HttpCallPathPolicy.Redacted
            ? redacted
            : uri?.AbsolutePath ?? string.Empty;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            _sink.Record(new HttpCallRecord(method, host, path, (int)response.StatusCode, stopwatch.ElapsedMilliseconds, Error: null, Port: uri?.Port));
            return response;
        }
        catch (OperationCanceledException) when (_recordUnanswered)
        {
            stopwatch.Stop();
            _sink.Record(new HttpCallRecord(method, host, path, StatusCode: null, stopwatch.ElapsedMilliseconds, Error: NoResponseError, Port: uri?.Port));
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            var ssrf = FindSsrfBlock(ex);
            _sink.Record(ssrf is not null
                ? new HttpCallRecord(
                    method, host, path, StatusCode: null, stopwatch.ElapsedMilliseconds, Error: nameof(SsrfBlockedException),
                    BlockReason: ssrf.Reason.ToString(), ResolvedIp: ssrf.ResolvedIp?.ToString(), BlockedPort: ssrf.Port, Port: uri?.Port)
                : new HttpCallRecord(method, host, path, StatusCode: null, stopwatch.ElapsedMilliseconds, Error: ex.GetType().Name, Port: uri?.Port));
            throw;
        }
    }

    private static SsrfBlockedException? FindSsrfBlock(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is SsrfBlockedException ssrf)
            {
                return ssrf;
            }
        }

        return null;
    }
}

public interface IHttpCallSink
{
    void Record(HttpCallRecord call);
}

public sealed record HttpCallRecord(
    string Method, string Host, string Path, int? StatusCode, long DurationMs, string? Error,
    string? BlockReason = null, string? ResolvedIp = null, int? BlockedPort = null, int? Port = null);
