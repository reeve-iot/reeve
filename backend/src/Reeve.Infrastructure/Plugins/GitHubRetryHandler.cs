using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class GitHubRetryHandler(ILogger<GitHubRetryHandler> logger) : DelegatingHandler
{
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromMinutes(2);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if ((int)response.StatusCode != 429) return response;

        var delay = ComputeRetryAfter(response);
        if (delay == null || delay > MaxRetryAfter)
        {
            logger.LogWarning("GitHub returned 429 with Retry-After {Delay} (exceeds cap or absent); not retrying.", delay);
            return response;
        }

        LogGitHubBackingOffBeforeSingle(logger, delay);
        response.Dispose();
        try { await Task.Delay(delay.Value, Time, cancellationToken); }
        catch (OperationCanceledException) { throw; }

        using var retry = await CloneRequestAsync(request, cancellationToken);
        return await base.SendAsync(retry, cancellationToken);
    }

    private static TimeSpan? ComputeRetryAfter(HttpResponseMessage response)
    {
        var ra = response.Headers.RetryAfter;
        if (ra == null) return null;
        if (ra.Delta.HasValue) return ra.Delta.Value;
        if (ra.Date.HasValue)
        {
            var delta = ra.Date.Value - DateTimeOffset.UtcNow;
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }
        return null;
    }

    private static async Task<HttpRequestMessage> CloneRequestAsync(HttpRequestMessage source, CancellationToken cancellationToken)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri) { Version = source.Version };
        foreach (var header in source.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);

        if (source.Content != null)
        {
            var bytes = await source.Content.ReadAsByteArrayAsync(cancellationToken);
            clone.Content = new ByteArrayContent(bytes);
            foreach (var header in source.Content.Headers)
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "GitHub 429: backing off for {Delay} before single retry.")]
    private static partial void LogGitHubBackingOffBeforeSingle(ILogger logger, TimeSpan? delay);
}
