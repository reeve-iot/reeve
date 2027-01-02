using Reeve.Api.Contracts.Changes;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Windows.Input;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

internal sealed class FakeApiConfigurationStore : IApiConfigurationStore
{
    public string? Value { get; set; }

    public Task<string?> GetBaseUrlAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Value);
    }

    public Task SetBaseUrlAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        Value = baseUrl;
        return Task.CompletedTask;
    }
}

internal sealed class FakeSecureTokenStorage : ISecureTokenStorage
{
    private readonly Dictionary<string, string> storage = [];

    public Func<string, string, CancellationToken, Task>? SetHandler { get; set; }

    public Func<string, CancellationToken, Task>? RemoveHandler { get; set; }

    public List<(string Key, bool TokenIsCancellable)> Removes { get; } = [];

    public async Task SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        if (SetHandler is not null)
        {
            await SetHandler(key, value, cancellationToken);
        }

        storage[key] = value;
    }

    public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(storage.TryGetValue(key, out var value) ? value : null);
    }

    public async Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        Removes.Add((key, cancellationToken.CanBeCanceled));

        if (RemoveHandler is not null)
        {
            await RemoveHandler(key, cancellationToken);
        }

        storage.Remove(key);
    }
}

internal sealed class FakeBiometricAuthenticator : IBiometricAuthenticator
{
    public bool IsAvailable { get; set; }
    public BiometricAuthenticationOutcome Outcome { get; set; } = BiometricAuthenticationOutcome.Authenticated;
    public string? LastReason { get; private set; }

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(IsAvailable);
    }

    public Task<BiometricAuthenticationOutcome> AuthenticateAsync(string reason, CancellationToken cancellationToken = default)
    {
        LastReason = reason;
        return Task.FromResult(Outcome);
    }
}

internal sealed class FakeSettingsService : ISettingsService
{
    private readonly HashSet<string> hiddenPresenceDevices = [];

    public Task<bool> GetPresenceDeviceHiddenAsync(string deviceId)
        => Task.FromResult(hiddenPresenceDevices.Contains(deviceId));

    public Task SetPresenceDeviceHiddenAsync(string deviceId, bool hidden)
    {
        if (hidden) hiddenPresenceDevices.Add(deviceId);
        else hiddenPresenceDevices.Remove(deviceId);
        return Task.CompletedTask;
    }

    private bool biometricUnlockEnabled;
    private readonly Dictionary<string, Guid> defaultOnboardingInstances = new(StringComparer.OrdinalIgnoreCase);

    private AppThemePreference theme = AppThemePreference.Dark;
    public bool? ShareLocationChoice { get; set; } = true;
    private bool showInQuickSettingsEnabled = true;
    private bool notifyWhenClosedEnabled;
    private bool autoPreviewCamerasEnabled;

    public event Action? AutoPreviewCamerasChanged;

    public bool AutoPreviewCameras
    {
        get => autoPreviewCamerasEnabled;
        set => SetAutoPreviewCamerasEnabledAsync(value).GetAwaiter().GetResult();
    }

    public Task<bool> GetAutoPreviewCamerasEnabledAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(autoPreviewCamerasEnabled);

    public Task SetAutoPreviewCamerasEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        autoPreviewCamerasEnabled = enabled;
        AutoPreviewCamerasChanged?.Invoke();
        return Task.CompletedTask;
    }

    private readonly Dictionary<int, Guid> sceneSlots = [];
    private bool addTilePromptShown;

    private Guid? sceneSlotOwner;

    public int SceneSlotClears { get; private set; }

    public bool FailSceneSlotClear { get; set; }

    public Func<int, Task>? SceneSlotReadGate { get; set; }

    public int ThemeWrites { get; private set; }

    public int ShareLocationWrites { get; private set; }

    public int QuickSettingsWrites { get; private set; }

    public int NotifyWhenClosedWrites { get; private set; }

    public bool FailNotifyWhenClosedRead { get; set; }

    public Task? NotifyWhenClosedReadBlocker { get; set; }

    public Task<bool> GetNotifyWhenClosedEnabledAsync(CancellationToken cancellationToken = default)
    {
        if (FailNotifyWhenClosedRead)
        {
            throw new InvalidOperationException("preference store unavailable");
        }

        return NotifyWhenClosedReadBlocker is { } blocker
            ? blocker.ContinueWith(_ => notifyWhenClosedEnabled, TaskScheduler.Default)
            : Task.FromResult(notifyWhenClosedEnabled);
    }

    public Task SetNotifyWhenClosedEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        notifyWhenClosedEnabled = enabled;
        NotifyWhenClosedWrites++;
        return Task.CompletedTask;
    }

    public Task<bool> GetBiometricUnlockEnabledAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(biometricUnlockEnabled);
    }

    public Task SetBiometricUnlockEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        biometricUnlockEnabled = enabled;
        return Task.CompletedTask;
    }

    public Task<Guid?> GetDefaultOnboardingInstanceAsync(string kind, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(defaultOnboardingInstances.TryGetValue(kind, out var id) ? id : (Guid?)null);
    }

    public Task SetDefaultOnboardingInstanceAsync(string kind, Guid pluginInstanceId, CancellationToken cancellationToken = default)
    {
        defaultOnboardingInstances[kind] = pluginInstanceId;
        return Task.CompletedTask;
    }

    public Task<AppThemePreference> GetThemeAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(theme);
    }

    public Task SetThemeAsync(AppThemePreference value, CancellationToken cancellationToken = default)
    {
        theme = value;
        ThemeWrites++;
        return Task.CompletedTask;
    }

    public Task<bool> GetShareLocationEnabledAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ShareLocationChoice ?? false);
    }

    public Task<bool?> GetShareLocationChoiceAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(ShareLocationChoice);

    public Task SetShareLocationEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        ShareLocationChoice = enabled;
        ShareLocationWrites++;
        return Task.CompletedTask;
    }

    public Task<bool> GetShowInQuickSettingsEnabledAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(showInQuickSettingsEnabled);
    }

    public Task SetShowInQuickSettingsEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        showInQuickSettingsEnabled = enabled;
        QuickSettingsWrites++;
        return Task.CompletedTask;
    }

    public async Task<Guid?> GetSceneSlotAsync(int slot, CancellationToken cancellationToken = default)
    {
        ValidateSlot(slot);

        if (SceneSlotReadGate is { } gate)
        {
            await gate(slot).ConfigureAwait(false);
        }

        return sceneSlots.TryGetValue(slot, out var id) ? id : (Guid?)null;
    }

    public Task SetSceneSlotAsync(int slot, Guid? sceneId, CancellationToken cancellationToken = default)
    {
        ValidateSlot(slot);
        if (sceneId is { } id)
        {
            sceneSlots[slot] = id;
        }
        else
        {
            sceneSlots.Remove(slot);
        }

        return Task.CompletedTask;
    }

    public Task ClearSceneSlotsAsync(CancellationToken cancellationToken = default)
    {
        SceneSlotClears++;
        if (FailSceneSlotClear)
        {
            return Task.FromException(new InvalidOperationException("preferences store unavailable"));
        }

        sceneSlots.Clear();
        return Task.CompletedTask;
    }

    public Task<Guid?> GetSceneSlotOwnerAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(sceneSlotOwner);
    }

    public Task SetSceneSlotOwnerAsync(Guid? userId, CancellationToken cancellationToken = default)
    {
        sceneSlotOwner = userId;
        return Task.CompletedTask;
    }

    public Task<bool> GetAddTilePromptShownAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(addTilePromptShown);
    }

    public Task SetAddTilePromptShownAsync(bool shown, CancellationToken cancellationToken = default)
    {
        addTilePromptShown = shown;
        return Task.CompletedTask;
    }

    private static void ValidateSlot(int slot)
    {
        if (slot < 1 || slot > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "Quick Settings scene slots are 1-based, 1..3.");
        }
    }
}

internal sealed class FakeSessionService : ISessionService
{
    public event EventHandler? SessionChanged;

    public string BaseUrl { get; set; } = "https://home.example.com";

    public CurrentUserResponse? CurrentUser { get; set; } = TestData.DefaultUser;

    private bool isAuthenticated = true;

    public Action? BeforeIsAuthenticatedRead { get; set; }

    public bool IsAuthenticated
    {
        get
        {
            BeforeIsAuthenticatedRead?.Invoke();
            return isAuthenticated;
        }

        set => isAuthenticated = value;
    }

    public SessionStanding Standing => isAuthenticated ? SessionStanding.SignedIn : SessionStanding.SignedOut;

    public int LogoutCalls { get; private set; }

    public void RaiseSessionChanged() => SessionChanged?.Invoke(this, SessionChangedEventArgs.NotATeardown);

    public Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        LogoutCalls++;
        IsAuthenticated = false;

        SessionChanged?.Invoke(this, SessionChangedEventArgs.AuthoritativeTeardown);
        return Task.CompletedTask;
    }

    public int InitializeCalls { get; private set; }

    public Action? OnInitialize { get; set; }

    public Func<CancellationToken, Task>? InitializeBlocker { get; set; }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        InitializeCalls++;
        OnInitialize?.Invoke();
        return InitializeBlocker?.Invoke(cancellationToken) ?? Task.CompletedTask;
    }

    public Task SetBaseUrlAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        BaseUrl = baseUrl;
        return Task.CompletedTask;
    }

    public Task<LoginClientResponse> LoginAsync(string userName, string password, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task<LoginClientResponse> VerifyTwoFactorAsync(string challengeToken, string? totp, string? backupCode, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task<CurrentUserResponse> ChangeBootstrapPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task<LoginOptionsResponse> GetLoginOptionsAsync(CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task<IReadOnlyCollection<OidcProviderSummaryResponse>> GetOidcProvidersAsync(CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task<LoginClientResponse> SignInWithOidcAsync(Guid providerId, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Func<string, CancellationToken, Task<WebAuthnBeginAssertionResponse>> BeginPasskeyHandler { get; set; } =
        (_, _) => throw new NotImplementedException();

    public Func<string, string, CancellationToken, Task<LoginClientResponse>> CompletePasskeyHandler { get; set; } =
        (_, _, _) => throw new NotImplementedException();

    public string? LastBeginPasskeyChallengeToken { get; private set; }

    public string? LastCompletePasskeyChallengeToken { get; private set; }

    public string? LastCompletePasskeyAssertionJson { get; private set; }

    public int BeginPasskeyCalls { get; private set; }

    public int CompletePasskeyCalls { get; private set; }

    public Task<WebAuthnBeginAssertionResponse> BeginPasskeyAsync(string challengeToken, CancellationToken cancellationToken = default)
    {
        BeginPasskeyCalls++;
        LastBeginPasskeyChallengeToken = challengeToken;
        return BeginPasskeyHandler(challengeToken, cancellationToken);
    }

    public Task<LoginClientResponse> CompletePasskeyAsync(string challengeToken, string assertionResponseJson, CancellationToken cancellationToken = default)
    {
        CompletePasskeyCalls++;
        LastCompletePasskeyChallengeToken = challengeToken;
        LastCompletePasskeyAssertionJson = assertionResponseJson;
        return CompletePasskeyHandler(challengeToken, assertionResponseJson, cancellationToken);
    }
}

internal sealed class FakeSignOutSheet : ISignOutSheet
{
    public int ShowCalls { get; private set; }

    public int CloseCalls { get; private set; }

    public bool IsOpen { get; private set; }

    public ICommand? LastConfirmCommand { get; private set; }

    public ICommand? LastCancelCommand { get; private set; }

    public void Show(ICommand confirmCommand, ICommand cancelCommand)
    {
        ShowCalls++;
        IsOpen = true;
        LastConfirmCommand = confirmCommand;
        LastCancelCommand = cancelCommand;
    }

    public void Close()
    {
        CloseCalls++;
        IsOpen = false;
    }
}

internal sealed class FakeOidcAuthenticator : IOidcAuthenticator
{
    public Uri CallbackUri { get; set; } = new("dev.reeve-iot.mobile://auth-callback?state=test&code=code");

    public Uri? LastStartUri { get; private set; }

    public Func<Exception>? Fault { get; set; }

    public Task<Uri> AuthenticateAsync(Uri startUri, Uri callbackUri, CancellationToken cancellationToken = default)
    {
        LastStartUri = startUri;
        return Fault is not null ? Task.FromException<Uri>(Fault()) : Task.FromResult(CallbackUri);
    }
}

internal sealed class FakePasskeyAuthenticator : IPasskeyAuthenticator
{
    public bool IsSupported { get; set; } = true;

    public int AssertionCalls { get; private set; }

    public int CreateCalls { get; private set; }

    public string? LastRequestJson { get; private set; }

    public Func<string, CancellationToken, Task<PasskeyResult>> AssertionHandler { get; set; } =
        (_, _) => Task.FromResult(new PasskeyResult(PasskeyOutcome.Success, "{\"id\":\"assertion\"}", null));

    public Func<string, CancellationToken, Task<PasskeyResult>> CreateHandler { get; set; } =
        (_, _) => Task.FromResult(new PasskeyResult(PasskeyOutcome.Success, "{\"id\":\"attestation\"}", null));

    public Task<PasskeyResult> GetAssertionAsync(string requestJson, CancellationToken cancellationToken = default)
    {
        AssertionCalls++;
        LastRequestJson = requestJson;
        return AssertionHandler(requestJson, cancellationToken);
    }

    public Task<PasskeyResult> CreateCredentialAsync(string requestJson, CancellationToken cancellationToken = default)
    {
        CreateCalls++;
        LastRequestJson = requestJson;
        return CreateHandler(requestJson, cancellationToken);
    }
}

internal sealed class FakeDeviceNameProvider : IDeviceNameProvider
{
    public string DeviceName { get; set; } = "Pixel 8";
}

internal sealed class FakeAuthApiClient : IAuthApiClient
{
    public Func<string, LoginRequest, CancellationToken, Task<LoginClientResponse>> LoginHandler { get; set; } = (_, _, _) => Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));
    public Func<string, ChangeBootstrapPasswordRequest, CancellationToken, Task<CurrentUserResponse>> ChangePasswordHandler { get; set; } = (_, _, _) => Task.FromResult(TestData.DefaultUser);
    public Func<string, CancellationToken, Task> LogoutHandler { get; set; } = (_, _) => Task.CompletedTask;
    public Func<string, CancellationToken, Task<CurrentUserResponse>> CurrentUserHandler { get; set; } = (_, _) => Task.FromResult(TestData.DefaultUser);
    public Func<string, CancellationToken, Task<IReadOnlyCollection<OidcProviderSummaryResponse>>> ProvidersHandler { get; set; } = (_, _) => Task.FromResult<IReadOnlyCollection<OidcProviderSummaryResponse>>([]);
    public Func<string, CancellationToken, Task<LoginOptionsResponse>> LoginOptionsHandler { get; set; } = (_, _) => Task.FromResult(new LoginOptionsResponse(true, []));
    public int LoginOptionsCalls { get; private set; }
    public Func<string, OidcNativeExchangeRequest, CancellationToken, Task<LoginClientResponse>> NativeExchangeHandler { get; set; } =
        (_, _, _) => Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));
    public Func<string, TotpLoginVerifyRequest, CancellationToken, Task<LoginClientResponse>> VerifyTwoFactorHandler { get; set; } = (_, _, _) => Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));

    public Task<LoginClientResponse> LoginAsync(string baseUrl, LoginRequest request, CancellationToken cancellationToken = default) => LoginHandler(baseUrl, request, cancellationToken);
    public Task<CurrentUserResponse> ChangeBootstrapPasswordAsync(string baseUrl, ChangeBootstrapPasswordRequest request, CancellationToken cancellationToken = default) => ChangePasswordHandler(baseUrl, request, cancellationToken);
    public Task LogoutAsync(string baseUrl, CancellationToken cancellationToken = default) => LogoutHandler(baseUrl, cancellationToken);
    public Task<CurrentUserResponse> GetCurrentUserAsync(string baseUrl, CancellationToken cancellationToken = default) => CurrentUserHandler(baseUrl, cancellationToken);
    public Task<LoginOptionsResponse> GetLoginOptionsAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        LoginOptionsCalls++;
        return LoginOptionsHandler(baseUrl, cancellationToken);
    }

    public Task<IReadOnlyCollection<OidcProviderSummaryResponse>> GetOidcProvidersAsync(string baseUrl, CancellationToken cancellationToken = default) => ProvidersHandler(baseUrl, cancellationToken);
    public Task<LoginClientResponse> ExchangeNativeOidcAsync(string baseUrl, OidcNativeExchangeRequest request, CancellationToken cancellationToken = default) => NativeExchangeHandler(baseUrl, request, cancellationToken);
    public Task<LoginClientResponse> VerifyTwoFactorAsync(string baseUrl, TotpLoginVerifyRequest request, CancellationToken cancellationToken = default) => VerifyTwoFactorHandler(baseUrl, request, cancellationToken);

    public Func<string, WebAuthnBeginAssertionRequest, CancellationToken, Task<WebAuthnBeginAssertionResponse>> BeginAssertionHandler { get; set; } =
        (_, request, _) => Task.FromResult(new WebAuthnBeginAssertionResponse(request.ChallengeToken, "{\"challenge\":\"AAAA\"}"));

    public Func<string, WebAuthnVerifyAssertionRequest, CancellationToken, Task<LoginClientResponse>> VerifyAssertionHandler { get; set; } =
        (_, _, _) => Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));

    public Func<string, WebAuthnBeginEnrollmentRequest, CancellationToken, Task<WebAuthnBeginEnrollmentResponse>> BeginEnrollmentHandler { get; set; } =
        (_, _, _) => Task.FromResult(new WebAuthnBeginEnrollmentResponse("enrollment-token", "{\"challenge\":\"AAAA\"}"));

    public Func<string, WebAuthnFinishEnrollmentRequest, CancellationToken, Task<WebAuthnFinishEnrollmentResponse>> FinishEnrollmentHandler { get; set; } =
        (_, _, _) => Task.FromResult(new WebAuthnFinishEnrollmentResponse(
            Guid.Parse("22222222-2222-2222-2222-222222222222"), "Phone", ["internal"], DateTimeOffset.UtcNow, null, null, []));

    public WebAuthnBeginAssertionRequest? LastBeginAssertionRequest { get; private set; }

    public WebAuthnVerifyAssertionRequest? LastVerifyAssertionRequest { get; private set; }

    public WebAuthnBeginEnrollmentRequest? LastBeginEnrollmentRequest { get; private set; }

    public WebAuthnFinishEnrollmentRequest? LastFinishEnrollmentRequest { get; private set; }

    public int BeginAssertionCalls { get; private set; }

    public int VerifyAssertionCalls { get; private set; }

    public int BeginEnrollmentCalls { get; private set; }

    public int FinishEnrollmentCalls { get; private set; }

    public Task<WebAuthnBeginAssertionResponse> BeginWebAuthnAssertionAsync(string baseUrl, WebAuthnBeginAssertionRequest request, CancellationToken cancellationToken = default)
    {
        BeginAssertionCalls++;
        LastBeginAssertionRequest = request;
        return BeginAssertionHandler(baseUrl, request, cancellationToken);
    }

    public Task<LoginClientResponse> VerifyWebAuthnAssertionAsync(string baseUrl, WebAuthnVerifyAssertionRequest request, CancellationToken cancellationToken = default)
    {
        VerifyAssertionCalls++;
        LastVerifyAssertionRequest = request;
        return VerifyAssertionHandler(baseUrl, request, cancellationToken);
    }

    public Task<WebAuthnBeginEnrollmentResponse> BeginWebAuthnEnrollmentAsync(string baseUrl, WebAuthnBeginEnrollmentRequest request, CancellationToken cancellationToken = default)
    {
        BeginEnrollmentCalls++;
        LastBeginEnrollmentRequest = request;
        return BeginEnrollmentHandler(baseUrl, request, cancellationToken);
    }

    public Task<WebAuthnFinishEnrollmentResponse> FinishWebAuthnEnrollmentAsync(string baseUrl, WebAuthnFinishEnrollmentRequest request, CancellationToken cancellationToken = default)
    {
        FinishEnrollmentCalls++;
        LastFinishEnrollmentRequest = request;
        return FinishEnrollmentHandler(baseUrl, request, cancellationToken);
    }

    public Func<string, CancellationToken, Task<IReadOnlyList<WebAuthnCredentialResponse>>> CredentialsHandler { get; set; } =
        (_, _) => Task.FromResult<IReadOnlyList<WebAuthnCredentialResponse>>([]);

    public Func<string, Guid, WebAuthnRevokeCredentialRequest, CancellationToken, Task> RevokeCredentialHandler { get; set; } =
        (_, _, _, _) => Task.CompletedTask;

    public int CredentialsCalls { get; private set; }

    public int RevokeCredentialCalls { get; private set; }

    public Guid? LastRevokedCredentialId { get; private set; }

    public WebAuthnRevokeCredentialRequest? LastRevokeCredentialRequest { get; private set; }

    public Task<IReadOnlyList<WebAuthnCredentialResponse>> GetWebAuthnCredentialsAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        CredentialsCalls++;
        return CredentialsHandler(baseUrl, cancellationToken);
    }

    public Task RevokeWebAuthnCredentialAsync(string baseUrl, Guid credentialId, WebAuthnRevokeCredentialRequest request, CancellationToken cancellationToken = default)
    {
        RevokeCredentialCalls++;
        LastRevokedCredentialId = credentialId;
        LastRevokeCredentialRequest = request;
        return RevokeCredentialHandler(baseUrl, credentialId, request, cancellationToken);
    }

    public Func<string, StepUpBeginRequest, CancellationToken, Task<StepUpBeginResponse>> StepUpBeginHandler { get; set; } =
        (_, _, _) => Task.FromResult(new StepUpBeginResponse("step-up-challenge", ["totp", "webauthn", "backup_code"]));

    public Func<string, StepUpVerifyRequest, CancellationToken, Task<StepUpVerifyResponse>> StepUpVerifyHandler { get; set; } =
        (_, _, _) => Task.FromResult(new StepUpVerifyResponse("step-up-token", DateTimeOffset.UtcNow.AddMinutes(5)));

    public Func<string, WebAuthnBeginAssertionRequest, CancellationToken, Task<WebAuthnBeginAssertionResponse>> StepUpBeginAssertionHandler { get; set; } =
        (_, request, _) => Task.FromResult(new WebAuthnBeginAssertionResponse(request.ChallengeToken, "{\"challenge\":\"AAAA\"}"));

    public Func<string, WebAuthnVerifyAssertionRequest, CancellationToken, Task<StepUpVerifyResponse>> StepUpVerifyAssertionHandler { get; set; } =
        (_, _, _) => Task.FromResult(new StepUpVerifyResponse("step-up-token", DateTimeOffset.UtcNow.AddMinutes(5)));

    public Func<string, StepUpVerifyRequest, CancellationToken, Task<StepUpVerifyResponse>> StepUpVerifyPasswordHandler { get; set; } =
        (_, _, _) => Task.FromResult(new StepUpVerifyResponse("step-up-token", DateTimeOffset.UtcNow.AddMinutes(5)));

    public StepUpBeginRequest? LastStepUpBeginRequest { get; private set; }

    public StepUpVerifyRequest? LastStepUpVerifyRequest { get; private set; }

    public StepUpVerifyRequest? LastStepUpVerifyPasswordRequest { get; private set; }

    public int StepUpVerifyPasswordCalls { get; private set; }

    public WebAuthnBeginAssertionRequest? LastStepUpBeginAssertionRequest { get; private set; }

    public WebAuthnVerifyAssertionRequest? LastStepUpVerifyAssertionRequest { get; private set; }

    public int StepUpBeginCalls { get; private set; }

    public int StepUpVerifyCalls { get; private set; }

    public Task<StepUpBeginResponse> BeginStepUpAsync(string baseUrl, StepUpBeginRequest request, CancellationToken cancellationToken = default)
    {
        StepUpBeginCalls++;
        LastStepUpBeginRequest = request;
        return StepUpBeginHandler(baseUrl, request, cancellationToken);
    }

    public Task<StepUpVerifyResponse> VerifyStepUpAsync(string baseUrl, StepUpVerifyRequest request, CancellationToken cancellationToken = default)
    {
        StepUpVerifyCalls++;
        LastStepUpVerifyRequest = request;
        return StepUpVerifyHandler(baseUrl, request, cancellationToken);
    }

    public Task<StepUpVerifyResponse> VerifyStepUpPasswordAsync(string baseUrl, StepUpVerifyRequest request, CancellationToken cancellationToken = default)
    {
        StepUpVerifyPasswordCalls++;
        LastStepUpVerifyPasswordRequest = request;
        return StepUpVerifyPasswordHandler(baseUrl, request, cancellationToken);
    }

    public Task<WebAuthnBeginAssertionResponse> BeginStepUpWebAuthnAssertionAsync(string baseUrl, WebAuthnBeginAssertionRequest request, CancellationToken cancellationToken = default)
    {
        LastStepUpBeginAssertionRequest = request;
        return StepUpBeginAssertionHandler(baseUrl, request, cancellationToken);
    }

    public Task<StepUpVerifyResponse> VerifyStepUpWebAuthnAssertionAsync(string baseUrl, WebAuthnVerifyAssertionRequest request, CancellationToken cancellationToken = default)
    {
        LastStepUpVerifyAssertionRequest = request;
        return StepUpVerifyAssertionHandler(baseUrl, request, cancellationToken);
    }
}

internal sealed class FakeCookieSessionStore : ICookieSessionStore
{
    public System.Net.CookieContainer Container { get; } = new();

    public bool HasPersistedCookie { get; set; }

    public bool HasStoredCookie { get; set; }

    public int RehydrateCalls { get; private set; }
    public int PersistCalls { get; private set; }
    public int ClearCalls { get; private set; }

    public Func<Exception>? ClearFault { get; set; }

    public bool HoldsSession(string baseUrl) => HasPersistedCookie;

    public Task RehydrateAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        RehydrateCalls++;
        HasPersistedCookie = HasStoredCookie;
        return Task.CompletedTask;
    }

    public Task PersistAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        PersistCalls++;
        HasPersistedCookie = true;
        return Task.CompletedTask;
    }

    public Task ClearAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        ClearCalls++;
        if (ClearFault is not null)
        {
            return Task.FromException(ClearFault());
        }

        HasPersistedCookie = false;
        return Task.CompletedTask;
    }
}

internal sealed class FakeDialogService : IDialogService
{
    public List<(string Title, string Message, string Cancel)> Alerts { get; } = [];

    public List<(string Title, string Message, string? Placeholder)> Prompts { get; } = [];

    public List<(string Title, string Message, string Accept, string Cancel)> Confirms { get; } = [];

    public Func<string, string, string, string, string?, int, KeyboardType?, string, Task<string?>> DisplayPromptHandler { get; set; } =
        (_, _, _, _, _, _, _, initialValue) => Task.FromResult<string?>(initialValue);

    public Func<string, string, string, string, Task<bool>> DisplayConfirmHandler { get; set; } =
        (_, _, _, _) => Task.FromResult(false);

    public Task DisplayAlertAsync(string title, string message, string cancel)
    {
        Alerts.Add((title, message, cancel));
        return Task.CompletedTask;
    }

    public Task<bool> DisplayConfirmAsync(string title, string message, string accept, string cancel)
    {
        Confirms.Add((title, message, accept, cancel));
        return DisplayConfirmHandler(title, message, accept, cancel);
    }

    public Task<string?> DisplayPromptAsync(string title, string message, string accept = "OK", string cancel = "Cancel", string? placeholder = null, int maxLength = -1, KeyboardType? keyboard = null, string initialValue = "")
    {
        Prompts.Add((title, message, placeholder));
        return DisplayPromptHandler(title, message, accept, cancel, placeholder, maxLength, keyboard, initialValue);
    }
}

internal sealed class FakeTwoFactorApiClient : ITwoFactorApiClient
{
    public Func<CancellationToken, Task<TotpStatusClientResponse>> StatusHandler { get; set; } =
        _ => Task.FromResult(new TotpStatusClientResponse(false, false, null, null, 0));

    public Func<CancellationToken, Task<TotpEnrollClientResponse>> EnrollHandler { get; set; } =
        _ => Task.FromResult(new TotpEnrollClientResponse(
            "JBSWY3DPEHPK3PXP",
            "otpauth://totp/Reeve:alex%40example.com?secret=JBSWY3DPEHPK3PXP&issuer=Reeve",
            ["AAAAA-BBBBB", "CCCCC-DDDDD"]));

    public Func<TotpVerifyEnrollmentRequest, CancellationToken, Task> ConfirmHandler { get; set; } =
        (_, _) => Task.CompletedTask;

    public Func<TotpDisableRequest, CancellationToken, Task> DisableHandler { get; set; } =
        (_, _) => Task.CompletedTask;

    public int StatusCalls { get; private set; }

    public int EnrollCalls { get; private set; }

    public List<string> ConfirmedCodes { get; } = [];

    public List<string?> DisablePasswords { get; } = [];

    public Task<TotpStatusClientResponse> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        StatusCalls++;
        return StatusHandler(cancellationToken);
    }

    public Task<TotpEnrollClientResponse> BeginEnrollmentAsync(
        TotpEnrollRequest request, CancellationToken cancellationToken = default)
    {
        EnrollCalls++;
        EnrollRequests.Add(request);
        return EnrollHandler(cancellationToken);
    }

    public Task ConfirmEnrollmentAsync(
        TotpVerifyEnrollmentRequest request, CancellationToken cancellationToken = default)
    {
        ConfirmedCodes.Add(request.Totp);
        ConfirmRequests.Add(request);
        return ConfirmHandler(request, cancellationToken);
    }

    public Task DisableAsync(TotpDisableRequest request, CancellationToken cancellationToken = default)
    {
        DisableRequests.Add(request);
        DisablePasswords.Add(request.CurrentPassword);
        return DisableHandler(request, cancellationToken);
    }


    public TotpStatusClientResponse StatusResult
    {
        set
        {
            var answer = value;
            StatusHandler = _ => Task.FromResult(answer);
        }
    }

    public IReadOnlyList<string> RegenerateResult
    {
        set
        {
            var codes = value;
            RegenerateHandler = (_, _) => Task.FromResult(new BackupCodeRegenerateResponse(codes));
        }
    }

    public Func<BackupCodeRegenerateRequest, CancellationToken, Task<BackupCodeRegenerateResponse>> RegenerateHandler { get; set; } =
        (_, _) => Task.FromResult(new BackupCodeRegenerateResponse(["NEW01-AAAAA", "NEW02-BBBBB"]));

    public List<TotpEnrollRequest> EnrollRequests { get; } = [];

    public List<TotpVerifyEnrollmentRequest> ConfirmRequests { get; } = [];

    public List<TotpDisableRequest> DisableRequests { get; } = [];

    public List<BackupCodeRegenerateRequest> RegenerateRequests { get; } = [];

    public Task<BackupCodeRegenerateResponse> RegenerateBackupCodesAsync(
        BackupCodeRegenerateRequest request, CancellationToken cancellationToken = default)
    {
        RegenerateRequests.Add(request);
        return RegenerateHandler(request, cancellationToken);
    }
}

internal sealed class FakeStepUpPrompt : IStepUpPrompt
{
    public string? NextToken { get; set; } = "step-up-token";

    public List<StepUpPurpose> Purposes { get; } = [];

    public int Calls => Purposes.Count;

    public Task<string?> ConfirmAsync(StepUpPurpose purpose, CancellationToken cancellationToken = default)
    {
        Purposes.Add(purpose);
        return Task.FromResult(NextToken);
    }
}

internal sealed class FakeAuthenticatorAppLauncher : IAuthenticatorAppLauncher
{
    public List<string> Opened { get; } = [];

    public bool Result { get; set; } = true;

    public Func<Exception>? Fault { get; set; }

    public Task<bool> TryOpenAsync(string uri)
    {
        Opened.Add(uri);
        return Fault is not null ? Task.FromException<bool>(Fault()) : Task.FromResult(Result);
    }
}

internal sealed class FakeGeolocationService : IGeolocationService
{
    public LocationInfo? CurrentLocation { get; set; } = new(52.2297, 21.0122);

    public Task<LocationInfo?> GetCurrentLocationAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(CurrentLocation);
    }
}

internal sealed class FakeAppVersionProvider : IAppVersionProvider
{
    public string DisplayVersion { get; set; } = "7.3.3+8771";

    public string BuildNumber { get; set; } = "8771";
}

internal sealed class FakeSessionManager : ISessionManager
{
    public string BaseUrl { get; set; } = "https://localhost:5001";
    public bool IsAuthenticated { get; set; } = true;
    public int SessionEpoch { get; set; }

    public int UnauthorizedNotifications { get; private set; }

    public Task NotifyUnauthorizedAsync(CancellationToken cancellationToken = default)
    {
        UnauthorizedNotifications++;
        IsAuthenticated = false;
        return Task.CompletedTask;
    }
}

internal sealed class FakeReeveApiClient : IReeveApiClient
{
    public Func<CancellationToken, Task<IReadOnlyCollection<RoomResponse>>> RoomsHandler { get; set; } = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>([]);
    public Func<CancellationToken, Task<IReadOnlyCollection<TypedDeviceSummaryResponse>>> DevicesHandler { get; set; } = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([]);
    public Func<Guid, CancellationToken, Task<TypedDeviceDetailResponse>> DeviceHandler { get; set; } = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id));
    public Func<Guid, string?, CancellationToken, Task<DeviceHistoryResponse>> HistoryHandler { get; set; } = (id, _, _) => Task.FromResult(TestData.CreateHistory(id));
    public Func<Guid, CancellationToken, Task<DeviceAreaLabelsResponse>> AreaLabelsHandler { get; set; } = (_, _) => Task.FromResult(new DeviceAreaLabelsResponse(new Dictionary<string, string>()));
    public Func<CancellationToken, Task<IReadOnlyCollection<SceneSummaryResponse>>> ScenesHandler { get; set; } = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>([]);
    public Func<CancellationToken, Task<MainMeterDevicesResponse>> MainMeterDevicesHandler { get; set; } = _ => Task.FromResult(new MainMeterDevicesResponse([]));
    public Func<Guid, CancellationToken, Task<SceneActivationResult>> ActivateSceneHandler { get; set; } = (_, _) => Task.FromResult(new SceneActivationResult(0, []));
    public Func<Guid, string, DateTimeOffset, DateTimeOffset, CancellationToken, Task<HistoricalChartResponse>> ChartSeriesHandler { get; set; } =
        (id, metric, from, to, _) => Task.FromResult(new HistoricalChartResponse(from, to, "1 hour", [new ChartSeriesResult(id, "Device", metric, null, null, [])]));
    public Func<Guid, DeviceCommand, CancellationToken, Task<DeviceCommandResponse>> SendCanonicalCommandHandler { get; set; } = (id, command, _) => Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    public Func<Guid, UpdateDeviceMetadataRequest, CancellationToken, Task<DeviceMetadataResponse>> UpdateDeviceMetadataHandler { get; set; } = (_, _, _) => throw new NotImplementedException();
    public Func<Guid, UpdateDeviceAssignmentRequest, CancellationToken, Task<DeviceAssignmentResponse>> UpdateDeviceAssignmentHandler { get; set; } = (_, _, _) => throw new NotImplementedException();
    public Func<CancellationToken, Task<IReadOnlyCollection<AutomationSummaryResponse>>> AutomationsHandler { get; set; } = _ => Task.FromResult<IReadOnlyCollection<AutomationSummaryResponse>>([]);
    public Func<UpdateUserLocationRequest, CancellationToken, Task> UpdateMyLocationHandler { get; set; } = (_, _) => Task.CompletedTask;
    public Func<CancellationToken, Task<IReadOnlyCollection<UserLocationResponse>>> LatestUserLocationsHandler { get; set; } = _ => Task.FromResult<IReadOnlyCollection<UserLocationResponse>>([]);
    public Func<CancellationToken, Task<IReadOnlyCollection<UserLocationResponse>>> MyLatestDeviceLocationsHandler { get; set; } = _ => Task.FromResult<IReadOnlyCollection<UserLocationResponse>>([]);
    public Func<DeviceKind?, string?, CancellationToken, Task<UserLocationResponse>> MyLatestLocationHandler { get; set; } = (_, _, _) => throw new NotImplementedException();
    public Func<Guid, DeviceKind?, string?, CancellationToken, Task<UserLocationResponse>> UserLatestLocationHandler { get; set; } = (_, _, _, _) => throw new NotImplementedException();
    public Func<CancellationToken, Task<UserPreferencesResponse>> MyPreferencesHandler { get; set; } = _ => Task.FromResult(new UserPreferencesResponse([], new Dictionary<string, object?>()));
    public Func<Guid, CancellationToken, Task<UserPreferencesResponse>> AddFavouriteHandler { get; set; } = (id, _) => Task.FromResult(new UserPreferencesResponse([id], new Dictionary<string, object?>()));
    public Func<Guid, CancellationToken, Task<UserPreferencesResponse>> RemoveFavouriteHandler { get; set; } = (_, _) => Task.FromResult(new UserPreferencesResponse([], new Dictionary<string, object?>()));
    public Func<CancellationToken, Task<IReadOnlyCollection<AdminUserResponse>>> UsersHandler { get; set; } = _ => Task.FromResult<IReadOnlyCollection<AdminUserResponse>>([]);
    public Func<Guid, UpdateAdminUserRequest, CancellationToken, Task<AdminUserResponse>> UpdateUserHandler { get; set; } = (_, _, _) => throw new NotImplementedException();
    public Func<Guid, CancellationToken, Task<IReadOnlyCollection<UserDeviceAccessResponse>>> UserDeviceAccessHandler { get; set; } = (_, _) => Task.FromResult<IReadOnlyCollection<UserDeviceAccessResponse>>([]);
    public Func<Guid, Guid, UpdateUserDeviceAccessRequest, CancellationToken, Task<UserDeviceAccessResponse>> UpdateUserDeviceAccessHandler { get; set; } = (_, _, _, _) => throw new NotImplementedException();
    public Func<AuditLogFilter, CancellationToken, Task<IReadOnlyCollection<AuditEntryResponse>>> AuditEntriesHandler { get; set; } = (_, _) => Task.FromResult<IReadOnlyCollection<AuditEntryResponse>>([]);
    public Func<CancellationToken, Task<HomeResponse>> GetHomeHandler { get; set; } = _ => Task.FromResult(TestData.DefaultHome);
    public Func<UpdateHomeLocationRequest, CancellationToken, Task<HomeResponse>> UpdateHomeLocationHandler { get; set; } = (req, _) => Task.FromResult(TestData.DefaultHome with { Latitude = req.Latitude, Longitude = req.Longitude, RadiusMeters = req.RadiusMeters });

    public Func<int, int, CancellationToken, Task<PagedResult<LogicalDeviceDto>>> LogicalDevicesHandler { get; set; } = (_, _, _) => Task.FromResult(TestData.CreateLogicalDevicesPagedResult());
    public Func<Guid, CancellationToken, Task<LogicalDeviceDto>> LogicalDeviceHandler { get; set; } = (id, _) => Task.FromResult(TestData.CreateLogicalDevice(id));

    public Task<IReadOnlyCollection<RoomResponse>> GetRoomsAsync(CancellationToken cancellationToken = default) => RoomsHandler(cancellationToken);
    public Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetDevicesAsync(CancellationToken cancellationToken = default) => DevicesHandler(cancellationToken);
    public Task<TypedDeviceDetailResponse> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default) => DeviceHandler(deviceId, cancellationToken);
    public Task<DeviceAreaLabelsResponse> GetDeviceAreaLabelsAsync(Guid deviceId, CancellationToken cancellationToken = default) => AreaLabelsHandler(deviceId, cancellationToken);
    public Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid deviceId, string? metricName = null, DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, int? limit = null, CancellationToken cancellationToken = default) => HistoryHandler(deviceId, metricName, cancellationToken);
    public Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(CancellationToken cancellationToken = default) => ScenesHandler(cancellationToken);
    public Task<MainMeterDevicesResponse> GetMainMeterDevicesAsync(CancellationToken cancellationToken = default) => MainMeterDevicesHandler(cancellationToken);
    public Task<SceneActivationResult> ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default) => ActivateSceneHandler(sceneId, cancellationToken);
    public Task<HistoricalChartResponse> GetChartSeriesAsync(Guid deviceId, string metricName, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default) => ChartSeriesHandler(deviceId, metricName, fromUtc, toUtc, cancellationToken);
    public Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid deviceId, DeviceCommand command, CancellationToken cancellationToken = default) => SendCanonicalCommandHandler(deviceId, command, cancellationToken);

    public Task<DeviceMetadataResponse> UpdateDeviceMetadataAsync(Guid deviceId, UpdateDeviceMetadataRequest request, CancellationToken cancellationToken = default) => UpdateDeviceMetadataHandler(deviceId, request, cancellationToken);
    public Task<DeviceAssignmentResponse> UpdateDeviceAssignmentAsync(Guid deviceId, UpdateDeviceAssignmentRequest request, CancellationToken cancellationToken = default) => UpdateDeviceAssignmentHandler(deviceId, request, cancellationToken);
    public Task<PagedResult<LogicalDeviceDto>> GetLogicalDevicesAsync(int pageIndex = 0, int pageSize = 20, CancellationToken cancellationToken = default) => LogicalDevicesHandler(pageIndex, pageSize, cancellationToken);
    public Task<LogicalDeviceDto> GetLogicalDeviceAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default) => LogicalDeviceHandler(logicalDeviceId, cancellationToken);
    public Task<IReadOnlyCollection<AutomationSummaryResponse>> GetAutomationsAsync(CancellationToken cancellationToken = default) => AutomationsHandler(cancellationToken);
    public Task UpdateMyLocationAsync(UpdateUserLocationRequest request, CancellationToken cancellationToken = default) => UpdateMyLocationHandler(request, cancellationToken);
    public Task<UserLocationResponse> GetMyLatestLocationAsync(DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default) => MyLatestLocationHandler(deviceKind, reporterLabel, cancellationToken);
    public Task<UserLocationResponse> GetUserLatestLocationAsync(Guid userId, DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default) => UserLatestLocationHandler(userId, deviceKind, reporterLabel, cancellationToken);
    public Task<IReadOnlyCollection<UserLocationResponse>> GetLatestUserLocationsAsync(CancellationToken cancellationToken = default) => LatestUserLocationsHandler(cancellationToken);
    public Task<IReadOnlyCollection<UserLocationResponse>> GetMyLatestDeviceLocationsAsync(CancellationToken cancellationToken = default) => MyLatestDeviceLocationsHandler(cancellationToken);
    public Task<UserPreferencesResponse> GetMyPreferencesAsync(CancellationToken cancellationToken = default) => MyPreferencesHandler(cancellationToken);
    public Task<UserPreferencesResponse> AddFavouriteAsync(Guid deviceId, CancellationToken cancellationToken = default) => AddFavouriteHandler(deviceId, cancellationToken);
    public Task<UserPreferencesResponse> RemoveFavouriteAsync(Guid deviceId, CancellationToken cancellationToken = default) => RemoveFavouriteHandler(deviceId, cancellationToken);
    public Task<IReadOnlyCollection<AdminUserResponse>> GetUsersAsync(CancellationToken cancellationToken = default) => UsersHandler(cancellationToken);
    public Task<AdminUserResponse> UpdateUserAsync(Guid userId, UpdateAdminUserRequest request, CancellationToken cancellationToken = default) => UpdateUserHandler(userId, request, cancellationToken);
    public Task<IReadOnlyCollection<UserDeviceAccessResponse>> GetUserDeviceAccessAsync(Guid userId, CancellationToken cancellationToken = default) => UserDeviceAccessHandler(userId, cancellationToken);
    public Task<UserDeviceAccessResponse> UpdateUserDeviceAccessAsync(Guid userId, Guid deviceId, UpdateUserDeviceAccessRequest request, CancellationToken cancellationToken = default) => UpdateUserDeviceAccessHandler(userId, deviceId, request, cancellationToken);
    public Task<IReadOnlyCollection<AuditEntryResponse>> GetAuditEntriesAsync(AuditLogFilter filter, CancellationToken cancellationToken = default) => AuditEntriesHandler(filter, cancellationToken);
    public Task<HomeResponse> GetHomeAsync(CancellationToken cancellationToken = default) => GetHomeHandler(cancellationToken);
    public Task<HomeResponse> UpdateHomeLocationAsync(UpdateHomeLocationRequest request, CancellationToken cancellationToken = default) => UpdateHomeLocationHandler(request, cancellationToken);
    public Func<CancellationToken, Task<string?>> ServerVersionHandler { get; set; } = _ => Task.FromResult<string?>("7.3.0");
    public Task<string?> GetServerVersionAsync(CancellationToken cancellationToken = default) => ServerVersionHandler(cancellationToken);
}

internal sealed class FakeOfflineCacheStore : IOfflineCacheStore
{
    public DashboardSnapshot? Dashboard { get; set; }
    public FavouritesCopy? Favourites { get; set; }
    public Action? AfterFavouritesSaved { get; set; }
    public readonly Dictionary<Guid, DeviceSnapshot> Devices = [];

    public Task<FavouritesCopy?> LoadFavouritesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Favourites);

    public Task SaveFavouritesAsync(FavouritesCopy copy, CancellationToken cancellationToken = default)
    {
        Favourites = copy;
        AfterFavouritesSaved?.Invoke();
        return Task.CompletedTask;
    }

    public Task<DashboardSnapshot?> LoadDashboardAsync(CancellationToken cancellationToken = default) => Task.FromResult(Dashboard);
    public Task SaveDashboardAsync(DashboardSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        Dashboard = snapshot;
        return Task.CompletedTask;
    }

    public Task<DeviceSnapshot?> LoadDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        Devices.TryGetValue(deviceId, out var snapshot);
        return Task.FromResult(snapshot);
    }

    public Task SaveDeviceAsync(DeviceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        Devices[snapshot.DeviceId] = snapshot;
        return Task.CompletedTask;
    }

    public IReadOnlyCollection<Guid>? LastPruneKeepIds { get; private set; }

    public Task PruneDeviceCacheAsync(IReadOnlyCollection<Guid> keepDeviceIds, CancellationToken cancellationToken = default)
    {
        LastPruneKeepIds = keepDeviceIds;
        foreach (var staleId in Devices.Keys.Where(id => !keepDeviceIds.Contains(id)).ToList())
        {
            Devices.Remove(staleId);
        }

        return Task.CompletedTask;
    }

    public int ClearAllCalls { get; private set; }

    public bool FailClearAll { get; set; }

    public Task ClearAllAsync(CancellationToken cancellationToken = default)
    {
        ClearAllCalls++;
        if (FailClearAll)
        {
            throw new IOException("offline cache directory is unreadable");
        }

        Dashboard = null;
        Favourites = null;
        Devices.Clear();
        return Task.CompletedTask;
    }
}

internal sealed class FakeNavigator : IAppNavigator
{
    public string? LastRoute { get; private set; }
    public Guid? LastDeviceId { get; private set; }
    public Guid? LastLogicalDeviceId { get; private set; }

    public Func<Task>? BeforeLoginNavigation { get; set; }

    public int LoginNavigations { get; private set; }

    public async Task GoToLoginAsync()
    {
        LoginNavigations++;

        if (BeforeLoginNavigation is not null)
        {
            await BeforeLoginNavigation();
        }

        LastRoute = "login";
    }

    public Task GoToHomeAsync()
    {
        LastRoute = "home";
        Routes.Add("home");
        return Task.CompletedTask;
    }

    public Task GoToChangePasswordAsync()
    {
        LastRoute = "change-password";
        return Task.CompletedTask;
    }

    public int? LastChannelIndex { get; private set; }

    public string? LastSettingsTarget { get; private set; }

    public Task GoToDeviceAsync(Guid deviceId) => GoToDeviceAsync(deviceId, channelIndex: null);

    public Task GoToDeviceAsync(Guid deviceId, int? channelIndex)
    {
        LastRoute = "device";
        LastDeviceId = deviceId;
        LastChannelIndex = channelIndex;
        return Task.CompletedTask;
    }

    public Task GoToSettingsAsync(string? settingsTarget)
    {
        LastRoute = "settings";
        LastSettingsTarget = settingsTarget;
        return Task.CompletedTask;
    }

    public Task GoToLogicalDeviceAsync(Guid logicalDeviceId)
    {
        LastRoute = "logical-device";
        LastLogicalDeviceId = logicalDeviceId;
        return Task.CompletedTask;
    }

    public Guid? LastRoomId { get; private set; }

    public Task GoToDevicesAsync(Guid? roomId)
    {
        LastRoute = "devices";
        LastRoomId = roomId;
        return Task.CompletedTask;
    }

    public int OnboardingNavigations { get; private set; }

    public Task GoToOnboardingAsync()
    {
        LastRoute = "onboarding";
        OnboardingNavigations++;
        return Task.CompletedTask;
    }

    public int EcosystemsNavigations { get; private set; }

    public Task GoToEcosystemsAsync()
    {
        LastRoute = "ecosystems";
        EcosystemsNavigations++;
        return Task.CompletedTask;
    }

    public int TwoFactorChallengeNavigations { get; private set; }

    public int IntegrationActionsNavigations { get; private set; }

    public Task GoToIntegrationActionsAsync()
    {
        LastRoute = "integration-actions";
        IntegrationActionsNavigations++;
        return Task.CompletedTask;
    }

    public Task GoToTwoFactorChallengeAsync()
    {
        LastRoute = "two-factor-challenge";
        TwoFactorChallengeNavigations++;
        return Task.CompletedTask;
    }

    public int SecurityNavigations { get; private set; }

    public Task GoToSecurityAsync()
    {
        LastRoute = "security";
        Routes.Add("security");
        SecurityNavigations++;
        return Task.CompletedTask;
    }

    public List<string> Routes { get; } = [];

    public int BackupCodesLowNavigations { get; private set; }

    public Task GoToBackupCodesLowAsync()
    {
        LastRoute = "backup-codes-low";
        Routes.Add("backup-codes-low");
        BackupCodesLowNavigations++;
        return Task.CompletedTask;
    }

    public Task GoBackAsync()
    {
        LastRoute = "back";
        Routes.Add("back");
        return Task.CompletedTask;
    }

    public Task GoToBabyMonitorAsync()
    {
        LastRoute = "baby-monitor";
        Routes.Add("baby-monitor");
        return Task.CompletedTask;
    }

    public Task GoToBabyMonitorReadinessAsync()
    {
        LastRoute = "baby-monitor-readiness";
        Routes.Add("baby-monitor-readiness");
        return Task.CompletedTask;
    }

    public Task GoToBabyMonitorSettingsAsync()
    {
        LastRoute = "baby-monitor-settings";
        Routes.Add("baby-monitor-settings");
        return Task.CompletedTask;
    }
}

internal sealed class FakeOnboardingApiClient : IOnboardingApiClient
{
    public Func<CancellationToken, Task<IReadOnlyList<DeviceOnboardingOfferDto>>> OffersHandler { get; set; } =
        _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([]);
    public Func<InitiateDeviceOnboardingRequest, CancellationToken, Task<DeviceOnboardingSessionDto>> InitiateHandler { get; set; } =
        (_, _) => throw new NotImplementedException();
    public Func<CompleteDeviceOnboardingRequest, CancellationToken, Task<DeviceOnboardingSessionDto>> CompleteHandler { get; set; } =
        (_, _) => throw new NotImplementedException();
    public Func<string, CancellationToken, Task<DeviceOnboardingSessionDto>> SessionHandler { get; set; } =
        (_, _) => throw new NotImplementedException();

    public Func<string, CancellationToken, Task<DeviceOnboardingSessionDto>> CancelHandler { get; set; } =
        (sessionId, _) => Task.FromResult(new DeviceOnboardingSessionDto(
            sessionId, "k", Guid.Empty, DeviceOnboardingSessionState.Cancelled,
            null, DeviceOnboardingFailureReasonKind.None, null, null));

    public List<string> CancelledSessionIds { get; } = [];

    public int InitiateCallCount { get; private set; }

    public int CompleteCallCount { get; private set; }

    public Task<IReadOnlyList<DeviceOnboardingOfferDto>> GetOffersAsync(CancellationToken ct = default) => OffersHandler(ct);
    public Task<DeviceOnboardingSessionDto> InitiateAsync(InitiateDeviceOnboardingRequest request, CancellationToken ct = default)
    {
        InitiateCallCount++;
        return InitiateHandler(request, ct);
    }

    public Task<DeviceOnboardingSessionDto> CompleteAsync(CompleteDeviceOnboardingRequest request, CancellationToken ct = default)
    {
        CompleteCallCount++;
        return CompleteHandler(request, ct);
    }

    public Task<DeviceOnboardingSessionDto> GetSessionAsync(string sessionId, CancellationToken ct = default) => SessionHandler(sessionId, ct);

    public Task<DeviceOnboardingSessionDto> CancelAsync(string sessionId, CancellationToken ct = default)
    {
        CancelledSessionIds.Add(sessionId);
        return CancelHandler(sessionId, ct);
    }
}

internal sealed class FakeCommissioningBoundary : ICommissioningBoundary
{
    public int CommissionCallCount { get; private set; }

    public Func<CancellationToken, Task<CommissioningMetadata>> CommissionHandler { get; set; } =
        _ => throw new NotImplementedException();

    public Task<CommissioningMetadata> CommissionAsync(CancellationToken ct = default)
    {
        CommissionCallCount++;
        return CommissionHandler(ct);
    }
}

internal sealed class FakeThreadCredentialsBoundary : IThreadCredentialsBoundary
{
    public int AddCredentialsCallCount { get; private set; }

    public string? BorderAgentId { get; private set; }

    public string? OperationalDatasetTlv { get; private set; }

    public Func<string, string, CancellationToken, Task> AddCredentialsHandler { get; set; } = (_, _, _) => Task.CompletedTask;

    public Task AddCredentialsAsync(string borderAgentId, string operationalDatasetTlv, CancellationToken ct = default)
    {
        AddCredentialsCallCount++;
        BorderAgentId = borderAgentId;
        OperationalDatasetTlv = operationalDatasetTlv;
        return AddCredentialsHandler(borderAgentId, operationalDatasetTlv, ct);
    }

    public Func<CancellationToken, Task<ThreadCredentialsResult>> GetAllActiveHandler { get; set; } =
        _ => Task.FromResult(ThreadCredentialsResult.Ok([]));

    public Func<CancellationToken, Task<ThreadCredentialsResult>> GetPreferredHandler { get; set; } =
        _ => Task.FromResult(ThreadCredentialsResult.Ok([]));

    public Func<string, CancellationToken, Task<ThreadPreferredMatch>> IsPreferredHandler { get; set; } =
        (_, _) => Task.FromResult(ThreadPreferredMatch.Unknown);

    public bool IsConsentShowing { get; set; }

    public List<string> Notes { get; } = [];

    public void Note(string message) => Notes.Add(message);

    public int GetAllActiveCallCount { get; private set; }

    public int GetPreferredCallCount { get; private set; }

    public List<string> IsPreferredAsked { get; } = [];

    public Task<ThreadCredentialsResult> GetAllActiveCredentialsAsync(CancellationToken ct = default)
    {
        GetAllActiveCallCount++;
        return GetAllActiveHandler(ct);
    }

    public Task<ThreadCredentialsResult> GetPreferredCredentialsAsync(CancellationToken ct = default)
    {
        GetPreferredCallCount++;
        return GetPreferredHandler(ct);
    }

    public Task<ThreadPreferredMatch> IsPreferredAsync(string operationalDatasetTlv, CancellationToken ct = default)
    {
        IsPreferredAsked.Add(operationalDatasetTlv);
        return IsPreferredHandler(operationalDatasetTlv, ct);
    }
}

internal sealed class FakeOnboardingHandler(string kind) : IOnboardingHandler
{
    public string Kind { get; set; } = kind;

    public List<DeviceOnboardingOfferDto> StartedOffers { get; } = [];

    public string? ReturnedSessionId { get; set; }

    public int ResumePendingCallCount { get; private set; }

    public Func<CancellationToken, Task>? ResumePendingBehavior { get; set; }

    public Func<DeviceOnboardingOfferDto, CancellationToken, Task<string?>>? StartOnboardingBehavior { get; set; }

    public IProgress<OnboardingHandlerProgress>? Progress { get; private set; }

    public void Report(OnboardingHandlerPhase phase, string sessionId)
        => Progress?.Report(new OnboardingHandlerProgress(phase, sessionId));

    public Task<string?> StartOnboardingAsync(
        DeviceOnboardingOfferDto offer,
        CancellationToken ct = default,
        IProgress<OnboardingHandlerProgress>? progress = null)
    {
        StartedOffers.Add(offer);
        Progress = progress;
        return StartOnboardingBehavior is null
            ? Task.FromResult(ReturnedSessionId)
            : StartOnboardingBehavior(offer, ct);
    }

    public Task ResumePendingAsync(CancellationToken ct = default)
    {
        ResumePendingCallCount++;
        return ResumePendingBehavior?.Invoke(ct) ?? Task.CompletedTask;
    }
}

internal sealed class FakeBootstrapPasswordFlowState : IBootstrapPasswordFlowState
{
    public bool IsPending { get; private set; }
    public string? CurrentPassword { get; private set; }

    public void Begin(string currentPassword)
    {
        IsPending = true;
        CurrentPassword = currentPassword;
    }

    public void Clear()
    {
        IsPending = false;
        CurrentPassword = null;
    }
}

internal sealed class ActivitySignal
{
    private volatile TaskCompletionSource next = New();

    public void Pulse() => Interlocked.Exchange(ref next, New()).TrySetResult();

    public async Task UntilAsync(Func<bool> condition)
    {
        while (true)
        {
            var pulse = next.Task;
            if (condition())
            {
                return;
            }

            await pulse.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class TimerObservingClock : FakeTimeProvider
{
    private readonly ConcurrentQueue<TimeSpan> armed = new();
    private readonly ActivitySignal activity = new();

    public TimerObservingClock()
    {
    }

    public TimerObservingClock(DateTimeOffset start)
        : base(start)
    {
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        armed.Enqueue(dueTime);
        activity.Pulse();
        return timer;
    }

    public int Armed(TimeSpan dueTime) => armed.Count(due => due == dueTime);

    public Task ArmedAsync(TimeSpan dueTime, int times) => activity.UntilAsync(() => Armed(dueTime) >= times);
}

internal sealed class FakeNetworkAvailability : INetworkAvailability
{
    public event Action? BecameAvailable;

    public void RaiseAvailable() => BecameAvailable?.Invoke();
}

internal sealed class FakeDeviceHubConnection : IDeviceHubConnection
{
    private readonly Dictionary<string, Delegate> handlers = new(StringComparer.Ordinal);

    public ActivitySignal Activity { get; set; } = new();

    public HubConnectionState State { get; set; } = HubConnectionState.Disconnected;

    public int DisposeCalls { get; private set; }

    public Func<Exception>? StartFault { get; set; }

    public Task? StartBlocker { get; set; }

    public Action? Disposing { get; set; }

    public void On<T>(string methodName, Action<T> handler) => handlers[methodName] = handler;

    public void On(string methodName, Action handler) => handlers[methodName] = handler;

    public void Raise(string methodName)
    {
        if (handlers.TryGetValue(methodName, out var handler))
        {
            ((Action)handler).Invoke();
        }
    }

    public void RaiseJson(string methodName, string json)
    {
        var handler = handlers[methodName];
        var payload = System.Text.Json.JsonSerializer.Deserialize(
            json, handler.GetType().GetGenericArguments()[0], System.Text.Json.JsonSerializerOptions.Web);
        handler.DynamicInvoke(payload);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        State = HubConnectionState.Connecting;
        if (StartBlocker is not null)
        {
            await StartBlocker.WaitAsync(cancellationToken);
        }

        if (StartFault is not null)
        {
            State = HubConnectionState.Disconnected;
            throw StartFault();
        }

        State = HubConnectionState.Connected;
        Activity.Pulse();
    }

    public ValueTask DisposeAsync()
    {
        Disposing?.Invoke();
        DisposeCalls++;
        State = HubConnectionState.Disconnected;
        Activity.Pulse();
        return ValueTask.CompletedTask;
    }

    public void Raise<T>(string methodName, T payload)
    {
        if (handlers.TryGetValue(methodName, out var handler))
        {
            ((Action<T>)handler).Invoke(payload);
        }
    }

    public List<(string Method, object? Argument)> Invocations { get; } = [];

    public Func<Exception>? InvokeFault { get; set; }

    public Task? InvokeBlocker { get; set; }

    public async Task InvokeAsync(string methodName, object? argument, CancellationToken cancellationToken)
    {
        Invocations.Add((methodName, argument));
        Activity.Pulse();
        if (InvokeBlocker is { } blocker)
        {
            InvokeBlocker = null;
            await blocker;
        }

        if (InvokeFault is not null)
        {
            throw InvokeFault();
        }
    }

    public event Action<Exception?>? Closed;

    public void Lose(Exception? error = null)
    {
        State = HubConnectionState.Disconnected;
        Closed?.Invoke(error);
    }
}

internal sealed class FakeMainThreadDispatcher : IMainThreadDispatcher
{
    private readonly List<Action> pending = [];

    public int PostCount { get; private set; }

    public bool Defer { get; set; }

    public void Post(Action action)
    {
        PostCount++;
        if (Defer)
        {
            pending.Add(action);
        }
        else
        {
            action();
        }
    }

    public void DrainPending()
    {
        var snapshot = pending.ToArray();
        pending.Clear();
        foreach (var action in snapshot)
        {
            action();
        }
    }
}

internal sealed class FakeDeviceHubConnectionFactory : IDeviceHubConnectionFactory
{
    private readonly Queue<FakeDeviceHubConnection> queued = new();

    public List<FakeDeviceHubConnection> Created { get; } = [];
    public int CreateCalls => Created.Count;

    public List<int> OpenAtCreate { get; } = [];

    public Uri? LastHubUrl { get; private set; }

    public ActivitySignal Activity { get; } = new();

    public FakeDeviceHubConnection Enqueue(FakeDeviceHubConnection connection)
    {
        queued.Enqueue(connection);
        return connection;
    }

    public IDeviceHubConnection Create(System.Uri hubUrl, System.Net.CookieContainer cookies)
    {
        LastHubUrl = hubUrl;
        var connection = queued.Count > 0 ? queued.Dequeue() : new FakeDeviceHubConnection();
        connection.Activity = Activity;
        OpenAtCreate.Add(Created.Count(open => open.DisposeCalls == 0));
        Created.Add(connection);
        Activity.Pulse();
        return connection;
    }

    public Task CreatedAsync(int count) => Activity.UntilAsync(() => Created.Count >= count);
}

internal static class DeviceHubReplacement
{
    public static async Task LoseAndReplaceAsync(this FakeDeviceHubConnectionFactory factory, DeviceUpdatesClient client, bool visible)
    {
        var next = factory.CreateCalls + 1;
        var resynchronised = false;
        void OnResynchronised()
        {
            resynchronised = true;
            factory.Activity.Pulse();
        }

        client.Resynchronised += OnResynchronised;
        factory.Created[^1].Lose();
        await client.StartAsync();
        await factory.Activity.UntilAsync(() => factory.CreateCalls == next
            && (visible ? resynchronised : factory.Created[^1].Invocations.Count > 0));
        client.Resynchronised -= OnResynchronised;
        await client.SetAppVisibleAsync(visible);
    }
}

internal sealed class FakeDeviceUpdatesClient : IDeviceUpdatesClient
{
    public Action? HoldReleased { get; set; }

    public event Action<DeviceStateChangedEvent>? DeviceStateChanged;

    public event Action<ServerChanges>? DataChanged;
    public event Action<DeviceAvailabilityChangedEvent>? DeviceAvailabilityChanged;
    public event Action<DeviceCommandStatusChangedEvent>? DeviceCommandStatusChanged;
    public event Action<AutomationNotificationEvent>? AutomationNotificationReceived;
    public event Action<BabyMonitorMessage>? BabyMonitorMessageReceived;
    public event Action? Resynchronised;

    public object? UnbrokenStream { get; set; } = new();

    public void ReplaceStream() => UnbrokenStream = new object();

    public void RaiseResynchronised()
    {
        ReplaceStream();
        Resynchronised?.Invoke();
    }

    public void RaiseBabyMonitor(BabyMonitorMessage message) => BabyMonitorMessageReceived?.Invoke(message);

    public int ResynchronisedSubscriberCount => Resynchronised?.GetInvocationList().Length ?? 0;

    public event Action? ListRefreshDue;

    public void RaiseListRefreshDue() => ListRefreshDue?.Invoke();

    public int ListRefreshDueSubscriberCount => ListRefreshDue?.GetInvocationList().Length ?? 0;

    public List<bool> VisibilityChanges { get; } = [];

    public Task SetAppVisibleAsync(bool visible)
    {
        VisibilityChanges.Add(visible);
        return Task.CompletedTask;
    }

    public int HoldsTaken { get; private set; }

    public int ActiveHolds { get; private set; }

    public IDisposable HoldDeviceStream()
    {
        HoldsTaken++;
        ActiveHolds++;
        return new Hold(this);
    }

    private sealed class Hold(FakeDeviceUpdatesClient owner) : IDisposable
    {
        private bool released;

        public void Dispose()
        {
            if (!released)
            {
                released = true;
                owner.ActiveHolds--;
                owner.HoldReleased?.Invoke();
            }
        }
    }

    public void RaiseNotification(AutomationNotificationEvent frame) => AutomationNotificationReceived?.Invoke(frame);

    public int NotificationSubscriberCount => AutomationNotificationReceived?.GetInvocationList().Length ?? 0;

    public int StartCalls { get; private set; }
    public int StopCalls { get; private set; }

    public bool ConnectsOnStart { get; set; } = true;

    public Task? StartBlocker { get; set; }

    public TaskCompletionSource? StartEntered { get; set; }

    public bool IsConnected { get; private set; }

    public bool IsInterrupted { get; private set; }

    public event Action? InterruptedChanged;

    public void SetInterrupted(bool interrupted)
    {
        IsInterrupted = interrupted;
        InterruptedChanged?.Invoke();
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        StartCalls++;
        StartEntered?.TrySetResult();

        if (StartBlocker is not null)
        {
            await StartBlocker.ConfigureAwait(false);
        }

        IsConnected = ConnectsOnStart;
    }

    public Task? StopBlocker { get; set; }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        StopCalls++;
        if (StopBlocker is not null)
        {
            await StopBlocker.ConfigureAwait(false);
        }

        IsConnected = false;
    }

    public void RaiseDeviceStateChanged(DeviceStateChangedEvent e) => DeviceStateChanged?.Invoke(e);

    public void Redefine(FakeReeveApiClient api, TypedDeviceDetailResponse detail)
    {
        api.DeviceHandler = (_, _) => Task.FromResult(detail);
        RaiseDeviceChanged(detail.Id);
    }
    public void RaiseChanged(ServerChanges changes) => DataChanged?.Invoke(changes);

    public void RaiseDeviceChanged(params Guid[] deviceIds) =>
        RaiseChanged(new ServerChanges().Add(ChangeKind.Device, deviceIds));
    public void RaiseDeviceAvailabilityChanged(DeviceAvailabilityChangedEvent e) => DeviceAvailabilityChanged?.Invoke(e);
    public void RaiseDeviceCommandStatusChanged(DeviceCommandStatusChangedEvent e) => DeviceCommandStatusChanged?.Invoke(e);

    public ValueTask DisposeAsync()
    {
        StopCalls++;
        return ValueTask.CompletedTask;
    }
}

internal static class TestLists
{
    public static DeviceList For(IReeveApiClient apiClient, IDeviceUpdatesClient updatesClient) =>
        new(apiClient, new FakeSessionService(), updatesClient, new FakeMainThreadDispatcher(), TimeProvider.System);
}

internal sealed class ClockTimeProvider(Func<DateTimeOffset> now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now();
}

internal static class TestData
{
    public static CurrentUserResponse DefaultUser => new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        "alex",
        "Alex",
        "alex@example.com",
        false,
        ["Member"],
        ["devices.view", "devices.control", "scenes.control"]);

    public static RoomResponse CreateRoom(Guid id, string name, int count) => new(id, name, count, null, count, 0);

    public static TypedDeviceSummaryResponse CreateTypedDeviceSummary(Guid id, Guid? roomId, string? roomName, Guid? categoryId, string? categoryName, bool canControl = true)
    {
        return new TypedDeviceSummaryResponse(
            id,
            $"source-{id:N}",
            $"Device {id.ToString()[..4]}",
            "Light",
            "Online",
            roomId,
            roomName,
            categoryId,
            categoryName?.ToLowerInvariant().Replace(' ', '-'),
            categoryName,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Fresh",
            canControl,
            new EffectiveDeviceAccessResponse(id, true, canControl, canControl ? "role" : "override", canControl ? null : "view-only"),
            [],
            null);
    }

    public static TypedDeviceDetailResponse CreateDeviceDetail(Guid id, bool canControl = true)
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Light,
            [
                new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, canControl, "Power"),
                new CapabilityAvailability("light.brightness", CapabilityKind.Number, canControl, "Brightness", Unit: "percent", Min: 0, Max: 100),
            ]);

        var canonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
            ["light.brightness"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 40),
        };

        return new TypedDeviceDetailResponse(
            id,
            $"source-{id:N}",
            "Kitchen light",
            "Light",
            "Online",
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            "Kitchen",
            Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            "light",
            "Lights",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Fresh",
            JsonSerializer.Deserialize<JsonElement>("{\"state\":\"OFF\",\"brightness\":40}"),
            canControl,
            [
                new DeviceCapabilityResponse("state", "State", null, canControl, null, null),
                new DeviceCapabilityResponse("brightness", "Brightness", null, canControl, "%", null)
            ],
            new EffectiveDeviceAccessResponse(id, true, canControl, canControl ? "role" : "override", canControl ? null : "view-only"),
            [],
            [],
            descriptor,
            canonicalState);
    }

    public static TypedDeviceDetailResponse CreateSwitchDeviceDetail(
        Guid id,
        int gangCount,
        IReadOnlyList<string>? labels = null,
        IReadOnlySet<int>? onGangs = null,
        bool canControl = true)
    {
        var channelLabels = labels is null
            ? null
            : labels.Select((label, index) => new ChannelLabel(index, label)).ToArray();

        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, canControl, "Channels", ChannelLabels: channelLabels)
            ]);

        var canonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < gangCount; index++)
        {
            canonicalState[$"switch.channels[{index}].isOn"] =
                new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: onGangs?.Contains(index) ?? false);
        }

        return new TypedDeviceDetailResponse(
            id,
            $"source-{id:N}",
            "Hallway switch",
            "Switch",
            "Online",
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            "Hallway",
            Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
            "switches",
            "Switches",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Fresh",
            JsonSerializer.Deserialize<JsonElement>("{\"state_l1\":\"ON\"}"),
            canControl,
            [],
            new EffectiveDeviceAccessResponse(id, true, canControl, canControl ? "role" : "override", canControl ? null : "view-only"),
            [],
            [],
            descriptor,
            canonicalState);
    }

    public static DeviceHistoryResponse CreateHistory(Guid id)
    {
        return new DeviceHistoryResponse(
            id,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow,
            [new DeviceTelemetrySampleResponse(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-5), "brightness", 40, null, null, "%", "good")],
            [new DeviceStateEventResponse(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-2), "state", "OFF", "ON", "test")]);
    }

    public static HomeResponse DefaultHome => new(Guid.NewGuid(), "My Home", 52.2297, 21.0122, 100, "Europe/Warsaw", DateTimeOffset.UtcNow);

    public static PagedResult<LogicalDeviceDto> CreateLogicalDevicesPagedResult()
    {
        var device1 = CreateLogicalDevice(Guid.Parse("22222222-2222-2222-2222-222222222222"));
        var device2 = CreateLogicalDevice(Guid.Parse("33333333-3333-3333-3333-333333333333"), "Hall Sensor", "Sensor", SourceHealth.Offline);
        return new PagedResult<LogicalDeviceDto>([device1, device2], 2, 0, 20);
    }

    public static LogicalDeviceDto CreateLogicalDevice(Guid id, string friendlyName = "Kitchen Light", string deviceType = "Light", SourceHealth health = SourceHealth.Online)
    {
        var sourceId = Guid.NewGuid();
        var pluginInstanceId = Guid.NewGuid();
        return new LogicalDeviceDto(
            id,
            deviceType,
            friendlyName,
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            FailoverPolicy.PreferPrimary,
            sourceId,
            [
                new DeviceSourceDto(
                    sourceId,
                    pluginInstanceId,
                    null,
                    null,
                    $"z2m-{id:N}",
                    deviceType,
                    "1.0.0",
                    health,
                    DateTimeOffset.UtcNow,
                    0,
                    [new DeviceCapabilityDto("state", "State", true)])
            ],
            DateTimeOffset.UtcNow);
    }
}

public sealed class RecordingSharingController : ILocationSharingController
{
    public int Calls { get; private set; }

    public bool? LastRequested { get; private set; }

    public Task ApplyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public bool Refuse { get; set; }

    public bool CanReadLocation { get; set; } = true;

    public Task<bool> SetSharingEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        Calls++;
        LastRequested = enabled;
        return Task.FromResult(enabled && !Refuse);
    }

    public Task<bool> CanReadLocationAsync(CancellationToken cancellationToken) => Task.FromResult(CanReadLocation);
}

internal sealed class FakeWebViewSessionBridge : IWebViewSessionBridge
{
    public List<string?> Prepared { get; } = [];

    public List<string?> Cleared { get; } = [];

    public void Prepare(string? baseUrl) => Prepared.Add(baseUrl);

    public void Clear(string? baseUrl) => Cleared.Add(baseUrl);
}


internal sealed class FakeNotificationPermissionService : INotificationPermissionService
{
    public bool Granted { get; set; }

    public int HasCalls { get; private set; }
    public int RequestCalls { get; private set; }

    public Func<Exception>? Fault { get; set; }

    public Task<bool> HasPermissionAsync(CancellationToken cancellationToken = default)
    {
        HasCalls++;
        return Fault is not null ? Task.FromException<bool>(Fault()) : Task.FromResult(Granted);
    }

    public bool RequestSucceeds { get; set; } = true;

    public Task<bool> RequestPermissionAsync(CancellationToken cancellationToken = default)
    {
        RequestCalls++;
        if (Fault is not null)
        {
            return Task.FromException<bool>(Fault());
        }

        Granted = RequestSucceeds;
        return Task.FromResult(Granted);
    }
}

internal sealed class FakeLocalNotifier : ILocalNotifier
{
    public List<(string Title, string Message, LocalNotificationImportance Importance)> Shown { get; } = [];

    public void Show(string title, string message, LocalNotificationImportance importance)
        => Shown.Add((title, message, importance));
}

internal sealed class InMemoryNotificationCursorStore : INotificationCursorStore
{
    private NotificationCursor? cursor;

    public NotificationCursor? Load() => cursor;

    public void Save(NotificationCursor value) => cursor = value;

    public void Clear() => cursor = null;
}

internal sealed class RecordingBackgroundServiceHost : IBackgroundServiceHost
{
    public List<BackgroundJobs> Applied { get; } = [];

    public int Attempts { get; private set; }

    public bool FailNext { get; set; }

    public BackgroundJobs? Current => Applied.Count == 0 ? null : Applied[^1];

    public BackgroundJobs Running { get; set; }

    public void Apply(BackgroundJobs jobs)
    {
        Attempts++;
        if (FailNext)
        {
            FailNext = false;
            throw new InvalidOperationException("ForegroundServiceStartNotAllowedException");
        }

        Applied.Add(jobs);
        if (!StartsLag || jobs == BackgroundJobs.None)
        {
            Running = jobs;
        }
    }

    public bool StartsLag { get; set; }
}

internal sealed class RecordingBackgroundServiceCoordinator(FakeSettingsService? settings = null) : IBackgroundServiceCoordinator
{
    public int Applies { get; private set; }

    public List<(bool ShareLocation, bool NotifyWhenClosed)> Seen { get; } = [];

    public async Task ApplyAsync(CancellationToken cancellationToken)
    {
        Applies++;
        if (settings is not null)
        {
            Seen.Add((await settings.GetShareLocationEnabledAsync(cancellationToken),
                await settings.GetNotifyWhenClosedEnabledAsync(cancellationToken)));
        }
    }
}

internal sealed class FakeLocationPermissionService : ILocationPermissionService
{
    public bool HasFineLocation { get; set; }

    public int FineChecks { get; private set; }

    public Task<bool> HasFineLocationPermissionAsync(CancellationToken cancellationToken = default)
    {
        FineChecks++;
        return Task.FromResult(HasFineLocation);
    }

    public Func<Task<bool>>? RequestHandler { get; set; }

    public int Requests { get; private set; }

    public async Task<bool> RequestLocationPermissionsAsync(CancellationToken cancellationToken = default)
    {
        Requests++;
        if (RequestHandler is { } handler)
        {
            HasFineLocation = await handler();
        }

        return HasFineLocation;
    }
}

internal sealed class RecordingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
{
    public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries)
        {
            Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }
}

internal sealed class RecordingAutoStop : IBabyMonitorAutoStop
{
    public Func<TimeOnly?>? StoredAtCall { get; set; }

    public List<(TimeOnly? Requested, TimeOnly? Stored)> Changes { get; } = [];

    public void AutoStopChanged(TimeOnly? autoStopAt) => Changes.Add((autoStopAt, StoredAtCall?.Invoke()));
}

internal sealed class FakeAlarmPlayer : IAlarmPlayer
{
    public List<(BabyMonitorPhoneSettings Settings, TimeSpan MaxDuration)> Plays { get; } = [];

    public int StopCalls { get; private set; }

    public List<BabyMonitorPhoneSettings> Previewed { get; } = [];

    public int Previews => Previewed.Count;

    public bool IsPlaying { get; private set; }

    public void Play(BabyMonitorPhoneSettings settings, TimeSpan maxDuration)
    {
        Plays.Add((settings, maxDuration));
        IsPlaying = true;
    }

    public void Stop()
    {
        StopCalls++;
        IsPlaying = false;
    }

    public void Preview(BabyMonitorPhoneSettings settings) => Previewed.Add(settings);

    public void SelfStop() => IsPlaying = false;
}

internal sealed class FakeDeadManSwitch : IDeadManSwitch
{
    public List<DateTimeOffset> Armed { get; } = [];

    public int Disarms { get; private set; }

    public DateTimeOffset? Current { get; private set; }

    public bool ThrowOnArm { get; set; }

    public void Arm(DateTimeOffset fireAtUtc)
    {
        if (ThrowOnArm)
        {
            throw new InvalidOperationException("alarm manager refused");
        }

        Armed.Add(fireAtUtc);
        Current = fireAtUtc;
    }

    public void Disarm()
    {
        Disarms++;
        Current = null;
    }
}

internal sealed class FakeWakeLock : IWakeLock
{
    public int Acquires { get; private set; }

    public int Releases { get; private set; }

    public bool IsHeld => Acquires > Releases;

    public bool ThrowOnAcquire { get; set; }

    public void Acquire()
    {
        if (ThrowOnAcquire)
        {
            throw new InvalidOperationException("power manager refused");
        }

        Acquires++;
    }

    public void Release() => Releases++;
}

internal sealed class FakeBabyMonitorNotifier : IBabyMonitorNotifier
{
    private readonly object sync = new();

    public List<BabyMonitorAlarmContent> Alarms { get; } = [];

    public List<(BabyMonitorAlarmContent Content, bool Alert)> AlarmPosts { get; } = [];

    public List<(BabyMonitorProblemContent Content, bool Alert)> ProblemPosts { get; } = [];

    public List<(Guid ProfileId, int Slot)> Cancelled { get; } = [];

    public List<(string Title, string Body)> Infos { get; } = [];

    public int ProblemCancels { get; private set; }

    public int CancelAllCalls { get; private set; }

    public bool ThrowOnShow { get; set; }

    public event Action? Touched;

    public ManualResetEventSlim? WedgeAlarm { get; set; }

    public ManualResetEventSlim WedgeReached { get; } = new(false);

    public void ShowAlarm(BabyMonitorAlarmContent content, bool alert)
    {
        if (WedgeAlarm is { } wedge)
        {
            WedgeReached.Set();
            wedge.Wait();
        }

        if (ThrowOnShow)
        {
            throw new InvalidOperationException("notification manager refused");
        }

        lock (sync)
        {
            Alarms.Add(content);
            AlarmPosts.Add((content, alert));
        }
    }

    public void CancelAlarm(Guid profileId, int slot)
    {
        lock (sync)
        {
            Cancelled.Add((profileId, slot));
        }

        Touched?.Invoke();
    }

    public void ShowProblem(BabyMonitorProblemContent content, bool alert)
    {
        if (ThrowOnShow)
        {
            throw new InvalidOperationException("notification manager refused");
        }

        lock (sync)
        {
            ProblemPosts.Add((content, alert));
        }

        Touched?.Invoke();
    }

    public void CancelProblem()
    {
        lock (sync)
        {
            ProblemCancels++;
        }
    }

    public void ShowInfo(string title, string body)
    {
        if (ThrowOnShow)
        {
            throw new InvalidOperationException("notification manager refused");
        }

        lock (sync)
        {
            Infos.Add((title, body));
        }
    }

    public List<(string Title, string Body)> StopInfos { get; } = [];

    public int StopNoticeCancels { get; private set; }

    public void ShowStopNotice(string title, string body)
    {
        ShowInfo(title, body);
        lock (sync)
        {
            StopInfos.Add((title, body));
        }
    }

    public void CancelStopNotices()
    {
        lock (sync)
        {
            StopNoticeCancels++;
        }
    }

    public void CancelAll()
    {
        CancelAllCalls++;
        Touched?.Invoke();
    }
}

internal sealed class InMemoryBabyMonitorLocalStore : IBabyMonitorLocalStore
{
    public Guid? Owner { get; set; }

    public BabyMonitorPhoneSettings Settings { get; set; } = BabyMonitorPhoneSettings.Default;

    public IReadOnlyList<Guid> LastRun { get; set; } = [];

    public IReadOnlyList<BabyMonitorRunningEntry> Running { get; set; } = [];

    public IReadOnlyList<BabyMonitorHeardEntry> Heard { get; set; } = [];

    public int ClearCalls { get; private set; }

    public Task? NextOwnerReadHold { get; set; }

    public async Task<Guid?> GetOwnerAsync()
    {
        var owner = Owner;
        if (NextOwnerReadHold is { } hold)
        {
            NextOwnerReadHold = null;
            await hold;
        }

        return owner;
    }

    public Task SetOwnerAsync(Guid owner)
    {
        Owner = owner;
        return Task.CompletedTask;
    }

    public Exception? SettingsReadThrows { get; set; }

    public Action? AfterNextSettingsRead { get; set; }

    public Task<BabyMonitorPhoneSettings> GetSettingsAsync()
    {
        if (SettingsReadThrows is { } failure)
        {
            return Task.FromException<BabyMonitorPhoneSettings>(failure);
        }

        var read = Settings;
        if (AfterNextSettingsRead is { } afterRead)
        {
            AfterNextSettingsRead = null;
            afterRead();
        }

        return Task.FromResult(read);
    }

    public Task SetSettingsAsync(BabyMonitorPhoneSettings settings)
    {
        Settings = settings;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Guid>> GetLastRunAsync() => Task.FromResult(LastRun);

    public Task SetLastRunAsync(IReadOnlyList<Guid> profileIds)
    {
        LastRun = profileIds;
        return Task.CompletedTask;
    }

    public Task? RunningReadGate { get; set; }

    public async Task<IReadOnlyList<BabyMonitorRunningEntry>> GetRunningAsync()
    {
        var seen = Running;
        if (RunningReadGate is { } gate)
        {
            await gate.ConfigureAwait(false);
        }

        return seen;
    }

    public Task SetRunningAsync(IReadOnlyList<BabyMonitorRunningEntry> entries)
    {
        Running = entries;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BabyMonitorHeardEntry>> GetHeardAsync() => Task.FromResult(Heard);

    public int HeardWrites { get; private set; }

    public Task SetHeardAsync(IReadOnlyList<BabyMonitorHeardEntry> entries)
    {
        HeardWrites++;
        Heard = entries;
        return Task.CompletedTask;
    }

    public bool FirstStartNoticesSeen { get; set; }

    public Task<bool> GetFirstStartNoticesSeenAsync() => Task.FromResult(FirstStartNoticesSeen);

    public Task SetFirstStartNoticesSeenAsync()
    {
        FirstStartNoticesSeen = true;
        return Task.CompletedTask;
    }

    public Task<int> GetAlertChannelVersionAsync() => Task.FromResult(0);

    public Task SetAlertChannelVersionAsync(int version) => Task.CompletedTask;

    public Task ClearAsync()
    {
        ClearCalls++;
        Owner = null;
        Settings = BabyMonitorPhoneSettings.Default;
        LastRun = [];
        Running = [];
        Heard = [];
        return Task.CompletedTask;
    }
}

internal sealed class FakeBabyMonitorActivity : IBabyMonitorActivity
{
    public bool HasLiveSessions { get; set; }

    public event Action? LiveChanged;

    public void RaiseChanged() => LiveChanged?.Invoke();
}

internal sealed class FakeInstallationIdProvider(string? id) : IInstallationIdProvider
{
    public Task<string?> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(id);
}

internal sealed class ScriptedBabyMonitorApiClient(TimeProvider clock) : IBabyMonitorApiClient
{
    private readonly object sync = new();
    private readonly Dictionary<Guid, Guid> sessionByProfile = [];

    public List<(Guid ProfileId, string InstallationId)> Starts { get; } = [];

    public List<(Guid ProfileId, Guid SessionId)> Heartbeats { get; } = [];

    public List<(Guid ProfileId, Guid SessionId)> Ends { get; } = [];

    public List<(Guid ProfileId, Guid EpisodeId)> Acknowledges { get; } = [];

    public List<(Guid ProfileId, Guid SessionId)> Tests { get; } = [];

    public Func<Guid, BabyMonitorEpisodeResponse?> EpisodeFor { get; set; } = _ => null;

    public Func<Guid, IReadOnlyCollection<string>> HealthFor { get; set; } = _ => [];

    public Func<Guid, Guid, Task<ApiOutcome<BabyMonitorStateResponse>>>? HeartbeatOverride { get; set; }

    public Func<Guid, Task<ApiOutcome<BabyMonitorSessionResponse>>>? StartOverride { get; set; }

    public Func<Guid, Guid, Task<ApiOutcomeKind>>? AcknowledgeOverride { get; set; }

    public Task? StartGate { get; set; }

    public Task? EndGate { get; set; }

    public event Action? Ended;

    public int HeartbeatCount
    {
        get
        {
            lock (sync)
            {
                return Heartbeats.Count;
            }
        }
    }

    public BabyMonitorStateResponse StateFor(Guid profileId) => new(
        profileId, clock.GetUtcNow(), clock.GetUtcNow(), EpisodeFor(profileId), HealthFor(profileId), [])
    {
        EvaluatorLastCommittedAtUtc = clock.GetUtcNow(),
    };

    public Guid SessionOf(Guid profileId)
    {
        lock (sync)
        {
            return sessionByProfile[profileId];
        }
    }

    public ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>> MineAnswer { get; set; } = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Ok([]);

    public int MineCalls { get; private set; }

    public Func<CancellationToken, Task<ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>>>? MineBehaviour { get; set; }

    public Task<ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>> GetMyProfilesAsync(CancellationToken cancellationToken)
    {
        MineCalls++;
        return MineBehaviour?.Invoke(cancellationToken) ?? Task.FromResult(MineAnswer);
    }

    public async Task<ApiOutcome<BabyMonitorSessionResponse>> StartSessionAsync(Guid profileId, string installationId, CancellationToken cancellationToken)
    {
        lock (sync)
        {
            Starts.Add((profileId, installationId));
        }

        if (StartGate is { } gate)
        {
            await gate.ConfigureAwait(false);
        }

        if (StartOverride is { } over)
        {
            return await over(profileId).ConfigureAwait(false);
        }

        var sessionId = Guid.NewGuid();
        lock (sync)
        {
            sessionByProfile[profileId] = sessionId;
        }

        return ApiOutcome<BabyMonitorSessionResponse>.Ok(new BabyMonitorSessionResponse(sessionId, 30, 90, StateFor(profileId)));
    }

    public async Task<ApiOutcome<BabyMonitorStateResponse>> HeartbeatAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken)
    {
        lock (sync)
        {
            Heartbeats.Add((profileId, sessionId));
        }

        if (HeartbeatOverride is { } over)
        {
            return await over(profileId, sessionId).ConfigureAwait(false);
        }

        return ApiOutcome<BabyMonitorStateResponse>.Ok(StateFor(profileId));
    }

    public async Task<ApiOutcomeKind> EndSessionAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken)
    {
        lock (sync)
        {
            Ends.Add((profileId, sessionId));
        }

        Ended?.Invoke();
        if (EndGate is { } gate)
        {
            await gate.ConfigureAwait(false);
        }

        return ApiOutcomeKind.Ok;
    }

    public Task<ApiOutcome<BabyMonitorStateResponse>> GetStateAsync(Guid profileId, CancellationToken cancellationToken)
        => Task.FromResult(ApiOutcome<BabyMonitorStateResponse>.Ok(StateFor(profileId)));

    public Task<ApiOutcomeKind> AcknowledgeAsync(Guid profileId, Guid episodeId, CancellationToken cancellationToken)
    {
        lock (sync)
        {
            Acknowledges.Add((profileId, episodeId));
        }

        return AcknowledgeOverride?.Invoke(profileId, episodeId) ?? Task.FromResult(ApiOutcomeKind.Ok);
    }

    public Task<ApiOutcomeKind> RequestTestAlertAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken)
    {
        lock (sync)
        {
            Tests.Add((profileId, sessionId));
        }

        return Task.FromResult(ApiOutcomeKind.Ok);
    }
}

internal sealed class RecordingBabyMonitorSessions : IBabyMonitorSessions
{
    public IReadOnlyList<MonitorSessionView> Snapshot { get; set; } = [];

    public event Action? Changed;

    public event Action<Guid>? ProfilesChanged;

    public List<(StopReason Reason, TimeSpan Budget)> StopAllCalls { get; } = [];

    public List<Guid?> OwnerCalls { get; } = [];

    public Func<Task>? StopAllBehaviour { get; set; }

    public Func<Task>? EnsureOwnerBehaviour { get; set; }

    public void RaiseChanged() => Changed?.Invoke();

    public void RaiseProfilesChanged(Guid profileId) => ProfilesChanged?.Invoke(profileId);

    public List<IReadOnlyList<Guid>> StartCalls { get; } = [];

    public List<Guid> StopCalls { get; } = [];

    public List<(Guid ProfileId, Guid? EpisodeId)> AcknowledgeCalls { get; } = [];

    public List<Guid> TestCalls { get; } = [];

    public int RefuseFromEnd { get; set; }

    public Task<IReadOnlyList<Guid>> StartAsync(IReadOnlyList<BabyMonitorMyProfileResponse> profiles, CancellationToken cancellationToken, IReadOnlyCollection<Guid>? existingProfileIds = null)
    {
        StartCalls.Add(profiles.Select(profile => profile.Id).ToList());
        return Task.FromResult<IReadOnlyList<Guid>>(profiles.Skip(Math.Max(0, profiles.Count - RefuseFromEnd)).Select(profile => profile.Id).ToList());
    }

    public Task StopAsync(Guid profileId)
    {
        StopCalls.Add(profileId);
        return Task.CompletedTask;
    }

    public Task StopAllAsync(StopReason reason, TimeSpan deleteBudget)
    {
        StopAllCalls.Add((reason, deleteBudget));
        return StopAllBehaviour?.Invoke() ?? Task.CompletedTask;
    }

    public Task AcknowledgeAsync(Guid profileId, Guid? episodeId)
    {
        AcknowledgeCalls.Add((profileId, episodeId));
        return Task.CompletedTask;
    }

    public Task SendTestAsync(Guid profileId)
    {
        TestCalls.Add(profileId);
        return Task.CompletedTask;
    }

    public Task HandleNotificationActionAsync(Guid profileId, int slot, BabyMonitorNotificationAction? action, Guid? episodeId) => Task.CompletedTask;

    public Task OnDeadManFiredAsync() => Task.CompletedTask;

    public Task OnBootCompletedAsync() => Task.CompletedTask;

    public Task OnPackageReplacedAsync() => Task.CompletedTask;

    public Task ReconcileOrphansAsync() => Task.CompletedTask;

    public Task EnsureOwnerAsync(Guid? userId)
    {
        OwnerCalls.Add(userId);
        return EnsureOwnerBehaviour?.Invoke() ?? Task.CompletedTask;
    }
}

internal sealed class FakeAlarmReadiness : IAlarmReadiness
{
    public AlarmReadinessFacts Facts { get; set; } = new(true, true, true, true, true, 5, 7, DndFilter.Off, null, true);

    public Exception? ReadThrows { get; set; }

    public List<ReadinessFix> Fixes { get; } = [];

    public Task<AlarmReadinessFacts> ReadAsync(CancellationToken cancellationToken)
        => ReadThrows is { } failure ? Task.FromException<AlarmReadinessFacts>(failure) : Task.FromResult(Facts);

    public Task ApplyFixAsync(ReadinessFix fix, CancellationToken cancellationToken)
    {
        Fixes.Add(fix);
        return Task.CompletedTask;
    }
}

internal sealed class FakeRoomStillSource : IRoomStillSource
{
    public Dictionary<Guid, byte[]> Pictures { get; } = [];

    public List<Guid> Requests { get; } = [];

    public Exception? Throws { get; set; }

    public Task<byte[]?> GetAsync(Guid cameraDeviceId, CancellationToken cancellationToken)
    {
        Requests.Add(cameraDeviceId);
        return Throws is { } failure
            ? Task.FromException<byte[]?>(failure)
            : Task.FromResult(Pictures.TryGetValue(cameraDeviceId, out var bytes) ? bytes : null);
    }
}

internal sealed class FakeAppVisibility : IAppVisibility
{
    public bool IsVisible { get; set; } = true;

    public event Action<bool>? VisibilityChanged;

    public void Set(bool visible)
    {
        IsVisible = visible;
        VisibilityChanged?.Invoke(visible);
    }
}

internal sealed class FakeBabyMonitorShortcut : IBabyMonitorShortcut
{
    public List<bool> Offers { get; } = [];

    public Task SetOfferedAsync(bool offered)
    {
        Offers.Add(offered);
        return Task.CompletedTask;
    }
}

internal sealed class FakeCameraStills : ICameraStills
{
    public int ClearCalls { get; private set; }

    public void Clear() => ClearCalls++;

    public void Forget(Guid cameraDeviceId)
    {
    }

    public Task<CameraStill?> GetAsync(Guid cameraDeviceId, bool refresh, CancellationToken cancellationToken) => Task.FromResult<CameraStill?>(null);
}

internal sealed class WatchedClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    private readonly object sync = new();
    private readonly List<TimeSpan> oneShots = [];
    private TaskCompletionSource created = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task WhenOneShotAsync(TimeSpan due)
    {
        while (true)
        {
            var next = Volatile.Read(ref created).Task;
            lock (sync)
            {
                if (oneShots.Contains(due))
                {
                    return;
                }
            }

            try
            {
                await next.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"No {due} timer was ever set.");
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        if (period == Timeout.InfiniteTimeSpan)
        {
            lock (sync)
            {
                oneShots.Add(dueTime);
            }

            Interlocked.Exchange(ref created, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }

        return timer;
    }
}

internal sealed class Signal
{
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Raise() => Interlocked.Exchange(ref changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public async Task UntilAsync(Func<bool> condition, string because = "the awaited condition")
    {
        while (true)
        {
            var next = Volatile.Read(ref changed).Task;
            if (condition())
            {
                return;
            }

            try
            {
                await next.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"Never happened: {because}");
            }
        }
    }
}

internal sealed class InlineSynchronizationContext : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state)
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            d(state);
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }

    public override void Send(SendOrPostCallback d, object? state) => Post(d, state);

    public override SynchronizationContext CreateCopy() => this;
}
