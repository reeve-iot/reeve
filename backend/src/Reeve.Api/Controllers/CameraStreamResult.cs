using System.Buffers;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Http;
using Reeve.Infrastructure.Cameras;

namespace Reeve.Api.Controllers;

/// <summary>What a camera route serves, and so which response types it may pass on.</summary>
internal enum CameraMediaKind
{
    Image,
    Video,
}

/// <summary>
/// Copies a camera upstream's body to the response. The upstream (a camera, recorder or workload on the household
/// network) is not trusted with the API origin: its Content-Type is passed on only when it is a media type the route
/// serves, anything else goes out as <c>application/octet-stream</c>, and the response is a sandboxed document with no
/// script, so an upstream that answers HTML or JavaScript cannot run it as the signed-in viewer.
/// </summary>
internal sealed class CameraStreamResult(
    CameraUpstreamResponse upstream, CameraMediaKind kind, bool endsOnShutdown = false, Action? onIncomplete = null)
    : IActionResult
{
    private const string ImageContentSecurityPolicy =
        "sandbox; default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'";

    private const string VideoContentSecurityPolicy =
        "sandbox allow-same-origin; default-src 'none'; media-src 'self'; frame-ancestors 'none'";

    private const int CopyBufferSize = 81920;

    private const string Fallback = "application/octet-stream";

    private static readonly string[] ImageTypes = ["image/jpeg", "image/png", "image/webp", "image/gif", "image/avif"];

    private static readonly string[] VideoTypes = ["video/mp4", "video/webm", "video/quicktime", "video/mp2t"];

    internal static string ContentSecurityPolicy(CameraMediaKind kind)
        => kind == CameraMediaKind.Image ? ImageContentSecurityPolicy : VideoContentSecurityPolicy;

    internal static string SafeContentType(string? upstreamContentType, CameraMediaKind kind)
    {
        if (upstreamContentType is null
            || !Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(upstreamContentType, out var parsed)
            || parsed.MediaType.Value is not { } mediaType)
        {
            return Fallback;
        }

        var allowed = kind == CameraMediaKind.Image ? ImageTypes : VideoTypes;
        return allowed.FirstOrDefault(type => string.Equals(type, mediaType, StringComparison.OrdinalIgnoreCase)) ?? Fallback;
    }

    public async Task ExecuteResultAsync(ActionContext context)
    {
        var http = context.HttpContext;
        var response = http.Response;
        using var streaming = endsOnShutdown
            ? http.LinkedToShutdown()
            : CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        var cancellationToken = streaming.Token;
        var complete = false;

        try
        {
            response.Headers.CacheControl = "no-store";
            response.Headers.Pragma = "no-cache";

            if (!IsSuccess(upstream.StatusCode))
            {
                await WriteOurOwnFailureAsync(response, upstream.StatusCode, cancellationToken).ConfigureAwait(false);
                return;
            }

            complete = await CopyPictureAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!http.RequestAborted.IsCancellationRequested)
            {
                if (response.HasStarted)
                {
                    http.Abort();
                }
                else
                {
                    response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    response.ContentType = null;
                }
            }
        }
        catch (CameraUpstreamUnavailableException)
        {
            if (response.HasStarted)
            {
                http.Abort();
            }
            else
            {
                await WriteOurOwnFailureAsync(response, HttpStatusCode.ServiceUnavailable, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!complete)
            {
                onIncomplete?.Invoke();
            }

            upstream.Dispose();
        }
    }

    private async Task<bool> CopyPictureAsync(HttpResponse response, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            var read = await upstream.Body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                await WriteOurOwnFailureAsync(response, HttpStatusCode.ServiceUnavailable, cancellationToken).ConfigureAwait(false);
                return false;
            }

            response.StatusCode = (int)upstream.StatusCode;
            response.ContentType = SafeContentType(upstream.ContentType, kind);
            response.Headers.ContentSecurityPolicy = ContentSecurityPolicy(kind);
            response.Headers.XContentTypeOptions = "nosniff";

            do
            {
                await response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            while ((read = await upstream.Body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0);

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and <= 299;

    private static Task WriteOurOwnFailureAsync(
        HttpResponse response, HttpStatusCode upstreamStatus, CancellationToken cancellationToken)
    {
        var (status, detail) = (int)upstreamStatus >= 500
            ? (StatusCodes.Status503ServiceUnavailable, "The camera is not available right now")
            : (StatusCodes.Status502BadGateway, "The camera workload answered unexpectedly");

        response.StatusCode = status;
        return response.WriteAsJsonAsync(
            new ProblemDetails { Status = status, Detail = detail }.WithRequestContext(response.HttpContext),
            options: null,
            contentType: "application/problem+json",
            cancellationToken);
    }
}
