using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;

namespace Reeve.Infrastructure.Authentication.OneTime;

internal static class OneTimeTokenExtensions
{
    private const int TokenBytes = 32;

    public static async Task<string> IssueAsync<T>(
        this IOneTimeTokens tokens, string purpose, T value, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));
        await tokens.PutAsync(purpose, token, value, lifetime, cancellationToken);
        return token;
    }

    public static Task PutAsync<T>(
        this IOneTimeTokens tokens, string purpose, string token, T value, TimeSpan lifetime, CancellationToken cancellationToken) =>
        tokens.PutAsync(purpose, token, JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web), lifetime, cancellationToken);

    public static async Task<T?> PeekAsync<T>(
        this IOneTimeTokens tokens, string purpose, string token, CancellationToken cancellationToken)
        where T : class =>
        Read<T>(await tokens.PeekAsync(purpose, token, cancellationToken));

    public static async Task<T?> TakeAsync<T>(
        this IOneTimeTokens tokens, string purpose, string token, CancellationToken cancellationToken)
        where T : class =>
        Read<T>(await tokens.TakeAsync(purpose, token, cancellationToken));

    public static T Read<T>(this OneTimeAttempt attempt)
        where T : class =>
        JsonSerializer.Deserialize<T>(attempt.Payload, JsonSerializerOptions.Web)!;

    private static T? Read<T>(byte[]? payload)
        where T : class =>
        payload is null ? null : JsonSerializer.Deserialize<T>(payload, JsonSerializerOptions.Web);
}
