using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Hubs;

namespace Reeve.Api.Controllers;

internal sealed class RevocableCameraStreamResult(
    IActionResult stream,
    CredentialConnectionRegistry registry,
    Guid viewerUserId,
    DateTimeOffset? viewEndsAtUtc,
    TimeProvider clock) : IActionResult
{
    private static readonly TimeSpan LongestWindowTimer = TimeSpan.FromDays(7);

    public async Task ExecuteResultAsync(ActionContext context)
    {
        var http = context.HttpContext;
        var connectionId = $"camera:{Guid.NewGuid():N}";
        var now = clock.GetUtcNow();
        var completed = 0;
        void Abort()
        {
            if (Volatile.Read(ref completed) != 0)
            {
                return;
            }

            try
            {
                http.Abort();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (!CredentialTrackingHubFilter.TryTrack(registry, connectionId, http.User, Abort, now))
        {
            registry.AddUserOnly(connectionId, viewerUserId, Abort, now);
        }

        using var windowCloses = viewEndsAtUtc is { } end
            ? clock.CreateTimer(_ => Abort(), null, Clamp(end - now), Timeout.InfiniteTimeSpan)
            : null;
        try
        {
            await stream.ExecuteResultAsync(context).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref completed, 1);
            registry.Remove(connectionId);
        }
    }

    private static TimeSpan Clamp(TimeSpan due) =>
        due < TimeSpan.Zero ? TimeSpan.Zero : due > LongestWindowTimer ? LongestWindowTimer : due;
}
