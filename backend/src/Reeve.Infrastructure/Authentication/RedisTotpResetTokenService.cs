using System.Security.Cryptography;
using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Authentication;

public sealed class RedisTotpResetTokenService(IConnectionMultiplexer redis, ISystemClock clock) : ITotpResetTokenService
{
    public static readonly TimeSpan TokenTtl = TimeSpan.FromMinutes(30);

    internal const string KeyPrefix = "reeve:totp_reset:";

    private readonly IDatabase _db = redis.GetDatabase();

    private static string BuildKey(string token) => $"{KeyPrefix}{token}";

    public async Task<string> IssueResetTokenAsync(
        Guid targetUserId,
        Guid issuedByAdminId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var raw = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToBase64String(raw)
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var payload = new ResetTokenPayload(targetUserId, issuedByAdminId, clock.UtcNow.Add(TokenTtl));
        var json = JsonSerializer.Serialize(payload);

        await _db.StringSetAsync(
            BuildKey(token),
            json,
            expiry: new Expiration(TokenTtl));

        return token;
    }

    public async Task<TotpResetTokenResolution> ResolveAndConsumeAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        cancellationToken.ThrowIfCancellationRequested();

        var raw = await _db.StringGetDeleteAsync(BuildKey(token));

        if (raw.IsNull)
        {
            throw new TotpResetTokenInvalidException();
        }

        ResetTokenPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<ResetTokenPayload>(((string)raw)!);
        }
        catch (JsonException)
        {
            throw new TotpResetTokenInvalidException();
        }

        if (payload is null || payload.ExpiresAt < clock.UtcNow)
        {
            throw new TotpResetTokenInvalidException();
        }

        return new TotpResetTokenResolution(payload.TargetUserId, payload.IssuedByAdminId, payload.ExpiresAt);
    }

    private sealed record ResetTokenPayload(Guid TargetUserId, Guid IssuedByAdminId, DateTimeOffset ExpiresAt);
}
