using System.Net;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class CookieSessionStore(ISecureTokenStorage secureTokenStorage) : ICookieSessionStore
{
    internal const string CookieStorageKey = "reeve.mobile.session-cookie";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly ISecureTokenStorage secureTokenStorage = secureTokenStorage;

    public CookieContainer Container { get; } = new();

    public bool HoldsSession(string baseUrl) =>
        TryGetBaseUri(baseUrl, out var baseUri) && !string.IsNullOrWhiteSpace(FindSessionCookie(baseUri)?.Value);

    public async Task RehydrateAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        if (!TryGetBaseUri(baseUrl, out var baseUri))
        {
            return;
        }

        var payload = await secureTokenStorage.GetAsync(CookieStorageKey, cancellationToken);
        if (string.IsNullOrWhiteSpace(payload))
        {
            return;
        }

        PersistedCookie? persisted;
        try
        {
            persisted = JsonSerializer.Deserialize<PersistedCookie>(payload, SerializerOptions);
        }
        catch (JsonException)
        {
            await secureTokenStorage.RemoveAsync(CookieStorageKey, cancellationToken);
            return;
        }

        if (persisted is null || string.IsNullOrWhiteSpace(persisted.Value))
        {
            return;
        }

        if (persisted.ExpiresUtc is { } expires && expires <= DateTimeOffset.UtcNow)
        {
            await secureTokenStorage.RemoveAsync(CookieStorageKey, cancellationToken);
            return;
        }

        var cookie = new Cookie(SessionCookieDefaults.CookieName, persisted.Value, "/")
        {
            HttpOnly = true,
            Secure = baseUri.Scheme == Uri.UriSchemeHttps,
        };

        Container.Add(baseUri, cookie);
    }

    public async Task PersistAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        if (!TryGetBaseUri(baseUrl, out var baseUri))
        {
            return;
        }

        var sessionCookie = FindSessionCookie(baseUri);
        if (sessionCookie is null || string.IsNullOrWhiteSpace(sessionCookie.Value))
        {
            return;
        }

        var persisted = new PersistedCookie(
            sessionCookie.Value,
            sessionCookie.Expires == default ? null : new DateTimeOffset(sessionCookie.Expires.ToUniversalTime(), TimeSpan.Zero));

        var payload = JsonSerializer.Serialize(persisted, SerializerOptions);
        await secureTokenStorage.SetAsync(CookieStorageKey, payload, cancellationToken);
    }

    public async Task ClearAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        if (TryGetBaseUri(baseUrl, out var baseUri))
        {
            var sessionCookie = FindSessionCookie(baseUri);
            if (sessionCookie is not null)
            {
                sessionCookie.Expired = true;
            }
        }

        await secureTokenStorage.RemoveAsync(CookieStorageKey, cancellationToken);
    }

    private Cookie? FindSessionCookie(Uri baseUri)
    {
        foreach (Cookie cookie in Container.GetCookies(baseUri))
        {
            if (string.Equals(cookie.Name, SessionCookieDefaults.CookieName, StringComparison.Ordinal))
            {
                return cookie;
            }
        }

        return null;
    }

    private static bool TryGetBaseUri(string baseUrl, out Uri baseUri)
    {
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out baseUri!);
    }

    private sealed record PersistedCookie(string Value, DateTimeOffset? ExpiresUtc);
}
