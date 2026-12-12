using System.Text.Json;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services.Onboarding;

public sealed class MatterOnboardingHandler(
    IOnboardingApiClient apiClient,
    ICommissioningBoundary boundary,
    IThreadCredentialsBoundary threadCredentials,
    ISecureTokenStorage secureStorage,
    IDialogService dialogService,
    ISessionService sessionService,
    TimeProvider? timeProvider = null) : IOnboardingHandler
{
    private const string HoldKey = "reeve.onboarding.matter.pending";

    private const int MaxCompleteAttempts = 3;

    private const int MaxResumeAttempts = 3;

    private static readonly TimeSpan CompleteRetryBackoff = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ResumeAttemptInterval = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan HoldLifetime = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan SessionResolveTimeout = TimeSpan.FromSeconds(10);

    public const string DifferentNetworkTitle = "Different network";

    public const string DifferentNetworkMessage =
        "If this is a Thread device: this phone is set up to put new devices on a different Thread network than the one "
        + "Reeve uses, so Reeve may not be able to reach it afterwards. Wi-Fi devices are not affected.";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly IOnboardingApiClient apiClient = apiClient;
    private readonly ICommissioningBoundary boundary = boundary;
    private readonly IThreadCredentialsBoundary threadCredentials = threadCredentials;
    private readonly ISecureTokenStorage secureStorage = secureStorage;
    private readonly IDialogService dialogService = dialogService;
    private readonly ISessionService sessionService = sessionService;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    private readonly SemaphoreSlim slotGate = new(1, 1);

    public string Kind => "matter";

    public async Task<string?> StartOnboardingAsync(
        DeviceOnboardingOfferDto offer,
        CancellationToken ct = default,
        IProgress<OnboardingHandlerProgress>? progress = null)
    {
        await slotGate.WaitAsync(ct);
        try
        {
            return await StartOnboardingCoreAsync(offer, ct, progress);
        }
        finally
        {
            slotGate.Release();
        }
    }

    private async Task<string?> StartOnboardingCoreAsync(
        DeviceOnboardingOfferDto offer,
        CancellationToken ct,
        IProgress<OnboardingHandlerProgress>? progress)
    {
        await ResumePendingCoreAsync(ct, progress);

        if (!string.IsNullOrWhiteSpace(await secureStorage.GetAsync(HoldKey, ct)))
        {
            await dialogService.DisplayAlertAsync(
                "Finish the previous device",
                "A device you added earlier hasn't finished setting up yet. Please try again in a moment.",
                "OK");
            return null;
        }

        if (!await ConfirmPhoneNetworkAsync(offer, ct))
        {
            return null;
        }

        var session = await apiClient.InitiateAsync(new InitiateDeviceOnboardingRequest(offer.Kind, offer.PluginInstanceId), ct);

        progress?.Report(new OnboardingHandlerProgress(OnboardingHandlerPhase.SessionCreated, session.SessionId));

        var handoff = new HandoffState();
        try
        {
            return await RunPostInitiateAsync(session, offer, progress, handoff, ct);
        }
        catch (OperationCanceledException) when (handoff.HandedOff)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            await TryCancelSessionAsync(session.SessionId);
            throw;
        }
    }

    private async Task<bool> ConfirmPhoneNetworkAsync(DeviceOnboardingOfferDto offer, CancellationToken ct)
    {
        if (offer.Context?.Thread is not { } thread || string.IsNullOrWhiteSpace(thread.OperationalDatasetTlv))
        {
            return true;
        }

        ThreadPreferredMatch match;
        try
        {
            match = await threadCredentials.IsPreferredAsync(thread.OperationalDatasetTlv, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }

        return match != ThreadPreferredMatch.NotMatched
            || await dialogService.DisplayConfirmAsync(DifferentNetworkTitle, DifferentNetworkMessage, "Continue", "Stop");
    }

    private async Task<string?> RunPostInitiateAsync(
        DeviceOnboardingSessionDto session,
        DeviceOnboardingOfferDto offer,
        IProgress<OnboardingHandlerProgress>? progress,
        HandoffState handoff,
        CancellationToken ct)
    {
        if (offer.Context?.Thread is { } thread && !string.IsNullOrWhiteSpace(thread.BorderAgentId))
        {
            try
            {
                await threadCredentials.AddCredentialsAsync(thread.BorderAgentId, thread.OperationalDatasetTlv, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        CommissioningMetadata metadata;
        try
        {
            metadata = await boundary.CommissionAsync(ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await TryCancelSessionAsync(session.SessionId);
            return null;
        }
        catch (CommissioningUnavailableException ex)
        {
            await dialogService.DisplayAlertAsync("Can't add device", ex.Message, "OK");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await dialogService.DisplayAlertAsync("Commissioning failed", "Couldn't finish setup on the phone. Please try again.", "OK");
            return null;
        }

        progress?.Report(new OnboardingHandlerProgress(OnboardingHandlerPhase.HandingOffToServer, session.SessionId));
        handoff.HandedOff = true;

        var hold = new MatterOnboardingHold(
            session.SessionId,
            metadata.IpAddress,
            metadata.Port,
            metadata.Passcode,
            metadata.VendorId,
            metadata.ProductId,
            metadata.DeviceType,
            CurrentPrincipalId(),
            clock.GetUtcNow());
        try
        {
            await secureStorage.SetAsync(HoldKey, JsonSerializer.Serialize(hold, SerializerOptions), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        DeviceOnboardingSessionDto relayed;
        try
        {
            relayed = await CompleteWithRetryAsync(hold, MaxCompleteAttempts, CancellationToken.None);
        }
        catch (ApiException ex) when (IsDeadHoldCompleteFailure(ex.StatusCode))
        {
            await TryReleaseHoldAsync();
            throw;
        }

        if (!IsSettled(relayed))
        {
            await CountKeptAttemptAsync(hold, CancellationToken.None);
            return session.SessionId;
        }

        await secureStorage.RemoveAsync(HoldKey, CancellationToken.None);

        return session.SessionId;
    }

    private sealed class HandoffState
    {
        public bool HandedOff { get; set; }
    }

    private static bool IsSettled(DeviceOnboardingSessionDto session) => session.Status switch
    {
        DeviceOnboardingSessionState.Commissioning => !string.IsNullOrEmpty(session.NodeId),
        DeviceOnboardingSessionState.Failed => !IsRetryable(session),
        _ => true,
    };

    private static bool IsRetryable(DeviceOnboardingSessionDto session) =>
        session.Status == DeviceOnboardingSessionState.Failed
        && session.FailureKind == DeviceOnboardingFailureReasonKind.Retryable;

    public async Task ResumePendingAsync(CancellationToken ct = default)
    {
        if (!await slotGate.WaitAsync(0, ct))
        {
            return;
        }

        try
        {
            await ResumePendingCoreAsync(ct);
        }
        finally
        {
            slotGate.Release();
        }
    }

    private async Task<MatterOnboardingHold?> ReadHoldAsync(CancellationToken ct)
    {
        var json = await secureStorage.GetAsync(HoldKey, ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        MatterOnboardingHold? hold;
        try
        {
            hold = JsonSerializer.Deserialize<MatterOnboardingHold>(json, SerializerOptions);
        }
        catch (JsonException)
        {
            await secureStorage.RemoveAsync(HoldKey, ct);
            return null;
        }

        if (hold is null || string.IsNullOrWhiteSpace(hold.SessionId))
        {
            await secureStorage.RemoveAsync(HoldKey, ct);
            return null;
        }

        return hold;
    }

    private static bool BelongsToAnotherPrincipal(MatterOnboardingHold hold, string? principalId) =>
        hold.OwnerPrincipalId is { Length: > 0 } owner
        && principalId is { Length: > 0 } livePrincipal
        && !string.Equals(owner, livePrincipal, StringComparison.Ordinal);

    private async Task ResumePendingCoreAsync(CancellationToken ct, IProgress<OnboardingHandlerProgress>? progress = null)
    {
        var hold = await ReadHoldAsync(ct);
        if (hold is null)
        {
            return;
        }

        if (hold.CreatedAtUtc is null)
        {
            hold = hold with { CreatedAtUtc = clock.GetUtcNow() };
            await TrySaveHoldAsync(hold, ct);
        }

        if (IsExpired(hold) || hold.Attempts >= MaxResumeAttempts)
        {
            await secureStorage.RemoveAsync(HoldKey, ct);
            return;
        }

        if (hold.LastAttemptAtUtc is { } lastAttempt && clock.GetUtcNow() - lastAttempt < ResumeAttemptInterval)
        {
            return;
        }

        if (!await sessionService.ResolveAsync(SessionResolveTimeout, ct))
        {
            return;
        }

        var principalId = CurrentPrincipalId();

        if (BelongsToAnotherPrincipal(hold, principalId))
        {
            await secureStorage.RemoveAsync(HoldKey, ct);
            return;
        }

        if (SignedInPrincipalCannotOnboard())
        {
            return;
        }

        progress?.Report(new OnboardingHandlerProgress(OnboardingHandlerPhase.FinishingPreviousDevice, hold.SessionId));

        DeviceOnboardingSessionDto relayed;
        try
        {
            relayed = await CompleteWithRetryAsync(hold, maxAttempts: 1, CancellationToken.None);
        }
        catch (ApiException ex) when (IsUnrecoverableCompleteFailure(ex.StatusCode))
        {
            await secureStorage.RemoveAsync(HoldKey, CancellationToken.None);
            return;
        }
        catch (ApiException ex) when (ex.StatusCode == 403 && principalId is not null)
        {
            await secureStorage.RemoveAsync(HoldKey, CancellationToken.None);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await CountKeptAttemptAsync(hold, CancellationToken.None);
            return;
        }

        if (!IsSettled(relayed))
        {
            await CountKeptAttemptAsync(hold, CancellationToken.None);
            return;
        }

        await secureStorage.RemoveAsync(HoldKey, CancellationToken.None);
    }

    private async Task TryCancelSessionAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        try
        {
            await apiClient.CancelAsync(sessionId, CancellationToken.None);
        }
        catch (Exception)
        {
        }
    }

    private async Task TryReleaseHoldAsync()
    {
        try
        {
            await secureStorage.RemoveAsync(HoldKey, CancellationToken.None);
        }
        catch (Exception)
        {
        }
    }

    private static bool IsUnrecoverableCompleteFailure(int statusCode) =>
        statusCode is 400 or 404 or 405 or 409 or 410 or 422;

    private static bool IsDeadHoldCompleteFailure(int statusCode) =>
        IsUnrecoverableCompleteFailure(statusCode) || statusCode == 403;

    private string? CurrentPrincipalId()
    {
        var id = sessionService.CurrentUser?.Id;
        return id is { } value && value != Guid.Empty ? value.ToString() : null;
    }

    private bool SignedInPrincipalCannotOnboard()
    {
        var permissions = sessionService.CurrentUser?.Permissions;
        return permissions is { Count: > 0 }
            && !permissions.Contains(MobilePermissions.DevicesOnboard, StringComparer.Ordinal);
    }

    private bool IsExpired(MatterOnboardingHold hold) =>
        hold.CreatedAtUtc is { } createdAt && clock.GetUtcNow() - createdAt >= HoldLifetime;

    private Task CountKeptAttemptAsync(MatterOnboardingHold hold, CancellationToken ct) =>
        TrySaveHoldAsync(
            hold with
            {
                Attempts = hold.Attempts + 1,
                CreatedAtUtc = hold.CreatedAtUtc ?? clock.GetUtcNow(),
                LastAttemptAtUtc = clock.GetUtcNow(),
            },
            ct);

    private async Task TrySaveHoldAsync(MatterOnboardingHold hold, CancellationToken ct)
    {
        try
        {
            await secureStorage.SetAsync(HoldKey, JsonSerializer.Serialize(hold, SerializerOptions), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    private async Task<DeviceOnboardingSessionDto> CompleteWithRetryAsync(MatterOnboardingHold hold, int maxAttempts, CancellationToken ct)
    {
        var request = new CompleteDeviceOnboardingRequest(
            hold.SessionId,
            new DeviceOnboardingNetworkLocationDto(hold.IpAddress, hold.Port),
            hold.Passcode,
            new DeviceOnboardingDeviceDescriptorDto(hold.VendorId, hold.ProductId, hold.DeviceType));

        var session = await apiClient.CompleteAsync(request, ct);
        var attempts = 1;

        while (IsRetryable(session) && attempts < maxAttempts)
        {
            await Task.Delay(CompleteRetryBackoff * attempts, clock, ct);
            session = await apiClient.CompleteAsync(request, ct);
            attempts++;
        }

        return session;
    }

    private sealed record MatterOnboardingHold(
        string SessionId,
        string IpAddress,
        int Port,
        string Passcode,
        int VendorId,
        int ProductId,
        int DeviceType,
        string? OwnerPrincipalId = null,
        DateTimeOffset? CreatedAtUtc = null,
        int Attempts = 0,
        DateTimeOffset? LastAttemptAtUtc = null);
}
