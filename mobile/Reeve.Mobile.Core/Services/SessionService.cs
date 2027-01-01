using System.Net;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Models;

namespace Reeve.Mobile.Core.Services;

public sealed class SessionService : ISessionService, ISessionManager
{
    private readonly IAuthApiClient authApiClient;
    private readonly IApiConfigurationStore configurationStore;
    private readonly ICookieSessionStore cookieSessionStore;

    private readonly ChallengeBinding challengeBinding;

    private readonly IOidcAuthenticator? oidcAuthenticator;

    private readonly IWebViewSessionBridge? webViewSessionBridge;

    private readonly object initializeGate = new();

    private bool initialized;

    private bool nothingStored;

    private Task? initializeProbe;

    private int sessionEpoch;

    public SessionService(
        IAuthApiClient authApiClient,
        IApiConfigurationStore configurationStore,
        ICookieSessionStore cookieSessionStore,
        ChallengeBinding challengeBinding,
        IOidcAuthenticator? oidcAuthenticator = null,
        IWebViewSessionBridge? webViewSessionBridge = null)
    {
        this.authApiClient = authApiClient;
        this.configurationStore = configurationStore;
        this.cookieSessionStore = cookieSessionStore;
        this.challengeBinding = challengeBinding;
        this.oidcAuthenticator = oidcAuthenticator;
        this.webViewSessionBridge = webViewSessionBridge;
        BaseUrl = ApiServerDefaults.DefaultBaseUrl;
    }

    public event EventHandler? SessionChanged;

    public string BaseUrl { get; private set; }

    public CurrentUserResponse? CurrentUser { get; private set; }

    public bool IsAuthenticated => CurrentUser is not null;

    public SessionStanding Standing
    {
        get
        {
            if (CurrentUser is not null)
            {
                return SessionStanding.SignedIn;
            }

            lock (initializeGate)
            {
                return initialized || nothingStored ? SessionStanding.SignedOut : SessionStanding.Unconfirmed;
            }
        }
    }

    public int SessionEpoch => Volatile.Read(ref sessionEpoch);

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Task probe;
        lock (initializeGate)
        {
            if (initialized)
            {
                return Task.CompletedTask;
            }

            if (initializeProbe is null || initializeProbe.IsCompleted)
            {
                initializeProbe = ProbeSessionAsync();

                _ = initializeProbe.ContinueWith(
                    static probe => _ = probe.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            probe = initializeProbe;
        }

        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled(cancellationToken)
            : probe.WaitAsync(cancellationToken);
    }

    private async Task ProbeSessionAsync()
    {
        var authoritative = false;
        var wasAuthenticated = CurrentUser is not null;

        try
        {
            BaseUrl = TryNormalizeBaseUrl(await configurationStore.GetBaseUrlAsync(CancellationToken.None), out var persistedBaseUrl)
                ? persistedBaseUrl
                : ApiServerDefaults.DefaultBaseUrl;

            await cookieSessionStore.RehydrateAsync(BaseUrl, CancellationToken.None);
            lock (initializeGate)
            {
                nothingStored = !cookieSessionStore.HoldsSession(BaseUrl);
            }

            var epochAtProbeStart = Volatile.Read(ref sessionEpoch);

            try
            {
                var probedUser = await authApiClient.GetCurrentUserAsync(BaseUrl, CancellationToken.None);

                authoritative = true;

                if (Volatile.Read(ref sessionEpoch) != epochAtProbeStart)
                {
                    return;
                }

                CurrentUser = probedUser;

                await cookieSessionStore.PersistAsync(BaseUrl, CancellationToken.None);

                if (!wasAuthenticated && CurrentUser is not null)
                {
                    SessionChanged?.Invoke(this, SessionChangedEventArgs.NotATeardown);
                }
            }
            catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.Unauthorized)
            {
                authoritative = true;

                if (Volatile.Read(ref sessionEpoch) == epochAtProbeStart)
                {
                    await ClearSessionInternalAsync(CancellationToken.None);
                }
            }
            catch (Exception exception) when (
                exception is HttpRequestException
                or JsonException
                or NotSupportedException
                or ApiException
                or OperationCanceledException)
            {
            }
        }
        finally
        {
            lock (initializeGate)
            {
                initialized = initialized || authoritative;
            }
        }
    }

    public async Task SetBaseUrlAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeBaseUrl(baseUrl, out var normalized))
        {
            throw new ArgumentException(
                "Enter a valid server address, for example https://home.example.com.");
        }

        var changed = !string.Equals(BaseUrl, normalized, StringComparison.Ordinal);
        BaseUrl = normalized;
        await configurationStore.SetBaseUrlAsync(BaseUrl, cancellationToken);

        if (changed)
        {
            SessionChanged?.Invoke(this, SessionChangedEventArgs.NotATeardown);
        }
    }

    public async Task<LoginClientResponse> LoginAsync(string userName, string password, CancellationToken cancellationToken = default)
    {
        LoginClientResponse response;
        try
        {
            response = await authApiClient.LoginAsync(
                BaseUrl,
                new LoginRequest(userName, password) { BindingVerifier = challengeBinding.Mint() },
                cancellationToken);
        }
        catch
        {
            challengeBinding.Clear();
            throw;
        }

        if (!response.Requires2Fa || string.IsNullOrWhiteSpace(response.ChallengeToken))
        {
            challengeBinding.Clear();
        }

        if (response.User is not null)
        {
            await SaveAuthenticatedAsync(response.User, cancellationToken);
        }

        return response;
    }

    public async Task<LoginClientResponse> VerifyTwoFactorAsync(
        string challengeToken,
        string? totp,
        string? backupCode,
        CancellationToken cancellationToken = default)
    {
        var response = await authApiClient.VerifyTwoFactorAsync(
            BaseUrl,
            new TotpLoginVerifyRequest(challengeToken, totp, backupCode)
            {
                BindingVerifier = challengeBinding.Verifier,
            },
            cancellationToken);

        if (response.User is not null)
        {
            challengeBinding.Clear();
            await SaveAuthenticatedAsync(response.User, cancellationToken);
        }

        return response;
    }

    public Task<WebAuthnBeginAssertionResponse> BeginPasskeyAsync(string challengeToken, CancellationToken cancellationToken = default)
    {
        return authApiClient.BeginWebAuthnAssertionAsync(
            BaseUrl,
            new WebAuthnBeginAssertionRequest(challengeToken)
            {
                BindingVerifier = challengeBinding.Verifier,
            },
            cancellationToken);
    }

    public async Task<LoginClientResponse> CompletePasskeyAsync(
        string challengeToken,
        string assertionResponseJson,
        CancellationToken cancellationToken = default)
    {
        var response = await authApiClient.VerifyWebAuthnAssertionAsync(
            BaseUrl,
            new WebAuthnVerifyAssertionRequest(challengeToken, assertionResponseJson)
            {
                BindingVerifier = challengeBinding.Verifier,
            },
            cancellationToken);

        if (response.User is not null)
        {
            challengeBinding.Clear();
            await SaveAuthenticatedAsync(response.User, cancellationToken);
        }

        return response;
    }

    public async Task<CurrentUserResponse> ChangeBootstrapPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        var user = await authApiClient.ChangeBootstrapPasswordAsync(
            BaseUrl,
            new ChangeBootstrapPasswordRequest(currentPassword, newPassword),
            cancellationToken);

        await SaveAuthenticatedAsync(user, cancellationToken);
        return user;
    }

    public Task<LoginOptionsResponse> GetLoginOptionsAsync(CancellationToken cancellationToken = default)
    {
        return authApiClient.GetLoginOptionsAsync(BaseUrl, cancellationToken);
    }

    public Task<IReadOnlyCollection<OidcProviderSummaryResponse>> GetOidcProvidersAsync(CancellationToken cancellationToken = default)
    {
        return authApiClient.GetOidcProvidersAsync(BaseUrl, cancellationToken);
    }

    public async Task<LoginClientResponse> SignInWithOidcAsync(Guid providerId, CancellationToken cancellationToken = default)
    {
        if (oidcAuthenticator is null)
        {
            throw new NotSupportedException(
                "External sign-in is unavailable in this build. Please sign in with your user name and password.");
        }

        var bindingVerifier = challengeBinding.Mint();

        try
        {
            var bindingChallenge = OidcBindingChallenge.Compute(bindingVerifier);

            var startUri = new Uri(
                new Uri(BaseUrl),
                $"/api/auth/oidc/start?providerId={providerId:D}" +
                $"&client={NativeOidcDefaults.NativeClient}" +
                $"&bindingChallenge={Uri.EscapeDataString(bindingChallenge)}");

            var callbackUri = await oidcAuthenticator.AuthenticateAsync(
                startUri, new Uri(NativeOidcCallback.Url), cancellationToken);

            var parameters = ParseQueryString(callbackUri);

            if (parameters.TryGetValue("error", out var error) && !string.IsNullOrWhiteSpace(error))
            {
                throw new ApiException(400, "External sign-in did not complete. Please try again.");
            }

            if (!parameters.TryGetValue("handoff", out var handoff) || string.IsNullOrWhiteSpace(handoff))
            {
                throw new ApiException(400, "External sign-in did not return a usable result. Please try again.");
            }

            var response = await authApiClient.ExchangeNativeOidcAsync(
                BaseUrl, new OidcNativeExchangeRequest(handoff, bindingVerifier), cancellationToken);

            if (!response.Requires2Fa || string.IsNullOrWhiteSpace(response.ChallengeToken))
            {
                challengeBinding.Clear();
            }

            if (response.User is not null)
            {
                await SaveAuthenticatedAsync(response.User, cancellationToken);
            }

            return response;
        }
        catch
        {
            challengeBinding.Clear();
            throw;
        }
    }

    private static Dictionary<string, string> ParseQueryString(Uri callbackUri)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var query = callbackUri.Query;
        if (query.StartsWith('?'))
        {
            query = query[1..];
        }

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            result[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
        }

        return result;
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        if (CurrentUser is null)
        {
            return;
        }

        try
        {
            await authApiClient.LogoutAsync(BaseUrl, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }

        await ClearSessionInternalAsync(cancellationToken);
    }

    public Task NotifyUnauthorizedAsync(CancellationToken cancellationToken = default)
    {
        return ClearSessionInternalAsync(cancellationToken);
    }

    private async Task SaveAuthenticatedAsync(CurrentUserResponse user, CancellationToken cancellationToken)
    {
        CurrentUser = user;
        MarkSessionResolved();
        Interlocked.Increment(ref sessionEpoch);
        await configurationStore.SetBaseUrlAsync(BaseUrl, cancellationToken);
        await cookieSessionStore.PersistAsync(BaseUrl, cancellationToken);

        SessionChanged?.Invoke(this, SessionChangedEventArgs.NotATeardown);
    }

    private async Task ClearSessionInternalAsync(CancellationToken cancellationToken)
    {
        CurrentUser = null;
        MarkSessionResolved();
        Interlocked.Increment(ref sessionEpoch);
        try
        {
            await cookieSessionStore.ClearAsync(BaseUrl, cancellationToken);

            webViewSessionBridge?.Clear(BaseUrl);
        }
        catch
        {
        }

        SessionChanged?.Invoke(this, SessionChangedEventArgs.AuthoritativeTeardown);
    }

    private void MarkSessionResolved()
    {
        lock (initializeGate)
        {
            initialized = true;
        }
    }

    private static bool TryNormalizeBaseUrl(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        normalized = trimmed;
        return true;
    }
}
