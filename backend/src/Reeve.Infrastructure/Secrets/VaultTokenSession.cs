using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using System.Text.Json;
using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public sealed class VaultAuthenticationOptions
{
    public string Method { get; set; } = "token";
    public VaultTokenAuthOptions Token { get; set; } = new();
    public VaultAppRoleAuthOptions AppRole { get; set; } = new();
    public VaultKubernetesAuthOptions Kubernetes { get; set; } = new();
}

public sealed class VaultTokenAuthOptions { public string? File { get; set; } }
public sealed class VaultAppRoleAuthOptions { public VaultCredentialFileOptions RoleId { get; set; } = new(); public VaultCredentialFileOptions SecretId { get; set; } = new(); }
public sealed class VaultCredentialFileOptions { public string? File { get; set; } }
public sealed class VaultKubernetesAuthOptions
{
    public string MountPath { get; set; } = "kubernetes";
    public string? Role { get; set; }
    public string? Audience { get; set; }
    public string? ServiceAccountTokenFile { get; set; }
}

public sealed class VaultTokenSession(HttpClient client, Uri address, string? namespaceName, VaultAuthenticationOptions options, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? token;
    private string? fileToken;
    private DateTimeOffset? renewAt;
    private long renewAtTicks = long.MinValue;
    private DateTimeOffset? expiresAt;
    private bool renewable;
    private bool tokenValidated;
    private DateTimeOffset? refreshNotBefore;
    private DateTimeOffset? lastHealthLookupAt;
    private string? lastVerifiedRejectedToken;
    private DateTimeOffset? lastVerifiedRejectedAt;
    private Exception? lastRefreshFailure;
    private string? authFailure;
    private string? healthFailure;
    private string? refusedFileToken;
    private DateTimeOffset refusedFileTokenAt;
    private DateTimeOffset? lastObservedExpiry;
    private string? failedRecoveryToken;
    private DateTimeOffset failedRecoveryAt;
    private SecretProviderException? failedRecovery;
    public string? LastAuthFailure => healthFailure ?? authFailure;
    public DateTimeOffset? NextRenewalAt => Volatile.Read(ref renewAtTicks) is var ticks && ticks != long.MinValue
        ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    public void SetHealthFailure(string? reason) => healthFailure = reason;

    public async Task ValidateTokenForHealthAsync(CancellationToken cancellationToken)
    {
        _ = await GetTokenAsync(cancellationToken);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var now = clock.GetUtcNow();
            if (token is null || lastHealthLookupAt is not null && now - lastHealthLookupAt < TimeSpan.FromSeconds(30)) return;
            _ = await ValidateOrRecoverTokenAsync(token, cancellationToken, gateHeld: true);
            lastHealthLookupAt = clock.GetUtcNow();
        }
        finally { gate.Release(); }
    }

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (IsTokenFileMethod()) await RefreshTokenFileIfChangedAsync(cancellationToken);
            var now = clock.GetUtcNow();
            var refreshDue = IsRefreshDue(now);
            if (refreshDue && refreshNotBefore is not null && now < refreshNotBefore)
                return ServeTokenDuringRefreshBackoff(now);
            await LoginOrRenewIfNeededAsync(cancellationToken);
            return RequireLiveToken();
        }
        catch (Exception exception)
        {
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            RecordFailure(exception);
            ScheduleRetryWhenRefreshIsDue(exception);
            if (CanServeCachedTokenAfter(exception)) return token;
            throw;
        }
        finally { gate.Release(); }
    }

    private bool IsRefreshDue(DateTimeOffset now) =>
        token is null || !tokenValidated || renewAt is not null && now >= renewAt;

    private async Task LoginOrRenewIfNeededAsync(CancellationToken cancellationToken)
    {
        if (token is null || !tokenValidated) await LoginOrLookupAsync(cancellationToken);
        if (renewAt is not null && clock.GetUtcNow() >= renewAt) await RenewDueAsync(cancellationToken);
    }

    private string RequireLiveToken()
    {
        if (token is null || expiresAt is not null && clock.GetUtcNow() >= expiresAt)
            throw Unavailable("Vault authentication token is expired or unavailable.");
        return token;
    }

    private string ServeTokenDuringRefreshBackoff(DateTimeOffset now)
    {
        if (tokenValidated && token is not null && (expiresAt is null || now < expiresAt)) return token;
        throw Unavailable("Vault authentication refresh is waiting to retry after a failure.", lastRefreshFailure);
    }

    private void ScheduleRetryWhenRefreshIsDue(Exception exception)
    {
        if (token is null || !tokenValidated || renewAt is not null && clock.GetUtcNow() >= renewAt)
            ScheduleRefreshRetry(exception);
    }

    [MemberNotNullWhen(true, nameof(token))]
    private bool CanServeCachedTokenAfter(Exception exception) =>
        token is not null && tokenValidated && (expiresAt is null || clock.GetUtcNow() < expiresAt) &&
        (exception is HttpRequestException || exception is SecretProviderException
            { Kind: SecretProviderFailureKind.Unavailable or SecretProviderFailureKind.Forbidden });

    public async Task MaintainAsync(CancellationToken cancellationToken)
    {
        try { _ = await GetTokenAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) { RecordFailure(exception); }
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativeUri, CancellationToken cancellationToken)
    {
        var observedToken = await GetTokenAsync(cancellationToken);
        var response = await SendWithTokenAsync(method, relativeUri, observedToken, cancellationToken);
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized))
            return response;
        response.Dispose();
        var replacement = await ValidateOrRecoverTokenAsync(observedToken, cancellationToken);
        if (replacement is null) throw Forbidden("Vault denied access to the requested secret path.");
        return await SendWithTokenAsync(method, relativeUri, replacement, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendWithTokenAsync(HttpMethod method, string relativeUri, string tokenValue, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(method, relativeUri, tokenValue);
        return await SendHttpAsync(request, cancellationToken);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativeUri, string? tokenValue)
    {
        var request = new HttpRequestMessage(method, new Uri(address, relativeUri));
        if (!string.IsNullOrEmpty(tokenValue)) request.Headers.Add("X-Vault-Token", tokenValue);
        AddNamespace(request);
        return request;
    }

    private async Task<string?> ValidateOrRecoverTokenAsync(string rejectedToken, CancellationToken cancellationToken, bool gateHeld = false)
    {
        if (!gateHeld) await gate.WaitAsync(cancellationToken);
        try
        {
            if (!StringComparer.Ordinal.Equals(token, rejectedToken)) return tokenValidated ? token : null;
            if (StringComparer.Ordinal.Equals(failedRecoveryToken, rejectedToken) && failedRecovery is not null &&
                clock.GetUtcNow() - failedRecoveryAt < TimeSpan.FromSeconds(15))
                throw new SecretProviderException(failedRecovery.Kind, failedRecovery.Message, failedRecovery);
            try { return await ValidateOrRecoverCoreAsync(rejectedToken, cancellationToken); }
            catch (Exception exception)
            {
                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
                RecordFailure(exception);
                failedRecoveryToken = rejectedToken;
                failedRecoveryAt = clock.GetUtcNow();
                failedRecovery = exception as SecretProviderException ?? Unavailable(exception.Message, exception);
                if (exception is SecretProviderException { Kind: SecretProviderFailureKind.Unavailable }) ScheduleRefreshRetry(exception);
                throw;
            }
        }
        finally { if (!gateHeld) gate.Release(); }
    }

    private async Task<string?> ValidateOrRecoverCoreAsync(string rejectedToken, CancellationToken cancellationToken)
    {
        if (tokenValidated)
        {
            if (StringComparer.Ordinal.Equals(lastVerifiedRejectedToken, rejectedToken) && lastVerifiedRejectedAt is not null &&
                clock.GetUtcNow() - lastVerifiedRejectedAt < TimeSpan.FromSeconds(5)) return null;
            using var lookup = await SendRawAsync(HttpMethod.Get, "v1/auth/token/lookup-self", rejectedToken, cancellationToken);
            if (lookup.IsSuccessStatusCode)
            {
                using var json = await ParseJsonAsync(lookup, cancellationToken);
                ApplyObservedLease(json.RootElement.GetProperty("data"));
                lastVerifiedRejectedToken = rejectedToken;
                lastVerifiedRejectedAt = clock.GetUtcNow();
                lastHealthLookupAt = clock.GetUtcNow();
                return null;
            }
            if (lookup.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound))
                await EnsureSuccessAsync(lookup, "Vault token lookup");
            tokenValidated = false;
            lastVerifiedRejectedToken = null;
            lastVerifiedRejectedAt = null;
            if (IsTokenFileMethod()) MarkFileTokenRefused(rejectedToken);
        }
        if (IsTokenFileMethod())
        {
            var updated = await ReadFileOrValueAsync(options.Token.File, null, cancellationToken);
            if (string.IsNullOrWhiteSpace(updated) || IsRecentlyRefused(updated))
                throw Forbidden("Vault rejected the token and the token file has not changed.");
            await LookupCandidateAsync(updated, cancellationToken);
            return token ?? throw Forbidden("Vault authentication returned no token.");
        }
        await LoginOrLookupAsync(cancellationToken);
        return token ?? throw Forbidden("Vault authentication returned no token.");
    }

    private async Task RefreshTokenFileIfChangedAsync(CancellationToken cancellationToken)
    {
        var configured = await ReadFileOrValueAsync(options.Token.File, null, cancellationToken);
        if (string.IsNullOrWhiteSpace(configured)) return;
        if (StringComparer.Ordinal.Equals(configured, fileToken)) return;
        if (IsRecentlyRefused(configured))
        {
            if (token is null) throw Forbidden("Vault rejected the configured token.");
            return;
        }
        await LookupCandidateAsync(configured, cancellationToken);
        refreshNotBefore = null;
    }

    private async Task RetryHeldTokenFileAsync(CancellationToken cancellationToken)
    {
        var configured = await ReadFileOrValueAsync(options.Token.File, null, cancellationToken);
        if (string.IsNullOrWhiteSpace(configured) || IsRecentlyRefused(configured))
            throw Forbidden("Vault rejected the token and the token file has not changed.");
        await LookupCandidateAsync(configured, cancellationToken);
        refreshNotBefore = null;
    }

    private void MarkFileTokenRefused(string value)
    {
        refusedFileToken = value;
        refusedFileTokenAt = clock.GetUtcNow();
    }

    private bool IsRecentlyRefused(string value) =>
        StringComparer.Ordinal.Equals(value, refusedFileToken) && clock.GetUtcNow() - refusedFileTokenAt < TimeSpan.FromSeconds(15);

    private async Task LookupCandidateAsync(string candidate, CancellationToken cancellationToken)
    {
        using var response = await SendRawAsync(HttpMethod.Get, "v1/auth/token/lookup-self", candidate, cancellationToken);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            MarkFileTokenRefused(candidate);
            throw Forbidden("Vault rejected the configured token.");
        }
        await EnsureSuccessAsync(response, "Vault token lookup");
        using var json = await ParseJsonAsync(response, cancellationToken);
        ApplyLease(json.RootElement.GetProperty("data"));
        token = fileToken = candidate;
        refusedFileToken = null;
        tokenValidated = true;
        lastVerifiedRejectedToken = null;
        lastVerifiedRejectedAt = null;
        lastHealthLookupAt = clock.GetUtcNow();
        lastRefreshFailure = null;
        authFailure = null;
    }

    private async Task LoginOrLookupAsync(CancellationToken cancellationToken)
    {
        var method = options.Method.ToLowerInvariant();
        if (method == "token")
        {
            if (token is null) await RefreshTokenFileIfChangedAsync(cancellationToken);
            else await RetryHeldTokenFileAsync(cancellationToken);
            return;
        }

        string path;
        string body;
        if (method == "approle")
        {
            path = "v1/auth/approle/login";
            var roleId = await ReadFileOrValueAsync(options.AppRole.RoleId.File, null, cancellationToken);
            var secretId = await ReadFileOrValueAsync(options.AppRole.SecretId.File, null, cancellationToken);
            body = JsonSerializer.Serialize(new { role_id = roleId, secret_id = secretId });
        }
        else if (method == "kubernetes")
        {
            path = $"v1/auth/{Uri.EscapeDataString(options.Kubernetes.MountPath.Trim('/'))}/login";
            var jwt = await ReadCredentialFileAsync(options.Kubernetes.ServiceAccountTokenFile!, cancellationToken);
            EnsureProjectedAudience(jwt);
            body = JsonSerializer.Serialize(new { role = options.Kubernetes.Role, jwt });
        }
        else throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, $"Unsupported Vault authentication method '{options.Method}'.");

        using var request = CreateRequest(HttpMethod.Post, path, null);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await SendHttpAsync(request, cancellationToken);
        await AcceptAuthResponseAsync(response, cancellationToken);
    }

    private async Task RenewDueAsync(CancellationToken cancellationToken)
    {
        if (renewAt is null || clock.GetUtcNow() < renewAt) return;
        if (!renewable)
        {
            await ReplaceNonRenewableTokenAsync(cancellationToken);
            return;
        }
        using var response = await SendRawAsync(HttpMethod.Post, "v1/auth/token/renew-self", token, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            await AcceptAuthResponseAsync(response, cancellationToken);
            return;
        }
        if ((int)response.StatusCode == 400)
        {
            await ReplaceTokenRefusedForRenewalAsync(cancellationToken);
            return;
        }
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            await RecoverTokenDeniedForRenewalAsync(cancellationToken);
            return;
        }
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw Unavailable("Vault token renewal endpoint was not found.");
        await EnsureSuccessAsync(response, "Vault token renewal");
    }

    private async Task ReplaceNonRenewableTokenAsync(CancellationToken cancellationToken)
    {
        if (IsTokenFileMethod())
        {
            var updated = await ReadFileOrValueAsync(options.Token.File, null, cancellationToken);
            if (!string.IsNullOrWhiteSpace(updated) && !StringComparer.Ordinal.Equals(updated, fileToken))
            {
                await LookupCandidateAsync(updated, cancellationToken);
            }
            else SetRenewalAt(null);
        }
        else await LoginOrLookupAsync(cancellationToken);
    }

    private async Task ReplaceTokenRefusedForRenewalAsync(CancellationToken cancellationToken)
    {
        if (IsTokenFileMethod())
        {
            var currentFileToken = await ReadFileOrValueAsync(options.Token.File, null, cancellationToken);
            if (!string.IsNullOrWhiteSpace(currentFileToken) && !StringComparer.Ordinal.Equals(currentFileToken, fileToken))
            {
                renewable = false;
                await LookupCandidateAsync(currentFileToken, cancellationToken);
            }
            else
            {
                renewable = false;
                SetRenewalAt(null);
            }
        }
        else
        {
            renewable = false;
            await LoginOrLookupAsync(cancellationToken);
        }
    }

    private async Task RecoverTokenDeniedForRenewalAsync(CancellationToken cancellationToken)
    {
        var replacement = await ValidateOrRecoverTokenAsync(token!, cancellationToken, gateHeld: true);
        if (replacement is null)
        {
            renewable = false;
            if (lastObservedExpiry > expiresAt) expiresAt = lastObservedExpiry;
            SetRenewalAt(expiresAt is null ? null : expiresAt.Value.AddSeconds(-1));
        }
    }

    private async Task AcceptAuthResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw Forbidden("Vault authentication was refused.");
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, "Vault authentication mount was not found.");
        await EnsureSuccessAsync(response, "Vault authentication");
        using var json = await ParseJsonAsync(response, cancellationToken);
        var auth = json.RootElement.GetProperty("auth");
        var newToken = auth.GetProperty("client_token").GetString();
        if (string.IsNullOrWhiteSpace(newToken)) throw Unavailable("Vault returned an empty client token.");
        ApplyLease(auth);
        token = newToken;
        tokenValidated = true;
        lastVerifiedRejectedToken = null;
        lastVerifiedRejectedAt = null;
        refreshNotBefore = null;
        lastRefreshFailure = null;
        authFailure = null;
    }

    private void ApplyLease(JsonElement lease)
    {
        var seconds = lease.TryGetProperty("lease_duration", out var duration)
            ? duration.GetInt32()
            : lease.TryGetProperty("ttl", out var ttl) ? ttl.GetInt32() : 0;
        renewable = lease.TryGetProperty("renewable", out var renew) && renew.GetBoolean();
        var now = clock.GetUtcNow();
        expiresAt = seconds > 0 ? now.AddSeconds(seconds) : null;
        SetRenewalAt(seconds > 0 ? now.AddSeconds(Math.Max(1, seconds * 0.8)) : null);
        lastObservedExpiry = null;
    }

    private void ApplyObservedLease(JsonElement data)
    {
        var seconds = data.TryGetProperty("ttl", out var ttl) && ttl.ValueKind == JsonValueKind.Number ? ttl.GetInt32() : 0;
        if (seconds <= 0) return;
        var now = clock.GetUtcNow();
        var observedExpiry = now.AddSeconds(seconds);
        lastObservedExpiry = observedExpiry;
        if (expiresAt is not null && observedExpiry >= expiresAt)
        {
            if (!renewable) expiresAt = observedExpiry;
            return;
        }
        expiresAt = observedExpiry;
        var due = now.AddSeconds(Math.Max(1, seconds * 0.8));
        if (renewAt is null || due < renewAt) SetRenewalAt(due);
    }

    private void SetRenewalAt(DateTimeOffset? value)
    {
        renewAt = value;
        Volatile.Write(ref renewAtTicks, value?.UtcTicks ?? long.MinValue);
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string uri, string? tokenValue, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(method, uri, tokenValue);
        if (method == HttpMethod.Post) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return await SendHttpAsync(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendHttpAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try { return await client.SendAsync(request, cancellationToken); }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw Unavailable("Vault request timed out.", exception);
        }
        catch (HttpRequestException exception) { throw Unavailable("Vault endpoint is unavailable.", exception); }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.NotFound) throw new SecretProviderException(SecretProviderFailureKind.NotFound, $"{operation} was not found.");
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) throw Forbidden($"{operation} was forbidden.");
        throw Unavailable($"{operation} failed with HTTP {(int)response.StatusCode}.");
    }

    private static async Task<JsonDocument> ParseJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try { return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken); }
        catch (JsonException exception) { throw Unavailable("Vault returned an invalid or empty JSON response.", exception); }
    }

    private void AddNamespace(HttpRequestMessage request)
    {
        if (!string.IsNullOrWhiteSpace(namespaceName)) request.Headers.Add("X-Vault-Namespace", namespaceName);
    }

    private bool IsTokenFileMethod() => options.Method.Equals("token", StringComparison.OrdinalIgnoreCase);
    private void ScheduleRefreshRetry(Exception exception)
    {
        if (refreshNotBefore is null || clock.GetUtcNow() >= refreshNotBefore)
        {
            lastRefreshFailure = exception;
            refreshNotBefore = clock.GetUtcNow().AddSeconds(15);
        }
    }
    private void EnsureProjectedAudience(string jwt)
    {
        try
        {
            var segments = jwt.Split('.');
            var payload = segments[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var json = JsonDocument.Parse(Convert.FromBase64String(payload));
            var audience = json.RootElement.GetProperty("aud");
            var matches = audience.ValueKind == JsonValueKind.String
                ? StringComparer.Ordinal.Equals(audience.GetString(), options.Kubernetes.Audience)
                : audience.EnumerateArray().Any(value => StringComparer.Ordinal.Equals(value.GetString(), options.Kubernetes.Audience));
            if (!matches) throw Forbidden("Projected ServiceAccount token does not contain the configured Vault audience.");
        }
        catch (SecretProviderException) { throw; }
        catch (Exception exception) when (exception is FormatException or IndexOutOfRangeException or JsonException or InvalidOperationException)
        {
            throw Forbidden("Projected ServiceAccount token is invalid or has no audience claim.");
        }
    }
    private static async Task<string?> ReadFileOrValueAsync(string? file, string? value, CancellationToken cancellationToken)
    {
        var result = file is not null ? await ReadCredentialFileAsync(file, cancellationToken) : value;
        return result?.TrimEnd('\r', '\n');
    }
    private static async Task<string> ReadCredentialFileAsync(string file, CancellationToken cancellationToken)
    {
        try { return await File.ReadAllTextAsync(file, cancellationToken); }
        catch (IOException exception) { throw Unavailable("Vault authentication credential file is unavailable.", exception); }
        catch (UnauthorizedAccessException exception) { throw Unavailable("Vault authentication credential file is inaccessible.", exception); }
    }
    private void RecordFailure(Exception exception) => authFailure = exception is SecretProviderException known ? known.Message : exception.Message;
    private static SecretProviderException Forbidden(string message) => new(SecretProviderFailureKind.Forbidden, message);
    private static SecretProviderException Unavailable(string message, Exception? inner = null) => new(SecretProviderFailureKind.Unavailable, message, inner);
}
