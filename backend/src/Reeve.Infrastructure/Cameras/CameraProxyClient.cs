using System.Net;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Cameras;

public sealed class CameraUpstreamUnavailableException(Uri uri, Exception inner)
    : Exception($"The camera workload at {uri.GetLeftPart(UriPartial.Authority)} did not answer.", inner);

public sealed class CameraUpstreamResponse : IDisposable
{
    private readonly HttpResponseMessage message;
    private readonly IDisposable? deadline;

    public CameraUpstreamResponse(HttpResponseMessage message)
        : this(message, deadline: null)
    {
    }

    internal CameraUpstreamResponse(HttpResponseMessage message, IDisposable? deadline)
    {
        this.message = message;
        this.deadline = deadline;
        Body = message.Content.ReadAsStream();
    }

    public HttpStatusCode StatusCode => message.StatusCode;

    public string? ContentType => message.Content.Headers.ContentType?.ToString();

    public Stream Body { get; }

    public void Dispose()
    {
        message.Dispose();
        deadline?.Dispose();
    }
}

public sealed class CameraProxyClient(HttpClient http, ILogger<CameraProxyClient> logger, TimeProvider? time = null)
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;

    public async Task<CameraUpstreamResponse> OpenAsync(
        Uri uri,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken cancellationToken,
        TimeSpan? deadline = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var expiry = deadline is { } budget ? new Deadline(budget, clock, cancellationToken) : null;

        try
        {
            var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, expiry?.Token ?? cancellationToken)
                .ConfigureAwait(false);

            try
            {
                var opened = new CameraUpstreamResponse(response, expiry);
                expiry = null;
                return opened;
            }
            catch (Exception)
            {
                response.Dispose();
                throw;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
                                          && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Camera workload at {Authority} did not answer.",
                uri.GetLeftPart(UriPartial.Authority));
            throw new CameraUpstreamUnavailableException(uri, exception);
        }
        finally
        {
            expiry?.Dispose();
        }
    }

    private sealed class Deadline : IDisposable
    {
        private readonly CancellationTokenSource timer;
        private readonly CancellationTokenSource linked;

        public Deadline(TimeSpan budget, TimeProvider clock, CancellationToken caller)
        {
            timer = new CancellationTokenSource(budget, clock);
            linked = CancellationTokenSource.CreateLinkedTokenSource(caller, timer.Token);
        }

        public CancellationToken Token => linked.Token;

        public void Dispose()
        {
            linked.Dispose();
            timer.Dispose();
        }
    }
}
