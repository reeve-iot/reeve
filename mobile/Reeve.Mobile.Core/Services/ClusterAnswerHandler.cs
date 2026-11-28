using System.Net;
using System.Text.Json;

namespace Reeve.Mobile.Core.Services;

public static class ApiTiming
{
    public static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(130);
}

public sealed class ClusterAnswerHandler(TimeProvider? timeProvider = null) : DelegatingHandler
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var buffered = await BufferRequestAsync(request, cancellationToken).ConfigureAwait(false);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string? code;
        try { code = await ReadCodeAsync(response, cancellationToken).ConfigureAwait(false); }
        catch { response.Dispose(); throw; }
        if (!IsAdmissionRefusal(response, code)) return Classify(response, code);

        var delay = response.Headers.RetryAfter?.Delta
            ?? (response.Headers.RetryAfter?.Date is DateTimeOffset date ? date - clock.GetUtcNow() : TimeSpan.FromSeconds(1));
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        response.Dispose();
        await Task.Delay(delay, clock, cancellationToken).ConfigureAwait(false);
        using var retry = CloneRequest(request, buffered);
        var retriedResponse = await base.SendAsync(retry, cancellationToken).ConfigureAwait(false);
        string? retriedCode;
        try { retriedCode = await ReadCodeAsync(retriedResponse, cancellationToken).ConfigureAwait(false); }
        catch { retriedResponse.Dispose(); throw; }
        return Classify(retriedResponse, retriedCode);
    }

    private static HttpResponseMessage Classify(HttpResponseMessage response, string? code)
    {
        if (response.StatusCode == HttpStatusCode.Accepted && code == "write_unconfirmed")
        {
            response.Dispose();
            throw new WriteUnconfirmedException();
        }

        if (response.StatusCode == HttpStatusCode.ServiceUnavailable && code == "write_refused")
        {
            response.Dispose();
            throw new WriteRefusedException();
        }

        return response;
    }

    private static bool IsAdmissionRefusal(HttpResponseMessage response, string? code) =>
        response.StatusCode == HttpStatusCode.ServiceUnavailable && IsAdmissionCode(code);

    private static bool IsAdmissionCode(string? code) =>
        code is "replica_fenced" or "replica_behind" or "replica_not_serving";

    private static async Task<byte[]?> BufferRequestAsync(HttpRequestMessage request, CancellationToken token) =>
        request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);

    private static HttpRequestMessage CloneRequest(HttpRequestMessage original, byte[]? body)
    {
        var clone = new HttpRequestMessage(original.Method, original.RequestUri) { Version = original.Version, VersionPolicy = original.VersionPolicy };
        foreach (var header in original.Headers) clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (body is not null)
        {
            clone.Content = new ByteArrayContent(body);
            if (original.Content is not null)
                foreach (var header in original.Content.Headers) clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return clone;
    }

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.StatusCode is not (HttpStatusCode.Accepted or HttpStatusCode.ServiceUnavailable)) return null;
        if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true) return null;
        var original = response.Content;
        var bytes = await original.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        var headers = original.Headers.ToArray();
        response.Content = new ByteArrayContent(bytes);
        foreach (var header in headers) response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        original.Dispose();
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var code = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("errorCode", out var element)
                ? element.GetString()
                : null;
            return code;
        }
        catch (JsonException)
        {
            return null;
        }
    }

}
