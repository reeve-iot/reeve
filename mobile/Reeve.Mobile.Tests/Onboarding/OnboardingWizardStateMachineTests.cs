using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class OnboardingWizardStateMachineTests
{
    private readonly FakeOnboardingApiClient _apiClient = new();
    private readonly FakeDialogService _dialogService = new();
    private readonly RecordingNavigator _navigator = new();
    private readonly FakeSettingsService _settingsService = new();
    private readonly WizardClock _clock = new();

    private Action? _atPollWait;

    private static DeviceOnboardingOfferDto Offer(string kind = "k", string displayName = "Device")
        => new(kind, Guid.NewGuid(), displayName, new DeviceOnboardingContextDto());

    private static DeviceOnboardingSessionDto Session(
        DeviceOnboardingSessionState status,
        string? deviceRef = null,
        DeviceOnboardingFailureReasonKind failureKind = DeviceOnboardingFailureReasonKind.None,
        string? failureReason = null,
        string? nodeId = "node-1")
        => new(
            "sess-1",
            "k",
            Guid.NewGuid(),
            status,
            status == DeviceOnboardingSessionState.Commissioning ? nodeId : null,
            failureKind,
            failureReason,
            deviceRef);

    private OnboardingViewModel CreateViewModel(params IOnboardingHandler[] handlers)
        => new(
            _apiClient,
            new OnboardingHandlerRegistry(handlers),
            _dialogService,
            _navigator,
            _settingsService,
            (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                _atPollWait?.Invoke();
                return Task.CompletedTask;
            },
            _clock);

    private static DeviceOnboardingOfferDto UnavailableOffer(string kind, string displayName, string reason)
        => new(kind, Guid.NewGuid(), displayName, new DeviceOnboardingContextDto())
        {
            IsAvailable = false,
            UnavailableReason = reason,
        };

    [Fact]
    public async Task AnUnavailableOffer_IsStillListed_SoTheAbsenceIsNeverSilent()
    {
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(
        [
            UnavailableOffer("matter", "Matter", "This integration did not respond in time."),
            Offer("zwave", "Z-Wave"),
        ]);
        var vm = CreateViewModel();

        await vm.LoadOffersAsync();

        vm.Offers.Should().HaveCount(2, "dropping the entry is exactly what made the tile disappear");
        var matter = vm.Offers.Should().ContainSingle(o => o.Kind == "matter").Subject;
        matter.IsAvailable.Should().BeFalse();
        matter.UnavailableReason.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task TappingAnUnavailableOffer_DoesNotStartASession()
    {
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(
            [UnavailableOffer("matter", "Matter", "busy")]);
        var vm = CreateViewModel();
        await vm.LoadOffersAsync();

        await vm.StartAsync(vm.Offers.Single());

        _apiClient.InitiateCallCount.Should().Be(0,
            "its context is empty — starting would burn the operator's time on a session that cannot succeed");
        vm.Step.Should().Be(OnboardingWizardStep.Choosing, "the wizard must stay where it was");
        vm.HasOutcome.Should().BeFalse("a refused tap is not a terminal failure — the list stays usable");
    }

    [Fact]
    public async Task TheDisabledRowsBindings_AreComputedInTheViewModel_NotAXamlConverter()
    {
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(
        [
            UnavailableOffer("matter", "Matter", "busy"),
            Offer("zwave", "Z-Wave"),
        ]);
        var vm = CreateViewModel();
        await vm.LoadOffersAsync();

        var down = vm.Offers.Single(o => o.Kind == "matter");
        var up = vm.Offers.Single(o => o.Kind == "zwave");

        down.IsUnavailable.Should().BeTrue();
        down.RowOpacity.Should().BeLessThan(up.RowOpacity, "the unavailable row must read as dimmed");
        up.IsUnavailable.Should().BeFalse();
        up.RowOpacity.Should().Be(1.0, "an ordinary row must not be dimmed at all");
    }

    [Fact]
    public async Task AnAvailableOffer_IsUnaffected()
    {
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([Offer("zwave", "Z-Wave")]);
        var vm = CreateViewModel();

        await vm.LoadOffersAsync();

        vm.Offers.Single().IsAvailable.Should().BeTrue();
        vm.Offers.Single().UnavailableReason.Should().BeNull();
    }

    private async Task<OnboardingViewModel> LoadedAsync(IOnboardingHandler handler, params DeviceOnboardingOfferDto[] offers)
    {
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(offers);
        var vm = CreateViewModel(handler);
        await vm.LoadOffersAsync();
        return vm;
    }

    [Fact]
    public void FreshViewModel_StartsOnStepOne()
    {
        var vm = CreateViewModel();

        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
        vm.StepLabel.Should().Be("Step 1 of 4 · Choosing");
        vm.IsChoosing.Should().BeTrue();
        vm.ShowsClock.Should().BeFalse("the count-up belongs to the two waiting steps");
        vm.HasOutcome.Should().BeFalse();
        vm.CanStop.Should().BeFalse("there is nothing to stop before the flow starts");
    }

    [Fact]
    public async Task Polling_DerivesTheStepFromTheRealSessionStatus()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var steps = new List<OnboardingWizardStep>();
        var call = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            call++;
            var status = call switch
            {
                1 => DeviceOnboardingSessionState.Pending,
                2 => DeviceOnboardingSessionState.Commissioning,
                _ => DeviceOnboardingSessionState.Succeeded,
            };

            return Task.FromResult(Session(
                status,
                deviceRef: status == DeviceOnboardingSessionState.Succeeded ? Guid.NewGuid().ToString() : null));
        };

        var vm = await LoadedAsync(handler, Offer());
        _atPollWait = () => steps.Add(vm.Step);

        await vm.StartAsync(vm.Offers.Single());

        steps.Should().Equal(
            [OnboardingWizardStep.FindingIt, OnboardingWizardStep.SettingItUp],
            "a still-pending session is the phone's story (step 2); commissioning is the server's (step 3)");
        vm.Step.Should().Be(OnboardingWizardStep.WhereItLives);
    }

    [Fact]
    public async Task StepThree_LabelAndSpineFollowTheCommissioningSession()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var call = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            call++;
            return Task.FromResult(call < 2
                ? Session(DeviceOnboardingSessionState.Commissioning)
                : Session(DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));
        };

        var vm = await LoadedAsync(handler, Offer());
        var labelDuringCommissioning = string.Empty;
        _atPollWait = () =>
        {
            if (vm.Step == OnboardingWizardStep.SettingItUp)
            {
                labelDuringCommissioning = vm.StepLabel;
            }
        };

        await vm.StartAsync(vm.Offers.Single());

        labelDuringCommissioning.Should().Be("Step 3 of 4 · Setting it up");
    }

    [Fact]
    public async Task Stop_IsOfferedInStepTwoOnly_NeverInStepThree()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var canStopWhilePending = (bool?)null;
        var canStopWhileCommissioning = (bool?)null;
        var call = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            call++;
            var status = call switch
            {
                1 => DeviceOnboardingSessionState.Pending,
                2 => DeviceOnboardingSessionState.Commissioning,
                _ => DeviceOnboardingSessionState.Succeeded,
            };

            return Task.FromResult(Session(
                status,
                deviceRef: status == DeviceOnboardingSessionState.Succeeded ? Guid.NewGuid().ToString() : null));
        };

        var vm = await LoadedAsync(handler, Offer());
        _atPollWait = () =>
        {
            if (vm.SessionStatus == DeviceOnboardingSessionState.Pending)
            {
                canStopWhilePending = vm.CanStop && vm.StopCommand.CanExecute(null);
            }
            else if (vm.SessionStatus == DeviceOnboardingSessionState.Commissioning)
            {
                canStopWhileCommissioning = vm.CanStop || vm.StopCommand.CanExecute(null);
            }
        };

        await vm.StartAsync(vm.Offers.Single());

        canStopWhilePending.Should().BeTrue("step 2 is the one step where nothing is committed anywhere");
        canStopWhileCommissioning.Should().BeFalse(
            "step 3's device has already joined the fabric — a stop there could not undo it, and the backend " +
            "deliberately refuses a cancel from that state");
        vm.StopCommand.CanExecute(null).Should().BeFalse("the command's own CanExecute must agree with CanStop");
    }

    [Fact]
    public async Task Stop_DuringAPendingPoll_CancelsTheServerSession_AndExitsSilently()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.SessionHandler = (_, _) => Task.FromResult(Session(DeviceOnboardingSessionState.Pending));

        var vm = await LoadedAsync(handler, Offer());
        var stopped = false;
        _atPollWait = () =>
        {
            if (stopped)
            {
                return;
            }

            stopped = true;
            vm.Step.Should().Be(OnboardingWizardStep.FindingIt);
            vm.StopAsync().GetAwaiter().GetResult();
        };

        await vm.StartAsync(vm.Offers.Single());

        _apiClient.CancelledSessionIds.Should().ContainSingle().Which.Should().Be("sess-1");
        _dialogService.Alerts.Should().BeEmpty("a user-initiated stop is silent");
        vm.HasOutcome.Should().BeFalse("a stop is not a failure and must not produce a failure body");
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
        _navigator.LastRoute.Should().BeNull();
    }

    [Fact]
    public async Task CancelledSession_IsTerminalAndSilent_NotSwallowedByTheDefaultKeepWaitingBranch()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var polls = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            polls++;
            return Task.FromResult(Session(DeviceOnboardingSessionState.Cancelled));
        };

        var vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());

        polls.Should().Be(1, "Cancelled is TERMINAL — it must not fall into the keep-waiting default and burn the bound");
        _dialogService.Alerts.Should().BeEmpty("a cancel the user asked for exits silently");
        vm.HasOutcome.Should().BeFalse();
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
        vm.IsCommissioning.Should().BeFalse();
        _navigator.LastRoute.Should().BeNull();
    }

    [Fact]
    public async Task Stop_WhileTheCommissionerIsRunning_AbandonsTheLocalCommission_Silently()
    {
        OnboardingViewModel? vm = null;
        var tokenWasCancelled = false;
        FakeOnboardingHandler? handler = null;
        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = async (_, ct) =>
            {
                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
                await vm!.StopAsync();
                tokenWasCancelled = ct.IsCancellationRequested;
                ct.ThrowIfCancellationRequested();
                return "sess-1";
            },
        };

        vm = await LoadedAsync(handler, Offer());
        var act = async () => await vm.StartAsync(vm.Offers.Single());

        await act.Should().NotThrowAsync();
        tokenWasCancelled.Should().BeTrue("Stop must fire the wizard's own token so the local commission is abandoned");
        _apiClient.CancelledSessionIds.Should().ContainSingle().Which.Should().Be(
            "sess-1",
            "the stop must GENUINELY abort the backend session. The handler publishes the id as soon as initiate "
            + "returns precisely so this branch is reachable while the row is still pending");
        _dialogService.Alerts.Should().BeEmpty();
        vm.HasOutcome.Should().BeFalse();
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
    }

    [Fact]
    public async Task Stop_DisappearsTheMomentTheHandlerHandsOffToTheServer_NotWhenThePollFinallyRuns()
    {
        OnboardingViewModel? vm = null;
        FakeOnboardingHandler? handler = null;
        var canStopWhilePending = (bool?)null;
        var canStopWhileHandingOff = (bool?)null;
        var stepWhileHandingOff = (OnboardingWizardStep?)null;
        var reassuranceWhileHandingOff = string.Empty;
        string? sessionIdWhilePending = null;

        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = (_, _) =>
            {
                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
                canStopWhilePending = vm!.CanStop && vm.StopCommand.CanExecute(null);
                sessionIdWhilePending = vm.CurrentSessionId;

                handler.Report(OnboardingHandlerPhase.HandingOffToServer, "sess-1");
                canStopWhileHandingOff = vm.CanStop || vm.StopCommand.CanExecute(null);
                stepWhileHandingOff = vm.Step;
                reassuranceWhileHandingOff = vm.WaitingReassurance;

                return Task.FromResult<string?>("sess-1");
            },
        };

        _apiClient.SessionHandler = (_, _) =>
            Task.FromResult(Session(DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));

        vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());

        canStopWhilePending.Should().BeTrue(
            "while the session is still pending the stop is true AND the backend accepts it");
        sessionIdWhilePending.Should().Be(
            "sess-1", "the id must be the wizard's while the row is still cancellable, not on return");
        canStopWhileHandingOff.Should().BeFalse(
            "once the phone hands off, the device is joining the fabric and the backend refuses a cancel — a Stop "
            + "rendered there would be an affordance lie");
        stepWhileHandingOff.Should().Be(
            OnboardingWizardStep.SettingItUp, "the hand-off IS step 3's definition: the server is now doing the work");
        reassuranceWhileHandingOff.Should().Be(
            OnboardingViewModel.LeaveWhileSettingUpText,
            "the step-2 promise that nothing is left half-finished is false once the device has joined");
    }

    [Fact]
    public async Task Stop_StaysGoneAfterTheHandoff_EvenIfAPollStillReadsPending()
    {
        OnboardingViewModel? vm = null;
        FakeOnboardingHandler? handler = null;
        var canStopAtPendingPoll = (bool?)null;
        var stepAtPendingPoll = (OnboardingWizardStep?)null;
        var labelAtPendingPoll = string.Empty;
        var reassuranceAtPendingPoll = string.Empty;
        var isFindingItAtPendingPoll = (bool?)null;
        var call = 0;

        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = (_, _) =>
            {
                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
                handler.Report(OnboardingHandlerPhase.HandingOffToServer, "sess-1");
                return Task.FromResult<string?>("sess-1");
            },
        };

        _apiClient.SessionHandler = (_, _) =>
        {
            call++;
            return Task.FromResult(call == 1
                ? Session(DeviceOnboardingSessionState.Pending)
                : Session(DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));
        };

        vm = await LoadedAsync(handler, Offer());
        _atPollWait = () =>
        {
            if (vm!.SessionStatus == DeviceOnboardingSessionState.Pending)
            {
                canStopAtPendingPoll = vm.CanStop || vm.StopCommand.CanExecute(null);
                stepAtPendingPoll = vm.Step;
                labelAtPendingPoll = vm.StepLabel;
                reassuranceAtPendingPoll = vm.WaitingReassurance;
                isFindingItAtPendingPoll = vm.IsFindingIt;
            }
        };

        await vm.StartAsync(vm.Offers.Single());

        canStopAtPendingPoll.Should().BeFalse(
            "IsCommitting is a latch, not a step: once the handler has handed off, no later poll may re-offer a stop");
        stepAtPendingPoll.Should().Be(
            OnboardingWizardStep.SettingItUp,
            "the latch pins the STEP too: the spine must never animate backwards across the hand-off, because the "
            + "hand-off is not reversible");
        labelAtPendingPoll.Should().Be("Step 3 of 4 · Setting it up");
        reassuranceAtPendingPoll.Should().Be(
            OnboardingViewModel.LeaveWhileSettingUpText,
            "step 2's 'nothing is left half-finished' is FALSE here, and rendering it with no stop "
            + "beneath it is a promise about a control that is not on screen");
        isFindingItAtPendingPoll.Should().BeFalse(
            "and the step-2 body must stay collapsed: it tells the user to hold the button until the light blinks, "
            + "which is wrong GUIDANCE — not merely stale copy — for a device that has already joined the fabric");
    }

    [Fact]
    public async Task Start_WhileTheHandlerSettlesAPreviousDevicesHold_StaysOnStepOne_AndNamesTheWait()
    {
        OnboardingViewModel? vm = null;
        FakeOnboardingHandler? handler = null;
        var stepDuringFlush = (OnboardingWizardStep?)null;
        var canStopDuringFlush = (bool?)null;
        var showsClockDuringFlush = (bool?)null;
        var elapsedDuringFlush = "unset";
        var reassuranceDuringFlush = "unset";
        var preparingDuringFlush = (bool?)null;
        var detailDuringFlush = "unset";
        var detailBeforeTheFlushWasNamed = "unset";

        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = (_, _) =>
            {
                detailBeforeTheFlushWasNamed = vm!.PreparingDetail;

                handler!.Report(OnboardingHandlerPhase.FinishingPreviousDevice, "sess-previous");

                stepDuringFlush = vm.Step;
                canStopDuringFlush = vm.CanStop || vm.StopCommand.CanExecute(null);
                showsClockDuringFlush = vm.ShowsClock;
                elapsedDuringFlush = vm.ElapsedText;
                reassuranceDuringFlush = vm.WaitingReassurance;
                preparingDuringFlush = vm.IsPreparing;
                detailDuringFlush = vm.PreparingDetail;

                handler.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
                return Task.FromResult<string?>("sess-1");
            },
        };

        _apiClient.SessionHandler = (_, _) =>
            Task.FromResult(Session(DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));

        vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());

        stepDuringFlush.Should().Be(
            OnboardingWizardStep.Choosing,
            "the previous device's complete is not this device's search — the spine may not say 'Finding it' yet");
        canStopDuringFlush.Should().BeFalse(
            "there is no session for this attempt to stop, and tapping Stop would abort the PREVIOUS device's "
            + "commission while cancelling nothing");
        showsClockDuringFlush.Should().BeFalse("the count-up must measure this attempt's wait, not another's");
        elapsedDuringFlush.Should().Be("0:00");
        reassuranceDuringFlush.Should().NotBe(
            OnboardingViewModel.StopReassuranceText,
            "'nothing is left half-finished' is false while a previous device's setup is mid-flight");

        detailBeforeTheFlushWasNamed.Should().Be(
            OnboardingViewModel.GettingReadyText,
            "before the handler says which case this is, step 1 says the only thing that is true in every case");
        preparingDuringFlush.Should().BeTrue(
            "step 1 is the only step allowed to promise nothing at all, which is why the preparation wait belongs "
            + "here — one sentence, no clock, no stop, no instruction to hold a button");
        detailDuringFlush.Should().Be(
            OnboardingViewModel.FinishingPreviousDeviceText,
            "…and the sentence NAMES the wait once the handler has said what it is. Only the handler knows, which "
            + "is why FinishingPreviousDevice exists on the phase channel at all");

        vm.Step.Should().Be(OnboardingWizardStep.WhereItLives, "and the flow the flush precedes still runs normally");
        vm.IsPreparing.Should().BeFalse("the preparation span ends at the first phase report, and again on unwind");
        vm.PreparingDetail.Should().Be(
            OnboardingViewModel.GettingReadyText, "a finished wizard must not hold the previous wait's sentence");
    }

    [Fact]
    public async Task Stop_WhenTheCancelCallItselfFails_StillStopsLocally_AndStaysSilent()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.CancelHandler = (_, _) => throw new HttpRequestException("network is unreachable");
        _apiClient.SessionHandler = (_, _) => Task.FromResult(Session(DeviceOnboardingSessionState.Pending));

        var vm = await LoadedAsync(handler, Offer());
        var stopped = false;
        Exception? thrown = null;
        _atPollWait = () =>
        {
            if (stopped)
            {
                return;
            }

            stopped = true;
            try
            {
                vm.StopAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
        };

        await vm.StartAsync(vm.Offers.Single());

        thrown.Should().BeNull("a failed best-effort cancel must not surface as a failure of the stop");
        _apiClient.CancelledSessionIds.Should().ContainSingle("the endpoint was still attempted");
        _dialogService.Alerts.Should().BeEmpty("the wizard forbids a dialog, and a failed cancel is not a wizard outcome");
        vm.HasOutcome.Should().BeFalse();
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
    }

    [Fact]
    public async Task Leaving_DuringStepTwo_CancelsTheServerSession_ExactlyAsStopDoes()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var polls = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            polls++;
            return Task.FromResult(Session(DeviceOnboardingSessionState.Pending));
        };

        var vm = await LoadedAsync(handler, Offer());
        var leftOnce = false;
        _atPollWait = () =>
        {
            if (leftOnce)
            {
                return;
            }

            leftOnce = true;

            vm.AbandonAsync().GetAwaiter().GetResult();
        };

        await vm.StartAsync(vm.Offers.Single());

        _apiClient.CancelledSessionIds.Should().ContainSingle(
            "backing out of step 2 must reach the same cancel endpoint the Stop button does — otherwise the two "
            + "exits on this screen leave the server in opposite states and the abandoned session occupies "
            + "`pending` for the full 24 h idle TTL")
            .Which.Should().Be("sess-1");
        polls.Should().Be(
            1,
            "the bounded poll must die with the screen; un-cancelled it runs its 30 x 2 s out against a popped page");
        _dialogService.Alerts.Should().BeEmpty("leaving is a user action, and user actions are silent");
        vm.HasOutcome.Should().BeFalse("leaving is not a failure and must not leave a terminal body behind");
        vm.IsCommissioning.Should().BeFalse();
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
        vm.CurrentSessionId.Should().BeNull("the wizard's own state is cleared as the page goes");
    }

    [Fact]
    public async Task Leaving_DuringStepThree_StopsThePoll_WithoutCancellingTheServerSession()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var polls = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            polls++;
            return Task.FromResult(Session(DeviceOnboardingSessionState.Commissioning));
        };

        var vm = await LoadedAsync(handler, Offer());
        var stepWhenLeaving = (OnboardingWizardStep?)null;
        _atPollWait = () =>
        {
            if (stepWhenLeaving is not null)
            {
                return;
            }

            stepWhenLeaving = vm.Step;
            vm.AbandonAsync().GetAwaiter().GetResult();
        };

        await vm.StartAsync(vm.Offers.Single());

        stepWhenLeaving.Should().Be(
            OnboardingWizardStep.SettingItUp, "a commissioning session is step 3 — the step whose copy invites leaving");
        _apiClient.CancelledSessionIds.Should().BeEmpty(
            "the backend deliberately refuses a cancel from `commissioning`, and the setup genuinely does finish on "
            + "its own — leaving must not pretend otherwise");
        polls.Should().Be(
            1,
            "'the state dies with this page' has to be true: without a cancel the loop keeps polling "
            + "GET /session/{id} for the rest of its 30-attempt bound after the modal is gone");
        vm.HasOutcome.Should().BeFalse(
            "the exhausted-bound StillFinishing body would otherwise be written to a view-model nobody is watching");
        vm.IsCommissioning.Should().BeFalse();
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
    }

    [Fact]
    public async Task Leaving_DuringStepThree_WhileTheRelayIsStillRunning_DoesNotAbortIt_NorDropTheDurableHold()
    {
        const string holdKey = "reeve.onboarding.matter.pending";
        const string passcode = "SECRET-PASS-27";

        var secureStorage = new FakeSecureTokenStorage();
        var handler = new MatterOnboardingHandler(
            _apiClient,
            new FakeCommissioningBoundary
            {
                CommissionHandler = _ => Task.FromResult(new CommissioningMetadata("192.168.1.50", 5540, passcode, 1, 2, 3)),
            },
            new FakeThreadCredentialsBoundary(),
            secureStorage,
            _dialogService,
            new FakeSessionService(),
            _clock);

        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session(DeviceOnboardingSessionState.Pending));

        var relayEntered = new TaskCompletionSource();
        var releaseRelay = new TaskCompletionSource();
        var relayWasAborted = (bool?)null;
        _apiClient.CompleteHandler = async (_, ct) =>
        {
            relayEntered.SetResult();
            await releaseRelay.Task.WaitAsync(ct);
            relayWasAborted = ct.IsCancellationRequested;
            return Session(DeviceOnboardingSessionState.Commissioning);
        };

        var polls = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            polls++;
            return Task.FromResult(Session(DeviceOnboardingSessionState.Commissioning));
        };

        var vm = await LoadedAsync(handler, Offer("matter"));
        var run = vm.StartAsync(vm.Offers.Single());
        await relayEntered.Task;

        vm.Step.Should().Be(
            OnboardingWizardStep.SettingItUp, "the hand-off signal puts the spine on step 3 BEFORE the relay is dispatched");
        vm.CanStop.Should().BeFalse("step 3 offers no stop at all — leaving is its only affordance");
        vm.WaitingReassurance.Should().Be(
            OnboardingViewModel.LeaveWhileSettingUpText, "and its only copy is the one that invites leaving");

        await vm.AbandonAsync();
        var holdWhileLeaving = await secureStorage.GetAsync(holdKey);

        releaseRelay.SetResult();
        await run;

        relayWasAborted.Should().BeFalse(
            "leaving must not abort the request that IS the finishing. 'It will finish on its own' is the only thing "
            + "step 3 says, and the wizard's token flows straight into that HTTP call");
        holdWhileLeaving.Should().NotBeNull(
            "the durable hold must SURVIVE the leave: it is the only recovery for the session the server-side sweep "
            + "would leave Failed(Retryable), so deleting it made leaving strictly worse than the app kill the hold "
            + "was built to survive");
        holdWhileLeaving!.Should().Contain(passcode, "and it must still carry the passcode a re-complete needs");
        _apiClient.CancelledSessionIds.Should().BeEmpty(
            "the backend refuses a cancel from `commissioning`, and nobody asked to stop — the copy said the opposite");
        polls.Should().Be(0, "what leaving DOES end is ours: the bounded poll never runs against a popped page");
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
        vm.HasOutcome.Should().BeFalse("leaving is not a failure");
        (await secureStorage.GetAsync(holdKey)).Should().BeNull(
            "and once the relay settles it acks its own hold, so the next add is not refused at step 1b");
        _dialogService.Alerts.Should().BeEmpty("none of this raises a dialog");
    }

    [Fact]
    public async Task Stop_EndsTheLocalWait_BeforeItAwaitsTheUnboundedServerCancel()
    {
        var cancelEntered = new TaskCompletionSource();
        var releaseCancel = new TaskCompletionSource();
        _apiClient.CancelHandler = async (_, _) =>
        {
            cancelEntered.SetResult();
            await releaseCancel.Task;
            return Session(DeviceOnboardingSessionState.Cancelled);
        };

        OnboardingViewModel? vm = null;
        FakeOnboardingHandler? handler = null;
        var tokenFiredBeforeTheCancelReturned = (bool?)null;
        var canStopInsideTheCancel = (bool?)null;
        var stepInsideTheCancel = (OnboardingWizardStep?)null;
        var elapsedInsideTheCancel = TimeSpan.MinValue;
        var elapsedAfterTimePassed = TimeSpan.MinValue;

        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = async (_, ct) =>
            {
                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
                _clock.Advance(TimeSpan.FromSeconds(9));

                var stopping = vm!.StopAsync();
                await cancelEntered.Task;

                tokenFiredBeforeTheCancelReturned = ct.IsCancellationRequested;
                stepInsideTheCancel = vm.Step;
                canStopInsideTheCancel = vm.CanStop || vm.StopCommand.CanExecute(null);
                elapsedInsideTheCancel = vm.Elapsed;

                _clock.Advance(TimeSpan.FromSeconds(5));
                elapsedAfterTimePassed = vm.Elapsed;

                releaseCancel.SetResult();
                await stopping;
                ct.ThrowIfCancellationRequested();
                return "sess-1";
            },
        };

        vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());

        tokenFiredBeforeTheCancelReturned.Should().BeTrue(
            "the token that abandons the local commission must fire BEFORE the unbounded best-effort call, not after "
            + "it: the page is popped the moment the tap lands, so everything the token would end keeps running — "
            + "including the handler's commission and its durable-hold write — until it does");
        elapsedAfterTimePassed.Should().Be(
            elapsedInsideTheCancel,
            "the count-up must already be dead too: every tick from here posts RefreshElapsed to the main thread and "
            + "raises Elapsed/ElapsedText/IsTakingLonger on the bindings of a popped page");
        stepInsideTheCancel.Should().Be(OnboardingWizardStep.Choosing, "the spine returns to step 1 on the tap, not on the reply");
        canStopInsideTheCancel.Should().BeFalse(
            "and the button goes with it, rather than sitting live under a second tap for the length of the call");
        _apiClient.CancelledSessionIds.Should().ContainSingle().Which.Should().Be(
            "sess-1", "the cancel guarantee is untouched: the server session is still genuinely cancelled, it is merely cancelled LAST");
        _dialogService.Alerts.Should().BeEmpty();
        vm.HasOutcome.Should().BeFalse();
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
    }

    [Fact]
    public async Task ATickAlreadyPostedToTheMainThread_CannotRewriteTheCountUpAfterTheWizardHasReset()
    {
        var dispatcher = new QueueingDispatcher();
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        FakeOnboardingHandler? handler = null;
        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = async (_, _) =>
            {
                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
                started.SetResult();
                await release.Task;
                return null;
            },
        };

        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([Offer()]);
        var vm = new OnboardingViewModel(
            _apiClient,
            new OnboardingHandlerRegistry([handler]),
            _dialogService,
            _navigator,
            _settingsService,
            (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            _clock,
            dispatcher);
        await vm.LoadOffersAsync();

        var run = vm.StartAsync(vm.Offers.Single());
        await started.Task;

        _clock.Advance(TimeSpan.FromSeconds(7));

        dispatcher.PostCount.Should().BeGreaterThan(
            0, "the tick is POSTED — TimeProvider fires it on a thread-pool thread, where touching a binding crashes MAUI");
        vm.Elapsed.Should().Be(TimeSpan.Zero, "nothing has run those callbacks yet: that queued state IS the race");

        await vm.AbandonAsync();
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);

        dispatcher.Drain();

        vm.Elapsed.Should().Be(
            TimeSpan.Zero,
            "a wizard back on step 1 has no elapsed time. A late tick re-measuring the span re-raises ElapsedText and "
            + "IsTakingLonger on a spine that has already reset, which is the leak the teardown promises to close");
        vm.ElapsedText.Should().Be("0:00");
        vm.IsTakingLonger.Should().BeFalse();

        release.SetResult();
        await run;
    }

    [Fact]
    public async Task LoadOffers_OnAResumeMidWizard_CannotPaintAnOutcomeOverARunningStep()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var deviceId = Guid.NewGuid();
        var call = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            call++;
            return Task.FromResult(call < 2
                ? Session(DeviceOnboardingSessionState.Commissioning)
                : Session(DeviceOnboardingSessionState.Succeeded, deviceRef: deviceId.ToString()));
        };

        var vm = await LoadedAsync(handler, Offer());

        var offersCalls = 0;
        _apiClient.OffersHandler = _ =>
        {
            offersCalls++;
            throw new ApiException(403, "Forbidden");
        };

        OnboardingOutcome? outcomeAfterResume = null;
        var stepAfterResume = (OnboardingWizardStep?)null;
        _atPollWait = () =>
        {
            if (stepAfterResume is not null)
            {
                return;
            }

            vm.LoadOffersAsync().GetAwaiter().GetResult();
            outcomeAfterResume = vm.Outcome;
            stepAfterResume = vm.Step;
        };

        await vm.StartAsync(vm.Offers.Single());

        offersCalls.Should().Be(
            0,
            "the offers list belongs to step 1. Refetching it mid-wizard rebuilds Offers under an offer the flow has "
            + "already committed to, flips IsBusy under the step-1 RefreshView, and on a 403 hands the wizard an "
            + "outcome from a read that has nothing to do with the step on screen");
        outcomeAfterResume.Should().BeNull(
            "the opaque terminal-outcome body would have painted 'You can't add devices' straight over the live "
            + "step-3 wait while the server was still correlating the device");
        stepAfterResume.Should().Be(OnboardingWizardStep.SettingItUp, "the running step is untouched by a resume");
        _dialogService.Alerts.Should().BeEmpty("nor may the resume raise the step-1 load alert over a running step");
        vm.Step.Should().Be(OnboardingWizardStep.WhereItLives, "the flow it interrupted must still reach step 4");

        await vm.FinishAsync();
        await vm.LoadOffersAsync();

        offersCalls.Should().Be(1, "the guard is a STEP guard, not a dead call site");
        vm.Outcome!.Kind.Should().Be(
            OnboardingOutcomeKind.NotAllowed,
            "and the 403 path the launcher shortcut depends on still works on the step that owns it");
    }

    [Fact]
    public async Task Finish_PopsTheWizardBEFOREPushingTheDeviceSheet()
    {
        var deviceId = Guid.NewGuid();
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.SessionHandler = (_, _) =>
            Task.FromResult(Session(DeviceOnboardingSessionState.Succeeded, deviceRef: deviceId.ToString()));

        var vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());
        vm.Step.Should().Be(OnboardingWizardStep.WhereItLives);
        vm.StepLabel.Should().Be("Step 4 of 4 · Where it lives");

        await vm.FinishAsync();

        _navigator.Routes.Should().Equal(
            ["back", "device"],
            "GoToDeviceAsync only PUSHES a modal, so popping the wizard must come FIRST — the reverse order stacks " +
            "the device sheet over the still-open wizard instead of over Home");
        _navigator.LastDeviceId.Should().Be(deviceId);
        vm.Step.Should().Be(OnboardingWizardStep.Choosing, "finishing resets the wizard");
        vm.CorrelatedDeviceId.Should().BeNull();
    }

    [Fact]
    public void TheWizard_HoldsNoRoomChoiceOfItsOwn()
    {
        typeof(OnboardingViewModel).GetProperty("SelectedRoomId").Should().BeNull(
            "step 4's room choice belongs to MoveToRoomViewModel, which both holds it and writes it. A second copy "
            + "on the wizard would have to be read by something to be worth its existence — the deleted one was not");
    }

    [Fact]
    public async Task Finish_WithoutARoomChoice_StillOpensTheDeviceOverHome()
    {
        var deviceId = Guid.NewGuid();
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.SessionHandler = (_, _) =>
            Task.FromResult(Session(DeviceOnboardingSessionState.Succeeded, deviceRef: deviceId.ToString()));

        var vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());
        await vm.FinishAsync();

        _navigator.Routes.Should().Equal(["back", "device"]);
        _navigator.LastDeviceId.Should().Be(deviceId);
    }

    [Fact]
    public async Task Elapsed_CountsUpOnTheInjectedClock_AndFlipsTheCopyPastThirtySeconds()
    {
        FakeOnboardingHandler? handler = null;
        handler = new FakeOnboardingHandler("k")
        {
            ReturnedSessionId = "sess-1",
            StartOnboardingBehavior = (_, _) =>
            {
                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
                return Task.FromResult<string?>("sess-1");
            },
        };

        OnboardingViewModel? vm = null;
        var textAtStart = string.Empty;
        var longerAtStart = true;
        var textLater = string.Empty;
        var longerLater = false;
        var call = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            call++;
            if (call == 1)
            {
                textAtStart = vm!.ElapsedText;
                longerAtStart = vm.IsTakingLonger;
                _clock.Advance(TimeSpan.FromSeconds(41));
                return Task.FromResult(Session(DeviceOnboardingSessionState.Commissioning));
            }

            textLater = vm!.ElapsedText;
            longerLater = vm.IsTakingLonger;
            return Task.FromResult(Session(DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));
        };

        vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());

        textAtStart.Should().Be("0:00");
        longerAtStart.Should().BeFalse();
        textLater.Should().Be("0:41", "the readout is the mockup's mm:ss count-up, driven by the injected clock");
        longerLater.Should().BeTrue("past 0:30 the 'taking a little longer' copy applies");
        OnboardingViewModel.TakingLongerNote.Should().Contain("battery-powered");
    }

    [Fact]
    public async Task Elapsed_TicksOnItsOwnTimerWithoutAPoll()
    {
        var handler = new FakeOnboardingHandler("k");
        var vm = await LoadedAsync(handler, Offer());

        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        handler.StartOnboardingBehavior = async (_, _) =>
        {
            handler.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
            started.SetResult();
            await release.Task;
            return null;
        };

        var run = vm.StartAsync(vm.Offers.Single());
        await started.Task;

        _clock.Advance(TimeSpan.FromSeconds(3));
        vm.ElapsedText.Should().Be("0:03");

        release.SetResult();
        await run;
    }

    [Fact]
    public async Task DisclosureRow_ReadsTheRealSessionStatus_NotAFabricatedCount()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var pendingDetail = string.Empty;
        var commissioningDetail = string.Empty;
        var call = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            call++;
            return Task.FromResult(call switch
            {
                1 => Session(DeviceOnboardingSessionState.Pending),
                2 => Session(DeviceOnboardingSessionState.Commissioning),
                _ => Session(DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()),
            });
        };

        var vm = await LoadedAsync(handler, Offer());
        _atPollWait = () =>
        {
            if (vm.SessionStatus == DeviceOnboardingSessionState.Pending)
            {
                pendingDetail = vm.DisclosureDetail;
            }
            else if (vm.SessionStatus == DeviceOnboardingSessionState.Commissioning)
            {
                commissioningDetail = vm.DisclosureDetail;
            }
        };

        await vm.StartAsync(vm.Offers.Single());

        pendingDetail.Should().NotBeNullOrWhiteSpace();
        commissioningDetail.Should().NotBeNullOrWhiteSpace();
        commissioningDetail.Should().NotBe(pendingDetail, "the row must actually track the session, not print one string");
        (pendingDetail + commissioningDetail).Should().NotMatchRegex(
            @"\d+\s+devices?\s+heard",
            "the fabricated discovery count is gone — there is no producer for it");
    }

    [Fact]
    public async Task EveryTerminalOutcome_RaisesZeroDialogs()
    {
        var outcomes = new[]
        {
            Session(DeviceOnboardingSessionState.Failed, failureKind: DeviceOnboardingFailureReasonKind.Terminal, failureReason: "commissioning failed"),
            Session(DeviceOnboardingSessionState.Succeeded, deviceRef: null),
            Session(DeviceOnboardingSessionState.Commissioning),
        };

        foreach (var settled in outcomes)
        {
            var dialogs = new FakeDialogService();
            var apiClient = new FakeOnboardingApiClient
            {
                OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([Offer()]),
                SessionHandler = (_, _) => Task.FromResult(settled),
            };
            var vm = new OnboardingViewModel(
                apiClient,
                new OnboardingHandlerRegistry([new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" }]),
                dialogs,
                new RecordingNavigator(),
                new FakeSettingsService(),
                (_, _) => Task.CompletedTask,
                new WizardClock());

            await vm.LoadOffersAsync();
            await vm.StartAsync(vm.Offers.Single());

            dialogs.Alerts.Should().BeEmpty(
                "the failure, never-settles and success-anomaly paths raise ZERO IDialogService alerts — " +
                "otherwise the alert dialog could remain in use unnoticed");
            vm.Outcome.Should().NotBeNull("every terminal outcome has a typed body");
            vm.Outcome!.Cause.Should().NotBeNullOrWhiteSpace("a body without a cause is the symptom-naming alert again");
            vm.Outcome.ActionLabel.Should().NotBeNullOrWhiteSpace("exactly one action, and it must be labelled");
        }
    }

    [Fact]
    public async Task FailureBody_NeverEchoesTheServersRawFailureReason()
    {
        var rawFragments = new[] { "commissioning failed", "invalid device descriptor", "invalid device address" };

        foreach (var raw in rawFragments)
        {
            var apiClient = new FakeOnboardingApiClient
            {
                OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([Offer()]),
                SessionHandler = (_, _) => Task.FromResult(Session(
                    DeviceOnboardingSessionState.Failed,
                    failureKind: DeviceOnboardingFailureReasonKind.Terminal,
                    failureReason: raw)),
            };
            var vm = new OnboardingViewModel(
                apiClient,
                new OnboardingHandlerRegistry([new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" }]),
                new FakeDialogService(),
                new RecordingNavigator(),
                new FakeSettingsService(),
                (_, _) => Task.CompletedTask,
                new WizardClock());

            await vm.LoadOffersAsync();
            await vm.StartAsync(vm.Offers.Single());

            vm.Outcome!.Cause.Should().NotContain(raw, "a raw server fragment is never surfaced");
            vm.Outcome.Title.Should().NotContain(raw);
        }
    }

    [Fact]
    public async Task StartFault_ProducesATypedCause_NotTheExceptionText()
    {
        const string exceptionText = "Connection refused (192.168.1.7:443)";
        var handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = (_, _) => throw new HttpRequestException(exceptionText),
        };

        var vm = await LoadedAsync(handler, Offer());
        var act = async () => await vm.StartAsync(vm.Offers.Single());

        await act.Should().NotThrowAsync();
        _dialogService.Alerts.Should().BeEmpty("a start failure raises no generic alert dialog");
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.CouldNotStart);
        vm.Outcome.Cause.Should().NotContain(exceptionText, "an exception message is a developer artefact, not copy");
        vm.Outcome.CanRetry.Should().BeTrue();
    }

    [Fact]
    public async Task RetryableOutcome_SingleAction_ReAttemptsTheSameOffer()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var call = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            call++;
            return Task.FromResult(call == 1
                ? Session(DeviceOnboardingSessionState.Failed, failureKind: DeviceOnboardingFailureReasonKind.Terminal, failureReason: "commissioning failed")
                : Session(DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));
        };

        var vm = await LoadedAsync(handler, Offer());
        var tapped = vm.Offers.Single();
        await vm.StartAsync(tapped);
        vm.Outcome!.CanRetry.Should().BeTrue();

        await vm.OutcomeActionAsync();

        handler.StartedOffers.Should().HaveCount(2, "the one action re-attempts the offer the user actually chose");
        handler.StartedOffers[1].Should().BeSameAs(tapped.Offer);
        vm.Step.Should().Be(OnboardingWizardStep.WhereItLives);
    }

    [Fact]
    public async Task ClosingOutcome_SingleAction_ClosesTheWizard_WithoutOpeningADevice()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.SessionHandler = (_, _) => Task.FromResult(Session(DeviceOnboardingSessionState.Commissioning));

        var vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.StillFinishing);
        vm.Outcome.CanRetry.Should().BeFalse();

        await vm.OutcomeActionAsync();

        _navigator.Routes.Should().Equal(["back"], "the long-wait action closes the wizard and nothing else");
        vm.HasOutcome.Should().BeFalse();
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
    }

    private static DeviceOnboardingSessionDto SessionWithNode(
        DeviceOnboardingSessionState status,
        string? nodeId,
        DeviceOnboardingFailureReasonKind failureKind = DeviceOnboardingFailureReasonKind.None,
        string? failureReason = null)
        => new("sess-1", "k", Guid.NewGuid(), status, nodeId, failureKind, failureReason, null);

    [Theory]
    [InlineData(DeviceOnboardingFailureReasonKind.Retryable)]
    [InlineData(DeviceOnboardingFailureReasonKind.Terminal)]
    public async Task FailedSessionThatNamesACommissionedNode_OffersNoRecommission(
        DeviceOnboardingFailureReasonKind failureKind)
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.SessionHandler = (_, _) => Task.FromResult(SessionWithNode(
            DeviceOnboardingSessionState.Failed,
            nodeId: "2245995111443796326",
            failureKind: failureKind,
            failureReason: "the device never joined the fabric"));

        var vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());

        _dialogService.Alerts.Should().BeEmpty("no outcome path raises a dialog");
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.AddedNotFullyRead);
        vm.Outcome.CanRetry.Should().BeFalse(
            "a node id means the device is on the fabric, and no outcome past the fabric line may offer a retry");
        vm.Outcome.ActionLabel.Should().Be("Close");
        vm.Outcome.Cause.Should().NotContain("pairing mode and try",
            "the shipped copy sent the operator to re-pair an already-paired device");
        vm.Outcome.Cause.Should().NotContain("may have stopped listening",
            "that named a cause the app does not know, and which was false in the incident");
        vm.Outcome.Cause.Should().NotContain("the device never joined the fabric",
            "the server's raw operator fragment is never surfaced — least of all this one, which the node id "
            + "contradicts");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0000000000000000")]
    public async Task FailedSessionNamingAnAllZeroNode_IsATrueFailure_NotAnAddedDevice(string zeroNode)
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.SessionHandler = (_, _) => Task.FromResult(SessionWithNode(
            DeviceOnboardingSessionState.Failed,
            nodeId: zeroNode,
            failureKind: DeviceOnboardingFailureReasonKind.Retryable,
            failureReason: "the device never joined the fabric"));

        var vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());

        vm.Outcome!.Kind.Should().NotBe(OnboardingOutcomeKind.AddedNotFullyRead,
            "nothing reached the fabric, so telling the user the device was added is a lie they cannot act on");
        vm.Outcome.CanRetry.Should().BeTrue(
            "no fabric slot was burned and the hardware was never touched, so a retry is safe and is the advice");
    }

    [Fact]
    public async Task TerminalSessionWithAnUnusableAddress_OffersNoRetryAndNamesTheSetupCodeRoute()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.SessionHandler = (_, _) => Task.FromResult(SessionWithNode(
            DeviceOnboardingSessionState.Failed,
            nodeId: null,
            failureKind: DeviceOnboardingFailureReasonKind.Terminal,
            failureReason: "the device address is only valid on the network link of whatever resolved it, so the "
                + "commissioner cannot reach the device — add the device using its setup code instead"));

        var vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());

        vm.Outcome!.CanRetry.Should().BeFalse(
            "the same hand-off yields the same unusable address, so a retry cannot succeed");
        vm.Outcome.Cause.Should().NotContain("may have stopped listening",
            "the device was never contacted, so it cannot have stopped listening");
        vm.Outcome.Cause.Should().NotContain("pairing mode and try",
            "re-pairing is not the fix and the device is not the problem");
        vm.Outcome.Cause.Should().Contain("setup code",
            "the one action the user can take is to add the device by its setup code, where the hub resolves it itself");
        vm.Outcome.Cause.Should().NotContain("network link of whatever resolved it",
            "the server's raw operator fragment is classified, never surfaced");
    }

    [Fact]
    public async Task FailedSessionThatNamesACommissionedNode_ItsSingleAction_StartsNoSecondCommission()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.SessionHandler = (_, _) => Task.FromResult(SessionWithNode(
            DeviceOnboardingSessionState.Failed,
            nodeId: "node-on-fabric",
            failureKind: DeviceOnboardingFailureReasonKind.Retryable,
            failureReason: "commissioning failed"));

        var vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());
        handler.StartedOffers.Should().HaveCount(1);

        await vm.OutcomeActionAsync();

        handler.StartedOffers.Should().HaveCount(1,
            "the action closes; it must never mint a second session and re-run the OS commissioner against a node "
            + "that is already on the fabric");
        _navigator.Routes.Should().Equal(["back"]);
        vm.HasOutcome.Should().BeFalse();
    }

    [Fact]
    public async Task FailedSessionWithNoNode_StillOffersARetry()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.SessionHandler = (_, _) => Task.FromResult(SessionWithNode(
            DeviceOnboardingSessionState.Failed,
            nodeId: null,
            failureKind: DeviceOnboardingFailureReasonKind.Retryable,
            failureReason: "the device never joined the fabric"));

        var vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());

        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.SetupFailed);
        vm.Outcome.CanRetry.Should().BeTrue();
        vm.Outcome.ActionLabel.Should().Be("Try again");
    }

    [Fact]
    public async Task Offers403_ProducesThePermissionCause_NeverTheGenericServerBody_AndNeverARoleName()
    {
        _apiClient.OffersHandler = _ => throw new ApiException(403, "Forbidden");
        var vm = CreateViewModel();

        await vm.LoadOffersAsync();

        _dialogService.Alerts.Should().BeEmpty();
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.NotAllowed);
        vm.Outcome.Cause.Should().Be(
            "Your account isn't set up to add devices. Ask whoever manages your home to do it, or open the web app.");
        vm.Outcome.Cause.Should().NotContain("Forbidden", "the server's 403 body is deliberately generic — the cause is ours");
        vm.Outcome.Cause.Should().NotContainAny(
            ["administrator", "admin", "owner"],
            "the gate is a PERMISSION and roles are re-configurable data. A custom role can hold "
            + "devices.onboard and a role named Administrator can have lost it, so copy that names a role tells "
            + "some households the exact opposite of the truth — on the one surface (the static launcher shortcut) "
            + "that cannot be permission-hidden and therefore has no other honesty mechanism");
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task OffersLoadFault_ProducesATypedBody_NotADialog_AndNeverTheExceptionText()
    {
        const string exceptionText = "No such host is known. (reeve.local:443)";
        _apiClient.OffersHandler = _ => throw new HttpRequestException(exceptionText);
        var vm = CreateViewModel();

        await vm.LoadOffersAsync();

        _dialogService.Alerts.Should().BeEmpty("a failure is a step-shaped body, never a modal");
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.CouldNotLoadOffers);
        vm.Outcome.Cause.Should().NotContain(exceptionText, "the exception's own text never reaches the user");
        vm.Outcome.Cause.Should().NotBeNullOrWhiteSpace("a body without a cause is the symptom-naming alert again");
        vm.Outcome.ActionLabel.Should().Be("Try again");
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task OffersLoadFault_TheSingleAction_RefetchesTheOffers_AndDoesNotCloseTheWizard()
    {
        var attempts = 0;
        _apiClient.OffersHandler = _ =>
        {
            attempts++;
            return attempts == 1
                ? throw new HttpRequestException("offline")
                : Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([Offer(displayName: "Kitchen Hub")]);
        };

        var vm = CreateViewModel(new FakeOnboardingHandler("k"));
        await vm.LoadOffersAsync();
        vm.Outcome!.CanRetry.Should().BeTrue();

        await vm.OutcomeActionAsync();

        attempts.Should().Be(2, "the ONE action means what its label says: fetch the list again");
        _navigator.Routes.Should().BeEmpty("a control labelled 'Try again' must not close the wizard");
        vm.HasOutcome.Should().BeFalse("a successful retry clears the body it replaced");
        vm.Offers.Should().ContainSingle().Which.Label.Should().Be("Add Kitchen Hub");
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
    }

    [Fact]
    public async Task Start403_ProducesTheAdminOnlyCause()
    {
        var handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = (_, _) => throw new ApiException(403, "Forbidden"),
        };

        var vm = await LoadedAsync(handler, Offer());
        await vm.StartAsync(vm.Offers.Single());

        _dialogService.Alerts.Should().BeEmpty();
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.NotAllowed);
        vm.Outcome.CanRetry.Should().BeFalse("re-tapping cannot grant a permission");
    }

    [Fact]
    public async Task UnknownKind_StillSurfacesUpdateTheApp_AndNeverEntersTheWizard()
    {
        var vm = await LoadedAsync(new FakeOnboardingHandler("known"), Offer("some-future-kind", "Future Device"));

        await vm.StartAsync(vm.Offers.Single());

        _dialogService.Alerts.Should().ContainSingle();
        _dialogService.Alerts.Single().Message.Should().Be("Update the app to add this device type.");
        vm.Step.Should().Be(OnboardingWizardStep.Choosing, "an unknown kind never opens the spine");
        vm.HasOutcome.Should().BeFalse();
    }

    [Fact]
    public async Task OffersArePresentedSolelyFromDisplayName()
    {
        var offer = new DeviceOnboardingOfferDto("k", Guid.NewGuid(), "Kitchen Hub", new DeviceOnboardingContextDto());
        var vm = await LoadedAsync(new FakeOnboardingHandler("k"), offer);

        vm.Offers.Single().Label.Should().Be("Add Kitchen Hub");
        vm.Offers.Single().Kind.Should().Be("k", "the wire kind is the sole routing key");
    }

    private sealed class QueueingDispatcher : IMainThreadDispatcher
    {
        private readonly List<Action> queued = [];

        public int PostCount { get; private set; }

        public void Post(Action action)
        {
            PostCount++;
            queued.Add(action);
        }

        public int Drain()
        {
            var pending = queued.ToArray();
            queued.Clear();
            foreach (var action in pending)
            {
                action();
            }

            return pending.Length;
        }
    }

    private sealed class WizardClock : TimeProvider
    {
        private static readonly DateTimeOffset Origin = new(2026, 7, 25, 18, 32, 0, TimeSpan.Zero);

        private readonly object gate = new();
        private readonly List<TickTimer> timers = [];
        private long ticks;

        public override DateTimeOffset GetUtcNow()
        {
            lock (gate)
            {
                return Origin.AddTicks(ticks);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TickTimer(this, callback, state);
            lock (gate)
            {
                timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        internal void Advance(TimeSpan by)
        {
            TickTimer[] snapshot;
            lock (gate)
            {
                ticks += by.Ticks;
                snapshot = [.. timers];
            }

            foreach (var timer in snapshot)
            {
                timer.FireDue(GetTicks());
            }
        }

        private long GetTicks()
        {
            lock (gate)
            {
                return ticks;
            }
        }

        private sealed class TickTimer(WizardClock owner, TimerCallback callback, object? state) : ITimer
        {
            private long? nextDueAt;
            private long periodTicks;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner.gate)
                {
                    nextDueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.ticks + dueTime.Ticks;
                    periodTicks = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                }

                return true;
            }

            internal void FireDue(long now)
            {
                while (true)
                {
                    lock (owner.gate)
                    {
                        if (nextDueAt is not { } due || due > now)
                        {
                            return;
                        }

                        nextDueAt = periodTicks > 0 ? due + periodTicks : null;
                    }

                    callback(state);
                }
            }

            public void Dispose()
            {
                lock (owner.gate)
                {
                    nextDueAt = null;
                    owner.timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RecordingNavigator : IAppNavigator
    {
        public List<string> Routes { get; } = [];

        public string? LastRoute => Routes.Count == 0 ? null : Routes[^1];

        public Guid? LastDeviceId { get; private set; }

        public Task GoToLoginAsync() => Record("login");

        public Task GoToHomeAsync() => Record("home");

        public Task GoToChangePasswordAsync() => Record("change-password");

        public Task GoToDeviceAsync(Guid deviceId) => GoToDeviceAsync(deviceId, null);

        public Task GoToDeviceAsync(Guid deviceId, int? channelIndex)
        {
            LastDeviceId = deviceId;
            return Record("device");
        }

        public Task GoToSettingsAsync(string? settingsTarget) => Record("settings");

        public Task GoToDevicesAsync(Guid? roomId) => Record("devices");

        public Task GoToLogicalDeviceAsync(Guid logicalDeviceId) => Record("logical-device");

        public Task GoToOnboardingAsync() => Record("onboarding");

        public Task GoToEcosystemsAsync() => Record("ecosystems");

        public Task GoToTwoFactorChallengeAsync() => Record("two-factor-challenge");

        public Task GoToIntegrationActionsAsync() => Record("integration-actions");

        public Task GoToSecurityAsync() => Record("security");

        public Task GoToBackupCodesLowAsync() => Record("backup-codes-low");

        public Task GoBackAsync() => Record("back");

        public Task GoToBabyMonitorAsync() => Record("baby-monitor");

        public Task GoToBabyMonitorReadinessAsync() => Record("baby-monitor-readiness");

        public Task GoToBabyMonitorSettingsAsync() => Record("baby-monitor-settings");

        private Task Record(string route)
        {
            Routes.Add(route);
            return Task.CompletedTask;
        }
    }
}
