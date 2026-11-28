namespace Reeve.Application.Plugins.ConfigFlow;

public sealed record PendingOAuthTokens(
    string AccessTokenEncrypted,
    string? RefreshTokenEncrypted,
    DateTimeOffset ExpiresAtUtc,
    string Scope);
