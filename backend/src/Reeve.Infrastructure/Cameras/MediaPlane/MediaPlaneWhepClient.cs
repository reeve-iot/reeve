using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed record MediaPlaneWhepAnswer(string Sdp, Uri? Resource);

public sealed partial class MediaPlaneWhepClient(
    HttpClient http,
    IMediaPlaneSettings mediaPlane,
    ILogger<MediaPlaneWhepClient> logger,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<MediaPlaneWhepAnswer?> OpenAsync(string path, string offerSdp, CancellationToken cancellationToken)
    {
        var settings = mediaPlane.Current;
        var signalling = settings.SignallingAddress;
        if (signalling is null)
        {
            return null;
        }

        var endpoint = new Uri(signalling, $"{Uri.EscapeDataString(path)}/whep");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(offerSdp),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/sdp");
        request.Headers.Authorization = settings.AuthenticationHeader();

        using var wait = new CancellationTokenSource(settings.WhepWait, clock);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, wait.Token);
        try
        {
            using var response = await http.SendAsync(request, bounded.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("The media plane refused a viewer on {Path} with {Status}.", path, (int)response.StatusCode);
                return null;
            }

            var answer = await response.Content.ReadAsStringAsync(bounded.Token).ConfigureAwait(false);
            return new MediaPlaneWhepAnswer(answer, ViewerResource(endpoint, response.Headers.Location));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The media plane did not answer a viewer on {Path}.", path);
            return null;
        }
    }

    private Uri? ViewerResource(Uri endpoint, Uri? location)
    {
        if (location is null)
        {
            return null;
        }

        var resource = new Uri(endpoint, location);
        if (Uri.Compare(resource, endpoint, UriComponents.SchemeAndServer, UriFormat.Unescaped,
                StringComparison.OrdinalIgnoreCase) == 0)
        {
            return resource;
        }

        logger.LogWarning("The media plane answered with a viewer session on another host; ignoring it.");
        return null;
    }

    public async Task CloseAsync(Uri resource, CancellationToken cancellationToken)
    {
        var settings = mediaPlane.Current;
        using var wait = new CancellationTokenSource(settings.WhepWait, clock);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, wait.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, resource);
            request.Headers.Authorization = settings.AuthenticationHeader();
            using var response = await http.SendAsync(request, bounded.Token).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            logger.LogDebug(failure, "The media plane did not acknowledge the end of a viewer session.");
        }
    }

    public async Task<bool> PatchCandidateAsync(Uri resource, string fragment, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1), clock);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Patch, resource)
                {
                    Content = new StringContent(fragment),
                };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/trickle-ice-sdpfrag");
                request.Headers.Authorization = mediaPlane.Current.AuthenticationHeader();
                using var response = await http.SendAsync(request, bounded.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return true;
                }

                if (attempt == 0 && response.StatusCode is HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), clock, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                LogCandidateDeclined(logger, (int)response.StatusCode);
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException or TimeoutException)
            {
                if (attempt == 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), clock, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                logger.LogDebug(failure, "The media plane did not accept a viewer candidate.");
                return false;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The media plane declined a viewer candidate with {Status}.")]
    private static partial void LogCandidateDeclined(ILogger logger, int status);
}
