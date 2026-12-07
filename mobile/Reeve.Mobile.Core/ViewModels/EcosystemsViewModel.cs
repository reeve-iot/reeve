using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services.Ecosystems;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public enum EcosystemsPhase
{
    Reading,

    CodeReady,

    NotReadyYet,

    Blocked,
}

public enum EcosystemsAction
{
    CheckAgain,

    ShowCode,

    Close,
}

public partial class EcosystemsViewModel : ObservableObject
{
    public const string Headline = "Add Reeve to your other apps";

    public const string Intro =
        "Reeve can appear in Google Home, Apple Home and Alexa as a Matter bridge, so the things in your house show "
        + "up there too. Scan the code below with the app you want to add it to.";

    public const string ReadingText = "Checking with your home server…";

    public const string ShowCodeActionLabel = "Show the pairing code";

    public const string CheckAgainActionLabel = "Check again";

    public const string CloseActionLabel = "Close";

    public const string ManualCodeHeading = "Or type this code instead";

    public const string ManualCodeNote =
        "Every app that takes a scan also takes the code typed by hand. Use whichever is easier.";

    public const string DestinationsHeading = "Where do you want Reeve to appear?";

    public const string GoogleCardTitle = "Google Home";

    public const string GoogleCardBody =
        "In the Google Home app tap Add, choose Set up device, then Matter-enabled device, and scan the code. This "
        + "only works if you have a Google hub — a Nest speaker, display or Google TV — switched on in the same "
        + "house, because that hub is what talks to Reeve.";

    public const string AppleCardTitle = "Apple Home";

    public const string AppleCardBody =
        "In the Home app on an iPhone or iPad tap Add Accessory and scan the code. Apple will say the accessory is "
        + "not certified — choose Add Anyway.";

    public const string AlexaCardTitle = "Alexa";

    public const string AlexaCardBody =
        "In the Alexa app open Devices, tap the plus button, choose Add Device, then Other, and scan the code. Alexa "
        + "needs an Echo with a built-in hub — a fourth-generation Echo, an Echo Hub or an Echo Show 10 or newer — in "
        + "the same house.";

    public const string UncertifiedTitle = "You will be told Reeve is not certified";

    public const string UncertifiedFootnote =
        "Google's warning can be switched off for good by registering these same two numbers in a free Google Home "
        + "developer project, which takes about five minutes on a computer. Changing the numbers themselves is a very "
        + "different thing, and doing that makes every app you have already paired forget Reeve completely — which is "
        + "why they are left alone here.";

    public const string NoCodeYetTitle = "There is no pairing code open yet";

    public const string NoCodeYetDetail =
        "Nothing has been opened, or the last code has already lapsed. Open one when the app you want to add Reeve to "
        + "is ready to scan.";

    public const string ExpiredTitle = "That code has run out";

    public const string ExpiredDetail =
        "Pairing codes last a few minutes on purpose. Open a fresh one and scan it straight away.";

    public const string NoAnswerTitle = "Your home server has not answered yet";

    public const string NoAnswerDetail =
        "It has not reported whether a pairing code is available. That is normal for a minute or two after a restart.";

    public const string CodeMissingTitle = "A code is open, but it did not reach this phone";

    public const string CodeMissingDetail =
        "Your home server says pairing is open but sent nothing to show. Opening a fresh code is the quickest way out.";

    public const string NotSetUpTitle = "This is not switched on for your house yet";

    public const string NotSetUpDetail =
        "Somebody with admin access has to turn the bridge on in the Reeve web app on a computer, and pick which "
        + "bridge Reeve should present itself as. It cannot be done from a phone.";

    public const string NotAllowedTitle = "Your account cannot do this";

    public const string NotAllowedDetail =
        "Changing how Reeve appears in other apps is limited to accounts that manage integrations. Ask whoever set up "
        + "your house to do it, or to give you access.";

    public const string SignedOutTitle = "You have been signed out";

    public const string SignedOutDetail = "Sign in again and reopen this screen.";

    public const string UnreachableTitle = "Reeve could not reach your home server";

    public const string UnreachableDetail =
        "So there is no telling yet whether a pairing code is waiting. Nothing has been changed — try again when you "
        + "are back on your home network.";

    public const string OutcomeUnknownTitle = "We could not tell whether a code was opened";

    public const string OpenRefusedTitle = "A pairing code was not opened";

    public const string OpenRefusedDetail = "The request was not accepted. Check the current status or try again.";

    public const string OutcomeUnknownDetail =
        "Your home server did not finish answering, so a pairing code may or may not be waiting now. Check again to "
        + "find out.";

    private const string EnhancedWindowKind = "enhanced";

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly IEcosystemsApiClient apiClient;
    private readonly IAppNavigator navigator;

    private readonly TimeProvider clock;

    private readonly IMainThreadDispatcher? mainThread;

    private DateTimeOffset? enforcedExpiryUtc;

    private ITimer? countdownTicker;

    private int generation;

    public EcosystemsViewModel(
        IEcosystemsApiClient apiClient,
        IAppNavigator navigator,
        TimeProvider? timeProvider = null,
        IMainThreadDispatcher? mainThreadDispatcher = null)
    {
        this.apiClient = apiClient;
        this.navigator = navigator;
        clock = timeProvider ?? TimeProvider.System;
        mainThread = mainThreadDispatcher;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReading))]
    [NotifyPropertyChangedFor(nameof(HasCode))]
    [NotifyPropertyChangedFor(nameof(ShowsCause))]
    public partial EcosystemsPhase Phase { get; set; } = EcosystemsPhase.Reading;

    public bool IsReading => Phase == EcosystemsPhase.Reading;

    public bool HasCode => Phase == EcosystemsPhase.CodeReady;

    public bool ShowsCause => Phase is EcosystemsPhase.NotReadyYet or EcosystemsPhase.Blocked;

    [ObservableProperty]
    public partial string QrPayload { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ManualCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasManualCode { get; set; }

    [ObservableProperty]
    public partial bool ShowsCountdown { get; set; }

    [ObservableProperty]
    public partial string CountdownText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UncertifiedDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CauseTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CauseDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ActionLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial EcosystemsAction ActionKind { get; set; } = EcosystemsAction.CheckAgain;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct))]
    public partial bool IsBusy { get; set; }

    public bool CanAct => !IsBusy;

    [RelayCommand]
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }

        ResetToReading();

        var started = generation;

        IsBusy = true;
        try
        {
            var result = await apiClient.GetCommissioningStateAsync(cancellationToken);
            if (started != generation)
            {
                return;
            }

            Apply(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            ShowFailureIfCurrent(started, EcosystemsFailureReason.Unreachable);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ShowCodeAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }

        var started = generation;

        IsBusy = true;
        try
        {
            var result = await apiClient.OpenCommissioningWindowAsync(cancellationToken);
            if (started != generation)
            {
                return;
            }

            Apply(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
        {
            await WriteOutcomeHandler.TryHandleAsync(exception,
                message => ShowFailureIfCurrent(started, exception is WriteRefusedException
                    ? EcosystemsFailureReason.OpenRefused
                    : EcosystemsFailureReason.OutcomeUnknown),
                async () =>
                {
                    var result = await apiClient.GetCommissioningStateAsync(cancellationToken);
                    if (started == generation) Apply(result);
                });
        }
        catch (Exception)
        {
            ShowFailureIfCurrent(started, EcosystemsFailureReason.OutcomeUnknown);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public Task RunActionAsync(CancellationToken cancellationToken = default) => ActionKind switch
    {
        EcosystemsAction.ShowCode => ShowCodeAsync(cancellationToken),
        EcosystemsAction.Close => CloseAsync(),
        _ => InitializeAsync(cancellationToken),
    };

    [RelayCommand]
    public Task CloseAsync()
    {
        Deactivate();
        return navigator.GoBackAsync();
    }

    public void Deactivate() => ResetToReading();

    private void ResetToReading()
    {
        generation++;
        StopCountdown();
        ClearCode();
        ClearCause();
        Phase = EcosystemsPhase.Reading;
    }

    private void Apply(EcosystemsCommissioningResult result)
    {
        StopCountdown();

        switch (result.Outcome)
        {
            case EcosystemsCommissioningOutcome.WindowOpen:
            case EcosystemsCommissioningOutcome.WindowClosed:
                ApplyState(result.State!);
                return;

            case EcosystemsCommissioningOutcome.NoSnapshot:
                ShowCause(EcosystemsPhase.NotReadyYet, NoAnswerTitle, NoAnswerDetail, EcosystemsAction.CheckAgain, CheckAgainActionLabel);
                return;

            default:
                ApplyFailure(result.Reason);
                return;
        }
    }

    private void ApplyState(MatterBridgeCommissioningStateResponse state)
    {
        UncertifiedDetail = DescribeUncertified(state.VendorId, state.ProductId);

        var enhanced = string.Equals(state.WindowKind, EnhancedWindowKind, StringComparison.OrdinalIgnoreCase);
        var expiry = enhanced ? ParseUtc(state.WindowExpiresAtUtc) : null;
        var remaining = expiry is { } deadline ? deadline - clock.GetUtcNow() : (TimeSpan?)null;

        var open = state.WindowOpen && (remaining is null || remaining > TimeSpan.Zero);

        if (!open)
        {
            ClearCode();
            var lapsed = state.WindowOpen && remaining is not null;
            ShowCause(
                EcosystemsPhase.NotReadyYet,
                lapsed ? ExpiredTitle : NoCodeYetTitle,
                lapsed ? ExpiredDetail : NoCodeYetDetail,
                EcosystemsAction.ShowCode,
                ShowCodeActionLabel);
            return;
        }

        if (string.IsNullOrWhiteSpace(state.QrCodePayload))
        {
            ClearCode();
            ShowCause(EcosystemsPhase.NotReadyYet, CodeMissingTitle, CodeMissingDetail, EcosystemsAction.ShowCode, ShowCodeActionLabel);
            return;
        }

        QrPayload = state.QrCodePayload;
        ManualCode = state.ManualPairingCode ?? string.Empty;
        HasManualCode = !string.IsNullOrWhiteSpace(ManualCode);
        ClearCause();
        Phase = EcosystemsPhase.CodeReady;

        enforcedExpiryUtc = expiry;

        if (remaining is { } left)
        {
            CountdownText = DescribeRemaining(left);
            ShowsCountdown = true;
            countdownTicker = clock.CreateTimer(_ => PostTick(), null, TickInterval, TickInterval);
        }
        else
        {
            ShowsCountdown = false;
            CountdownText = string.Empty;
        }
    }

    private void ApplyFailure(EcosystemsFailureReason? reason)
    {
        var (title, detail, action, label) = DescribeFailure(reason);
        ShowCause(EcosystemsPhase.Blocked, title, detail, action, label);
    }

    private void ShowFailureIfCurrent(int started, EcosystemsFailureReason reason)
    {
        if (started == generation)
        {
            ApplyFailure(reason);
        }
    }

    public static (string Title, string Detail, EcosystemsAction Action, string ActionLabel) DescribeFailure(
        EcosystemsFailureReason? reason) => reason switch
        {
            EcosystemsFailureReason.BridgeNotConnected =>
                (NotSetUpTitle, NotSetUpDetail, EcosystemsAction.CheckAgain, CheckAgainActionLabel),
            EcosystemsFailureReason.NotPermitted =>
                (NotAllowedTitle, NotAllowedDetail, EcosystemsAction.Close, CloseActionLabel),
            EcosystemsFailureReason.SessionExpired =>
                (SignedOutTitle, SignedOutDetail, EcosystemsAction.Close, CloseActionLabel),

            EcosystemsFailureReason.Unreachable =>
                (UnreachableTitle, UnreachableDetail, EcosystemsAction.CheckAgain, CheckAgainActionLabel),

            EcosystemsFailureReason.OutcomeUnknown =>
                (OutcomeUnknownTitle, OutcomeUnknownDetail, EcosystemsAction.CheckAgain, CheckAgainActionLabel),

            EcosystemsFailureReason.OpenRefused =>
                (OpenRefusedTitle, OpenRefusedDetail, EcosystemsAction.CheckAgain, CheckAgainActionLabel),

            _ => (OutcomeUnknownTitle, OutcomeUnknownDetail, EcosystemsAction.CheckAgain, CheckAgainActionLabel),
        };

    private void ShowCause(EcosystemsPhase target, string title, string detail, EcosystemsAction action, string actionLabel)
    {
        StopCountdown();
        ClearCode();
        CauseTitle = title;
        CauseDetail = detail;
        ActionKind = action;
        ActionLabel = actionLabel;
        Phase = target;
    }

    private void ClearCause()
    {
        CauseTitle = string.Empty;
        CauseDetail = string.Empty;
        ActionLabel = string.Empty;
        ActionKind = EcosystemsAction.CheckAgain;
    }

    private void ClearCode()
    {
        QrPayload = string.Empty;
        ManualCode = string.Empty;
        HasManualCode = false;
        ShowsCountdown = false;
        CountdownText = string.Empty;
        enforcedExpiryUtc = null;
    }

    public static string DescribeUncertified(int vendorId, int productId) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "Reeve identifies itself with the test ids this home server is set to — vendor 0x{0:X4}, product 0x{1:X4} "
            + "— which are not registered with anyone. Apple will ask you to confirm with Add Anyway and Google will "
            + "show a warning; both then work normally.",
            vendorId,
            productId);

    public static string DescribeRemaining(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
        {
            return string.Empty;
        }

        var seconds = (int)remaining.TotalSeconds;
        if (seconds < 60)
        {
            var whole = Math.Max(1, seconds);
            return whole == 1 ? "Open for 1 more second" : $"Open for {whole} more seconds";
        }

        var minutes = seconds / 60;
        return minutes == 1 ? "Open for 1 more minute" : $"Open for {minutes} more minutes";
    }

    private static DateTimeOffset? ParseUtc(string? raw) =>
        DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;

    private void PostTick()
    {
        if (mainThread is null)
        {
            Tick();
            return;
        }

        mainThread.Post(Tick);
    }

    private void Tick()
    {
        if (enforcedExpiryUtc is not { } deadline)
        {
            return;
        }

        var remaining = deadline - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            StopCountdown();
            ShowCause(EcosystemsPhase.NotReadyYet, ExpiredTitle, ExpiredDetail, EcosystemsAction.ShowCode, ShowCodeActionLabel);
            return;
        }

        CountdownText = DescribeRemaining(remaining);
    }

    private void StopCountdown()
    {
        countdownTicker?.Dispose();
        countdownTicker = null;
    }
}
