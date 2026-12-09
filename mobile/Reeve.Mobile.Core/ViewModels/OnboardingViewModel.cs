using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Core.ViewModels;

public enum OnboardingWizardStep
{
    Choosing = 1,

    FindingIt = 2,

    SettingItUp = 3,

    WhereItLives = 4,
}

public enum OnboardingOutcomeKind
{
    None = 0,

    NotReachable,

    SetupFailed,

    CouldNotStart,

    CouldNotLoadOffers,

    WriteOutcomeUnknown,

    NotAllowed,

    StillFinishing,

    AddedWillAppear,

    StatusNotUnderstood,

    AddedNotFullyRead,
}

public sealed record OnboardingOutcome(
    OnboardingOutcomeKind Kind,
    string Title,
    string Cause,
    string ActionLabel,
    bool CanRetry);

public partial class OnboardingViewModel(
    IOnboardingApiClient apiClient,
    IOnboardingHandlerRegistry registry,
    IDialogService dialogService,
    IAppNavigator navigator,
    ISettingsService settingsService,
    Func<TimeSpan, CancellationToken, Task>? pollDelay = null,
    TimeProvider? timeProvider = null,
    IMainThreadDispatcher? mainThreadDispatcher = null) : ObservableObject
{
    private const string CloseButtonText = "Close";

    private const int MaxPollAttempts = 30;

    public const string UsualDurationText = "Usually 0:30";

    public const string DisclosureTitle = "What Reeve is doing right now";

    public const string TakingLongerNote =
        "It is taking a little longer than usual. That is normal for battery-powered devices — they only listen "
        + "for a few seconds at a time.";

    public const string StopReassuranceText =
        "Stopping closes the setup on your home server, so nothing is left half-finished.";

    public const string LeaveWhileSettingUpText =
        "You can close this — it will finish on its own and appear in your devices.";

    public const string GettingReadyText = "Getting ready…";

    public const string FinishingPreviousDeviceText = "Finishing the device you added a moment ago…";

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan TakingLongerThreshold = TimeSpan.FromSeconds(30);

    private readonly Func<TimeSpan, CancellationToken, Task> delayBetweenPolls =
        pollDelay ?? ((duration, token) => Task.Delay(duration, token));

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    private readonly IMainThreadDispatcher? mainThread = mainThreadDispatcher;

    private string? lastStartedKind;
    private DeviceOnboardingOfferDto? lastStartedOffer;

    private CancellationTokenSource? wizardCancellation;

    private DateTimeOffset? wizardStartedAtUtc;
    private ITimer? elapsedTicker;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsPreparing { get; set; }

    [ObservableProperty]
    public partial string PreparingDetail { get; set; } = GettingReadyText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    public partial bool IsCommissioning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepLabel))]
    [NotifyPropertyChangedFor(nameof(IsChoosing))]
    [NotifyPropertyChangedFor(nameof(IsFindingIt))]
    [NotifyPropertyChangedFor(nameof(IsSettingItUp))]
    [NotifyPropertyChangedFor(nameof(IsWhereItLives))]
    [NotifyPropertyChangedFor(nameof(ShowsClock))]
    [NotifyPropertyChangedFor(nameof(WaitingReassurance))]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    public partial OnboardingWizardStep Step { get; set; } = OnboardingWizardStep.Choosing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOutcome))]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    public partial OnboardingOutcome? Outcome { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ElapsedText))]
    [NotifyPropertyChangedFor(nameof(IsTakingLonger))]
    public partial TimeSpan Elapsed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisclosureDetail))]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    public partial DeviceOnboardingSessionState? SessionStatus { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    public partial bool IsCommitting { get; set; }

    [ObservableProperty]
    public partial string? CurrentSessionId { get; set; }

    [ObservableProperty]
    public partial Guid? CorrelatedDeviceId { get; set; }

    public bool CanStart => !IsCommissioning;

    public string StepLabel => Step switch
    {
        OnboardingWizardStep.FindingIt => "Step 2 of 4 · Finding it",
        OnboardingWizardStep.SettingItUp => "Step 3 of 4 · Setting it up",
        OnboardingWizardStep.WhereItLives => "Step 4 of 4 · Where it lives",
        _ => "Step 1 of 4 · Choosing",
    };

    public bool IsChoosing => Step == OnboardingWizardStep.Choosing;

    public bool IsFindingIt => Step == OnboardingWizardStep.FindingIt;

    public bool IsSettingItUp => Step == OnboardingWizardStep.SettingItUp;

    public bool IsWhereItLives => Step == OnboardingWizardStep.WhereItLives;

    public bool ShowsClock => Step is OnboardingWizardStep.FindingIt or OnboardingWizardStep.SettingItUp;

    public string ElapsedText => $"{(int)Elapsed.TotalMinutes}:{Elapsed.Seconds:00}";

    public bool IsTakingLonger => Elapsed >= TakingLongerThreshold;

    public string WaitingReassurance => Step switch
    {
        OnboardingWizardStep.FindingIt => StopReassuranceText,
        OnboardingWizardStep.SettingItUp => LeaveWhileSettingUpText,
        _ => string.Empty,
    };

    public string DisclosureDetail => SessionStatus switch
    {
        DeviceOnboardingSessionState.Pending => "Waiting for the device to answer.",
        DeviceOnboardingSessionState.Commissioning => "Your home server is finishing the setup and matching the device up.",
        DeviceOnboardingSessionState.Succeeded => "Done — the device is set up.",
        DeviceOnboardingSessionState.Failed => "Setup stopped before it finished.",
        DeviceOnboardingSessionState.Cancelled => "You stopped the setup.",
        DeviceOnboardingSessionState.Unknown => "Your home server reported a status this version of the app can't read.",
        _ => "Getting ready.",
    };

    public bool HasOutcome => Outcome is not null;

    public bool CanStop =>
        Step == OnboardingWizardStep.FindingIt
        && !HasOutcome
        && !IsCommitting
        && SessionStatus is null or DeviceOnboardingSessionState.Pending;

    public ObservableCollection<OnboardingOfferItem> Offers { get; } = [];

    [RelayCommand]
    public async Task LoadOffersAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy || IsCommissioning || HasOutcome || Step != OnboardingWizardStep.Choosing)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var offers = await apiClient.GetOffersAsync(cancellationToken);
            Offers.Clear();
            foreach (var item in BuildItems(offers))
            {
                Offers.Add(item);
            }
        }
        catch (ApiException ex) when (ex.StatusCode == 403)
        {
            Outcome = NotAllowedOutcome();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            Outcome = CouldNotLoadOffersOutcome();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public Task StartAsync(OnboardingOfferItem item, CancellationToken cancellationToken = default)
    {
        return item is null || !item.IsAvailable
            ? Task.CompletedTask
            : StartOfferAsync(item.Kind, item.Offer, cancellationToken);
    }

    [RelayCommand]
    public async Task StartDefaultAsync(string kind, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return;
        }

        var offer = await ResolveDefaultOfferAsync(kind, cancellationToken);
        if (offer is null)
        {
            return;
        }

        await StartOfferAsync(kind, offer, cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    public async Task StopAsync()
    {
        if (!CanStop)
        {
            return;
        }

        var sessionId = CurrentSessionId;
        var wizard = wizardCancellation;

        StopElapsedClock();
        await CancelWizardTokenAsync(wizard);

        Step = OnboardingWizardStep.Choosing;
        SessionStatus = null;

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            try
            {
                await apiClient.CancelAsync(sessionId, CancellationToken.None);
            }
            catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
            {
                await WriteOutcomeHandler.TryHandleAsync(exception,
                    message => _ = dialogService.DisplayAlertAsync("Notice", message, "OK"),
                    async () => { _ = await apiClient.GetOffersAsync(CancellationToken.None); });
            }
            catch (ApiException ex) when (ex.StatusCode is 409 or 404)
            {
            }
            catch (Exception)
            {
            }
        }
    }

    public async Task AbandonAsync()
    {
        if (CanStop)
        {
            await StopAsync();
        }
        else
        {
            await CancelWizardTokenAsync(wizardCancellation);
        }

        ResetWizard();
    }

    [RelayCommand]
    public async Task FinishAsync()
    {
        var deviceId = CorrelatedDeviceId;
        ResetWizard();

        await navigator.GoBackAsync();
        if (deviceId is { } id)
        {
            await navigator.GoToDeviceAsync(id);
        }
    }

    [RelayCommand]
    public async Task OutcomeActionAsync(CancellationToken cancellationToken = default)
    {
        var current = Outcome;
        if (current is null)
        {
            return;
        }

        if (current.Kind == OnboardingOutcomeKind.CouldNotLoadOffers)
        {
            Outcome = null;
            await LoadOffersAsync(cancellationToken);
            return;
        }

        if (current.CanRetry && lastStartedKind is { } kind && lastStartedOffer is { } offer)
        {
            Outcome = null;
            await StartOfferAsync(kind, offer, cancellationToken);
            return;
        }

        ResetWizard();
        await navigator.GoBackAsync();
    }

    private async Task StartOfferAsync(string kind, DeviceOnboardingOfferDto offer, CancellationToken cancellationToken)
    {
        if (IsCommissioning)
        {
            return;
        }

        var handler = registry.Resolve(kind);
        if (handler is null)
        {
            await dialogService.DisplayAlertAsync(
                "Update required",
                "Update the app to add this device type.",
                "OK");
            return;
        }

        lastStartedKind = kind;
        lastStartedOffer = offer;

        var wizard = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wizardCancellation = wizard;

        StopElapsedClock();
        Step = OnboardingWizardStep.Choosing;
        Elapsed = TimeSpan.Zero;

        Outcome = null;
        CorrelatedDeviceId = null;
        CurrentSessionId = null;
        SessionStatus = null;
        IsCommitting = false;
        IsCommissioning = true;
        PreparingDetail = GettingReadyText;

        try
        {
            IsPreparing = true;
            var sessionId = await handler.StartOnboardingAsync(
                offer, wizard.Token, new HandlerProgressRelay(this));
            if (string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            CurrentSessionId = sessionId;
            await PollUntilSettledAsync(sessionId, wizard.Token);
        }
        catch (OperationCanceledException) when (wizard.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
        {
            await WriteOutcomeHandler.TryHandleAsync(exception,
                message => Outcome = new OnboardingOutcome(OnboardingOutcomeKind.WriteOutcomeUnknown, "Setup status is unknown", message, CloseButtonText, CanRetry: false),
                async () =>
                {
                    var offers = await apiClient.GetOffersAsync(CancellationToken.None);
                    Offers.Clear();
                    foreach (var item in BuildItems(offers)) Offers.Add(item);
                });
        }
        catch (ApiException ex) when (ex.StatusCode == 403)
        {
            Outcome = NotAllowedOutcome();
        }
        catch (Exception)
        {
            Outcome = IsCommitting ? StillFinishingOutcome() : CouldNotStartOutcome();
        }
        finally
        {
            wizardCancellation = null;
            wizard.Dispose();
            IsCommissioning = false;
            IsCommitting = false;
            IsPreparing = false;
            PreparingDetail = GettingReadyText;
            StopElapsedClock();

            if (Step is OnboardingWizardStep.FindingIt or OnboardingWizardStep.SettingItUp && !HasOutcome)
            {
                Step = OnboardingWizardStep.Choosing;
            }
        }
    }

    private async Task PollUntilSettledAsync(string sessionId, CancellationToken cancellationToken)
    {
        IsCommissioning = true;
        try
        {
            for (var attempt = 0; attempt < MaxPollAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var session = await apiClient.GetSessionAsync(sessionId, cancellationToken);
                ApplySessionStatus(session.Status);
                RefreshElapsed();

                switch (session.Status)
                {
                    case DeviceOnboardingSessionState.Succeeded:
                        if (!string.IsNullOrEmpty(session.DeviceRef) && Guid.TryParse(session.DeviceRef, out var deviceId))
                        {
                            CorrelatedDeviceId = deviceId;
                            Step = OnboardingWizardStep.WhereItLives;
                        }
                        else
                        {
                            Outcome = AddedWillAppearOutcome();
                        }

                        return;

                    case DeviceOnboardingSessionState.Failed:
                        Outcome = DescribeFailure(session);
                        return;

                    case DeviceOnboardingSessionState.Cancelled:
                        Step = OnboardingWizardStep.Choosing;
                        return;

                    case DeviceOnboardingSessionState.Pending:
                    case DeviceOnboardingSessionState.Commissioning:
                        await delayBetweenPolls(PollInterval, cancellationToken);
                        break;

                    default:
                        Outcome = StatusNotUnderstoodOutcome();
                        return;
                }
            }

            Outcome = StillFinishingOutcome();
        }
        finally
        {
            IsCommissioning = false;
        }
    }

    private void OnHandlerProgress(OnboardingHandlerProgress progress)
    {
        switch (progress.Phase)
        {
            case OnboardingHandlerPhase.FinishingPreviousDevice:
                PreparingDetail = FinishingPreviousDeviceText;
                break;

            case OnboardingHandlerPhase.SessionCreated:
                CurrentSessionId = progress.SessionId;
                IsPreparing = false;
                Step = OnboardingWizardStep.FindingIt;
                EnsureElapsedClock();
                break;

            case OnboardingHandlerPhase.HandingOffToServer:
                CurrentSessionId = progress.SessionId;
                IsPreparing = false;
                IsCommitting = true;
                Step = OnboardingWizardStep.SettingItUp;

                EnsureElapsedClock();
                break;
        }
    }

    private void ApplySessionStatus(DeviceOnboardingSessionState status)
    {
        SessionStatus = status;
        Step = status switch
        {
            DeviceOnboardingSessionState.Pending when !IsCommitting => OnboardingWizardStep.FindingIt,
            DeviceOnboardingSessionState.Commissioning => OnboardingWizardStep.SettingItUp,
            _ => Step,
        };

        if (ShowsClock)
        {
            EnsureElapsedClock();
        }
    }

    private static OnboardingOutcome DescribeFailure(DeviceOnboardingSessionDto session)
    {
        if (NamesACommissionedNode(session.NodeId))
        {
            return AddedNotFullyReadOutcome();
        }

        if (IndicatesUnusableAddress(session.FailureReason))
        {
            return new OnboardingOutcome(
                OnboardingOutcomeKind.NotReachable,
                "Couldn't add this device",
                "This device was shared from another app, which gave Reeve an address that only works on your "
                + "phone's own network connection — so the hub had nothing to connect to. Add it again using the "
                + "device's setup code instead, and the hub will find it itself.",
                CloseButtonText,
                CanRetry: false);
        }

        if (IndicatesUnreachable(session.FailureReason))
        {
            return new OnboardingOutcome(
                OnboardingOutcomeKind.NotReachable,
                "Couldn't add this device",
                "Reeve set it up but then couldn't reach it over your network. Devices that join a Thread mesh "
                + "aren't supported yet — Wi-Fi only for now.",
                CloseButtonText,
                CanRetry: false);
        }

        return new OnboardingOutcome(
            OnboardingOutcomeKind.SetupFailed,
            "Couldn't add this device",
            "Setup didn't finish. The device may have stopped listening before it was done — put it back into "
            + "pairing mode and try once more.",
            "Try again",
            CanRetry: true);
    }

    private static OnboardingOutcome CouldNotStartOutcome() => new(
        OnboardingOutcomeKind.CouldNotStart,
        "Couldn't start setup",
        "Reeve couldn't reach your home server to begin. Check that you're on the same network and try again.",
        "Try again",
        CanRetry: true);

    private static OnboardingOutcome CouldNotLoadOffersOutcome() => new(
        OnboardingOutcomeKind.CouldNotLoadOffers,
        "Couldn't load your options",
        "Reeve couldn't reach your home server to see what you can add. Check that you're on the same network and "
        + "try again.",
        "Try again",
        CanRetry: true);

    private static OnboardingOutcome NotAllowedOutcome() => new(
        OnboardingOutcomeKind.NotAllowed,
        "You can't add devices",
        "Your account isn't set up to add devices. Ask whoever manages your home to do it, or open the web app.",
        CloseButtonText,
        CanRetry: false);

    private static OnboardingOutcome StillFinishingOutcome() => new(
        OnboardingOutcomeKind.StillFinishing,
        "Still finishing up",
        "Your home server is still setting this device up. You can close this — it will appear in your devices "
        + "when it's done.",
        CloseButtonText,
        CanRetry: false);

    private static OnboardingOutcome StatusNotUnderstoodOutcome() => new(
        OnboardingOutcomeKind.StatusNotUnderstood,
        "Can't read this setup's status",
        "Your home server is newer than this version of Reeve, so the app can't tell how this setup ended. Update the "
        + "app, then check your devices — the setup may already have finished.",
        CloseButtonText,
        CanRetry: false);

    private static OnboardingOutcome AddedNotFullyReadOutcome() => new(
        OnboardingOutcomeKind.AddedNotFullyRead,
        "Added, but not fully set up",
        "Your device joined your home — Reeve just didn't finish reading what it can do. Check your devices in a few "
        + "minutes. Don't put it back into pairing mode: that would add it a second time.",
        CloseButtonText,
        CanRetry: false);

    private static OnboardingOutcome AddedWillAppearOutcome() => new(
        OnboardingOutcomeKind.AddedWillAppear,
        "Added",
        "Your device was set up. It will appear in your devices shortly.",
        CloseButtonText,
        CanRetry: false);

    private static bool NamesACommissionedNode(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return false;
        }

        foreach (var c in nodeId.AsSpan().Trim())
        {
            if (c != '0')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IndicatesUnusableAddress(string? failureReason)
        => !string.IsNullOrWhiteSpace(failureReason)
            && failureReason.Contains("only valid on the network link", StringComparison.OrdinalIgnoreCase);

    private static bool IndicatesUnreachable(string? failureReason)
    {
        if (string.IsNullOrWhiteSpace(failureReason))
        {
            return false;
        }

        return failureReason.Contains("unreachable", StringComparison.OrdinalIgnoreCase)
            || failureReason.Contains("could not be reached", StringComparison.OrdinalIgnoreCase)
            || failureReason.Contains("couldn't be reached", StringComparison.OrdinalIgnoreCase)
            || failureReason.Contains("thread", StringComparison.OrdinalIgnoreCase);
    }

    private void ResetWizard()
    {
        StopElapsedClock();
        Step = OnboardingWizardStep.Choosing;
        Outcome = null;
        CorrelatedDeviceId = null;
        CurrentSessionId = null;
        SessionStatus = null;
        IsCommitting = false;
        IsPreparing = false;
        PreparingDetail = GettingReadyText;
        Elapsed = TimeSpan.Zero;
    }

    private sealed class HandlerProgressRelay(OnboardingViewModel owner) : IProgress<OnboardingHandlerProgress>
    {
        public void Report(OnboardingHandlerProgress value) => owner.OnHandlerProgress(value);
    }

    private static async Task CancelWizardTokenAsync(CancellationTokenSource? wizard)
    {
        if (wizard is null)
        {
            return;
        }

        try
        {
            await wizard.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void EnsureElapsedClock()
    {
        if (wizardStartedAtUtc is null)
        {
            StartElapsedClock();
        }
    }

    private void StartElapsedClock()
    {
        StopElapsedClock();
        wizardStartedAtUtc = clock.GetUtcNow();
        Elapsed = TimeSpan.Zero;
        elapsedTicker = clock.CreateTimer(_ => PostElapsedTick(), null, TickInterval, TickInterval);
    }

    private void StopElapsedClock()
    {
        elapsedTicker?.Dispose();
        elapsedTicker = null;

        wizardStartedAtUtc = null;
    }

    private void PostElapsedTick()
    {
        if (mainThread is null)
        {
            RefreshElapsed();
            return;
        }

        mainThread.Post(RefreshElapsed);
    }

    private void RefreshElapsed()
    {
        if (wizardStartedAtUtc is not { } startedAt)
        {
            return;
        }

        var measured = clock.GetUtcNow() - startedAt;
        Elapsed = measured < TimeSpan.Zero ? TimeSpan.Zero : measured;
    }

    private async Task<DeviceOnboardingOfferDto?> ResolveDefaultOfferAsync(string kind, CancellationToken cancellationToken)
    {
        var sameKind = Offers
            .Where(o => string.Equals(o.Kind, kind, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (sameKind.Count < 2)
        {
            return null;
        }

        var defaultInstance = await settingsService.GetDefaultOnboardingInstanceAsync(kind, cancellationToken);
        if (defaultInstance is Guid preferred)
        {
            var match = sameKind.FirstOrDefault(o => o.Offer.PluginInstanceId == preferred);
            if (match is not null)
            {
                return match.Offer;
            }
        }

        return null;
    }

    private static IEnumerable<OnboardingOfferItem> BuildItems(IReadOnlyList<DeviceOnboardingOfferDto> offers)
    {
        var collidingNames = offers
            .GroupBy(offer => offer.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var offer in offers)
        {
            var label = collidingNames.Contains(offer.DisplayName)
                ? $"Add {offer.DisplayName} ({offer.PluginInstanceId.ToString("N")[..8]})"
                : $"Add {offer.DisplayName}";
            yield return new OnboardingOfferItem(offer, label);
        }
    }
}

public sealed record OnboardingOfferItem(DeviceOnboardingOfferDto Offer, string Label)
{
    public string Kind => Offer.Kind;

    public bool IsAvailable => Offer.IsAvailable;

    public string? UnavailableReason => Offer.UnavailableReason;

    public bool IsUnavailable => !Offer.IsAvailable;

    public double RowOpacity => Offer.IsAvailable ? 1.0 : 0.55;
}
