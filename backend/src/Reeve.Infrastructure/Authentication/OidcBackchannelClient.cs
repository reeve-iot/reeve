using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Authentication;

public interface IOidcBackchannelClient
{
    Task<OidcExchangeResult> ExchangeCodeForUserAsync(OidcBackchannelRequest request, CancellationToken cancellationToken = default);

    Task<OidcRefreshAnswer> RefreshTokensAsync(OidcRefreshRequest request, CancellationToken cancellationToken = default);

    Task<OidcExchangeResult> ValidateRefreshAsync(OidcRefreshRequest request, OidcRefreshAnswer answer, CancellationToken cancellationToken = default);
}

public sealed record OidcRefreshAnswer(string? IdToken, string RefreshToken, int? ExpiresIn);

public sealed record OidcExchangeResult(
    OidcAuthenticatedUser User,
    string? IdpRefreshToken,
    DateTimeOffset? IdpAccessTokenExpiresAt,
    DateTimeOffset? AuthenticatedAtUtc = null);

public sealed record OidcBackchannelRequest(
    string ProviderName,
    string Issuer,
    string MetadataAddress,
    string TokenEndpoint,
    string ClientId,
    string? ClientSecret,
    string Code,
    string RedirectUri,
    string ExpectedNonce,
    string CodeVerifier,
    string? RolesClaimName = null);

public sealed record OidcRefreshRequest(
    string ProviderName,
    string Issuer,
    string MetadataAddress,
    string TokenEndpoint,
    string ClientId,
    string? ClientSecret,
    string RefreshToken,
    string? RolesClaimName = null);

public sealed class OidcBackchannelClient(
    HttpClient httpClient,
    IMemoryCache memoryCache,
    IConfiguration configuration,
    ILogger<OidcBackchannelClient> logger,
    OidcSigningKeyRefetchGate signingKeyRefetchGate) : IOidcBackchannelClient
{
    public const string AllowPrivateMetadataKey = "Authentication:Oidc:AllowPrivateMetadata";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ConfigurationCacheLifetime = TimeSpan.FromMinutes(15);
    private readonly HttpClient httpClient = httpClient;
    private readonly IMemoryCache memoryCache = memoryCache;
    private readonly IConfiguration configuration = configuration;
    private readonly ILogger<OidcBackchannelClient> logger = logger;
    private readonly JwtSecurityTokenHandler tokenHandler = new();

    public async Task<OidcExchangeResult> ExchangeCodeForUserAsync(OidcBackchannelRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            throw new InvalidOidcCallbackException("The OIDC callback did not include an authorization code.");
        }

        var tokenPayload = await ExchangeCodeAsync(request, cancellationToken);
        var validated = await ValidateIdTokenAsync(tokenPayload.IdToken, request.Issuer, request.MetadataAddress, request.ClientId, request.ExpectedNonce, request.RolesClaimName, request.ProviderName, cancellationToken);

        DateTimeOffset? expiresAt = tokenPayload.ExpiresIn.HasValue
            ? DateTimeOffset.UtcNow.AddSeconds(tokenPayload.ExpiresIn.Value)
            : null;

        return new OidcExchangeResult(validated.User, tokenPayload.RefreshToken, expiresAt, validated.AuthenticatedAtUtc);
    }

    public async Task<OidcRefreshAnswer> RefreshTokensAsync(OidcRefreshRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            throw new InvalidOidcCallbackException("The OIDC refresh token is missing.");
        }

        var tokenPayload = await RefreshTokensInternalAsync(request, cancellationToken);
        return new OidcRefreshAnswer(tokenPayload.IdToken, tokenPayload.RefreshToken ?? request.RefreshToken, tokenPayload.ExpiresIn);
    }

    public async Task<OidcExchangeResult> ValidateRefreshAsync(OidcRefreshRequest request, OidcRefreshAnswer answer, CancellationToken cancellationToken = default)
    {
        var validated = await ValidateIdTokenAsync(answer.IdToken, request.Issuer, request.MetadataAddress, request.ClientId, null, request.RolesClaimName, request.ProviderName, cancellationToken);

        DateTimeOffset? expiresAt = answer.ExpiresIn.HasValue
            ? DateTimeOffset.UtcNow.AddSeconds(answer.ExpiresIn.Value)
            : null;

        return new OidcExchangeResult(validated.User, answer.RefreshToken, expiresAt, validated.AuthenticatedAtUtc);
    }

    private async Task<ValidatedIdToken> ValidateIdTokenAsync(
        string? idToken,
        string issuer,
        string metadataAddress,
        string clientId,
        string? expectedNonce,
        string? rolesClaimName,
        string providerName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idToken))
        {
            throw new InvalidOidcCallbackException("The OIDC token response did not include an ID token.");
        }

        var oidcConfiguration = await LoadConfigurationAsync(issuer, metadataAddress, cancellationToken);
        ClaimsPrincipal principal;
        SecurityToken validatedToken;
        try
        {
            principal = tokenHandler.ValidateToken(
                idToken,
                CreateIdTokenValidationParameters(issuer, clientId, oidcConfiguration.SigningKeys),
                out validatedToken);
        }
        catch (SecurityTokenSignatureKeyNotFoundException exception)
        {
            var refetched = await RefetchConfigurationAsync(issuer, metadataAddress, cancellationToken)
                ?? throw RefuseIdToken(exception, providerName);
            try
            {
                principal = tokenHandler.ValidateToken(
                    idToken,
                    CreateIdTokenValidationParameters(issuer, clientId, refetched.SigningKeys),
                    out validatedToken);
            }
            catch (SecurityTokenException retryException)
            {
                throw RefuseIdToken(retryException, providerName);
            }
        }
        catch (SecurityTokenException exception)
        {
            throw RefuseIdToken(exception, providerName);
        }

        WarnOnLapsedSigningCertificate(validatedToken, providerName);

        if (expectedNonce != null)
        {
            var nonce = principal.FindFirstValue("nonce");
            if (!string.Equals(nonce, expectedNonce, StringComparison.Ordinal))
            {
                throw new InvalidOidcCallbackException("The OIDC ID token nonce is invalid.");
            }
        }

        var subject = principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue(JwtRegisteredClaimNames.Sub)
            ?? principal.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new InvalidOidcCallbackException("The OIDC ID token did not include a subject identifier.");
        }

        var email = NormalizeOptional(principal.FindFirstValue(ClaimTypes.Email) ?? principal.FindFirstValue("email"));
        var emailVerifiedClaim = principal.FindFirstValue("email_verified");
        var emailVerified = ParseEmailVerified(emailVerifiedClaim);
        var displayName = NormalizeOptional(principal.FindFirstValue(ClaimTypes.Name) ?? principal.FindFirstValue("name") ?? principal.FindFirstValue("preferred_username"));
        var userName = NormalizeOptional(principal.FindFirstValue(ClaimTypes.Upn) ?? principal.FindFirstValue("preferred_username") ?? principal.FindFirstValue("nickname"));

        var roles = ReadIdpRoles(principal, rolesClaimName);

        var authenticatedAt = ParseAuthenticationTime(
            principal.FindFirstValue("auth_time") ?? principal.FindFirstValue(ClaimTypes.AuthenticationInstant));

        var user = new OidcAuthenticatedUser(subject.Trim(), email, emailVerified, displayName, userName, providerName, roles)
        {
            EmailVerifiedClaimPresent = !string.IsNullOrWhiteSpace(emailVerifiedClaim),
        };

        return new ValidatedIdToken(user, authenticatedAt);
    }

    private InvalidOidcCallbackException RefuseIdToken(SecurityTokenException exception, string providerName)
    {
        logger.LogWarning(exception, "The ID token from OIDC provider {ProviderName} failed validation.", providerName);
        return new InvalidOidcCallbackException("The identity provider's ID token could not be validated.");
    }

    private void WarnOnLapsedSigningCertificate(SecurityToken validatedToken, string providerName)
    {
        if (validatedToken.SigningKey is X509SecurityKey { Certificate: { } certificate }
            && certificate.NotAfter.ToUniversalTime() < DateTime.UtcNow)
        {
            logger.LogWarning(
                "OIDC provider {ProviderName} signs ID tokens with a certificate that expired on {ExpiredAtUtc:u}. Sign-in still works, but rotate the provider's signing certificate.",
                providerName,
                certificate.NotAfter.ToUniversalTime());
        }
    }

    internal static TokenValidationParameters CreateIdTokenValidationParameters(
        string issuer,
        string clientId,
        IEnumerable<SecurityKey> signingKeys) => new()
    {
        ValidateIssuer = true,
        ValidIssuer = issuer,
        ValidateAudience = true,
        ValidAudience = clientId,
        ValidateIssuerSigningKey = false,
        IssuerSigningKeys = signingKeys,
        RequireSignedTokens = true,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        ClockSkew = TimeSpan.FromMinutes(1),
        NameClaimType = ClaimTypes.Name
    };

    internal static IReadOnlyList<string> ReadIdpRoles(ClaimsPrincipal principal, string? rolesClaimName)
    {
        if (string.IsNullOrWhiteSpace(rolesClaimName))
        {
            return [];
        }

        var configuredName = rolesClaimName.Trim();
        var mappedName = JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.TryGetValue(configuredName, out var mapped)
            ? mapped
            : null;

        var roles = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in principal.Claims)
        {
            if (!ClaimCarriesConfiguredRoles(claim, configuredName, mappedName))
            {
                continue;
            }

            if (seen.Add(claim.Value))
            {
                roles.Add(claim.Value);
            }
        }

        return roles;
    }

    private static bool ClaimCarriesConfiguredRoles(Claim claim, string configuredName, string? mappedName)
    {
        if (string.Equals(claim.Type, configuredName, StringComparison.Ordinal))
        {
            return true;
        }

        if (mappedName is null || !string.Equals(claim.Type, mappedName, StringComparison.Ordinal))
        {
            return false;
        }

        return !claim.Properties.TryGetValue(JwtSecurityTokenHandler.ShortClaimTypeProperty, out var wireName)
            || string.Equals(wireName, configuredName, StringComparison.Ordinal);
    }

    internal static DateTimeOffset? ParseAuthenticationTime(string? claimValue)
    {
        if (string.IsNullOrWhiteSpace(claimValue))
        {
            return null;
        }

        if (!double.TryParse(claimValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            return null;
        }

        var truncated = Math.Truncate(seconds);
        if (truncated is < -62135596800d or > 253402300799d)
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeSeconds((long)truncated);
    }

    private sealed record ValidatedIdToken(OidcAuthenticatedUser User, DateTimeOffset? AuthenticatedAtUtc);

    internal static bool ParseEmailVerified(string? claimValue)
    {
        if (string.IsNullOrWhiteSpace(claimValue))
        {
            return false;
        }

        var normalized = claimValue.Trim();
        return bool.TryParse(normalized, out var parsed)
            ? parsed
            : normalized is "1" || normalized.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<OidcTokenPayload> ExchangeCodeAsync(OidcBackchannelRequest request, CancellationToken cancellationToken)
    {
        ValidateAddress(request.TokenEndpoint);
        using var message = new HttpRequestMessage(HttpMethod.Post, request.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(BuildTokenRequest(request))
        };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return await SendTokenRequestAsync(message, isRefresh: false, cancellationToken);
    }

    private async Task<OidcTokenPayload> RefreshTokensInternalAsync(OidcRefreshRequest request, CancellationToken cancellationToken)
    {
        ValidateAddress(request.TokenEndpoint);
        using var message = new HttpRequestMessage(HttpMethod.Post, request.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(BuildRefreshRequest(request))
        };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return await SendTokenRequestAsync(message, isRefresh: true, cancellationToken);
    }

    private async Task<OidcTokenPayload> SendTokenRequestAsync(HttpRequestMessage message, bool isRefresh, CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (isRefresh && response.StatusCode == HttpStatusCode.BadRequest && ReadTokenError(payload) == "invalid_grant")
            {
                throw new OidcRefreshTokenRejectedException($"The OIDC token endpoint refused the refresh token ({(int)response.StatusCode}).");
            }

            throw new InvalidOidcCallbackException($"The OIDC token endpoint rejected the request ({(int)response.StatusCode}).");
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOidcCallbackException("The OIDC token response format is invalid.");
            }

            if (TryReadString(document.RootElement, "error") is { Length: > 0 } tokenError)
            {
                if (isRefresh && tokenError == "invalid_grant")
                {
                    throw new OidcRefreshTokenRejectedException("The OIDC token endpoint refused the refresh token.");
                }

                var description = TryReadString(document.RootElement, "error_description");
                throw new InvalidOidcCallbackException(string.IsNullOrWhiteSpace(description) ? $"OIDC token exchange failed: {tokenError}." : $"OIDC token exchange failed: {description}");
            }

            return new OidcTokenPayload(
                TryReadString(document.RootElement, "access_token"),
                TryReadString(document.RootElement, "id_token"),
                TryReadString(document.RootElement, "token_type"),
                TryReadString(document.RootElement, "refresh_token"),
                document.RootElement.TryGetProperty("expires_in", out var expiresIn) && expiresIn.ValueKind == JsonValueKind.Number ? expiresIn.GetInt32() : null);
        }
        catch (JsonException)
        {
            throw new InvalidOidcCallbackException("The OIDC token response could not be parsed.");
        }
    }

    private async Task<OpenIdConnectConfiguration> LoadConfigurationAsync(string issuer, string metadataAddress, CancellationToken cancellationToken)
    {
        ValidateAddress(metadataAddress);
        var oidcConfiguration = await memoryCache.GetOrCreateAsync(
            ConfigurationCacheKey(metadataAddress),
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = ConfigurationCacheLifetime;
                return await RetrieveConfigurationAsync(metadataAddress, cancellationToken);
            }) ?? throw new InvalidOidcCallbackException("The OIDC provider metadata could not be loaded.");

        return EnsureUsable(oidcConfiguration, issuer);
    }

    private async Task<OpenIdConnectConfiguration?> RefetchConfigurationAsync(string issuer, string metadataAddress, CancellationToken cancellationToken)
    {
        var refetch = signingKeyRefetchGate.Refetch(metadataAddress, () => RefetchUsableConfigurationAsync(issuer, metadataAddress));

        try
        {
            return await refetch.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Refetching the OIDC provider metadata at {MetadataAddress} timed out.", metadataAddress);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not InvalidOidcCallbackException)
        {
            logger.LogWarning(exception, "Refetching the OIDC provider metadata at {MetadataAddress} failed.", metadataAddress);
            return null;
        }
    }

    private async Task<OpenIdConnectConfiguration> RefetchUsableConfigurationAsync(string issuer, string metadataAddress)
    {
        var refetched = EnsureUsable(await RetrieveConfigurationAsync(metadataAddress, CancellationToken.None), issuer);
        memoryCache.Set(ConfigurationCacheKey(metadataAddress), refetched, ConfigurationCacheLifetime);
        return refetched;
    }

    internal static string ConfigurationCacheKey(string metadataAddress) => $"oidc-backchannel-configuration:{metadataAddress}";

    internal static void ForgetConfiguration(IMemoryCache cache, string metadataAddress) => cache.Remove(ConfigurationCacheKey(metadataAddress));

    private Task<OpenIdConnectConfiguration> RetrieveConfigurationAsync(string metadataAddress, CancellationToken cancellationToken)
    {
        var documentRetriever = new HttpDocumentRetriever(httpClient)
        {
            RequireHttps = !configuration.GetValue<bool>("Authentication:Oidc:AllowInsecureMetadata")
        };
        var configurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(metadataAddress, new OpenIdConnectConfigurationRetriever(), documentRetriever);
        return configurationManager.GetConfigurationAsync(cancellationToken);
    }

    private static OpenIdConnectConfiguration EnsureUsable(OpenIdConnectConfiguration oidcConfiguration, string issuer)
    {
        if (oidcConfiguration.SigningKeys.Count == 0)
        {
            throw new InvalidOidcCallbackException("The OIDC provider metadata did not include signing keys.");
        }

        if (!string.Equals(oidcConfiguration.Issuer, issuer, StringComparison.Ordinal))
        {
            throw new InvalidOidcCallbackException("The OIDC provider metadata issuer does not match the configured issuer.");
        }

        return oidcConfiguration;
    }

    private static IEnumerable<KeyValuePair<string, string>> BuildTokenRequest(OidcBackchannelRequest request)
    {
        var values = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("client_id", request.ClientId),
            new("code", request.Code),
            new("redirect_uri", request.RedirectUri),
            new("code_verifier", request.CodeVerifier)
        };

        if (!string.IsNullOrWhiteSpace(request.ClientSecret))
        {
            values.Add(new KeyValuePair<string, string>("client_secret", request.ClientSecret));
        }

        return values;
    }

    private static IEnumerable<KeyValuePair<string, string>> BuildRefreshRequest(OidcRefreshRequest request)
    {
        var values = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "refresh_token"),
            new("client_id", request.ClientId),
            new("refresh_token", request.RefreshToken)
        };

        if (!string.IsNullOrWhiteSpace(request.ClientSecret))
        {
            values.Add(new KeyValuePair<string, string>("client_secret", request.ClientSecret));
        }

        return values;
    }

    private static string? ReadTokenError(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object ? TryReadString(document.RootElement, "error") : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private void ValidateAddress(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            throw new InvalidOidcCallbackException("The OIDC address is not a valid absolute URI.");
        }

        if (uri.Scheme != Uri.UriSchemeHttps && !configuration.GetValue<bool>("Authentication:Oidc:AllowInsecureMetadata"))
        {
            throw new InvalidOidcCallbackException("The OIDC address must use the https scheme.");
        }
    }

    private sealed record OidcTokenPayload(string? AccessToken, string? IdToken, string? TokenType, string? RefreshToken, int? ExpiresIn);
}
