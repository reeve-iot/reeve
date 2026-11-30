using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class OnboardingLifecycleContractTests
{
    private const string HoldKey = "reeve.onboarding.matter.pending";

    private readonly FakeOnboardingApiClient _apiClient = new();
    private readonly FakeCommissioningBoundary _boundary = new();
    private readonly FakeThreadCredentialsBoundary _threadCredentials = new();
    private readonly FakeSecureTokenStorage _secureStorage = new();
    private readonly FakeDialogService _dialogService = new();
    private readonly FakeNavigator _navigator = new();
    private readonly FakeSettingsService _settings = new();
    private readonly ContractClock _clock = new();

    private readonly FakeSessionService _session = new()
    {
        CurrentUser = TestData.DefaultUser with
        {
            Permissions = ["devices.view", "devices.control", MobilePermissions.DevicesOnboard],
        },
    };

    private MatterOnboardingHandler RealHandler()
        => new(_apiClient, _boundary, _threadCredentials, _secureStorage, _dialogService, _session, _clock);

    private static DeviceOnboardingOfferDto MatterOffer()
        => new("matter", Guid.NewGuid(), "Matter", new DeviceOnboardingContextDto());

    private static DeviceOnboardingOfferDto FakeOffer()
        => new("k", Guid.NewGuid(), "Hub", new DeviceOnboardingContextDto());

    private static CommissioningMetadata Metadata(string passcode = "20202021")
        => new("10.0.0.7", 5540, passcode, 4, 5, 6);

    private static DeviceOnboardingSessionDto Session(
        string sessionId,
        DeviceOnboardingSessionState status,
        DeviceOnboardingFailureReasonKind failureKind = DeviceOnboardingFailureReasonKind.None,
        string? deviceRef = null)
        => new(
            sessionId,
            "matter",
            Guid.NewGuid(),
            status,
            status == DeviceOnboardingSessionState.Commissioning ? "node-1" : null,
            failureKind,
            failureKind == DeviceOnboardingFailureReasonKind.None ? null : "reason",
            deviceRef);

    private string PreviousDeviceHoldJson(string sessionId = "sess-previous", string passcode = "prev-secret")
        => $$"""
             {"sessionId":"{{sessionId}}","ipAddress":"10.0.0.7","port":5540,"passcode":"{{passcode}}","vendorId":4,"productId":5,"deviceType":6,"ownerPrincipalId":"{{_session.CurrentUser!.Id}}","createdAtUtc":"{{_clock.GetUtcNow():o}}","attempts":0}
             """;

    private async Task<OnboardingViewModel> LoadedWizardOver(
        IOnboardingHandler handler,
        DeviceOnboardingOfferDto offer,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([offer]);
        var vm = new OnboardingViewModel(
            _apiClient,
            new OnboardingHandlerRegistry([handler]),
            _dialogService,
            _navigator,
            _settings,
            delay ?? ((_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }),
            _clock);

        await vm.LoadOffersAsync();
        return vm;
    }

    private static WizardClaims Claims(OnboardingViewModel vm) => new(
        vm.Step,
        vm.CanStop,
        vm.StopCommand.CanExecute(null),
        vm.ShowsClock,
        vm.ElapsedText,
        vm.WaitingReassurance,
        vm.CurrentSessionId,
        vm.IsPreparing,
        vm.PreparingDetail);

    private readonly record struct WizardClaims(
        OnboardingWizardStep Step,
        bool CanStop,
        bool StopCommandEnabled,
        bool ShowsClock,
        string ElapsedText,
        string Reassurance,
        string? SessionId,
        bool IsPreparing,
        string PreparingDetail);

    private static void ShouldBeClaimingNothing(WizardClaims claims, string entry)
    {
        claims.Step.Should().Be(
            OnboardingWizardStep.Choosing,
            "{0}: the wizard is TOLD its step and never asserts one. No session has been reported for THIS "
            + "attempt, so the spine may not say 'Finding it'", entry);
        claims.CanStop.Should().BeFalse(
            "{0}: a Stop here would cancel nothing server-side — there is no session id — while firing the token, "
            + "which is how it came to abort a PREVIOUS device's commission", entry);
        claims.StopCommandEnabled.Should().BeFalse("{0}: the command's own CanExecute must agree", entry);
        claims.ShowsClock.Should().BeFalse(
            "{0}: the count-up measures THIS attempt's wait (reqs 4/5), and this attempt has not begun waiting on "
            + "anything of its own", entry);
        claims.ElapsedText.Should().Be("0:00", "{0}: nothing may be counting", entry);
        claims.Reassurance.Should().NotBe(
            OnboardingViewModel.StopReassuranceText,
            "{0}: 'nothing is left half-finished' is a promise about a cancellable session, and there is none", entry);
        claims.SessionId.Should().BeNull("{0}: nothing has minted a session for this attempt", entry);
    }

    [Fact]
    public async Task WhileTheHandlerFlushesAPreviousDevicesHold_TheWizardClaimsNothing_AndNamesTheWait()
    {
        await _secureStorage.SetAsync(HoldKey, PreviousDeviceHoldJson());

        var relayEntered = new TaskCompletionSource();
        var releaseRelay = new TaskCompletionSource();
        OnboardingViewModel? vm = null;
        WizardClaims claims = default;
        var relays = 0;

        _apiClient.CompleteHandler = async (_, _) =>
        {
            if (++relays == 1)
            {
                claims = Claims(vm!);
                relayEntered.SetResult();
                await releaseRelay.Task;
                return Session("sess-previous", DeviceOnboardingSessionState.Succeeded);
            }

            return Session("sess-new", DeviceOnboardingSessionState.Succeeded);
        };
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-new", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.SessionHandler = (id, _) =>
            Task.FromResult(Session(id, DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));

        vm = await LoadedWizardOver(RealHandler(), MatterOffer());
        var run = vm.StartAsync(vm.Offers.Single());
        await relayEntered.Task;

        ShouldBeClaimingNothing(claims, "the handler's step-1 flush");
        claims.IsPreparing.Should().BeTrue(
            "step 1 is the only step that may promise nothing at all, which is exactly why the preparation wait "
            + "belongs to it");
        claims.PreparingDetail.Should().Be(
            OnboardingViewModel.FinishingPreviousDeviceText,
            "and the one sentence it does say must be TRUE of this span. Only the handler knows which case it is, "
            + "so it says so on the phase channel — that report is the single mechanism for it");

        releaseRelay.SetResult();
        await run;

        relays.Should().Be(
            2,
            "ONE relay for the previous device's hold and one for the new device's own — the view-model's pre-start "
            + "flush is deleted, so a single tap can no longer relay the same hold twice");
        vm.Step.Should().Be(
            OnboardingWizardStep.WhereItLives, "and the new device's own flow runs normally once the slot is free");
    }

    [Fact]
    public async Task WhileASweepHoldsTheSlot_TheWizardClaimsNothing_AndSaysOnlyThatItIsGettingReady()
    {
        await _secureStorage.SetAsync(HoldKey, PreviousDeviceHoldJson());

        var sweepRelayEntered = new TaskCompletionSource();
        var releaseSweep = new TaskCompletionSource();
        _apiClient.CompleteHandler = async (_, _) =>
        {
            sweepRelayEntered.TrySetResult();
            await releaseSweep.Task;
            return Session("sess-previous", DeviceOnboardingSessionState.Succeeded);
        };
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-new", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.SessionHandler = (id, _) =>
            Task.FromResult(Session(id, DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));

        var handler = RealHandler();
        var sweep = handler.ResumePendingAsync(CancellationToken.None);
        await sweepRelayEntered.Task;

        var vm = await LoadedWizardOver(handler, MatterOffer());
        var run = vm.StartAsync(vm.Offers.Single());

        var claims = Claims(vm);

        ShouldBeClaimingNothing(claims, "a slot held by a parked sweep relay");
        claims.IsPreparing.Should().BeTrue("the wizard is waiting, and step 1 says so");
        claims.PreparingDetail.Should().Be(
            OnboardingViewModel.GettingReadyText,
            "the handler has reported nothing yet — it is blocked before its first report — so the sentence stays "
            + "NEUTRAL. It must be true in every case the span covers, and 'finishing the device you added a moment "
            + "ago' is not something the wizard may infer on the handler's behalf");

        releaseSweep.SetResult();
        await sweep;
        await run;
    }

    public enum RetryAntecedent
    {
        FaultedInStepTwo,

        FaultedInStepThree,
    }

    [Theory]
    [InlineData(RetryAntecedent.FaultedInStepTwo)]
    [InlineData(RetryAntecedent.FaultedInStepThree)]
    public async Task TheRetryEntry_ResetsTheSpineAndTheClock_BeforeTheHandlerRunsAgain(RetryAntecedent antecedent)
    {
        FakeOnboardingHandler? handler = null;
        OnboardingViewModel? vm = null;
        var attempt = 0;
        WizardClaims onSecondEntry = default;

        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = (_, _) =>
            {
                attempt++;
                if (attempt == 2)
                {
                    onSecondEntry = Claims(vm!);
                    handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-2");
                    return Task.FromResult<string?>("sess-2");
                }

                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
                if (antecedent == RetryAntecedent.FaultedInStepThree)
                {
                    handler.Report(OnboardingHandlerPhase.HandingOffToServer, "sess-1");
                }

                _clock.Advance(TimeSpan.FromSeconds(42));
                if (antecedent == RetryAntecedent.FaultedInStepTwo)
                {
                    throw new HttpRequestException("the home server could not be reached");
                }

                return Task.FromResult<string?>("sess-1");
            },
        };

        var polls = 0;
        _apiClient.SessionHandler = (id, _) =>
        {
            if (id == "sess-2")
            {
                return Task.FromResult(Session(id, DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));
            }

            polls++;
            return Task.FromResult(polls == 1
                ? Session(id, DeviceOnboardingSessionState.Commissioning)
                : Session(id, DeviceOnboardingSessionState.Failed, DeviceOnboardingFailureReasonKind.Retryable));
        };

        vm = await LoadedWizardOver(handler, FakeOffer());
        await vm.StartAsync(vm.Offers.Single());

        vm.Outcome.Should().NotBeNull();
        vm.Outcome!.CanRetry.Should().BeTrue(
            "this antecedent must be one whose single action re-enters, or the retry test is testing nothing");
        vm.Step.Should().Be(
            antecedent == RetryAntecedent.FaultedInStepTwo
                ? OnboardingWizardStep.FindingIt
                : OnboardingWizardStep.SettingItUp,
            "the failure body replaces the body of the step that reached it, so the spine deliberately stays put — "
            + "which is exactly the stale screen the retry then has to clear");
        vm.ElapsedText.Should().NotBe(
            "0:00", "the previous attempt really did count up, or the reset below asserts nothing");

        await vm.OutcomeActionAsync();

        attempt.Should().Be(2, "the single action must have re-entered, or the sample below was never taken");
        ShouldBeClaimingNothing(onSecondEntry, $"the retry entry after {antecedent}");
        onSecondEntry.PreparingDetail.Should().Be(
            OnboardingViewModel.GettingReadyText, "a retry starts its preparation sentence over too");
    }

    public enum PostHandoffFault
    {
        ServerError,

        UnsignalledTimeout,

        BareException,
    }

    [Theory]
    [InlineData(PostHandoffFault.ServerError)]
    [InlineData(PostHandoffFault.UnsignalledTimeout)]
    [InlineData(PostHandoffFault.BareException)]
    public async Task AFaultAtOrPastTheFabricLine_SaysStillFinishing_AndOffersNoRetry(PostHandoffFault fault)
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-past", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata("SECRET-PAST-FABRIC"));
        _apiClient.CompleteHandler = (_, _) => fault switch
        {
            PostHandoffFault.ServerError => throw new ApiException(500, "Internal Server Error"),
            PostHandoffFault.UnsignalledTimeout =>
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
            _ => throw new InvalidOperationException("something nobody classified"),
        };

        var vm = await LoadedWizardOver(RealHandler(), MatterOffer());
        await vm.StartAsync(vm.Offers.Single());

        vm.Outcome.Should().NotBeNull("a fault must land as a typed body, never as silence");
        vm.Outcome!.Kind.Should().Be(
            OnboardingOutcomeKind.StillFinishing,
            "the device has JOINED THE FABRIC — the commissioner returned — so the phase, not the exception type, "
            + "decides the body");
        vm.Outcome.Cause.Should().NotContain(
            "couldn't reach your home server to begin",
            "that sentence names a cause that did not happen: initiate succeeded and the phone finished");
        vm.Outcome.CanRetry.Should().BeFalse(
            "THE LOAD-BEARING HALF. A retry past the fabric line re-runs the OS commissioner against a device that "
            + "has already joined — the exact hazard StatusNotUnderstoodOutcome and the Unknown-status arm already "
            + "refuse to offer");

        var initiatesBefore = _apiClient.InitiateCallCount;
        var commissionsBefore = _boundary.CommissionCallCount;

        await vm.OutcomeActionAsync();

        _apiClient.InitiateCallCount.Should().Be(
            initiatesBefore, "the single action must not mint a SECOND session for a device that is already joining");
        _boundary.CommissionCallCount.Should().Be(
            commissionsBefore,
            "…and above all must not run the OS commissioner again. THIS is the assertion that pins the hazard; the "
            + "CanRetry flag above is only how it is implemented");
        _dialogService.Alerts.Should().BeEmpty("no outcome path raises a dialog");
        _dialogService.Prompts.Should().BeEmpty("…and a prompt is strictly worse than an alert");
    }

    [Fact]
    public async Task AFaultBeforeTheFabricLine_StillSaysCouldNotStart_AndItsRetryIsSafe()
    {
        _apiClient.InitiateHandler = (_, _) => throw new HttpRequestException("no route to host");

        var vm = await LoadedWizardOver(RealHandler(), MatterOffer());
        await vm.StartAsync(vm.Offers.Single());

        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.CouldNotStart);
        vm.Outcome.CanRetry.Should().BeTrue(
            "nothing joined anything — initiate never returned — so re-running the commissioner is safe, and the "
            + "user's one action is the useful one");
        _boundary.CommissionCallCount.Should().Be(0, "the commissioner never ran, which is why the retry is safe");
    }

    [Fact]
    public async Task TheHandoffLatchIsSetBeforeTheHoldWrite_NotAfterIt()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-a8", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-a8", DeviceOnboardingSessionState.Commissioning));
        _apiClient.SessionHandler = (id, _) => Task.FromResult(Session(id, DeviceOnboardingSessionState.Commissioning));

        OnboardingViewModel? vm = null;
        var committingAtTheWrite = (bool?)null;
        var stepAtTheWrite = (OnboardingWizardStep?)null;
        var canStopAtTheWrite = (bool?)null;

        _secureStorage.SetHandler = (_, _, _) =>
        {
            committingAtTheWrite = vm!.IsCommitting;
            stepAtTheWrite = vm.Step;
            canStopAtTheWrite = vm.CanStop || vm.StopCommand.CanExecute(null);
            throw new InvalidOperationException("keystore unavailable");
        };

        vm = await LoadedWizardOver(RealHandler(), MatterOffer());
        var act = async () => await vm.StartAsync(vm.Offers.Single());
        await act.Should().NotThrowAsync();

        committingAtTheWrite.Should().BeTrue(
            "the latch flips on the commissioner's RETURN, not on complete's dispatch: that is the instant the "
            + "device joins the fabric, and therefore the instant the Stop button stops being honest");
        stepAtTheWrite.Should().Be(OnboardingWizardStep.SettingItUp, "…and the spine has already moved with it");
        canStopAtTheWrite.Should().BeFalse(
            "so the Stop button and its 'nothing is left half-finished' promise are gone the moment the Google "
            + "sheet closes, which is the only honest moment for them to be");
        _apiClient.CompleteCallCount.Should().Be(
            1, "and the failed write did not abandon the device: the relay ran from the in-memory hold");
    }

    [Fact]
    public async Task EverywhereCanStopIsTrue_ASessionExistsAndIsStillCancellable()
    {
        FakeOnboardingHandler? handler = null;
        OnboardingViewModel? vm = null;
        var samples = new List<(string Where, bool CanStop, string? SessionId, DeviceOnboardingSessionState? Status)>();

        void Sample(string where) => samples.Add((where, vm!.CanStop, vm.CurrentSessionId, vm.SessionStatus));

        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = (_, _) =>
            {
                Sample("before any report");
                handler!.Report(OnboardingHandlerPhase.FinishingPreviousDevice, "sess-previous");
                Sample("during a previous device's flush");
                handler.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
                Sample("after SessionCreated");
                handler.Report(OnboardingHandlerPhase.HandingOffToServer, "sess-1");
                Sample("after the hand-off");
                return Task.FromResult<string?>("sess-1");
            },
        };

        var polls = 0;
        _apiClient.SessionHandler = (id, _) =>
        {
            polls++;
            var status = polls switch
            {
                1 => DeviceOnboardingSessionState.Pending,
                2 => DeviceOnboardingSessionState.Commissioning,
                _ => DeviceOnboardingSessionState.Succeeded,
            };

            return Task.FromResult(Session(
                id,
                status,
                deviceRef: status == DeviceOnboardingSessionState.Succeeded ? Guid.NewGuid().ToString() : null));
        };

        vm = await LoadedWizardOver(
            handler,
            FakeOffer(),
            delay: (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Sample("at a poll wait");
                return Task.CompletedTask;
            });

        Sample("on a fresh wizard");
        await vm.StartAsync(vm.Offers.Single());
        Sample("after the flow settled");

        samples.Should().HaveCountGreaterThan(5, "the sweep must actually visit the state space it claims to");
        samples.Where(s => s.CanStop).Should().NotBeEmpty(
            "if CanStop were never true anywhere, the implication below would hold vacuously");

        foreach (var sample in samples.Where(s => s.CanStop))
        {
            sample.SessionId.Should().NotBeNull(
                "at '{0}' the wizard offered a Stop. Since step 2 is entered ONLY from the SessionCreated "
                + "report, or from a poll — which by definition already has a session — so a rendered Stop always "
                + "has a row to cancel. That is what makes the Stop always cancellable", sample.Where);
            (sample.Status == null || sample.Status == DeviceOnboardingSessionState.Pending).Should().BeTrue(
                "at '{0}' the session read {1}: pending (or not yet read) is the ONLY state the backend's cancel "
                + "endpoint accepts, so it is the only state in which the button's promise is true",
                sample.Where,
                sample.Status);
        }
    }

    [Fact]
    public async Task ATapWhileCanStopWasTrue_IssuesExactlyOneCancel_OnAnUncancellableToken()
    {
        FakeOnboardingHandler? handler = null;
        OnboardingViewModel? vm = null;
        var cancelTokens = new List<bool>();
        var canStopAtTheTap = (bool?)null;

        _apiClient.CancelHandler = (sessionId, ct) =>
        {
            cancelTokens.Add(ct.CanBeCanceled);
            return Task.FromResult(Session(sessionId, DeviceOnboardingSessionState.Cancelled));
        };

        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = async (_, ct) =>
            {
                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-1");
                canStopAtTheTap = vm!.CanStop;

                await vm.StopAsync();
                ct.ThrowIfCancellationRequested();
                return "sess-1";
            },
        };

        vm = await LoadedWizardOver(handler, FakeOffer());
        await vm.StartAsync(vm.Offers.Single());

        canStopAtTheTap.Should().BeTrue("the tap is only meaningful where the button is actually rendered");
        _apiClient.CancelledSessionIds.Should().ContainSingle().Which.Should().Be(
            "sess-1", "exactly one cancel, for the session the button was offered over");
        cancelTokens.Should().ContainSingle().Which.Should().BeFalse(
            "the cancel is the POINT of the tap and the wizard's own token has just fired — handing it that token "
            + "would make the stop abort itself");
    }

    [Fact]
    public async Task AfterAStepTwoStop_TheSessionReadsCancelled()
    {
        var serverState = DeviceOnboardingSessionState.Pending;
        var cancelledFromState = (DeviceOnboardingSessionState?)null;

        _apiClient.CancelHandler = (sessionId, _) =>
        {
            cancelledFromState = serverState;
            serverState = DeviceOnboardingSessionState.Cancelled;
            return Task.FromResult(Session(sessionId, DeviceOnboardingSessionState.Cancelled));
        };
        _apiClient.SessionHandler = (id, _) => Task.FromResult(Session(id, serverState));

        FakeOnboardingHandler? handler = null;
        OnboardingViewModel? vm = null;
        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = async (_, ct) =>
            {
                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-e2");
                await vm!.StopAsync();
                ct.ThrowIfCancellationRequested();
                return "sess-e2";
            },
        };

        vm = await LoadedWizardOver(handler, FakeOffer());
        await vm.StartAsync(vm.Offers.Single());

        cancelledFromState.Should().Be(
            DeviceOnboardingSessionState.Pending, "the stop must reach the endpoint while the row is still cancellable");

        var afterwards = await _apiClient.GetSessionAsync("sess-e2");
        afterwards.Status.Should().Be(
            DeviceOnboardingSessionState.Cancelled,
            "the cancel GENUINELY aborts the backend session, verifiable against GET /session/{id} — not merely "
            + "a local teardown that leaves the row squatting `pending` for the idle TTL");
        vm.HasOutcome.Should().BeFalse("a stop the user asked for is silent, not a failure");
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
    }

    [Fact]
    public async Task TheNotHasOutcomeConjunct_SuppressesTheStopUnderATerminalBodyOnAStillPendingRow()
    {
        _apiClient.SessionHandler = (id, _) => Task.FromResult(Session(id, DeviceOnboardingSessionState.Pending));

        FakeOnboardingHandler? handler = null;
        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = (_, _) =>
            {
                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-stuck");
                return Task.FromResult<string?>("sess-stuck");
            },
        };

        var vm = await LoadedWizardOver(handler, FakeOffer());
        await vm.StartAsync(vm.Offers.Single());

        vm.Step.Should().Be(OnboardingWizardStep.FindingIt, "the row never left pending, so the spine never left step 2");
        vm.IsCommitting.Should().BeFalse("nothing ever handed off");
        vm.SessionStatus.Should().Be(DeviceOnboardingSessionState.Pending, "…and the row is still one a cancel accepts");
        vm.HasOutcome.Should().BeTrue("the bounded poll ended in a terminal body");

        vm.CanStop.Should().BeFalse(
            "!HasOutcome is the ONLY conjunct suppressing the button here. Without it a live 'Stop searching' would "
            + "render under a failure body — an affordance offering to stop something the screen has just said is "
            + "over");
        vm.StopCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task TheSessionStateConjunct_SuppressesTheStopTheInstantTheRowLeavesPending()
    {
        FakeOnboardingHandler? handler = null;
        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = (_, _) =>
            {
                handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-move");
                return Task.FromResult<string?>("sess-move");
            },
        };

        var polls = 0;
        _apiClient.SessionHandler = (id, _) =>
        {
            polls++;
            return Task.FromResult(polls == 1
                ? Session(id, DeviceOnboardingSessionState.Commissioning)
                : Session(id, DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));
        };

        var vm = await LoadedWizardOver(handler, FakeOffer());

        var observed = new List<(DeviceOnboardingSessionState? Status, OnboardingWizardStep Step, bool CanStop, bool Committing)>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OnboardingViewModel.SessionStatus))
            {
                observed.Add((vm.SessionStatus, vm.Step, vm.CanStop, vm.IsCommitting));
            }
        };

        await vm.StartAsync(vm.Offers.Single());

        var theTick = observed
            .Where(o => o.Status == DeviceOnboardingSessionState.Commissioning && o.Step == OnboardingWizardStep.FindingIt)
            .ToList();

        theTick.Should().NotBeEmpty(
            "the assignment order inside ApplySessionStatus must still make this instant observable — if it stopped "
            + "being, this test would pass vacuously and the conjunct would be untested again");
        theTick[0].Committing.Should().BeFalse("no hand-off was reported, so the latch cannot be what suppresses it");
        theTick[0].CanStop.Should().BeFalse(
            "`SessionStatus is null or Pending` is the ONLY conjunct suppressing the button at this tick: the step "
            + "still says FindingIt, there is no outcome and the latch is clear. The backend REFUSES a cancel from "
            + "commissioning, so offering one would be an affordance lie");
    }

    [Theory]
    [InlineData(DeviceOnboardingSessionState.Failed)]
    [InlineData(DeviceOnboardingSessionState.Succeeded)]
    [InlineData(DeviceOnboardingSessionState.Unknown)]
    public async Task NoTerminalOutcomeRaisesAnAlertOrAPrompt(DeviceOnboardingSessionState terminal)
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        _apiClient.SessionHandler = (id, _) => Task.FromResult(Session(
            id,
            terminal,
            terminal == DeviceOnboardingSessionState.Failed
                ? DeviceOnboardingFailureReasonKind.Terminal
                : DeviceOnboardingFailureReasonKind.None));

        var vm = await LoadedWizardOver(handler, FakeOffer());
        await vm.StartAsync(vm.Offers.Single());

        vm.HasOutcome.Should().BeTrue("{0} is terminal and must produce a typed body", terminal);
        _dialogService.Alerts.Should().BeEmpty("{0} renders a step-shaped body, never a modal", terminal);
        _dialogService.Prompts.Should().BeEmpty(
            "…and never a PROMPT either. A prompt is a modal that also collects input, so the source scan "
            + "and the behavioural half look for prompts as well as DisplayAlertAsync");
    }

    [Fact]
    public async Task TheZeroDialogAssertionIsMeasuredAgainstAFakeThatCanSeeBothMembersOfTheSeam()
    {
        var vm = await LoadedWizardOver(new FakeOnboardingHandler("k"), FakeOffer());
        var unknownKind = new DeviceOnboardingOfferDto("not-a-kind", Guid.NewGuid(), "Mystery", new DeviceOnboardingContextDto());

        await vm.StartAsync(new OnboardingOfferItem(unknownKind, "Mystery"));

        _dialogService.Alerts.Should().ContainSingle(
            "the unrecognised-kind refusal is the ONE allowlisted dialog — a refusal to ENTER the wizard, raised "
            + "before any session, step or outcome exists")
            .Which.Title.Should().Be("Update required");

        await _dialogService.DisplayPromptAsync("Name this device", "What should Reeve call it?");

        _dialogService.Prompts.Should().ContainSingle(
            "the fake must be able to SEE a prompt, or `Prompts.Should().BeEmpty()` is an assertion about a list "
            + "nothing can ever add to")
            .Which.Title.Should().Be("Name this device");
    }

    private sealed class ContractClock : TimeProvider
    {
        private static readonly DateTimeOffset Origin = new(2026, 7, 27, 10, 0, 0, TimeSpan.Zero);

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
                timer.FireDue(Now());
            }
        }

        private long Now()
        {
            lock (gate)
            {
                return ticks;
            }
        }

        private sealed class TickTimer(ContractClock owner, TimerCallback callback, object? state) : ITimer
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
}
