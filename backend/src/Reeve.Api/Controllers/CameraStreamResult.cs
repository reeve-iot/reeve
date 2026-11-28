using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Http;
using Reeve.Cluster.AspNetCore;
using Reeve.Infrastructure.Cameras;

namespace Reeve.Api.Controllers;

internal sealed record CameraViewerSlot(
    Func<Task<CameraSlotRenewalResult>> RenewAsync,
    Func<Task> ReleaseAsync,
    TimeSpan RenewEvery,
    TimeProvider Clock);

internal sealed class CameraStreamResult(
    CameraUpstreamResponse upstream, CameraViewerSlot? slot = null, bool endsOnShutdown = false)
    : IActionResult
{
    public async Task ExecuteResultAsync(ActionContext context)
    {
        var http = context.HttpContext;
        using var tracked = http.RequestServices.GetRequiredService<ClusterConnections>().Track(http);
        var response = http.Response;
        using var streaming = endsOnShutdown
            ? http.LinkedToShutdown()
            : CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        var cancellationToken = streaming.Token;
        var renewing = slot is null ? Task.CompletedTask : RenewWhileStreamingAsync(slot, streaming);

        try
        {
            response.Headers.CacheControl = "no-store";
            response.Headers.Pragma = "no-cache";

            if (!IsSuccess(upstream.StatusCode))
            {
                await WriteOurOwnFailureAsync(response, upstream.StatusCode, cancellationToken).ConfigureAwait(false);
                return;
            }

            response.StatusCode = (int)upstream.StatusCode;
            if (upstream.ContentType is { } contentType)
            {
                response.ContentType = contentType;
            }

            await upstream.Body.CopyToAsync(response.Body, cancellationToken).ConfigureAwait(false);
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
        finally
        {
            await streaming.CancelAsync().ConfigureAwait(false);
            await renewing.ConfigureAwait(false);
            upstream.Dispose();
            if (slot is not null)
            {
                await slot.ReleaseAsync().ConfigureAwait(false);
            }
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
            new ProblemDetails { Status = status, Detail = detail },
            options: null,
            contentType: "application/problem+json",
            cancellationToken);
    }

    private static async Task RenewWhileStreamingAsync(CameraViewerSlot slot, CancellationTokenSource streaming)
    {
        try
        {
            using var timer = new PeriodicTimer(slot.RenewEvery, slot.Clock);
            while (await timer.WaitForNextTickAsync(streaming.Token).ConfigureAwait(false))
            {
                if (await slot.RenewAsync().ConfigureAwait(false) == CameraSlotRenewalResult.Refused)
                {
                    await streaming.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (Exception)
        {
        }
    }
}
