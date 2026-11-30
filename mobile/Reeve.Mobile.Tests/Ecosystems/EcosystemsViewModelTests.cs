using System.Net;
using System.Text;
using AwesomeAssertions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.Ecosystems;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class EcosystemsViewModelTests
{
    private const string StatusPath = "/api/integrations/matter-bridge";
    private const string OpenPath = "/api/integrations/matter-bridge/commissioning/open";

    private static readonly DateTimeOffset Now = new(2026, 7, 25, 12, 0, 0, TimeSpan.Zero);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            return Task.FromResult(responder(request));
        }
    }

    private sealed class GatedHandler(Task gate, Action onOpen) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == OpenPath)
            {
                onOpen();
                await gate;
            }

            return Json(HttpStatusCode.OK, Snapshot());
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset now = Now;

        public override DateTimeOffset GetUtcNow()
        {
            lock (gate)
            {
                return now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (gate)
            {
                timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        public int LiveTimers
        {
            get
            {
                lock (gate)
                {
                    return timers.Count(t => !t.Disposed);
                }
            }
        }

        public void Advance(TimeSpan by)
        {
            ManualTimer[] snapshot;
            lock (gate)
            {
                now += by;
                snapshot = [.. timers];
            }

            foreach (var timer in snapshot)
            {
                timer.FireDue(GetUtcNow());
            }
        }

        private sealed class ManualTimer(ManualClock owner, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? dueAt;
            private TimeSpan period;

            public bool Disposed { get; private set; }

            public bool Change(TimeSpan due, TimeSpan every)
            {
                lock (owner.gate)
                {
                    dueAt = due == Timeout.InfiniteTimeSpan ? null : owner.now + due;
                    period = every == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : every;
                }

                return true;
            }

            public void FireDue(DateTimeOffset at)
            {
                while (true)
                {
                    lock (owner.gate)
                    {
                        if (Disposed || dueAt is not { } due || due > at)
                        {
                            return;
                        }

                        dueAt = period > TimeSpan.Zero ? due + period : null;
                    }

                    callback(state);
                }
            }

            public void Dispose()
            {
                lock (owner.gate)
                {
                    Disposed = true;
                    dueAt = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static string Snapshot(
        bool windowOpen = true,
        string? windowKind = "enhanced",
        string? qr = "MT:Y.K9042C00KA0648G00",
        string? manual = "34970112332",
        string? expiresAtUtc = "2026-07-25T12:15:00Z",
        int vendorId = 0xFFF1,
        int productId = 0x8001,
        bool commissioned = false) =>
        $$"""
        {
          "commissioned": {{(commissioned ? "true" : "false")}},
          "windowOpen": {{(windowOpen ? "true" : "false")}},
          "vendorId": {{vendorId}},
          "productId": {{productId}},
          "windowKind": {{(windowKind is null ? "null" : $"\"{windowKind}\"")}},
          "qrCodePayload": {{(qr is null ? "null" : $"\"{qr}\"")}},
          "manualPairingCode": {{(manual is null ? "null" : $"\"{manual}\"")}},
          "windowExpiresAtUtc": {{(expiresAtUtc is null ? "null" : $"\"{expiresAtUtc}\"")}}
        }
        """;

    private static string StatusEnvelope(string? commissioning) =>
        $$"""
        {
          "config": {
            "enabled": true,
            "instanceId": "bridge-1",
            "bridgeIdentityId": "11111111-1111-1111-1111-111111111111",
            "vendorId": 65521,
            "productId": 32769,
            "fabricLabel": null,
            "exposeCoordinators": false,
            "commandTimeoutMs": 5000
          },
          "healthStatus": "healthy",
          "healthMessage": null,
          "lastSuccessfulCheckAtUtc": null,
          "commissioning": {{commissioning ?? "null"}},
          "fabrics": [],
          "preflight": []
        }
        """;

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record Sut(
        EcosystemsViewModel Vm,
        StubHandler Handler,
        FakeNavigator Navigator,
        ManualClock Clock,
        FakeSessionManager Session);

    private static Sut Build(
        Func<HttpResponseMessage> onRead,
        Func<HttpResponseMessage>? onOpen = null)
    {
        var handler = new StubHandler(request =>
            request.RequestUri!.AbsolutePath == OpenPath
                ? (onOpen ?? onRead)()
                : onRead());

        var session = new FakeSessionManager();
        var clock = new ManualClock();
        var navigator = new FakeNavigator();
        var client = new EcosystemsApiClient(new HttpClient(handler), session);

        return new Sut(new EcosystemsViewModel(client, navigator, clock), handler, navigator, clock, session);
    }

    private static Sut Read(string? commissioning) =>
        Build(() => Json(HttpStatusCode.OK, StatusEnvelope(commissioning)));

    [Fact]
    public async Task Entry_reads_the_bridge_status_and_never_opens_a_window()
    {
        var sut = Read(Snapshot());

        await sut.Vm.InitializeAsync();

        sut.Handler.Requests.Should().ContainSingle("entry makes exactly one request");
        sut.Handler.Requests[0].Should().Be((HttpMethod.Get, StatusPath));
        sut.Handler.Requests.Should().NotContain(
            r => r.Path == OpenPath,
            "opening on entry revokes any live window and mints a NEW code — it would invalidate the very QR the "
            + "user came back to finish scanning");
    }

    [Fact]
    public async Task Re_entering_repeatedly_still_only_ever_reads()
    {
        var sut = Read(Snapshot());

        await sut.Vm.InitializeAsync();
        await sut.Vm.InitializeAsync();
        await sut.Vm.InitializeAsync();

        sut.Handler.Requests.Should().NotBeEmpty().And.OnlyContain(
            r => r.Method == HttpMethod.Get && r.Path == StatusPath,
            "backgrounding and returning re-reads; it must never re-open");
    }

    [Fact]
    public async Task Opening_happens_only_from_the_explicit_show_code_action()
    {
        var sut = Build(
            onRead: () => Json(HttpStatusCode.OK, StatusEnvelope(Snapshot(windowOpen: false, windowKind: null, qr: null, manual: null, expiresAtUtc: null))),
            onOpen: () => Json(HttpStatusCode.OK, Snapshot()));

        await sut.Vm.InitializeAsync();
        sut.Vm.Phase.Should().Be(EcosystemsPhase.NotReadyYet);
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.ShowCode, "the one action offered is to open a window");

        await sut.Vm.RunActionAsync();

        sut.Handler.Requests.Should().HaveCount(2);
        sut.Handler.Requests[1].Should().Be((HttpMethod.Post, OpenPath));
        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady);
        sut.Vm.QrPayload.Should().Be("MT:Y.K9042C00KA0648G00");
        sut.Vm.ManualCode.Should().Be("34970112332");
        sut.Vm.HasManualCode.Should().BeTrue();
    }

    [Fact]
    public async Task An_enhanced_window_renders_a_countdown_as_a_human_duration()
    {
        var sut = Read(Snapshot(windowKind: "enhanced", expiresAtUtc: "2026-07-25T12:15:00Z"));

        await sut.Vm.InitializeAsync();

        sut.Vm.ShowsCountdown.Should().BeTrue("an enhanced window really does auto-close");
        sut.Vm.CountdownText.Should().Be("Open for 15 more minutes");
    }

    [Fact]
    public async Task An_initial_window_renders_NO_countdown_even_though_the_expiry_field_is_populated()
    {
        var sut = Read(Snapshot(windowKind: "initial", expiresAtUtc: "2026-07-25T12:15:00Z"));

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady, "the code is perfectly usable — only the deadline is fiction");
        sut.Vm.ShowsCountdown.Should().BeFalse("no timer at all for a first-ever pairing");
        sut.Vm.CountdownText.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("supercharged")]
    [InlineData("Enhanced-v2")]
    public async Task An_unrecognised_window_kind_is_treated_as_initial_and_renders_no_countdown(string? kind)
    {
        var sut = Read(Snapshot(windowKind: kind, expiresAtUtc: "2026-07-25T12:15:00Z"));

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady);
        sut.Vm.ShowsCountdown.Should().BeFalse($"'{kind}' is not the one kind with an enforced deadline");
    }

    [Fact]
    public async Task The_countdown_is_case_insensitive_about_the_one_kind_it_recognises()
    {
        var sut = Read(Snapshot(windowKind: "ENHANCED", expiresAtUtc: "2026-07-25T12:05:00Z"));

        await sut.Vm.InitializeAsync();

        sut.Vm.ShowsCountdown.Should().BeTrue();
    }

    [Fact]
    public async Task An_enhanced_window_with_an_unparseable_expiry_renders_no_countdown_rather_than_a_guess()
    {
        var sut = Read(Snapshot(windowKind: "enhanced", expiresAtUtc: "soon"));

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady, "the code itself is fine");
        sut.Vm.ShowsCountdown.Should().BeFalse("an unreadable deadline is no deadline, never an invented one");
    }

    [Fact]
    public async Task The_countdown_is_never_a_raw_or_iso_timestamp()
    {
        var sut = Read(Snapshot(windowKind: "enhanced", expiresAtUtc: "2026-07-25T12:04:00Z"));

        await sut.Vm.InitializeAsync();

        sut.Vm.CountdownText.Should().Be("Open for 4 more minutes");
        sut.Vm.CountdownText.Should().NotContain("2026", "user-facing copy bans ISO timestamps; this is a duration");
        sut.Vm.CountdownText.Should().NotContain(":", "a clock time would also mean rendering local time outside the one converter");
        sut.Vm.CountdownText.Should().NotContain("Z");
    }

    [Theory]
    [InlineData(1, "Open for 1 more second")]
    [InlineData(2, "Open for 2 more seconds")]
    [InlineData(59, "Open for 59 more seconds")]
    [InlineData(60, "Open for 1 more minute")]
    [InlineData(119, "Open for 1 more minute")]
    [InlineData(120, "Open for 2 more minutes")]
    [InlineData(901, "Open for 15 more minutes")]
    [InlineData(0.001, "Open for 1 more second")]
    [InlineData(0.4, "Open for 1 more second")]
    [InlineData(0.75, "Open for 1 more second")]
    [InlineData(0.999, "Open for 1 more second")]
    [InlineData(1.9, "Open for 1 more second")]
    [InlineData(59.9, "Open for 59 more seconds")]
    [InlineData(60.9, "Open for 1 more minute")]
    [InlineData(119.9, "Open for 1 more minute")]
    public void The_duration_readout_rounds_DOWN_so_it_never_promises_time_the_window_does_not_have(double seconds, string expected) =>
        EcosystemsViewModel.DescribeRemaining(TimeSpan.FromSeconds(seconds)).Should().Be(expected);

    [Fact]
    public async Task The_countdown_ticks_and_flips_to_the_expired_cause_when_it_reaches_zero()
    {
        var sut = Read(Snapshot(windowKind: "enhanced", expiresAtUtc: "2026-07-25T12:00:30.400Z"));

        await sut.Vm.InitializeAsync();
        sut.Vm.CountdownText.Should().Be("Open for 30 more seconds");

        sut.Clock.Advance(TimeSpan.FromSeconds(20));
        sut.Vm.CountdownText.Should().Be("Open for 10 more seconds");
        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady);

        sut.Clock.Advance(TimeSpan.FromSeconds(10));
        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady, "the window has NOT closed yet");
        sut.Vm.QrPayload.Should().NotBeEmpty("the code on screen is still live and still scannable");
        sut.Vm.CountdownText.Should().Be(
            "Open for 1 more second",
            "a live QR may never be captioned with zero time left");

        sut.Clock.Advance(TimeSpan.FromSeconds(1));

        sut.Vm.Phase.Should().Be(EcosystemsPhase.NotReadyYet, "the enforced window really has closed");
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.ExpiredTitle);
        sut.Vm.QrPayload.Should().BeEmpty("a code that no longer works must leave the screen");
        sut.Vm.ShowsCountdown.Should().BeFalse();
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.ShowCode, "the one action is to open a fresh one");
    }

    [Fact]
    public async Task Leaving_the_screen_stops_the_ticker_AND_takes_the_code_with_it()
    {
        var sut = Read(Snapshot(windowKind: "enhanced", expiresAtUtc: "2026-07-25T12:10:00Z"));
        await sut.Vm.InitializeAsync();
        sut.Clock.LiveTimers.Should().Be(1);
        sut.Vm.QrPayload.Should().NotBeEmpty();
        sut.Vm.CountdownText.Should().Be("Open for 10 more minutes");

        sut.Vm.Deactivate();

        sut.Clock.LiveTimers.Should().Be(0, "no timer may outlive the screen that owns it");
        sut.Vm.Phase.Should().Be(EcosystemsPhase.Reading,
            "ClearCode alone leaves Phase == CodeReady, which renders the plate with an empty payload — the very "
            + "state ApplyState refuses; the screen must fall back to the honest entry text");
        sut.Vm.HasCode.Should().BeFalse();
        sut.Vm.QrPayload.Should().BeEmpty("a credential must not survive the screen that showed it");
        sut.Vm.ManualCode.Should().BeEmpty();
        sut.Vm.HasManualCode.Should().BeFalse();
        sut.Vm.ShowsCountdown.Should().BeFalse("a stopped ticker must never keep asserting a duration");
        sut.Vm.CountdownText.Should().BeEmpty();

        sut.Clock.Advance(TimeSpan.FromMinutes(20));
        sut.Vm.CountdownText.Should().BeEmpty("a disposed ticker cannot still be writing");
    }

    [Fact]
    public async Task A_resumed_screen_shows_nothing_it_has_not_just_re_verified_rather_than_a_lapsed_code()
    {
        var sut = Read(Snapshot(windowKind: "enhanced", expiresAtUtc: "2026-07-25T12:10:00Z"));
        await sut.Vm.InitializeAsync();
        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady);

        sut.Vm.Deactivate();
        sut.Clock.Advance(TimeSpan.FromMinutes(30));

        sut.Vm.Phase.Should().Be(EcosystemsPhase.Reading);
        sut.Vm.QrPayload.Should().BeEmpty("the window really has lapsed and nothing has re-checked it");
        sut.Vm.ShowsCountdown.Should().BeFalse();
        sut.Vm.CountdownText.Should().BeEmpty();

        await sut.Vm.InitializeAsync();

        sut.Handler.Requests.Should().NotBeEmpty().And.OnlyContain(r => r.Method == HttpMethod.Get && r.Path == StatusPath);
        sut.Vm.Phase.Should().Be(EcosystemsPhase.NotReadyYet, "the fixture's deadline is now behind the clock");
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.ExpiredTitle);
    }

    [Fact]
    public async Task Coming_back_to_a_window_that_is_still_open_repaints_the_code_and_re_arms_the_ticker()
    {
        var sut = Read(Snapshot(windowKind: "enhanced", expiresAtUtc: "2026-07-25T12:10:00Z"));
        await sut.Vm.InitializeAsync();

        sut.Vm.Deactivate();
        sut.Clock.Advance(TimeSpan.FromMinutes(4));
        sut.Vm.QrPayload.Should().BeEmpty();

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady);
        sut.Vm.QrPayload.Should().Be("MT:Y.K9042C00KA0648G00", "the window never closed, so the read hands it back");
        sut.Vm.CountdownText.Should().Be("Open for 6 more minutes", "and the readout reflects the time actually left");
        sut.Clock.LiveTimers.Should().Be(1, "the ticker is live again, so the code can still expire itself on screen");

        sut.Clock.Advance(TimeSpan.FromMinutes(7));
        sut.Vm.Phase.Should().Be(EcosystemsPhase.NotReadyYet);
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.ExpiredTitle);
    }

    [Fact]
    public async Task The_entry_read_drops_the_previous_code_BEFORE_it_waits_on_the_network()
    {
        var reads = 0;
        EcosystemsViewModel? vm = null;
        var observedDuringSecondRead = default((EcosystemsPhase Phase, string Qr, bool ShowsCountdown, string Countdown)?);

        var handler = new StubHandler(_ =>
        {
            if (++reads == 2)
            {
                observedDuringSecondRead = (vm!.Phase, vm.QrPayload, vm.ShowsCountdown, vm.CountdownText);
            }

            return Json(HttpStatusCode.OK, StatusEnvelope(Snapshot(windowKind: "enhanced", expiresAtUtc: "2026-07-25T12:10:00Z")));
        });

        vm = new EcosystemsViewModel(
            new EcosystemsApiClient(new HttpClient(handler), new FakeSessionManager()),
            new FakeNavigator(),
            new ManualClock());

        await vm.InitializeAsync();
        vm.QrPayload.Should().NotBeEmpty();

        await vm.InitializeAsync();

        observedDuringSecondRead.Should().NotBeNull();
        observedDuringSecondRead!.Value.Phase.Should().Be(EcosystemsPhase.Reading,
            "until this read answers, nothing on screen has been verified");
        observedDuringSecondRead.Value.Qr.Should().BeEmpty("the previous code is not evidence about the current window");
        observedDuringSecondRead.Value.ShowsCountdown.Should().BeFalse();
        observedDuringSecondRead.Value.Countdown.Should().BeEmpty();
    }

    [Fact]
    public async Task A_read_that_lands_after_the_user_has_left_paints_no_code_and_arms_no_ticker()
    {
        EcosystemsViewModel? vm = null;
        var clock = new ManualClock();
        var reads = 0;
        var handler = new StubHandler(_ =>
        {
            if (++reads == 1)
            {
                vm!.Deactivate();
                vm.Deactivate();
            }

            return Json(HttpStatusCode.OK, StatusEnvelope(Snapshot(windowKind: "enhanced", expiresAtUtc: "2026-07-25T12:10:00Z")));
        });

        vm = new EcosystemsViewModel(
            new EcosystemsApiClient(new HttpClient(handler), new FakeSessionManager()),
            new FakeNavigator(),
            clock);

        await vm.InitializeAsync();

        clock.LiveTimers.Should().Be(0, "no timer may outlive the screen that owns it, including one armed by a late answer");
        vm.Phase.Should().Be(EcosystemsPhase.Reading, "the screen is gone; nothing may put it back into CodeReady");
        vm.QrPayload.Should().BeEmpty("a credential must not be re-materialised on a page the user has left");
        vm.ManualCode.Should().BeEmpty();
        vm.HasManualCode.Should().BeFalse();
        vm.ShowsCountdown.Should().BeFalse();
        vm.CountdownText.Should().BeEmpty();

        clock.Advance(TimeSpan.FromMinutes(3));
        vm.CountdownText.Should().BeEmpty("a ticker that was never armed cannot be writing");

        await vm.InitializeAsync();
        vm.Phase.Should().Be(EcosystemsPhase.CodeReady, "a fresh read owns the current generation and projects normally");
        vm.QrPayload.Should().Be("MT:Y.K9042C00KA0648G00");
    }

    [Fact]
    public async Task An_open_that_lands_after_the_user_has_left_paints_no_code_and_arms_no_ticker()
    {
        EcosystemsViewModel? vm = null;
        var clock = new ManualClock();
        var handler = new StubHandler(_ =>
        {
            vm!.Deactivate();
            return Json(HttpStatusCode.OK, Snapshot(windowKind: "enhanced", expiresAtUtc: "2026-07-25T12:10:00Z"));
        });

        vm = new EcosystemsViewModel(
            new EcosystemsApiClient(new HttpClient(handler), new FakeSessionManager()),
            new FakeNavigator(),
            clock);

        await vm.ShowCodeAsync();

        clock.LiveTimers.Should().Be(0, "an open that answers after teardown may not arm a ticker either");
        vm.Phase.Should().Be(EcosystemsPhase.Reading);
        vm.QrPayload.Should().BeEmpty();
        vm.ShowsCountdown.Should().BeFalse();
        handler.Requests.Should().ContainSingle("the discarded answer must not provoke a second open, which would revoke the window it may have minted");
        handler.Requests[0].Should().Be((HttpMethod.Post, OpenPath));
    }

    [Fact]
    public async Task Leaving_a_state_that_offered_to_open_a_window_retires_the_offer_and_its_label_together()
    {
        var sut = Build(
            onRead: () => Json(HttpStatusCode.OK, StatusEnvelope(Snapshot(windowOpen: false, windowKind: null, qr: null, manual: null, expiresAtUtc: null))),
            onOpen: () => Json(HttpStatusCode.OK, Snapshot()));

        await sut.Vm.InitializeAsync();
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.ShowCode);
        sut.Vm.ActionLabel.Should().Be(EcosystemsViewModel.ShowCodeActionLabel);

        sut.Vm.Deactivate();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.Reading);
        sut.Vm.ActionLabel.Should().BeEmpty();
        sut.Vm.ActionKind.Should().Be(
            EcosystemsAction.CheckAgain,
            "the resting kind is the non-mutating one; an unlabelled offer must never still be the open");

        await sut.Vm.RunActionAsync();

        sut.Handler.Requests.Should().NotBeEmpty().And.OnlyContain(
            r => r.Method == HttpMethod.Get && r.Path == StatusPath,
            "whatever the resting action does, it may not mint a window without the user having tapped a label saying so");
    }

    [Fact]
    public async Task A_code_on_screen_never_leaves_the_open_wired_up_behind_an_empty_label()
    {
        var sut = Build(
            onRead: () => Json(HttpStatusCode.OK, StatusEnvelope(Snapshot(windowOpen: false, windowKind: null, qr: null, manual: null, expiresAtUtc: null))),
            onOpen: () => Json(HttpStatusCode.OK, Snapshot(windowKind: "initial")));

        await sut.Vm.InitializeAsync();
        await sut.Vm.RunActionAsync();
        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady);

        sut.Vm.ActionLabel.Should().BeEmpty("there is no cause on screen, so there is no action to offer");
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.CheckAgain);

        await sut.Vm.RunActionAsync();

        sut.Handler.Requests.Should().HaveCount(3);
        sut.Handler.Requests[2].Should().Be(
            (HttpMethod.Get, StatusPath),
            "with a code on screen the resting action must not be the one that revokes it");
        sut.Handler.Requests.Should().ContainSingle(r => r.Path == OpenPath, "exactly one open, the one that was tapped for");
    }

    private static readonly Dictionary<EcosystemsFailureReason, (string Title, string Detail, EcosystemsAction Action, string Label)> ExpectedFailureCopy =
        new()
        {
            [EcosystemsFailureReason.BridgeNotConnected] = (
                EcosystemsViewModel.NotSetUpTitle, EcosystemsViewModel.NotSetUpDetail,
                EcosystemsAction.CheckAgain, EcosystemsViewModel.CheckAgainActionLabel),
            [EcosystemsFailureReason.NotPermitted] = (
                EcosystemsViewModel.NotAllowedTitle, EcosystemsViewModel.NotAllowedDetail,
                EcosystemsAction.Close, EcosystemsViewModel.CloseActionLabel),
            [EcosystemsFailureReason.SessionExpired] = (
                EcosystemsViewModel.SignedOutTitle, EcosystemsViewModel.SignedOutDetail,
                EcosystemsAction.Close, EcosystemsViewModel.CloseActionLabel),
            [EcosystemsFailureReason.Unreachable] = (
                EcosystemsViewModel.UnreachableTitle, EcosystemsViewModel.UnreachableDetail,
                EcosystemsAction.CheckAgain, EcosystemsViewModel.CheckAgainActionLabel),
            [EcosystemsFailureReason.OutcomeUnknown] = (
                EcosystemsViewModel.OutcomeUnknownTitle, EcosystemsViewModel.OutcomeUnknownDetail,
                EcosystemsAction.CheckAgain, EcosystemsViewModel.CheckAgainActionLabel),
            [EcosystemsFailureReason.OpenRefused] = (
                EcosystemsViewModel.OpenRefusedTitle, EcosystemsViewModel.OpenRefusedDetail,
                EcosystemsAction.CheckAgain, EcosystemsViewModel.CheckAgainActionLabel),
        };

    [Fact]
    public void Every_failure_reason_maps_to_a_cause_and_one_action_that_somebody_chose_for_it()
    {
        ExpectedFailureCopy.Keys.Should().BeEquivalentTo(
            Enum.GetValues<EcosystemsFailureReason>(),
            "a reason with no entry here is a reason nobody has written copy for; the wizard needs a cause plus exactly one "
            + "action for every failure it can reach");

        foreach (var (reason, expected) in ExpectedFailureCopy)
        {
            var actual = EcosystemsViewModel.DescribeFailure(reason);

            actual.Title.Should().Be(expected.Title, "the cause for {0}", reason);
            actual.Detail.Should().Be(expected.Detail, "the detail for {0}", reason);
            actual.Action.Should().Be(expected.Action, "the one action for {0}", reason);
            actual.ActionLabel.Should().Be(expected.Label, "the action's label for {0}", reason);
            actual.Title.Should().NotBeEmpty();
            actual.Detail.Should().NotBeEmpty();
            actual.ActionLabel.Should().NotBeEmpty("an action with no label is not an offer the user can read");
        }

        Enum.GetValues<EcosystemsFailureReason>()
            .Select(r => EcosystemsViewModel.DescribeFailure(r))
            .Select(c => (c.Title, c.Detail))
            .Should().OnlyHaveUniqueItems("two reasons sharing one explanation means one of them is not being explained");
    }

    [Fact]
    public void Exactly_one_reason_may_promise_that_nothing_has_been_changed_and_it_is_the_reads_own()
    {
        var promising = Enum.GetValues<EcosystemsFailureReason>()
            .Where(r => EcosystemsViewModel.DescribeFailure(r).Detail
                .Contains("Nothing has been changed", StringComparison.OrdinalIgnoreCase))
            .ToList();

        promising.Should().Equal(
            [EcosystemsFailureReason.Unreachable],
            "only the READ changes nothing, so only its own failure may say so");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(6)]
    [InlineData(99)]
    public void A_reason_this_build_has_never_heard_of_names_the_doubt_instead_of_asserting_a_negative(int? raw)
    {
        var described = EcosystemsViewModel.DescribeFailure((EcosystemsFailureReason?)raw);

        described.Title.Should().Be(EcosystemsViewModel.OutcomeUnknownTitle);
        described.Detail.Should().Be(EcosystemsViewModel.OutcomeUnknownDetail);
        described.Detail.Should().NotContainEquivalentOf(
            "nothing has been changed",
            "an unmapped reason may have been seen while opening; the wizard cannot assert that it was not");
        described.Action.Should().Be(
            EcosystemsAction.CheckAgain,
            "a read settles the doubt and cannot revoke anything; a second open could");
        described.ActionLabel.Should().Be(EcosystemsViewModel.CheckAgainActionLabel);
    }

    [Fact]
    public async Task A_lapsed_enhanced_window_advertised_as_open_is_treated_as_closed()
    {
        var sut = Read(Snapshot(windowOpen: true, windowKind: "enhanced", expiresAtUtc: "2026-07-25T11:59:00Z"));

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.NotReadyYet);
        sut.Vm.HasCode.Should().BeFalse();
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.ExpiredTitle);
        sut.Vm.QrPayload.Should().BeEmpty();
    }

    [Fact]
    public async Task An_initial_window_advertised_as_open_stays_open_because_it_has_no_deadline_to_miss()
    {
        var sut = Read(Snapshot(windowOpen: true, windowKind: "initial", expiresAtUtc: "2026-07-25T11:00:00Z"));

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady,
            "for a first pairing the expiry is not enforced, so a past value must not close the window");
        sut.Vm.ShowsCountdown.Should().BeFalse();
    }

    [Fact]
    public async Task A_closed_window_is_not_ready_yet_with_one_action_that_opens_one()
    {
        var sut = Read(Snapshot(windowOpen: false, windowKind: null, qr: null, manual: null, expiresAtUtc: null));

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.NotReadyYet);
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.NoCodeYetTitle);
        sut.Vm.CauseDetail.Should().Be(EcosystemsViewModel.NoCodeYetDetail);
        sut.Vm.ActionLabel.Should().Be(EcosystemsViewModel.ShowCodeActionLabel);
        sut.Vm.ShowsCause.Should().BeTrue();
    }

    [Fact]
    public async Task A_200_carrying_a_null_snapshot_is_not_ready_yet_with_a_re_read_action()
    {
        var sut = Read(commissioning: null);

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.NotReadyYet);
        sut.Vm.IsReading.Should().BeFalse("the screen answers; it does not keep spinning");
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.NoAnswerTitle);
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.CheckAgain);
        sut.Vm.ActionLabel.Should().Be(EcosystemsViewModel.CheckAgainActionLabel);
    }

    [Fact]
    public async Task Re_reading_from_the_no_answer_state_reads_again_rather_than_opening()
    {
        var sut = Read(commissioning: null);
        await sut.Vm.InitializeAsync();

        await sut.Vm.RunActionAsync();

        sut.Handler.Requests.Should().NotBeEmpty().And.OnlyContain(r => r.Method == HttpMethod.Get,
            "'Check again' is a read; a bridge that has not answered is not a reason to mint a code");
    }

    [Fact]
    public async Task An_open_window_that_sent_no_payload_says_so_instead_of_drawing_an_empty_plate()
    {
        var sut = Read(Snapshot(windowOpen: true, windowKind: "initial", qr: null, manual: null));

        await sut.Vm.InitializeAsync();

        sut.Vm.HasCode.Should().BeFalse();
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.CodeMissingTitle);
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.ShowCode);
    }

    [Fact]
    public async Task A_missing_manual_code_hides_only_the_manual_code_and_keeps_the_scannable_one()
    {
        var sut = Read(Snapshot(manual: null));

        await sut.Vm.InitializeAsync();

        sut.Vm.HasCode.Should().BeTrue();
        sut.Vm.HasManualCode.Should().BeFalse();
        sut.Vm.ManualCode.Should().BeEmpty();
    }

    [Fact]
    public async Task The_uncertified_warning_reads_the_vendor_and_product_ids_off_the_response()
    {
        var shipped = Read(Snapshot(vendorId: 0xFFF1, productId: 0x8001));
        await shipped.Vm.InitializeAsync();
        shipped.Vm.UncertifiedDetail.Should().Contain("0xFFF1").And.Contain("0x8001");

        var reconfigured = Read(Snapshot(vendorId: 0x1234, productId: 0x00AB));
        await reconfigured.Vm.InitializeAsync();
        reconfigured.Vm.UncertifiedDetail.Should().Contain("0x1234").And.Contain("0x00AB");
        reconfigured.Vm.UncertifiedDetail.Should().NotContain("0xFFF1").And.NotContain("0x8001");
    }

    [Fact]
    public async Task The_ids_are_available_even_when_the_window_is_closed()
    {
        var sut = Read(Snapshot(windowOpen: false, vendorId: 0x4242, productId: 0x0007));

        await sut.Vm.InitializeAsync();

        sut.Vm.UncertifiedDetail.Should().Contain("0x4242").And.Contain("0x0007");
    }

    [Fact]
    public async Task A_400_says_the_bridge_is_not_set_up_and_does_not_repeat_the_servers_run_a_container_advice()
    {
        var sut = Build(() => Json(HttpStatusCode.BadRequest, """{"detail":"The Matter bridge is not connected. Enable it and ensure the sidecar is running, then retry."}"""));

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.Blocked);
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.NotSetUpTitle);
        sut.Vm.CauseDetail.Should().Be(EcosystemsViewModel.NotSetUpDetail);
        sut.Vm.CauseDetail.Should().NotContain("sidecar", "a phone user cannot run a container; the copy must not tell them to");
        sut.Vm.CauseDetail.Should().NotContain("container");
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.CheckAgain);
    }

    [Fact]
    public async Task A_403_says_the_account_cannot_do_this_and_offers_leaving()
    {
        var sut = Build(() => Json(HttpStatusCode.Forbidden, "{}"));

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.Blocked);
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.NotAllowedTitle);
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.Close,
            "there is nothing on this phone that can grant the permission, so the honest action is leaving");
    }

    [Fact]
    public async Task A_401_reports_the_signed_out_session_and_the_client_has_already_torn_it_down()
    {
        var sut = Build(() => Json(HttpStatusCode.Unauthorized, "{}"));

        await sut.Vm.InitializeAsync();

        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.SignedOutTitle);
        sut.Session.UnauthorizedNotifications.Should().Be(1);
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.Close);
    }

    [Fact]
    public async Task An_unreachable_home_server_reports_not_knowing_rather_than_no()
    {
        var sut = Build(() => Json(HttpStatusCode.InternalServerError, "{}"));

        await sut.Vm.InitializeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.Blocked);
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.UnreachableTitle);
        sut.Vm.CauseDetail.Should().Be(EcosystemsViewModel.UnreachableDetail);
        sut.Vm.CauseDetail.Should().Contain(
            "Nothing has been changed",
            "the ENTRY path is a read, so the reassurance is a fact here — and it is the one place it may be said");
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.CheckAgain);
    }

    [Theory]
    [InlineData("a 500 from the open route", true)]
    [InlineData("a 200 whose body cannot be read", false)]
    public async Task A_failure_seen_while_OPENING_never_claims_nothing_has_been_changed(string scenario, bool serverError)
    {
        var sut = Build(() => serverError
            ? Json(HttpStatusCode.InternalServerError, "{}")
            : Json(HttpStatusCode.OK, "<html>proxy interstitial</html>"));

        await sut.Vm.ShowCodeAsync();

        sut.Vm.Phase.Should().Be(EcosystemsPhase.Blocked);
        sut.Vm.CauseDetail.Should().NotContainEquivalentOf(
            "nothing has been changed",
            "after {0} a window may in fact have been opened; the wizard cannot assert that it was not", scenario);
        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.OutcomeUnknownTitle);
        sut.Vm.CauseDetail.Should().Be(EcosystemsViewModel.OutcomeUnknownDetail);
    }

    [Fact]
    public async Task The_unknown_outcome_offers_a_re_read_that_settles_it_and_never_a_second_open()
    {
        var sut = Build(
            onRead: () => Json(HttpStatusCode.OK, StatusEnvelope(Snapshot())),
            onOpen: () => Json(HttpStatusCode.InternalServerError, "{}"));

        await sut.Vm.ShowCodeAsync();
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.CheckAgain);
        sut.Vm.ActionLabel.Should().Be(EcosystemsViewModel.CheckAgainActionLabel);

        await sut.Vm.RunActionAsync();

        sut.Handler.Requests.Should().HaveCount(2);
        sut.Handler.Requests[1].Should().Be((HttpMethod.Get, StatusPath), "the action that resolves the doubt is a read");
        sut.Vm.Phase.Should().Be(EcosystemsPhase.CodeReady, "and it finds the code the failed open had in fact minted");
    }

    [Fact]
    public async Task A_definitive_refusal_on_the_open_keeps_its_own_named_cause()
    {
        var sut = Build(() => Json(HttpStatusCode.Forbidden, "{}"));

        await sut.Vm.ShowCodeAsync();

        sut.Vm.CauseTitle.Should().Be(EcosystemsViewModel.NotAllowedTitle);
        sut.Vm.ActionKind.Should().Be(EcosystemsAction.Close);
    }

    [Fact]
    public async Task The_close_action_routes_back_and_never_touches_the_window()
    {
        var sut = Build(() => Json(HttpStatusCode.Forbidden, "{}"));
        await sut.Vm.InitializeAsync();

        await sut.Vm.RunActionAsync();

        sut.Navigator.LastRoute.Should().Be("back");
        sut.Handler.Requests.Should().HaveCount(1, "leaving makes no request — there is no close endpoint to call");
    }

    [Fact]
    public async Task An_open_already_in_flight_swallows_a_second_one()
    {
        var gate = new TaskCompletionSource();
        var opens = 0;
        var handler = new GatedHandler(gate.Task, () => opens++);

        var vm = new EcosystemsViewModel(
            new EcosystemsApiClient(new HttpClient(handler), new FakeSessionManager()),
            new FakeNavigator(),
            new ManualClock());

        var first = vm.ShowCodeAsync();
        var second = vm.ShowCodeAsync();
        gate.SetResult();
        await Task.WhenAll(first, second);

        opens.Should().Be(1, "a second open would revoke the code the first one just minted");
    }

    private sealed class FaultInjectingClient(
        IEcosystemsApiClient inner,
        Exception? readFault = null,
        Exception? openFault = null,
        Task? gate = null,
        Task? laterReadsGate = null) : IEcosystemsApiClient
    {
        public int ReadCalls { get; private set; }

        public int OpenCalls { get; private set; }

        public async Task<EcosystemsCommissioningResult> GetCommissioningStateAsync(CancellationToken cancellationToken = default)
        {
            if (++ReadCalls > 1 && laterReadsGate is not null)
            {
                await laterReadsGate;
            }

            return await (readFault is null ? inner.GetCommissioningStateAsync(cancellationToken) : Fault(readFault));
        }

        public Task<EcosystemsCommissioningResult> OpenCommissioningWindowAsync(CancellationToken cancellationToken = default)
        {
            OpenCalls++;
            return openFault is null ? inner.OpenCommissioningWindowAsync(cancellationToken) : Fault(openFault);
        }

        private async Task<EcosystemsCommissioningResult> Fault(Exception fault)
        {
            if (gate is not null)
            {
                await gate;
            }

            throw fault;
        }
    }

    [Fact]
    public async Task Open_outcome_reloads_commissioning_state()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, StatusEnvelope(Snapshot())));
        var real = new EcosystemsApiClient(new HttpClient(handler), new FakeSessionManager());
        var client = new FaultInjectingClient(real, openFault: new WriteUnconfirmedException());
        var vm = new EcosystemsViewModel(client, new FakeNavigator(), new ManualClock());
        await vm.InitializeAsync();
        var reads = client.ReadCalls;

        await vm.ShowCodeAsync();

        client.ReadCalls.Should().Be(reads + 1);
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_second_tap_during_the_reread_after_an_open_outcome_does_not_open_again()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, StatusEnvelope(Snapshot())));
        var real = new EcosystemsApiClient(new HttpClient(handler), new FakeSessionManager());
        var reread = new TaskCompletionSource();
        var client = new FaultInjectingClient(real, openFault: new WriteUnconfirmedException(), laterReadsGate: reread.Task);
        var vm = new EcosystemsViewModel(client, new FakeNavigator(), new ManualClock());
        await vm.InitializeAsync();

        var first = vm.ShowCodeAsync();
        while (client.ReadCalls < 2)
        {
            await Task.Yield();
        }

        await vm.ShowCodeAsync().WaitAsync(TimeSpan.FromSeconds(5));
        reread.SetResult();
        await first;

        client.OpenCalls.Should().Be(1, "a second open would revoke the window the first one minted");
        vm.IsBusy.Should().BeFalse();
    }

    private const string FaultText = "No such host is known. (bridge.invalid:443)";

    private static (EcosystemsViewModel Vm, ManualClock Clock) BuildFaulting(
        Exception? readFault = null,
        Exception? openFault = null,
        Task? gate = null,
        string? commissioning = null)
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, StatusEnvelope(commissioning ?? Snapshot())));
        var clock = new ManualClock();
        var real = new EcosystemsApiClient(new HttpClient(handler), new FakeSessionManager());

        return (
            new EcosystemsViewModel(new FaultInjectingClient(real, readFault, openFault, gate), new FakeNavigator(), clock),
            clock);
    }

    [Fact]
    public async Task An_unmapped_fault_on_the_READ_ends_in_the_honest_unreachable_cause_rather_than_escaping()
    {
        var (vm, _) = BuildFaulting(readFault: new InvalidOperationException(FaultText));

        Func<Task> act = () => vm.InitializeAsync();

        await act.Should().NotThrowAsync("an unhandled fault out of an async void page hook terminates the process");
        vm.Phase.Should().Be(EcosystemsPhase.Blocked, "the honest states are the only states; Reading is not a resting place");
        vm.IsReading.Should().BeFalse();
        vm.CauseTitle.Should().Be(EcosystemsViewModel.UnreachableTitle);
        vm.CauseDetail.Should().Be(EcosystemsViewModel.UnreachableDetail);
        vm.ActionKind.Should().Be(EcosystemsAction.CheckAgain, "exactly one action, and it is the read that can fix it");
        vm.ActionLabel.Should().Be(EcosystemsViewModel.CheckAgainActionLabel);
        vm.CanAct.Should().BeTrue("the finally still clears IsBusy, or the one action is dead on arrival");

        vm.CauseTitle.Should().NotContain(FaultText, "a rendered failure is never the exception's own words");
        vm.CauseDetail.Should().NotContain(FaultText);
        vm.CauseDetail.Should().NotContainEquivalentOf(
            "bridge.invalid", "nor any fragment of them — that is what a DisplayAlert($\"…{ex.Message}\") would show");
    }

    [Fact]
    public async Task An_unmapped_fault_on_the_OPEN_never_claims_nothing_has_been_changed()
    {
        var (vm, _) = BuildFaulting(openFault: new InvalidOperationException(FaultText));

        Func<Task> act = () => vm.ShowCodeAsync();

        await act.Should().NotThrowAsync();
        vm.Phase.Should().Be(EcosystemsPhase.Blocked);
        vm.CauseTitle.Should().Be(EcosystemsViewModel.OutcomeUnknownTitle);
        vm.CauseDetail.Should().Be(EcosystemsViewModel.OutcomeUnknownDetail);
        vm.CauseDetail.Should().NotContainEquivalentOf(
            "nothing has been changed",
            "a window may in fact have been opened before the fault; asserting otherwise is a false negative about a "
            + "mutation, which is the whole reason the OutcomeUnknown copy exists");
        vm.ActionKind.Should().Be(EcosystemsAction.CheckAgain,
            "the action that settles the doubt is a READ; a second open would revoke whatever this call minted");
        vm.CauseDetail.Should().NotContain(FaultText);
    }

    [Fact]
    public async Task A_fault_seen_while_OPENING_takes_the_live_ticker_down_with_it()
    {
        var (vm, clock) = BuildFaulting(
            openFault: new InvalidOperationException(FaultText),
            commissioning: Snapshot(windowKind: "enhanced", expiresAtUtc: "2026-07-25T12:10:00Z"));

        await vm.InitializeAsync();
        vm.Phase.Should().Be(EcosystemsPhase.CodeReady);
        clock.LiveTimers.Should().Be(1, "the fixture is a live enhanced window, so the ticker is armed");

        await vm.ShowCodeAsync();

        vm.Phase.Should().Be(EcosystemsPhase.Blocked);
        clock.LiveTimers.Should().Be(0, "no ticker may outlive the code it was policing");
        vm.ShowsCountdown.Should().BeFalse();
        vm.CountdownText.Should().BeEmpty();
        vm.QrPayload.Should().BeEmpty("and the credential leaves with it");

        clock.Advance(TimeSpan.FromMinutes(20));
        vm.CountdownText.Should().BeEmpty("a stopped ticker cannot still be writing");
        vm.Phase.Should().Be(EcosystemsPhase.Blocked, "nor still be driving the phase");
    }

    [Fact]
    public async Task A_cancel_the_USER_took_leaves_no_terminal_body_behind_them()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var (vm, _) = BuildFaulting(readFault: new OperationCanceledException(FaultText));

        Func<Task> act = () => vm.InitializeAsync(cts.Token);

        await act.Should().NotThrowAsync();
        vm.Phase.Should().Be(EcosystemsPhase.Reading, "the honest entry state, which is where leaving already put it");
        vm.CauseTitle.Should().BeEmpty("nothing failed, so there is nothing to explain");
        vm.CauseDetail.Should().BeEmpty();
        vm.ActionLabel.Should().BeEmpty();
        vm.QrPayload.Should().BeEmpty();
        vm.CanAct.Should().BeTrue();
    }

    [Fact]
    public async Task A_cancellation_NOBODY_asked_for_is_still_a_failure_and_still_names_a_cause()
    {
        var (vm, _) = BuildFaulting(readFault: new OperationCanceledException(FaultText));

        await vm.InitializeAsync();

        vm.Phase.Should().Be(EcosystemsPhase.Blocked,
            "the caller's token was never cancelled, so nobody chose this and the user is owed an answer");
        vm.CauseTitle.Should().Be(EcosystemsViewModel.UnreachableTitle);
        vm.ActionKind.Should().Be(EcosystemsAction.CheckAgain);
    }

    [Fact]
    public async Task A_fault_that_lands_after_the_user_has_left_paints_nothing_at_all()
    {
        var gate = new TaskCompletionSource();
        var (vm, _) = BuildFaulting(readFault: new InvalidOperationException(FaultText), gate: gate.Task);

        var read = vm.InitializeAsync();
        vm.Deactivate();
        gate.SetResult();
        await read;

        vm.Phase.Should().Be(EcosystemsPhase.Reading, "the screen is gone; Deactivate's reset stands");
        vm.CauseTitle.Should().BeEmpty("a cause is a thing shown to somebody, and there is nobody there");
        vm.CauseDetail.Should().BeEmpty();
        vm.ActionLabel.Should().BeEmpty();
        vm.ActionKind.Should().Be(EcosystemsAction.CheckAgain, "and never the mutating open");
    }

    [Fact]
    public void Every_string_on_the_screen_honours_the_copy_contract()
    {
        var banned = new[]
        {
            "entity", "endpoint", "cluster", "capability", "coordinator",
            "unavailable", "1 source(s)", "Enabled: True", "GUID",
        };

        foreach (var copy in AllCopy())
        {
            foreach (var word in banned)
            {
                copy.Should().NotContainEquivalentOf(word, "it is banned from every user-facing string");
            }

            copy.Should().NotContain("2026", "no ISO timestamp or date literal may reach the copy");
        }
    }

    [Fact]
    public void The_word_that_names_the_bridge_technology_appears_only_where_the_spec_permits_it()
    {
        var carriers = AllCopy().Where(c => c.Contains("Matter", StringComparison.Ordinal)).ToList();

        carriers.Should().NotBeEmpty("the instructions are unfollowable without the name on the box");
        carriers.Should().NotBeEmpty().And.OnlyContain(
            c => c == EcosystemsViewModel.Intro || c == EcosystemsViewModel.GoogleCardBody,
            "the permission is scoped to the instructional copy, not sprayed through every state message");
    }

    [Theory]
    [InlineData(nameof(EcosystemsViewModel.GoogleCardBody))]
    [InlineData(nameof(EcosystemsViewModel.AppleCardBody))]
    [InlineData(nameof(EcosystemsViewModel.AlexaCardBody))]
    public void Each_destination_card_is_exactly_two_sentences(string name)
    {
        var body = name switch
        {
            nameof(EcosystemsViewModel.GoogleCardBody) => EcosystemsViewModel.GoogleCardBody,
            nameof(EcosystemsViewModel.AppleCardBody) => EcosystemsViewModel.AppleCardBody,
            _ => EcosystemsViewModel.AlexaCardBody,
        };

        body.Count(c => c == '.').Should().Be(2, "each destination card carries its own TWO-sentence instruction");
    }

    [Fact]
    public void The_google_card_states_the_hub_requirement_and_implies_no_cloud_api()
    {
        EcosystemsViewModel.GoogleCardBody.Should().Contain("hub");
        EcosystemsViewModel.GoogleCardBody.Should().ContainEquivalentOf("same house");

        foreach (var forbidden in new[] { "API", "cloud", "sign in to Google", "link your Google account" })
        {
            EcosystemsViewModel.GoogleCardBody.Should().NotContainEquivalentOf(
                forbidden, "the copy must not imply a Google API or cloud account link");
        }
    }

    [Fact]
    public void The_uncertified_warning_covers_both_prompts_and_the_cost_of_changing_the_ids()
    {
        EcosystemsViewModel.DescribeUncertified(0xFFF1, 0x8001).Should().Contain("Add Anyway");
        EcosystemsViewModel.DescribeUncertified(0xFFF1, 0x8001).Should().ContainEquivalentOf("Google");
        EcosystemsViewModel.UncertifiedFootnote.Should().ContainEquivalentOf("forget Reeve");
    }

    private static IEnumerable<string> AllCopy()
    {
        const System.Reflection.BindingFlags publicStatic =
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;

        return typeof(EcosystemsViewModel)
            .GetFields(publicStatic)
            .Where(f => f.FieldType == typeof(string))
            .Select(f => (string)f.GetValue(null)!)
            .Concat(typeof(EcosystemsViewModel)
                .GetProperties(publicStatic)
                .Where(p => p.PropertyType == typeof(string) && p.GetMethod is not null)
                .Select(p => (string)p.GetValue(null)!))
            .Append(EcosystemsViewModel.DescribeUncertified(0xFFF1, 0x8001))
            .ToList();
    }
}
