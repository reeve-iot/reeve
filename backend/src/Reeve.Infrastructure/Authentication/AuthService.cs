using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Devices;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Authentication;

public sealed class AuthService(
    ReeveDbContext dbContext,
    IPasswordHasher passwordHasher,
    IPasswordPolicyValidator passwordPolicyValidator,
    ITokenService tokenService,
    ISystemClock systemClock,
    IOidcSettingsReader oidcSettings,
    IOptions<OidcOptions> oidcOptionsAccessor,
    LoginAttemptGate loginAttemptGate,
    IOidcBackchannelClient oidcBackchannelClient,
    DomainMetrics domainMetrics,
    ITotpService totpService,
    IWebAuthnService webAuthnService,
    IBackupCodeService backupCodeService,
    Reeve.Application.Authorization.IAuthorizationService authorizationService,
    IOidcHandoffStore oidcHandoffStore,
    IOptions<BabyMonitorOptions> babyMonitorOptionsAccessor,
    Reeve.Application.Configuration.IManagedFeatures managedFeatures,
    Reeve.Application.Configuration.IDeploymentCapabilities deploymentCapabilities,
    SignInAudit signInAudit,
    ISessionStore sessionStore) : IAuthService
{
    private const string LoginFailureOutcome = "failure";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private static readonly string DummyPasswordHash = PasswordHashTimingFiller.DummyPasswordHash;
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IPasswordHasher passwordHasher = passwordHasher;
    private readonly IPasswordPolicyValidator passwordPolicyValidator = passwordPolicyValidator;
    private readonly ITokenService tokenService = tokenService;
    private readonly ISystemClock systemClock = systemClock;
    private readonly IOidcSettingsReader oidcSettings = oidcSettings;
    private readonly OidcOptions oidcOptions = oidcOptionsAccessor.Value;
    private readonly LoginAttemptGate loginAttemptGate = loginAttemptGate;
    private readonly IOidcBackchannelClient oidcBackchannelClient = oidcBackchannelClient;
    private readonly DomainMetrics domainMetrics = domainMetrics;
    private readonly ITotpService totpService = totpService;
    private readonly IWebAuthnService webAuthnService = webAuthnService;
    private readonly IBackupCodeService backupCodeService = backupCodeService;
    private readonly IOidcHandoffStore oidcHandoffStore = oidcHandoffStore;
    private readonly bool babyMonitorEnabled = babyMonitorOptionsAccessor.Value.Enabled;

    public async Task<LoginResponse> LoginAsync(LoginRequest request, IPAddress? clientAddress, CancellationToken cancellationToken = default)
    {
        var settings = await oidcSettings.ReadAsync(cancellationToken);
        if (settings.DisableLocalLogin && !oidcOptions.AdministratorPasswordSignIn)
        {
            domainMetrics.RecordAuthLogin(LoginFailureOutcome);
            throw new LocalLoginDisabledException();
        }

        var now = systemClock.UtcNow;
        User? user = null;

        var administratorsOnly = settings.DisableLocalLogin;
        if (administratorsOnly)
        {
            user = await RequireAdministratorAsync(request, now, cancellationToken);
        }

        var attempt = await loginAttemptGate.BeginAsync(clientAddress, cancellationToken);
        await RefuseBlockedAttemptAsync(attempt, now, cancellationToken);

        try
        {
            if (!administratorsOnly)
            {
                user = await FindUserByUserNameAsync(request.UserName, cancellationToken);
            }

            var credential = user?.LocalCredential;
            var passwordHash = credential?.PasswordHash ?? DummyPasswordHash;
            var passwordValid = passwordHasher.VerifyPassword(request.Password, passwordHash);

            user = await RequireActiveUserWithValidPasswordAsync(user, passwordValid, request, attempt, now, cancellationToken);

            await loginAttemptGate.ReturnAsync(attempt, CancellationToken.None);

            if (administratorsOnly)
            {
                dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user.Id, "auth.login.administrator_password_used", "auth", "Administrator's password accepted while local login is disabled, allowed by the administrator password sign-in setting. The entry saved with it says whether a session, a password change or a second-factor challenge followed.", null, now));
            }

            await LoadUserRelationsAsync(user, cancellationToken);
            var roles = user.UserRoles.Select(entity => entity.Role).ToArray();
            var permissions = AuthorizationPolicyEvaluator.ResolvePermissions(roles);
            var orderedRoles = roles.Select(entity => entity.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

            var twoFactorChallenge = await IssueTwoFactorChallengeIfEnrolledAsync(user, request, now, cancellationToken);
            if (twoFactorChallenge is not null)
            {
                return twoFactorChallenge;
            }

            // The rotation comes after the second factor: an account that enrolled one (say through an identity
            // provider) while its bootstrap password was never changed must not get in on that password alone. With a
            // factor, the rotation token is issued once the factor checks out (IssuePasswordRotationTokenAsync).
            if (credential!.MustChangePassword)
            {
                var bootstrapToken = tokenService.IssueBootstrapPasswordChangeToken(user, now);
                dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user.Id, "auth.login.password_change_required", "auth", "Bootstrap password rotation required.", null, now));
                await dbContext.SaveChangesAsync(cancellationToken);

                domainMetrics.RecordAuthLogin("success");
                return new LoginResponse(true, bootstrapToken.Token, null, null);
            }

            var session = await CreateSessionAsync(user, orderedRoles, permissions, cancellationToken);
            dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user.Id, "auth.login.succeeded", "auth", "User logged in.", null, now));
            await dbContext.SaveChangesAsync(cancellationToken);

            domainMetrics.RecordAuthLogin("success");
            return new LoginResponse(false, null, session, null);
        }
        catch (InvalidCredentialsException)
        {
            domainMetrics.RecordAuthLogin(LoginFailureOutcome);
            throw;
        }
        catch (DbUpdateConcurrencyException race) when (DatabaseContention.IsLostOptimisticRace(race))
        {
            domainMetrics.RecordAuthLogin(LoginFailureOutcome);
            throw new InvalidCredentialsException();
        }
    }

    private async Task<User?> RequireAdministratorAsync(LoginRequest request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var user = await FindUserByUserNameAsync(request.UserName, cancellationToken);
        if (!await HoldsAdministratorRoleAsync(user, cancellationToken))
        {
            dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user?.Id, "auth.login.administrator_password_refused", "auth", "Local login refused while it is disabled: only an administrator may sign in with a password.", null, now));
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordAuthLogin(LoginFailureOutcome);
            throw new LocalLoginDisabledException();
        }

        return user;
    }

    private async Task RefuseBlockedAttemptAsync(LoginAttempt attempt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (attempt.Blocked)
        {
            dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), null, "auth.login.blocked", "auth", signInAudit.Blocked(attempt.Subject), null, now));
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordAuthLogin("locked");
            throw new LoginAddressBlockedException(attempt.RetryAfter);
        }
    }

    private async Task<User> RequireActiveUserWithValidPasswordAsync(
        User? user, bool passwordValid, LoginRequest request, LoginAttempt attempt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (user == null || user.Status != UserStatus.Active)
        {
            var auditUserId = user?.Id;
            var outcome = user == null ? "Failed login attempt (user not found)." : "Login attempt on inactive account.";
            var metadata = user == null ? signInAudit.UnknownName(request.UserName) : null;
            dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), auditUserId, "auth.login.failed", "auth", signInAudit.Failed(outcome, attempt.Subject), metadata, now));
            await dbContext.SaveChangesAsync(cancellationToken);
            throw new InvalidCredentialsException();
        }

        if (!passwordValid)
        {
            dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user.Id, "auth.login.failed", "auth", signInAudit.Failed("Failed login attempt.", attempt.Subject), null, now));
            await dbContext.SaveChangesAsync(cancellationToken);
            throw new InvalidCredentialsException();
        }

        return user;
    }

    private async Task<LoginResponse?> IssueTwoFactorChallengeIfEnrolledAsync(User user, LoginRequest request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var totpConfirmed = await totpService.HasConfirmedEnrollmentAsync(user.Id, cancellationToken);
        var webAuthnActive = await webAuthnService.HasActiveCredentialsAsync(user.Id, cancellationToken);
        if (totpConfirmed || webAuthnActive)
        {
            if (string.IsNullOrWhiteSpace(request.BindingVerifier))
            {
                throw new TwoFactorBindingRequiredException();
            }

            var challengeToken = await totpService.CreateChallengeAsync(
                user.Id, "password", ChallengeBinding.Compute(request.BindingVerifier), cancellationToken: cancellationToken);
            var remainingBackupCodes = await backupCodeService.GetRemainingCountAsync(user.Id, cancellationToken);
            var availableMethods = BuildAvailableMethods(totpConfirmed, webAuthnActive, remainingBackupCodes > 0);
            dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user.Id, "auth.login.2fa_required", "auth", "2FA challenge issued.", null, now));
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordAuthLogin("2fa_required");

            return new LoginResponse(false, null, null, challengeToken, availableMethods);
        }

        return null;
    }

    public async Task<LoginOptionsResponse> GetLoginOptionsAsync(CancellationToken cancellationToken = default)
    {
        var settings = await oidcSettings.ReadAsync(cancellationToken);
        var providers = settings.Enabled
            ? settings.Providers
                .Select(provider => new OidcProviderSummaryResponse(provider.Id, provider.Name))
                .OrderBy(provider => provider.Name)
                .ToArray()
            : [];

        return new LoginOptionsResponse(!settings.DisableLocalLogin || oidcOptions.AdministratorPasswordSignIn, providers);
    }

    public async Task<AuthSessionResponse> ChangeBootstrapPasswordAsync(string bootstrapToken, string currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        Guid userId;

        try
        {
            userId = tokenService.ValidateBootstrapPasswordChangeToken(bootstrapToken);
        }
        catch (SecurityTokenException)
        {
            throw new InvalidBootstrapPasswordChangeTokenException();
        }
        catch (ArgumentException)
        {
            throw new InvalidBootstrapPasswordChangeTokenException();
        }

        var user = await LoadUserByIdAsync(userId, cancellationToken);
        var credential = user.LocalCredential ?? throw new InvalidCredentialsException();

        if (!credential.MustChangePassword)
        {
            throw new BootstrapPasswordChangeNotRequiredException();
        }

        ValidateUserCanAuthenticate(credential, currentPassword);

        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
        {
            throw new ArgumentException("The new password must be different from the current password.", nameof(newPassword));
        }

        passwordPolicyValidator.Validate(newPassword);

        var now = systemClock.UtcNow;
        credential.ChangePassword(passwordHasher.HashPassword(newPassword), now);

        var roles = user.UserRoles.Select(entity => entity.Role).ToArray();
        var permissions = AuthorizationPolicyEvaluator.ResolvePermissions(roles);
        var orderedRoles = roles.Select(entity => entity.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var session = await CreateSessionAsync(user, orderedRoles, permissions, cancellationToken);

        dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user.Id, "auth.bootstrap_password.changed", "auth", "Bootstrap password changed.", null, now));
        await SaveAndEndSessionsAsync(user.Id, cancellationToken);

        return session;
    }

    public async Task<string?> IssuePasswordRotationTokenAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .SingleOrDefaultAsync(entity => entity.Id == userId, cancellationToken)
            ?? throw new InvalidCredentialsException();

        if (user.LocalCredential?.MustChangePassword != true)
        {
            return null;
        }

        var now = systemClock.UtcNow;
        var bootstrapToken = tokenService.IssueBootstrapPasswordChangeToken(user, now);
        dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user.Id, "auth.login.password_change_required", "auth", "Bootstrap password rotation required.", null, now));
        await dbContext.SaveChangesAsync(cancellationToken);

        return bootstrapToken.Token;
    }

    public async Task<bool> HasLowBackupCodesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        if (!await backupCodeService.HasConfirmedFactorAsync(userId, cancellationToken))
        {
            return false;
        }

        var remaining = await backupCodeService.GetRemainingCountAsync(userId, cancellationToken);
        return remaining <= AuthConstants.LowBackupCodeThreshold;
    }

    public async Task ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.AccountSelfService, caller, "Changing the password is refused.");
        var user = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .SingleOrDefaultAsync(entity => entity.Id == userId, cancellationToken);

        if (user is null)
        {
            throw new InvalidCredentialsException();
        }

        var credential = user.LocalCredential
            ?? throw new NoLocalCredentialException();

        if (!passwordHasher.VerifyPassword(currentPassword, credential.PasswordHash))
        {
            throw new InvalidCredentialsException();
        }

        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
        {
            throw new ArgumentException("The new password must be different from the current password.", nameof(newPassword));
        }

        passwordPolicyValidator.Validate(newPassword);

        var now = systemClock.UtcNow;
        credential.ChangePassword(passwordHasher.HashPassword(newPassword), now);

        dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), userId, "auth.password.changed", "auth", "User changed their password.", null, now));
        await SaveAndEndSessionsAsync(userId, cancellationToken);
    }

    private async Task SaveAndEndSessionsAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using (var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            await UserSessionRows.DeleteAsync(dbContext, userId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await sessionStore.AnnounceUserSessionsEndedAsync(userId);
    }

    public async Task CreatePasswordAsync(
        Guid userId, string newPassword, Func<CancellationToken, Task<bool>>? commitGate = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.AccountSelfService, caller, "Creating a password is refused.");
        var user = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .SingleOrDefaultAsync(entity => entity.Id == userId, cancellationToken);

        if (user is null)
        {
            throw new InvalidCredentialsException();
        }

        if (user.LocalCredential is not null)
        {
            throw new PasswordAlreadySetException();
        }

        passwordPolicyValidator.Validate(newPassword);

        await using (var gate = await StepUpGate.PassInTransactionAsync(dbContext, commitGate, cancellationToken))
        {
            var now = systemClock.UtcNow;

            dbContext.LocalCredentials.Add(new LocalCredential(
                userId, passwordHasher.HashPassword(newPassword), false, false, now, now));

            dbContext.AuditEntries.Add(new AuditEntry(
                Guid.NewGuid(), userId, "auth.password.created", "auth", "User set a first password on their account.", null, now));
            await dbContext.SaveChangesAsync(cancellationToken);
            await UserSessionRows.DeleteAsync(dbContext, userId, cancellationToken);
            await gate.CommitAsync(cancellationToken);
        }

        await sessionStore.AnnounceUserSessionsEndedAsync(userId);
    }

    public async Task LogoutAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;

        dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), userId, "auth.logout", "auth", "User logged out.", null, now));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyCollection<OidcProviderSummaryResponse>> GetOidcProvidersAsync(CancellationToken cancellationToken = default)
    {
        var settings = await oidcSettings.ReadAsync(cancellationToken);
        if (!settings.Enabled)
        {
            return [];
        }

        return settings.Providers
            .Select(provider => new OidcProviderSummaryResponse(provider.Id, provider.Name))
            .OrderBy(provider => provider.Name)
            .ToArray();
    }

    public Task<OidcChallengeResponse> CreateOidcChallengeAsync(OidcChallengeRequest request, CancellationToken cancellationToken = default)
    {
        return BuildOidcChallengeAsync(
            request.ProviderId,
            native: false,
            bindingChallenge: string.IsNullOrWhiteSpace(request.BindingVerifier)
                ? null
                : ChallengeBinding.Compute(request.BindingVerifier),
            cancellationToken);
    }

    public Task<OidcChallengeResponse> CreateNativeOidcChallengeAsync(OidcChallengeRequest request, string bindingChallenge, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingChallenge);
        return BuildOidcChallengeAsync(request.ProviderId, native: true, bindingChallenge, cancellationToken);
    }

    private async Task<OidcChallengeResponse> BuildOidcChallengeAsync(Guid providerId, bool native, string? bindingChallenge, CancellationToken cancellationToken)
    {
        var settings = await oidcSettings.ReadAsync(cancellationToken);
        if (!settings.Enabled)
        {
            throw new OidcProviderNotFoundException();
        }

        var provider = settings.Providers.SingleOrDefault(entity => entity.Id == providerId) ?? throw new OidcProviderNotFoundException();
        var now = systemClock.UtcNow;
        var nonce = CreateOpaqueToken();
        var codeVerifier = CreateOpaqueToken();
        var codeChallenge = CreateCodeChallenge(codeVerifier);
        var state = CreateSignedState(provider.Id, now, native, native ? bindingChallenge : null);
        var signedPkce = CreateSignedPkce(
            provider.Id,
            nonce,
            codeVerifier,
            now,
            native ? null : bindingChallenge);
        var callbackUri = BuildCallbackUri(provider.CallbackPath);
        var authorizationUrl = BuildAuthorizationUrl(
            provider,
            callbackUri,
            state,
            nonce,
            codeChallenge,
            native ? AuthenticationFreshness.RequestedYieldingToOperator : AuthenticationFreshness.NotRequested);

        return new OidcChallengeResponse(provider.Id, authorizationUrl, signedPkce, state);
    }

    private enum AuthenticationFreshness
    {
        NotRequested,

        RequestedYieldingToOperator,

        ForcedAndVerified,
    }

    private static string BuildAuthorizationUrl(
        OidcProviderConfig provider,
        string callbackUri,
        string state,
        string nonce,
        string codeChallenge,
        AuthenticationFreshness freshness)
    {
        var authorizationEndpoint = freshness == AuthenticationFreshness.ForcedAndVerified
            ? WithoutParameters(provider.AuthorizationEndpoint, PromptParameter, MaxAgeParameter)
            : provider.AuthorizationEndpoint;

        return new StringBuilder(authorizationEndpoint)
            .Append(authorizationEndpoint.Contains('?', StringComparison.Ordinal) ? '&' : '?')
            .Append("client_id=")
            .Append(Uri.EscapeDataString(provider.ClientId))
            .Append("&response_type=code")
            .Append("&scope=")
            .Append(Uri.EscapeDataString(provider.Scope))
            .Append("&redirect_uri=")
            .Append(Uri.EscapeDataString(callbackUri))
            .Append("&state=")
            .Append(Uri.EscapeDataString(state))
            .Append("&nonce=")
            .Append(Uri.EscapeDataString(nonce))
            .Append("&code_challenge=")
            .Append(Uri.EscapeDataString(codeChallenge))
            .Append("&code_challenge_method=S256")
            .Append(freshness switch
            {
                AuthenticationFreshness.ForcedAndVerified => "&prompt=login",
                AuthenticationFreshness.RequestedYieldingToOperator =>
                    CarriesPromptParameter(provider.AuthorizationEndpoint) ? string.Empty : "&prompt=login",
                _ => string.Empty,
            })
            .Append(freshness == AuthenticationFreshness.ForcedAndVerified ? "&max_age=0" : string.Empty)
            .ToString();
    }

    private const string PromptParameter = "prompt";

    private const string MaxAgeParameter = "max_age";

    private static string WithoutParameters(string authorizationEndpoint, params string[] parameterNames)
    {
        var queryStart = authorizationEndpoint.IndexOf('?', StringComparison.Ordinal);
        if (queryStart < 0)
        {
            return authorizationEndpoint;
        }

        var kept = authorizationEndpoint[(queryStart + 1)..]
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair =>
            {
                var separator = pair.IndexOf('=', StringComparison.Ordinal);
                var name = separator < 0 ? pair : pair[..separator];
                return !parameterNames.Contains(name, StringComparer.OrdinalIgnoreCase);
            })
            .ToArray();

        var baseUrl = authorizationEndpoint[..queryStart];

        return kept.Length == 0 ? baseUrl : $"{baseUrl}?{string.Join('&', kept)}";
    }

    public async Task<OidcChallengeResponse> CreateStepUpOidcChallengeAsync(
        Guid providerId,
        Guid userId,
        StepUpPurpose purpose,
        string stepUpChallengeToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepUpChallengeToken);

        var settings = await oidcSettings.ReadAsync(cancellationToken);
        if (!settings.Enabled)
        {
            throw new OidcProviderNotFoundException();
        }

        var provider = settings.Providers.SingleOrDefault(entity => entity.Id == providerId)
            ?? throw new OidcProviderNotFoundException();

        var now = systemClock.UtcNow;
        var nonce = CreateOpaqueToken();
        var codeVerifier = CreateOpaqueToken();
        var codeChallenge = CreateCodeChallenge(codeVerifier);

        var state = CreateSignedState(
            provider.Id,
            now,
            native: false,
            bindingChallenge: null,
            stepUpUserId: userId,
            stepUpPurpose: purpose.ToString(),
            stepUpChallengeToken: stepUpChallengeToken);

        var signedPkce = CreateSignedPkce(provider.Id, nonce, codeVerifier, now, bindingChallenge: null);
        var callbackUri = BuildCallbackUri(provider.CallbackPath);

        return new OidcChallengeResponse(
            provider.Id,
            BuildAuthorizationUrl(
                provider, callbackUri, state, nonce, codeChallenge,
                AuthenticationFreshness.ForcedAndVerified),
            signedPkce,
            state);
    }

    public OidcStepUpState ValidateStepUpState(string state)
    {
        var payload = ValidateSignedState(state);
        return new OidcStepUpState(
            payload.ProviderId,
            payload.StepUpUserId,
            payload.StepUpPurpose,
            payload.StepUpChallengeToken,
            payload.IssuedAtUtc);
    }

    public async Task<StepUpProviderAssertion> ExchangeStepUpCodeAsync(
        string signedState,
        string signedPkce,
        string? code,
        CancellationToken cancellationToken = default)
    {
        var state = ValidateSignedState(signedState);

        if (state.StepUpUserId is null || state.StepUpPurpose is null || state.StepUpChallengeToken is null)
        {
            throw new InvalidOidcStateException();
        }

        var pkce = ValidateSignedPkce(signedPkce);

        if (state.ProviderId != pkce.ProviderId)
        {
            throw new InvalidOidcStateException();
        }

        var settings = await oidcSettings.ReadAsync(cancellationToken);
        var provider = settings.Enabled
            ? settings.Providers.SingleOrDefault(entity => entity.Id == state.ProviderId)
            : null;
        if (provider is null)
        {
            throw new OidcProviderNotFoundException();
        }

        var callbackUri = BuildCallbackUri(provider.CallbackPath);
        var exchangeResult = await oidcBackchannelClient.ExchangeCodeForUserAsync(
            new OidcBackchannelRequest(
                provider.Name,
                provider.Issuer,
                provider.MetadataAddress,
                provider.TokenEndpoint,
                provider.ClientId,
                provider.ClientSecret,
                code ?? string.Empty,
                callbackUri,
                pkce.Nonce,
                pkce.CodeVerifier,
                provider.RolesClaimName),
            cancellationToken);

        return new StepUpProviderAssertion(
            provider.Issuer, exchangeResult.User.Subject, exchangeResult.AuthenticatedAtUtc);
    }

    public async Task<bool> ProviderStandsInForSecondFactorAsync(Guid providerId, CancellationToken cancellationToken = default)
    {
        var settings = await oidcSettings.ReadAsync(cancellationToken);
        return settings.Enabled
            && settings.Providers.SingleOrDefault(entity => entity.Id == providerId) is { SkipTwoFactor: true };
    }

    public async Task<bool> CanForceReauthenticationAsync(Guid providerId, CancellationToken cancellationToken = default)
    {
        var settings = await oidcSettings.ReadAsync(cancellationToken);

        if (!settings.Enabled)
        {
            return false;
        }

        var provider = settings.Providers.SingleOrDefault(entity => entity.Id == providerId);
        if (provider is null)
        {
            return false;
        }

        return true;
    }

    private static bool CarriesPromptParameter(string authorizationEndpoint) =>
        CarriesParameter(authorizationEndpoint, PromptParameter);

    private static bool CarriesParameter(string authorizationEndpoint, string parameterName)
    {
        var queryStart = authorizationEndpoint.IndexOf('?', StringComparison.Ordinal);
        if (queryStart < 0)
        {
            return false;
        }

        foreach (var pair in authorizationEndpoint[(queryStart + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            var name = separator < 0 ? pair : pair[..separator];
            if (string.Equals(name, parameterName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<OidcCallbackResponse> HandleOidcCallbackAsync(OidcCallbackQuery query, string signedPkce, CancellationToken cancellationToken = default)
    {
        var state = ValidateSignedState(query.State);

        if (state.StepUpPurpose is not null)
        {
            throw new InvalidOidcStateException();
        }

        var pkce = ValidateSignedPkce(signedPkce);

        if (state.ProviderId != pkce.ProviderId)
        {
            throw new InvalidOidcStateException();
        }

        var provider = await ResolveCallbackProviderAsync(state, query, cancellationToken);

        var callbackUri = BuildCallbackUri(provider.CallbackPath);
        var exchangeResult = await oidcBackchannelClient.ExchangeCodeForUserAsync(
            new OidcBackchannelRequest(
                provider.Name,
                provider.Issuer,
                provider.MetadataAddress,
                provider.TokenEndpoint,
                provider.ClientId,
                provider.ClientSecret,
                query.Code ?? string.Empty,
                callbackUri,
                pkce.Nonce,
                pkce.CodeVerifier,
                provider.RolesClaimName),
            cancellationToken);
        var oidcUser = exchangeResult.User;
        var now = systemClock.UtcNow;
        var linked = false;
        var created = false;

        var existingLink = await dbContext.ExternalIdentityLinks
            .Where(entity => entity.Issuer == provider.Issuer && entity.Subject == oidcUser.Subject)
            .Include(entity => entity.User.LocalCredential)
            .Include(entity => entity.User.UserRoles)
                .ThenInclude(entity => entity.Role.RolePermissions)
                .ThenInclude(entity => entity.Permission)
            .SingleOrDefaultAsync(cancellationToken);
        var user = existingLink?.User;

        if (user is null)
        {
            var resolution = await ResolveOrCreateOidcUserAsync(provider, oidcUser, cancellationToken);
            user = resolution.User;
            linked = true;
            created = resolution.UserCreated;
        }

        if (user.Status != UserStatus.Active)
        {
            throw new InvalidOidcCallbackException("The linked user is not active.");
        }

        if (provider.UseIdpRoles)
        {
            await OidcRoleSync.ApplyAsync(
                dbContext,
                user.Id,
                provider.Name,
                provider.RolesClaimName,
                oidcUser.IdpRoles,
                now,
                null,
                cancellationToken);

            user = await LoadUserByIdAsync(user.Id, cancellationToken);
        }

        var roles = user.UserRoles.Select(entity => entity.Role).ToArray();
        var permissions = AuthorizationPolicyEvaluator.ResolvePermissions(roles);
        var orderedRoles = roles.Select(entity => entity.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

        dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user.Id, "auth.oidc.login", "auth", "OIDC login completed.", JsonSerializer.Serialize(signInAudit.ExternalIdentity(new { provider = provider.Name, provider.Issuer, oidcUser.Subject })), now));
        await dbContext.SaveChangesAsync(cancellationToken);

        var (totpChallengeToken, availableMethods) = await ChallengeOidcSecondFactorAsync(user, provider, state, pkce, exchangeResult, cancellationToken);

        var nativeHandoffToken = await IssueNativeHandoffAsync(user, provider, state, exchangeResult, totpChallengeToken, availableMethods, cancellationToken);

        return new OidcCallbackResponse(
            await MapCurrentUserAsync(user, permissions, orderedRoles, cancellationToken),
            linked,
            created,
            provider.Id,
            exchangeResult.IdpRefreshToken,
            exchangeResult.IdpAccessTokenExpiresAt,
            totpChallengeToken,
            availableMethods)
        {
            NativeClient = state.Native,
            NativeHandoffToken = nativeHandoffToken
        };
    }

    private async Task<OidcProviderConfig> ResolveCallbackProviderAsync(OidcStatePayload state, OidcCallbackQuery query, CancellationToken cancellationToken)
    {
        var settings = await oidcSettings.ReadAsync(cancellationToken);
        var provider = settings.Enabled
            ? settings.Providers.SingleOrDefault(entity => entity.Id == state.ProviderId)
            : null;
        if (provider is null)
        {
            throw new OidcProviderNotFoundException();
        }

        if (!string.IsNullOrWhiteSpace(query.Error))
        {
            throw new InvalidOidcCallbackException(string.IsNullOrWhiteSpace(query.ErrorDescription)
                ? $"The OIDC provider returned '{query.Error}'."
                : query.ErrorDescription);
        }

        return provider;
    }

    private async Task<(string? ChallengeToken, IReadOnlyList<string>? AvailableMethods)> ChallengeOidcSecondFactorAsync(
        User user,
        OidcProviderConfig provider,
        OidcStatePayload state,
        OidcPkcePayload pkce,
        OidcExchangeResult exchangeResult,
        CancellationToken cancellationToken)
    {
        string? totpChallengeToken = null;
        IReadOnlyList<string>? availableMethods = null;
        var oidcTotpConfirmed = await totpService.HasConfirmedEnrollmentAsync(user.Id, cancellationToken);
        var oidcWebAuthnActive = await webAuthnService.HasActiveCredentialsAsync(user.Id, cancellationToken);

        var bindingChallenge = state.Native ? state.BindingChallenge : pkce.BindingChallenge;

        if (!provider.SkipTwoFactor && (oidcTotpConfirmed || oidcWebAuthnActive))
        {
            if (string.IsNullOrWhiteSpace(bindingChallenge))
            {
                throw new TwoFactorBindingRequiredException();
            }

            totpChallengeToken = await totpService.CreateChallengeAsync(
                user.Id,
                "oidc",
                bindingChallenge,
                new FederatedSessionLink(provider.Id, exchangeResult.IdpRefreshToken, exchangeResult.IdpAccessTokenExpiresAt),
                cancellationToken);
            var oidcBackupCodesAvailable = await backupCodeService.HasUnusedCodesAsync(user.Id, cancellationToken);
            availableMethods = BuildAvailableMethods(oidcTotpConfirmed, oidcWebAuthnActive, oidcBackupCodesAvailable);
        }

        return (totpChallengeToken, availableMethods);
    }

    private async Task<string?> IssueNativeHandoffAsync(
        User user,
        OidcProviderConfig provider,
        OidcStatePayload state,
        OidcExchangeResult exchangeResult,
        string? totpChallengeToken,
        IReadOnlyList<string>? availableMethods,
        CancellationToken cancellationToken)
    {
        string? nativeHandoffToken = null;
        if (state.Native)
        {
            if (string.IsNullOrWhiteSpace(state.BindingChallenge))
            {
                throw new InvalidOidcStateException();
            }

            nativeHandoffToken = await oidcHandoffStore.IssueAsync(
                new OidcHandoffTicket(
                    user.Id,
                    state.BindingChallenge,
                    provider.Id,
                    exchangeResult.IdpRefreshToken,
                    exchangeResult.IdpAccessTokenExpiresAt,
                    totpChallengeToken,
                    availableMethods),
                cancellationToken);
        }

        return nativeHandoffToken;
    }

    private static List<string> BuildAvailableMethods(bool totpConfirmed, bool webAuthnActive, bool backupCodesAvailable)
    {
        var list = new List<string>(3);
        if (totpConfirmed)
        {
            list.Add("totp");
        }
        if (webAuthnActive)
        {
            list.Add("webauthn");
        }
        if (backupCodesAvailable)
        {
            list.Add("backup_code");
        }
        return list;
    }

    public async Task<CurrentUserResponse> GetCurrentUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await LoadUserByIdAsync(userId, cancellationToken);
        var roles = user.UserRoles.Select(entity => entity.Role).ToArray();

        var permissions = await authorizationService.GetPermissionCodesAsync(userId, cancellationToken);

        return await MapCurrentUserAsync(user, permissions, roles.Select(entity => entity.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(), cancellationToken);
    }

    public Task<string> GetCallbackBaseUrlAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(oidcOptions.CallbackBaseUrl);
    }

    private async Task<OidcUserResolution> ResolveOrCreateOidcUserAsync(OidcProviderConfig provider, OidcAuthenticatedUser oidcUser, CancellationToken cancellationToken)
    {
        User? user = null;

        var normalizedEmail = string.IsNullOrWhiteSpace(oidcUser.Email) ? null : oidcUser.Email.Trim().ToLowerInvariant();

        var accountIdsWithSameEmail = normalizedEmail is null
            ? []
            : await dbContext.Users
                .Where(entity => entity.Email != null && entity.Email.ToLower() == normalizedEmail)
                .OrderBy(entity => entity.Id)
                .Select(entity => entity.Id)
                .ToListAsync(cancellationToken);

        var emailClaimIsAuthoritative = oidcUser.EmailVerified
            || (provider.TrustEmailForLinking && !oidcUser.EmailVerifiedClaimPresent);
        var mayMatchByEmail = accountIdsWithSameEmail.Count > 0 && emailClaimIsAuthoritative;

        if (mayMatchByEmail)
        {
            user = await MatchOidcUserByEmailAsync(accountIdsWithSameEmail, provider, oidcUser, cancellationToken);
        }

        var userCreated = false;
        if (user is null)
        {
            user = await ProvisionOidcUserAsync(accountIdsWithSameEmail, emailClaimIsAuthoritative, provider, oidcUser, cancellationToken);
            userCreated = true;
        }

        var existingLink = await dbContext.ExternalIdentityLinks.SingleOrDefaultAsync(entity => entity.Issuer == provider.Issuer && entity.Subject == oidcUser.Subject, cancellationToken);
        if (existingLink is null)
        {
            dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), user.Id, provider.Issuer, oidcUser.Subject, oidcUser.ProviderName, systemClock.UtcNow));
        }

        if (userCreated)
        {
            dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user.Id, "auth.oidc.user_created", "auth", "User auto-provisioned from OIDC.", JsonSerializer.Serialize(signInAudit.ExternalIdentity(new { provider = provider.Name, oidcUser.Subject })), systemClock.UtcNow));
        }
        else
        {
            dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), user.Id, "auth.oidc.user_linked", "auth", "OIDC identity linked to existing user.", JsonSerializer.Serialize(signInAudit.ExternalIdentity(new { provider = provider.Name, oidcUser.Subject })), systemClock.UtcNow));
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        var resolvedUser = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .Include(entity => entity.UserRoles)
                .ThenInclude(entity => entity.Role.RolePermissions)
                .ThenInclude(entity => entity.Permission)
            .SingleAsync(entity => entity.Id == user.Id, cancellationToken);

        return new OidcUserResolution(resolvedUser, userCreated);
    }

    private async Task<User?> MatchOidcUserByEmailAsync(
        List<Guid> accountIdsWithSameEmail, OidcProviderConfig provider, OidcAuthenticatedUser oidcUser, CancellationToken cancellationToken)
    {
        if (accountIdsWithSameEmail.Count > 1)
        {
            await RecordOidcLinkRefusedAsync(
                accountIdsWithSameEmail[0],
                provider,
                oidcUser,
                "duplicate_email_accounts",
                cancellationToken);

            throw new InvalidOidcCallbackException(
                "More than one household account uses this email address, so the identity cannot be attached automatically. Ask an administrator to resolve the duplicate accounts.");
        }

        var matchedUserId = accountIdsWithSameEmail[0];
        var user = await LoadOidcCandidateAsync(entity => entity.Id == matchedUserId, cancellationToken);

        if (user?.LocalCredential != null && !provider.TrustEmailForLinking)
        {
            await RecordOidcLinkRefusedAsync(user.Id, provider, oidcUser, "local_credential_email_not_trusted", cancellationToken);
            throw new InvalidOidcCallbackException(
                "The account with that email address signs in with a password. Ask an administrator to attach this identity to it from the user's detail page.");
        }

        return user;
    }

    private async Task<User> ProvisionOidcUserAsync(
        List<Guid> accountIdsWithSameEmail, bool emailClaimIsAuthoritative, OidcProviderConfig provider, OidcAuthenticatedUser oidcUser, CancellationToken cancellationToken)
    {
        if (!provider.AutoProvisionUsers)
        {
            throw new InvalidOidcCallbackException("No linked household user exists for this OIDC identity.");
        }

        if (accountIdsWithSameEmail.Count > 0)
        {
            await RecordOidcLinkRefusedAsync(
                accountIdsWithSameEmail[0],
                provider,
                oidcUser,
                "would_duplicate_existing_email",
                cancellationToken);

            throw new InvalidOidcCallbackException(
                "A household account already uses this email address, so no second account was created. Ask an administrator to attach this identity to that account from the user's detail page.");
        }

        var userName = await CreateUniqueOidcUserNameAsync(oidcUser, cancellationToken);
        var provisionedEmail = emailClaimIsAuthoritative ? oidcUser.Email : null;
        var user = new User(Guid.NewGuid(), userName, oidcUser.DisplayName ?? userName, provisionedEmail, UserStatus.Active, false);
        dbContext.Users.Add(user);
        user.AssignRole(SeedIds.HouseholdMemberRoleId, systemClock.UtcNow);

        return user;
    }

    private Task<User?> LoadOidcCandidateAsync(
        System.Linq.Expressions.Expression<Func<User, bool>> predicate,
        CancellationToken cancellationToken)
    {
        return dbContext.Users
            .Include(entity => entity.LocalCredential)
            .Include(entity => entity.UserRoles)
                .ThenInclude(entity => entity.Role.RolePermissions)
                .ThenInclude(entity => entity.Permission)
            .SingleOrDefaultAsync(predicate, cancellationToken);
    }

    private async Task RecordOidcLinkRefusedAsync(
        Guid? relatedUserId,
        OidcProviderConfig provider,
        OidcAuthenticatedUser oidcUser,
        string reason,
        CancellationToken cancellationToken)
    {
        dbContext.AuditEntries.Add(new AuditEntry(
            Guid.NewGuid(),
            relatedUserId,
            "auth.oidc.link_refused",
            "auth",
            "OIDC identity was not attached to a household account.",
            JsonSerializer.Serialize(signInAudit.ExternalIdentity(new
            {
                provider = provider.Name,
                provider.Issuer,
                oidcUser.Subject,
                oidcUser.Email,
                oidcUser.EmailVerified,
                oidcUser.EmailVerifiedClaimPresent,
                trustEmailForLinking = provider.TrustEmailForLinking,
                reason,
            })),
            systemClock.UtcNow));

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<string> CreateUniqueOidcUserNameAsync(OidcAuthenticatedUser oidcUser, CancellationToken cancellationToken)
    {
        var baseUserName = oidcUser.UserName;
        if (string.IsNullOrWhiteSpace(baseUserName) && !string.IsNullOrWhiteSpace(oidcUser.Email))
        {
            baseUserName = oidcUser.Email.Split('@')[0];
        }

        baseUserName ??= $"oidc-{oidcUser.Subject[..Math.Min(8, oidcUser.Subject.Length)]}";
        baseUserName = baseUserName.Trim();

        var candidate = baseUserName;
        var suffix = 1;
        while (await dbContext.Users.AnyAsync(entity => entity.NormalizedUserName == User.NormalizeUserName(candidate), cancellationToken))
        {
            candidate = $"{baseUserName}-{suffix++}";
        }

        return candidate;
    }

    private async Task<User?> FindUserByUserNameAsync(string userName, CancellationToken cancellationToken)
    {
        try
        {
            return await LoadUserByUserNameAsync(userName, cancellationToken);
        }
        catch (InvalidCredentialsException)
        {
            return null;
        }
    }

    private async Task<User> LoadUserByUserNameAsync(string userName, CancellationToken cancellationToken)
    {
        var normalizedUserName = User.NormalizeUserName(userName);
        var user = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .SingleOrDefaultAsync(entity => entity.NormalizedUserName == normalizedUserName, cancellationToken);

        return user ?? throw new InvalidCredentialsException();
    }

    private async Task<bool> HoldsAdministratorRoleAsync(User? user, CancellationToken cancellationToken)
    {
        var userId = user?.Id ?? Guid.Empty;
        return await dbContext.UserRoles
            .AnyAsync(entity => entity.UserId == userId && entity.RoleId == Role.AdministratorId, cancellationToken);
    }

    private async Task LoadUserRelationsAsync(User user, CancellationToken cancellationToken)
    {
        await dbContext.Entry(user)
            .Collection(u => u.UserRoles)
            .Query()
            .Include(ur => ur.Role.RolePermissions)
                .ThenInclude(rp => rp.Permission)
            .LoadAsync(cancellationToken);
    }

    private async Task<User> LoadUserByIdAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .SingleOrDefaultAsync(entity => entity.Id == userId, cancellationToken);

        if (user != null)
        {
            await LoadUserRelationsAsync(user, cancellationToken);
        }

        return user ?? throw new InvalidCredentialsException();
    }

    private void ValidateUserCanAuthenticate(LocalCredential credential, string password)
    {
        if (!passwordHasher.VerifyPassword(password, credential.PasswordHash))
        {
            throw new InvalidCredentialsException();
        }
    }

    private async Task<AuthSessionResponse> CreateSessionAsync(User user, IReadOnlyCollection<string> roles, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken)
    {
        var now = systemClock.UtcNow;
        var accessToken = tokenService.IssueAccessToken(user, roles, permissions, now);

        return new AuthSessionResponse(
            accessToken.Token,
            accessToken.ExpiresAtUtc,
            string.Empty,
            DateTimeOffset.MinValue,
            await MapCurrentUserAsync(user, permissions, roles, cancellationToken));
    }

    internal string CreateSignedState(
        Guid providerId,
        DateTimeOffset issuedAtUtc,
        bool native = false,
        string? bindingChallenge = null,
        Guid? stepUpUserId = null,
        string? stepUpPurpose = null,
        string? stepUpChallengeToken = null)
    {
        var payload = JsonSerializer.Serialize(
            new OidcStatePayload(
                providerId, issuedAtUtc, native, bindingChallenge,
                stepUpUserId, stepUpPurpose, stepUpChallengeToken),
            SerializerOptions);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        return SignPayload(payloadBytes);
    }

    internal OidcStatePayload ValidateSignedState(string state)
    {
        var payloadBytes = VerifyAndExtractPayload(state);
        try
        {
            var payload = JsonSerializer.Deserialize<OidcStatePayload>(payloadBytes, SerializerOptions) ?? throw new InvalidOidcStateException();
            if (payload.IssuedAtUtc.AddMinutes(10) < systemClock.UtcNow)
            {
                throw new InvalidOidcStateException();
            }

            return payload;
        }
        catch (JsonException)
        {
            throw new InvalidOidcStateException();
        }
    }

    private string CreateSignedPkce(Guid providerId, string nonce, string codeVerifier, DateTimeOffset issuedAtUtc, string? bindingChallenge)
    {
        var payload = JsonSerializer.Serialize(
            new OidcPkcePayload(providerId, nonce, codeVerifier, issuedAtUtc) { BindingChallenge = bindingChallenge },
            SerializerOptions);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        return SignPayload(payloadBytes);
    }

    private OidcPkcePayload ValidateSignedPkce(string signedPkce)
    {
        var payloadBytes = VerifyAndExtractPayload(signedPkce);
        try
        {
            var payload = JsonSerializer.Deserialize<OidcPkcePayload>(payloadBytes, SerializerOptions) ?? throw new InvalidOidcStateException();
            if (payload.IssuedAtUtc.AddMinutes(10) < systemClock.UtcNow)
            {
                throw new InvalidOidcStateException();
            }

            return payload;
        }
        catch (JsonException)
        {
            throw new InvalidOidcStateException();
        }
    }

    internal string SignPayload(byte[] payloadBytes)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(oidcOptions.StateSigningKey));
        var signature = hmac.ComputeHash(payloadBytes);
        return $"{Base64UrlEncoder.Encode(payloadBytes)}.{Base64UrlEncoder.Encode(signature)}";
    }

    private byte[] VerifyAndExtractPayload(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOidcStateException();
        }

        var parts = token.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            throw new InvalidOidcStateException();
        }

        try
        {
            var payloadBytes = Base64UrlEncoder.DecodeBytes(parts[0]);
            var signatureBytes = Base64UrlEncoder.DecodeBytes(parts[1]);
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(oidcOptions.StateSigningKey));
            var expectedSignature = hmac.ComputeHash(payloadBytes);
            if (!CryptographicOperations.FixedTimeEquals(signatureBytes, expectedSignature))
            {
                throw new InvalidOidcStateException();
            }

            return payloadBytes;
        }
        catch (FormatException)
        {
            throw new InvalidOidcStateException();
        }
    }

    private string BuildCallbackUri(string callbackPath)
    {
        return BuildCallbackUri(callbackPath, oidcOptions.CallbackBaseUrl);
    }

    internal static string BuildCallbackUri(string callbackPath, string callbackBaseUrl)
    {
        if (Uri.TryCreate(callbackPath, UriKind.Absolute, out var absoluteCallback) &&
            (absoluteCallback.Scheme == Uri.UriSchemeHttp || absoluteCallback.Scheme == Uri.UriSchemeHttps))
        {
            return absoluteCallback.ToString();
        }

        var baseUrl = callbackBaseUrl.TrimEnd('/');
        var path = callbackPath.StartsWith('/') ? callbackPath : $"/{callbackPath}";
        return $"{baseUrl}{path}";
    }

    private static string CreateCodeChallenge(string codeVerifier)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(codeVerifier));
        return Base64UrlEncoder.Encode(hashBytes);
    }

    private static string CreateOpaqueToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private async Task<CurrentUserResponse> MapCurrentUserAsync(
        User user, IReadOnlyCollection<string> permissions, IReadOnlyCollection<string> roles, CancellationToken cancellationToken)
    {
        var matterBridgeDeployed = await dbContext.WorkloadApplications.AsNoTracking()
            .AnyAsync(application => application.TypeId == MatterBridgeWellKnownIds.ApplicationTypeId, cancellationToken);
        return new CurrentUserResponse(
            user.Id,
            user.UserName,
            user.DisplayName,
            user.Email,
            user.LocalCredential?.MustChangePassword ?? false,
            roles,
            permissions,
            new ClientFeatureFlags(MatterBridge: matterBridgeDeployed)
            {
                BabyMonitor = babyMonitorEnabled,
                ManagedFeatures = managedFeatures.Keys.ToArray(),
                CSharpScripting = deploymentCapabilities.IsOn(CapabilitySwitches.CSharpScripting),
                PluginInstall = deploymentCapabilities.IsOn(CapabilitySwitches.PluginInstall),
                PrivilegedInstall = deploymentCapabilities.IsOn(CapabilitySwitches.PrivilegedInstall),
                CustomRepositories = deploymentCapabilities.IsOn(CapabilitySwitches.CustomRepositories),
                WorkloadOperations = deploymentCapabilities.IsOn(CapabilitySwitches.WorkloadOperations),
                HostOperations = deploymentCapabilities.IsOn(CapabilitySwitches.HostOperations),
                AccountSelfService = deploymentCapabilities.IsOn(CapabilitySwitches.AccountSelfService),
                PersonalAccessTokens = deploymentCapabilities.IsOn(CapabilitySwitches.PersonalAccessTokens),
                UserManagement = deploymentCapabilities.IsOn(CapabilitySwitches.UserManagement),
                SecretReveal = deploymentCapabilities.IsOn(CapabilitySwitches.SecretReveal),
                DiagnosticLogs = deploymentCapabilities.IsOn(CapabilitySwitches.DiagnosticLogs),
                MatterPairing = deploymentCapabilities.IsOn(CapabilitySwitches.MatterPairing),
            });
    }

    private sealed record OidcUserResolution(User User, bool UserCreated);

    internal sealed record OidcStatePayload(
        Guid ProviderId,
        DateTimeOffset IssuedAtUtc,
        bool Native = false,
        string? BindingChallenge = null,
        Guid? StepUpUserId = null,
        string? StepUpPurpose = null,
        string? StepUpChallengeToken = null);
}
