using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Http;

namespace Reeve.Api.Hubs;

internal static class HubRefusalWhileStopping
{
    /// <summary>
    /// SignalR closes its connections once, when the stop begins. A client that reconnects at once would get one that nobody
    /// closes, and the web server would wait for it until the client gives up after 30 seconds of silence.
    /// </summary>
    public static void UseHubRefusalWhileStopping(this WebApplication app) =>
        app.Use((context, next) =>
        {
            if (!context.StoppingToken().IsCancellationRequested || context.GetEndpoint()?.Metadata.GetMetadata<HubMetadata>() is null)
            {
                return next(context);
            }

            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        });
}
