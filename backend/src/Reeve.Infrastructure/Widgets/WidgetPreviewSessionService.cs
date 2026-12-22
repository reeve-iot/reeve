using System.Text.Json;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Authentication.OneTime;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Widgets;

public sealed class WidgetPreviewSessionService(
    IOneTimeTokens oneTimeTokens,
    IOptions<WidgetGalleryOptions> options,
    ISystemClock clock) : IWidgetPreviewSessionService
{
    private const string Purpose = "widget-preview";
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptionsDefaults.CanonicalWire;

    public async Task<WidgetPreviewSessionDto> CreateAsync(Guid userId, Guid repoId, string widgetId, CancellationToken cancellationToken = default)
    {
        var lifetime = TimeSpan.FromMinutes(options.Value.PreviewSessionTtlMinutes);
        var now = clock.UtcNow;
        var session = new WidgetPreviewSessionDto(Guid.NewGuid(), userId, repoId, widgetId, now, now + lifetime);
        await oneTimeTokens.PutAsync(
            Purpose, TokenOf(session.SessionId), JsonSerializer.SerializeToUtf8Bytes(session, JsonOpts), lifetime, cancellationToken);
        return session;
    }

    public async Task<WidgetPreviewSessionDto?> GetAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        var payload = await oneTimeTokens.PeekAsync(Purpose, TokenOf(sessionId), cancellationToken);
        var session = payload is null ? null : JsonSerializer.Deserialize<WidgetPreviewSessionDto>(payload, JsonOpts);
        return session?.UserId == userId ? session : null;
    }

    public Task EndAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        oneTimeTokens.TakeAsync(Purpose, TokenOf(sessionId), cancellationToken);

    private static string TokenOf(Guid sessionId) => sessionId.ToString("D");
}
