using System.Security.Cryptography;
using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts.Serialization;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Authentication;

public sealed class RedisOidcHandoffStore : IOidcHandoffStore
{
    internal const string KeyPrefix = "reeve:oidc_handoff:";

    private static readonly JsonSerializerOptions SerializerOptions = JsonSerializerOptionsDefaults.CanonicalWire;

    private readonly IDatabase db;
    private readonly ISystemClock systemClock;

    public RedisOidcHandoffStore(IConnectionMultiplexer redis, ISystemClock systemClock)
    {
        ArgumentNullException.ThrowIfNull(redis);
        this.db = redis.GetDatabase();
        this.systemClock = systemClock;
    }

    private static string BuildKey(string token) => $"{KeyPrefix}{token}";

    public async Task<string> IssueAsync(OidcHandoffTicket ticket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        cancellationToken.ThrowIfCancellationRequested();

        var token = CreateToken();
        var payload = new HandoffPayload(
            ticket.UserId,
            ticket.BindingChallenge,
            ticket.OidcProviderId,
            ticket.IdpRefreshToken,
            ticket.IdpAccessTokenExpiresAt,
            systemClock.UtcNow.Add(OidcHandoffDefaults.Ttl),
            ticket.TotpChallengeToken,
            ticket.AvailableMethods);

        await db.StringSetAsync(
            BuildKey(token),
            JsonSerializer.Serialize(payload, SerializerOptions),
            expiry: new Expiration(OidcHandoffDefaults.Ttl));

        return token;
    }

    public async Task<OidcHandoffTicket> ResolveAndConsumeAsync(string handoffToken, string bindingVerifier, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handoffToken);
        cancellationToken.ThrowIfCancellationRequested();

        var raw = await db.StringGetDeleteAsync(BuildKey(handoffToken));

        if (raw.IsNull)
        {
            throw new OidcHandoffInvalidException();
        }

        HandoffPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<HandoffPayload>(((string)raw)!, SerializerOptions);
        }
        catch (JsonException)
        {
            throw new OidcHandoffInvalidException();
        }

        if (payload is null || payload.ExpiresAtUtc < systemClock.UtcNow)
        {
            throw new OidcHandoffInvalidException();
        }

        if (!ChallengeBinding.Matches(bindingVerifier, payload.BindingChallenge))
        {
            throw new OidcHandoffInvalidException();
        }

        return new OidcHandoffTicket(
            payload.UserId,
            payload.BindingChallenge,
            payload.OidcProviderId,
            payload.IdpRefreshToken,
            payload.IdpAccessTokenExpiresAt,
            payload.TotpChallengeToken,
            payload.AvailableMethods);
    }

    internal static string CreateToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private sealed record HandoffPayload(
        Guid UserId,
        string BindingChallenge,
        Guid? OidcProviderId,
        string? IdpRefreshToken,
        DateTimeOffset? IdpAccessTokenExpiresAt,
        DateTimeOffset ExpiresAtUtc,
        string? TotpChallengeToken = null,
        IReadOnlyList<string>? AvailableMethods = null);
}
