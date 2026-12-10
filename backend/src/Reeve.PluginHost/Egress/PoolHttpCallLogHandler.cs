using Microsoft.Extensions.Logging;
using Reeve.Egress;

namespace Reeve.PluginHost.Egress;

internal sealed partial class PoolHttpCallLogHandler(ILogger logger, TimeProvider timeProvider, string proxyHost, int proxyPort, bool connectsFromOutside) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var method = request.Method.Method;
        var host = request.RequestUri?.Host ?? string.Empty;
        var path = EgressPathRedaction.Redact(request);
        request.Options.Set(EgressPathRedaction.RecordedPathKey, path);
        var started = timeProvider.GetTimestamp();
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (logger.IsEnabled(LogLevel.Information))
            {
                var durationMs = DurationMs(started);
                LogCompleted(logger, method, host, path, (int)response.StatusCode, durationMs);
            }

            return response;
        }
        catch (OperationCanceledException exception) when (connectsFromOutside && exception.InnerException is TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                LogTimedOut(logger, method, host, path, Proxy(), DurationMs(started));
            }

            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                var error = exception.GetType().Name;
                var durationMs = DurationMs(started);
                if (exception is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError })
                {
                    LogProxyUnreachable(logger, method, host, path, Proxy(), error, durationMs);
                }
                else
                {
                    LogFailed(logger, method, host, path, error, durationMs);
                }
            }

            throw;
        }
    }

    private string Proxy() => proxyHost.Contains(':', StringComparison.Ordinal) ? $"[{proxyHost}]:{proxyPort}" : $"{proxyHost}:{proxyPort}";

    private long DurationMs(long started) => (long)timeProvider.GetElapsedTime(started).TotalMilliseconds;

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin HTTP {Method} {Host}{Path} -> {Status} in {DurationMs}ms (reported by the plugin process)")]
    private static partial void LogCompleted(ILogger logger, string method, string host, string path, int status, long durationMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin HTTP {Method} {Host}{Path} failed ({Error}) after {DurationMs}ms (reported by the plugin process)")]
    private static partial void LogFailed(ILogger logger, string method, string host, string path, string error, long durationMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin HTTP {Method} {Host}{Path} failed (the egress proxy {Proxy} cannot be reached: {Error}) after {DurationMs}ms (reported by the plugin process)")]
    private static partial void LogProxyUnreachable(ILogger logger, string method, string host, string path, string proxy, string error, long durationMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin HTTP {Method} {Host}{Path} failed (timed out: the egress proxy {Proxy} or the target did not answer) after {DurationMs}ms (reported by the plugin process)")]
    private static partial void LogTimedOut(ILogger logger, string method, string host, string path, string proxy, long durationMs);
}
