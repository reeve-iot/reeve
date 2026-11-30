using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Tests;

public sealed class QuickSettingsSceneSlotsTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);
    private static readonly DateTimeOffset Start = new(2026, 7, 24, 12, 0, 0, TimeSpan.Zero);

    private static CurrentUserResponse Principal(Guid id) =>
        new(id, $"user-{id:N}", "Test User", null, false, [], ["scenes.control"]);

    private static SceneSummaryResponse Scene(Guid id, string name) =>
        new(id, name, Description: null, Icon: null, Color: null, IsEnabled: true, ActionCount: 3,
            LastActivatedAtUtc: null, CreatedAtUtc: Start, UpdatedAtUtc: Start);

    private sealed class Harness
    {
        public FakeSettingsService Settings { get; } = new();
        public FakeSessionService Session { get; } = new();
        public FakeReeveApiClient Api { get; } = new();
        public FakeMainThreadDispatcher Dispatcher { get; } = new();
        public MutableTimeProvider Clock { get; } = new(Start);

        public List<SceneSummaryResponse> Scenes { get; } = [];

        public List<string> Logs { get; } = [];

        public List<Guid> Activated { get; } = [];

        public int SceneListFetches { get; private set; }

        public QuickSettingsSceneSlots Sut { get; }

        public Harness(TimeSpan? sessionRehydrationTimeout = null)
        {
            Api.ScenesHandler = _ =>
            {
                SceneListFetches++;
                return Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(Scenes.ToArray());
            };
            Api.ActivateSceneHandler = (id, _) =>
            {
                Activated.Add(id);
                return Task.FromResult(new SceneActivationResult(1, []));
            };

            Sut = new QuickSettingsSceneSlots(
                Settings, Session, Api, Dispatcher, Clock, Window, sessionRehydrationTimeout, Logs.Add);
        }

        public async Task<Guid> MapAsync(int slot, string name)
        {
            var id = Guid.NewGuid();
            Scenes.Add(Scene(id, name));
            await Settings.SetSceneSlotAsync(slot, id);
            return id;
        }
    }

    [Fact]
    public async Task Exactly_three_slots_are_projected_and_a_fourth_is_not_addressable()
    {
        var h = new Harness();

        var states = await h.Sut.GetSlotStatesAsync();

        states.Should().HaveCount(3, "the hard structural limit is one tile per manifest-declared component, and the app ships THREE");
        states.Select(s => s.Slot).Should().Equal(1, 2, 3);

        var offEnd = () => h.Sut.IsArmed(4);
        offEnd.Should().Throw<ArgumentOutOfRangeException>("there is no fourth tile to arm");
        var offStart = () => h.Sut.IsArmed(0);
        offStart.Should().Throw<ArgumentOutOfRangeException>("the slots are 1-based, matching ReeveSceneTile1/2/3");
    }

    [Fact]
    public async Task A_role_without_a_scene_permission_has_no_runnable_slot_and_is_never_asked_for_the_scene_list()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        h.Session.CurrentUser = TestData.DefaultUser with { Permissions = ["devices.view"] };

        var states = await h.Sut.GetSlotStatesAsync();
        var armed = await h.Sut.ArmAsync(1);

        states.Should().NotBeEmpty().And.OnlyContain(s => s.Label == QuickSettingsSceneSlots.UnconfiguredLabel);
        armed.Should().Be(SceneSlotArmOutcome.Refused);
        h.SceneListFetches.Should().Be(0);
    }

    [Fact]
    public async Task A_scene_manager_without_the_control_code_still_runs_scenes_from_the_tile()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        h.Session.CurrentUser = TestData.DefaultUser with { Permissions = ["scenes.manage"] };

        var states = await h.Sut.GetSlotStatesAsync();

        states[0].Label.Should().Be("Movie night");
    }

    [Fact]
    public async Task Signed_out_slots_stay_clickable_and_say_sign_in_without_ever_calling_the_api()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        h.Session.IsAuthenticated = false;

        var states = await h.Sut.GetSlotStatesAsync();

        states.Should().NotBeEmpty().And.OnlyContain(s => s.TileState == TileState.Inactive,
            "'Sign in to Reeve' is an instruction, and Tile.STATE_UNAVAILABLE gives the tile no click action — " +
            "painting it Unavailable makes the Post(OpenSettings) unreachable and leaves the user with a tile that " +
            "tells them what to do and does nothing when they do it");
        states.Should().NotBeEmpty().And.OnlyContain(s => s.Label == "Sign in to Reeve");
        h.SceneListFetches.Should().Be(0,
            "signed-out is detected from ISessionService.IsAuthenticated BEFORE any API call — a 401 reaching " +
            "the error path is exactly the bug this guards against");
    }

    [Fact]
    public async Task A_cold_process_rehydrates_the_session_before_it_believes_a_signed_out_read()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");

        h.Session.IsAuthenticated = false;
        h.Session.OnInitialize = () => h.Session.IsAuthenticated = true;

        var states = await h.Sut.GetSlotStatesAsync();

        h.Session.InitializeCalls.Should().Be(1,
            "InitializeAsync is idempotent and is what turns a not-yet-rehydrated process into an authoritative " +
            "answer — the widget providers await it for exactly this reason");
        states[0].Label.Should().Be("Movie night",
            "the retry has to come BEFORE the decision, or it changes nothing: a signed-in user's shade paints the " +
            "signed-out plate on a read that was never authoritative");
        states[0].TileState.Should().Be(TileState.Inactive);
        states.Should().NotContain(s => s.Label == QuickSettingsSceneSlots.SignedOutLabel);
    }

    [Fact]
    public async Task A_cold_process_rehydrates_the_session_before_it_refuses_to_arm()
    {
        var h = new Harness();
        var sceneId = await h.MapAsync(1, "Movie night");

        h.Session.IsAuthenticated = false;
        h.Session.OnInitialize = () => h.Session.IsAuthenticated = true;

        var armed = await h.Sut.ArmAsync(1);

        armed.Should().Be(SceneSlotArmOutcome.Armed,
            "ArmAsync reads the same flag GetSlotStatesAsync does, so it needs the same rehydration — otherwise the " +
            "one tile the user CAN see is also the one tile they cannot use, with no in-shade route out");
        h.Session.InitializeCalls.Should().Be(1);
        h.Sut.IsArmed(1).Should().BeTrue();

        var dispatch = h.Sut.Confirm(1);
        dispatch.Should().NotBeNull();
        await dispatch!(CancellationToken.None);
        h.Activated.Should().Equal(sceneId);
    }

    [Fact]
    public async Task A_genuinely_signed_out_process_pays_for_one_rehydration_and_then_stays_signed_out()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        h.Session.IsAuthenticated = false;

        var states = await h.Sut.GetSlotStatesAsync();
        var armed = await h.Sut.ArmAsync(1);

        h.Session.InitializeCalls.Should().Be(2, "one authoritative re-read per entry point, and no more");
        states.Should().NotBeEmpty().And.OnlyContain(s => s.Label == QuickSettingsSceneSlots.SignedOutLabel,
            "the rehydration makes the read authoritative — it does not change the answer for a user who really is " +
            "signed out");
        armed.Should().Be(SceneSlotArmOutcome.Refused,
            "a resolved signed-out session is a genuine refusal, not an overtaken arm — the case the head routes to Settings");
        h.SceneListFetches.Should().Be(0, "still no API call behind a signed-out tile");
    }

    [Fact]
    public async Task A_rehydration_that_throws_is_logged_and_degrades_to_the_signed_out_tile()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        h.Session.IsAuthenticated = false;
        h.Session.OnInitialize = () => throw new HttpRequestException("no network in the shade");

        var states = await h.Sut.GetSlotStatesAsync();
        var armed = await h.Sut.ArmAsync(1);

        states.Should().NotBeEmpty().And.OnlyContain(s => s.Label == QuickSettingsSceneSlots.SignedOutLabel,
            "a failed rehydration must not propagate out of a call that runs on the shade's binder thread — the " +
            "honest fallback is the signed-out tile");
        armed.Should().Be(SceneSlotArmOutcome.Refused);
        h.Logs.Should().Contain(l => l.Contains("rehydration failed", StringComparison.Ordinal),
            "a swallowed failure that is never reported is the silent-failure class all over again");
    }

    [Fact]
    public async Task The_paint_path_gives_up_on_a_hung_rehydration_instead_of_parking_on_the_HttpClient_default()
    {
        var h = new Harness(sessionRehydrationTimeout: TimeSpan.FromMilliseconds(150));
        await h.MapAsync(1, "Movie night");

        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Session.IsAuthenticated = false;
        h.Session.InitializeBlocker = ct => probe.Task.WaitAsync(ct);

        var paint = h.Sut.GetSlotStatesAsync();

        var finished = await Task.WhenAny(paint, Task.Delay(TimeSpan.FromSeconds(10)));
        finished.Should().BeSameAs(paint,
            "OnStartListening → RefreshAsync → GetSlotStatesAsync must answer on ITS budget: left on HttpClient's " +
            "130-second timeout an unreachable home server leaves the tile painted with whatever it last said, and " +
            "these tiles are passive (no META_DATA_ACTIVE_TILE) so nothing ever re-drives the repaint");

        (await paint).Should().NotBeEmpty().And.OnlyContain(s => s.Label == QuickSettingsSceneSlots.SignedOutLabel,
            "a lapsed budget is not a cancellation of the caller — it falls through to the signed-out projection, " +
            "which is the honest answer for a tile that has to say something now");
        h.SceneListFetches.Should().Be(0, "the budget expired in the rehydration, before any API call");
        h.Logs.Should().Contain(l => l.Contains("rehydration failed", StringComparison.Ordinal),
            "swallowed is not the same as silent");

        probe.SetResult();
    }

    [Fact]
    public async Task The_tap_path_gives_up_on_a_hung_rehydration_and_routes_the_refusal_to_Settings()
    {
        var h = new Harness(sessionRehydrationTimeout: TimeSpan.FromMilliseconds(150));
        await h.MapAsync(1, "Movie night");

        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Session.IsAuthenticated = false;
        h.Session.InitializeBlocker = ct => probe.Task.WaitAsync(ct);

        var arm = h.Sut.ArmAsync(1);

        var finished = await Task.WhenAny(arm, Task.Delay(TimeSpan.FromSeconds(10)));
        finished.Should().BeSameAs(arm,
            "the shade tap is the most latency-sensitive of the three surfaces — the whole two-tap window is 5 s — " +
            "so an arm that parks for 100 s leaves the tile inert and then launches Settings at a user who moved on");

        (await arm).Should().Be(SceneSlotArmOutcome.Refused,
            "a session that could not be resolved inside the budget is a genuine 'this tile cannot act' — the " +
            "case the head routes to Settings. Superseded would tell it to stay silent instead");
        h.Sut.IsArmed(1).Should().BeFalse();
        h.SceneListFetches.Should().Be(0);

        probe.SetResult();
    }

    [Fact]
    public async Task The_rehydration_deadline_is_linked_so_the_callers_own_cancellation_still_propagates()
    {
        var h = new Harness(sessionRehydrationTimeout: TimeSpan.FromMinutes(5));
        await h.MapAsync(1, "Movie night");

        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Session.IsAuthenticated = false;
        h.Session.InitializeBlocker = ct =>
        {
            entered.TrySetResult();
            return probe.Task.WaitAsync(ct);
        };

        var paint = h.Sut.GetSlotStatesAsync(caller.Token);
        await entered.Task;
        await caller.CancelAsync();

        var act = async () => await paint;
        await act.Should().ThrowAsync<OperationCanceledException>(
            "the deadline is imposed through a LINKED source, so it bounds the wait WITHOUT swallowing the caller's " +
            "own cancellation — which every other await in this type propagates");

        probe.SetResult();
    }

    [Fact]
    public void The_rehydration_budget_is_explicit_and_far_below_the_HttpClient_default()
    {
        QuickSettingsSceneSlots.SessionRehydrationTimeout.Should().Be(TimeSpan.FromSeconds(8),
            "the tile budget is deliberately the widget's GoAsyncBuildDeadline rather than the controls panel's " +
            "20-second InitialSnapshotTimeout: a shade tap is the latency-sensitive one");
        QuickSettingsSceneSlots.SessionRehydrationTimeout.Should().BeLessThan(TimeSpan.FromSeconds(100),
            "the whole point of the literal is that it is FAR below HttpClient's default — a bound that is not is " +
            "documentation, not a liveness guarantee");
        QuickSettingsSceneSlots.SessionRehydrationTimeout.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task Show_in_quick_settings_false_degrades_every_slot_without_making_it_unclickable()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        await h.Settings.SetShowInQuickSettingsEnabledAsync(false);

        var states = await h.Sut.GetSlotStatesAsync();

        states.Should().NotBeEmpty().And.OnlyContain(s => s.TileState == TileState.Inactive,
            "the enforcement half means the tile cannot RUN a scene — not that it cannot be tapped. The " +
            "collision resolves in favour of the tappable tile, because the preference is turned back on in Settings and a " +
            "STATE_UNAVAILABLE tile can never take the user there");
        states.Should().NotBeEmpty().And.OnlyContain(s => s.Label == QuickSettingsSceneSlots.QuickSettingsDisabledLabel);
        states.Should().NotContain(s => s.Label == "Movie night", "a disabled tile must not leak the configured scene name");
    }

    [Fact]
    public async Task An_unconfigured_slot_asks_the_user_to_choose_a_scene()
    {
        var h = new Harness();
        await h.MapAsync(2, "Movie night");

        var states = await h.Sut.GetSlotStatesAsync();

        states.Single(s => s.Slot == 1).Should().BeEquivalentTo(
            new { Label = "Choose a scene in Reeve", TileState = TileState.Inactive, IsArmed = false });
        states.Single(s => s.Slot == 2).Should().BeEquivalentTo(
            new { Label = "Movie night", TileState = TileState.Inactive, IsArmed = false });
    }

    [Fact]
    public async Task A_slot_whose_scene_left_the_server_filtered_runnable_list_degrades_to_the_choose_a_scene_plate()
    {
        var h = new Harness();
        var id = await h.MapAsync(1, "Movie night");

        h.Scenes.RemoveAll(s => s.Id == id);

        var slot1 = (await h.Sut.GetSlotStatesAsync()).Single(s => s.Slot == 1);

        slot1.TileState.Should().Be(TileState.Inactive,
            "the slot cannot run anything, but 'Choose a scene in Reeve' is a call to action and only a clickable " +
            "tile can honour it");
        slot1.Label.Should().Be("Choose a scene in Reeve");
    }

    [Fact]
    public async Task Arming_a_slot_whose_scene_left_the_runnable_list_is_Refused()
    {
        var h = new Harness();
        var id = await h.MapAsync(1, "Movie night");
        h.Scenes.RemoveAll(s => s.Id == id);

        (await h.Sut.GetSlotStatesAsync()).Single(s => s.Slot == 1).Label
            .Should().Be(QuickSettingsSceneSlots.UnconfiguredLabel);

        var outcome = await h.Sut.ArmAsync(1);

        outcome.Should().Be(SceneSlotArmOutcome.Refused,
            "absence from the server-filtered list IS the answer, and the arm is the one place that answer " +
            "was not consulted. REFUSED, not Superseded: nothing raced this call, the slot genuinely cannot act — so " +
            "the head routes it to Settings and opens the picker in Settings, which is what the label just asked for");
        h.Sut.IsArmed(1).Should().BeFalse();

        (await h.Sut.GetSlotStatesAsync()).Single(s => s.Slot == 1).Should().BeEquivalentTo(
            new { Label = QuickSettingsSceneSlots.UnconfiguredLabel, TileState = TileState.Inactive, IsArmed = false });

        h.Sut.Confirm(1).Should().BeNull("no arm was taken, so a second tap is a fresh first tap — never a dispatch");
        h.Activated.Should().BeEmpty("the scene the server will not offer this session must never be dispatched");
    }

    [Fact]
    public async Task An_unattributed_mapping_cannot_be_two_tapped_into_a_dispatch()
    {
        var h = new Harness();

        var strandedScene = Guid.NewGuid();
        await h.Settings.SetSceneSlotAsync(1, strandedScene);
        (await h.Settings.GetSceneSlotOwnerAsync()).Should().BeNull("this test is about the UNATTRIBUTED case");

        h.Scenes.Add(Scene(Guid.NewGuid(), "This user's own scene"));

        (await h.Sut.GetSlotStatesAsync()).Single(s => s.Slot == 1).Label
            .Should().Be(QuickSettingsSceneSlots.UnconfiguredLabel, "the projection is honest about it");

        (await h.Sut.ArmAsync(1)).Should().Be(SceneSlotArmOutcome.Refused,
            "the tile shows 'Choose a scene in Reeve' and two taps must not actuate a scene the server never " +
            "offered this session — the surviving edge of the shared-phone leak once ownership cannot answer");
        h.Sut.Confirm(1).Should().BeNull();
        h.Activated.Should().BeEmpty($"the stranded scene {strandedScene} must never reach ActivateSceneAsync");
    }

    [Fact]
    public async Task A_mapping_owned_by_another_principal_neither_paints_nor_arms()
    {
        var h = new Harness();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var frontDoor = await h.MapAsync(1, "Unlock front door");
        await h.MapAsync(2, "All off");
        await h.Settings.SetSceneSlotOwnerAsync(userA);

        h.Session.CurrentUser = Principal(userB);

        var states = await h.Sut.GetSlotStatesAsync();

        states.Should().NotBeEmpty().And.OnlyContain(s => s.Label == QuickSettingsSceneSlots.UnconfiguredLabel,
            "B's shade must not read A's configuration — not the scene names, and not even the fact that a slot is " +
            "configured. 'Choose a scene in Reeve' is the honest plate: B is signed in and can map their own");
        states.Should().NotBeEmpty().And.OnlyContain(s => s.TileState == TileState.Inactive, "Inactive keeps the call to action tappable");
        states.Should().NotBeEmpty().And.OnlyContain(s => !s.IsArmed);
        h.SceneListFetches.Should().Be(0,
            "the ownership check runs BEFORE the mapping read, so a mapping that is not this principal's costs no " +
            "round trip and cannot leak a label through one");

        (await h.Sut.ArmAsync(1)).Should().Be(SceneSlotArmOutcome.Refused,
            "the actuation is the part that matters: a tap can land at any point during a user switch, and B must " +
            "not two-tap a scene A mapped. REFUSED, not Superseded — from this tile's side the slot genuinely " +
            "cannot act, and Settings is where B maps their own scene");
        h.Sut.IsArmed(1).Should().BeFalse();
        h.Sut.Confirm(1).Should().BeNull();
        h.Activated.Should().BeEmpty($"A's scene {frontDoor} must never reach ActivateSceneAsync from B's shade");
        h.Logs.Should().Contain(l => l.Contains("another principal", StringComparison.Ordinal),
            "a withheld mapping is a diagnosable event, not a silent one");
    }

    [Fact]
    public async Task An_owned_mapping_is_withheld_while_the_signed_in_principal_cannot_be_read()
    {
        var h = new Harness();
        await h.MapAsync(1, "Unlock front door");
        await h.Settings.SetSceneSlotOwnerAsync(Guid.NewGuid());

        h.Session.CurrentUser = null;
        h.Session.IsAuthenticated = true;

        (await h.Sut.EnsureSlotOwnerAsync(null)).Should().BeFalse(
            "the coordinator's step is deliberately a no-clear on an unreadable principal — destroying the mapping " +
            "on a race is the data loss this guard exists to stop");

        (await h.Sut.GetSlotStatesAsync()).Should().NotBeEmpty().And.OnlyContain(
            s => s.Label == QuickSettingsSceneSlots.UnconfiguredLabel,
            "…so the retained mapping has to be inert on its own, for as long as nobody can prove it is theirs");
        (await h.Sut.ArmAsync(1)).Should().Be(SceneSlotArmOutcome.Refused);
        h.Sut.Confirm(1).Should().BeNull();
        h.Activated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_mapping_owned_by_the_signed_in_principal_still_paints_and_still_dispatches()
    {
        var h = new Harness();
        var owner = Guid.NewGuid();
        var bedtime = await h.MapAsync(2, "Bedtime");
        await h.Settings.SetSceneSlotOwnerAsync(owner);
        h.Session.CurrentUser = Principal(owner);

        (await h.Sut.GetSlotStatesAsync()).Single(s => s.Slot == 2).Should().BeEquivalentTo(
            new { Label = "Bedtime", TileState = TileState.Inactive, IsArmed = false });

        (await h.Sut.ArmAsync(2)).Should().Be(SceneSlotArmOutcome.Armed);
        var runnable = h.Sut.Confirm(2);
        runnable.Should().NotBeNull();
        await runnable!(CancellationToken.None);

        h.Activated.Should().Equal(new[] { bedtime }, "the ownership gate must refuse OTHER principals, not the owner");
    }

    [Fact]
    public async Task A_runnable_list_that_throws_refuses_the_arm_and_reports_it()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        h.Api.ScenesHandler = _ => throw new HttpRequestException("no network in the shade");

        (await h.Sut.ArmAsync(1)).Should().Be(SceneSlotArmOutcome.Refused,
            "a failed lookup must not propagate out of a call running on the shade's binder thread, and it must not " +
            "be read as 'runnable' either — the refusing direction is the safe one on this " +
            "highest-blast-radius surface");
        h.Sut.IsArmed(1).Should().BeFalse();
        h.Sut.Confirm(1).Should().BeNull();
        h.Activated.Should().BeEmpty();
        h.Logs.Should().Contain(l => l.Contains("runnable scene list", StringComparison.Ordinal),
            "swallowed is not silent");
    }

    [Fact]
    public async Task Every_projection_that_is_not_a_scene_name_refuses_to_arm()
    {
        var cases = new List<(string Case, Harness Harness)>();

        var signedOut = new Harness();
        await signedOut.MapAsync(1, "Movie night");
        signedOut.Session.IsAuthenticated = false;
        cases.Add(("signed out", signedOut));

        var disabled = new Harness();
        await disabled.MapAsync(1, "Movie night");
        await disabled.Settings.SetShowInQuickSettingsEnabledAsync(false);
        cases.Add(("Show in Quick Settings off", disabled));

        cases.Add(("no scene mapped", new Harness()));

        var gone = new Harness();
        var id = await gone.MapAsync(1, "Movie night");
        gone.Scenes.RemoveAll(s => s.Id == id);
        cases.Add(("scene left the server-filtered runnable list", gone));

        var offenders = new List<string>();
        var labelsSeen = new List<string>();
        foreach (var (name, h) in cases)
        {
            var projected = (await h.Sut.GetSlotStatesAsync()).Single(s => s.Slot == 1);
            labelsSeen.Add(projected.Label);

            var outcome = await h.Sut.ArmAsync(1);
            if (outcome != SceneSlotArmOutcome.Refused)
            {
                offenders.Add($"{name}: slot 1 reads \"{projected.Label}\" but ArmAsync returned {outcome}");
            }
        }

        offenders.Should().BeEmpty(
            "the tile's label and the arm gate must answer to the same authority. A slot that paints a call to " +
            "action and then arms is an affordance lie in both directions: the user is told the tile cannot run " +
            "anything and is then shown 'Confirm?', and the Post(OpenSettings) — the only route to the place the " +
            "label points at — is taken only on Refused. Offenders:\n" + string.Join("\n", offenders));

        labelsSeen.Should().NotBeEmpty().And.OnlyContain(l =>
            l == QuickSettingsSceneSlots.SignedOutLabel
            || l == QuickSettingsSceneSlots.QuickSettingsDisabledLabel
            || l == QuickSettingsSceneSlots.UnconfiguredLabel);
        labelsSeen.Should().Contain(QuickSettingsSceneSlots.UnconfiguredLabel);
    }

    [Fact]
    public async Task A_configured_slot_shows_the_live_scene_name_from_the_server_filtered_list()
    {
        var h = new Harness();
        var id = await h.MapAsync(3, "Bedtime");

        var slot3 = (await h.Sut.GetSlotStatesAsync()).Single(s => s.Slot == 3);
        slot3.Label.Should().Be("Bedtime");
        slot3.TileState.Should().Be(TileState.Inactive);

        h.Scenes.RemoveAll(s => s.Id == id);
        h.Scenes.Add(Scene(id, "Good night"));

        (await h.Sut.GetSlotStatesAsync()).Single(s => s.Slot == 3).Label.Should().Be("Good night");
    }

    private static readonly string[] GenuinelyInertLabels = [];

    private static List<string> UnclickableOffenders(
        IEnumerable<(string Case, IReadOnlyList<SceneSlotState> States)> projections,
        IReadOnlyCollection<string> genuinelyInert) =>
        projections
            .SelectMany(p => p.States.Select(s => (p.Case, State: s)))
            .Where(x => x.State.TileState == TileState.Unavailable
                        && !genuinelyInert.Contains(x.State.Label, StringComparer.Ordinal))
            .Select(x => $"{x.Case}: slot {x.State.Slot} reads \"{x.State.Label}\" as {x.State.TileState}")
            .ToList();

    private static async Task<List<(string Case, IReadOnlyList<SceneSlotState> States)>> AllDegradedProjectionsAsync()
    {
        var projections = new List<(string Case, IReadOnlyList<SceneSlotState> States)>();

        var signedOut = new Harness();
        await signedOut.MapAsync(1, "Movie night");
        signedOut.Session.IsAuthenticated = false;
        projections.Add(("signed out", await signedOut.Sut.GetSlotStatesAsync()));

        var disabled = new Harness();
        await disabled.MapAsync(1, "Movie night");
        await disabled.Settings.SetShowInQuickSettingsEnabledAsync(false);
        projections.Add(("Show in Quick Settings off", await disabled.Sut.GetSlotStatesAsync()));

        var unmapped = new Harness();
        projections.Add(("no scene mapped", await unmapped.Sut.GetSlotStatesAsync()));

        var gone = new Harness();
        var id = await gone.MapAsync(1, "Movie night");
        gone.Scenes.RemoveAll(s => s.Id == id);
        projections.Add(("scene left the server-filtered runnable list", await gone.Sut.GetSlotStatesAsync()));

        return projections;
    }

    [Fact]
    public async Task No_projection_is_painted_unclickable_unless_it_was_declared_genuinely_inert()
    {
        var projections = await AllDegradedProjectionsAsync();

        var offenders = UnclickableOffenders(projections, GenuinelyInertLabels);

        offenders.Should().BeEmpty(
            "a tile painted Tile.STATE_UNAVAILABLE has NO click action, so OnClick — and with it ArmAsync's refusal " +
            "and the Post(OpenSettings) — is never delivered. Every plate the slots produce today either runs a scene " +
            "or tells the user how to make it run one, so none of them may be Unavailable unless it is added to " +
            "GenuinelyInertLabels with a reason. Offenders:\n" + string.Join("\n", offenders));

        projections.SelectMany(p => p.States).Select(s => s.Label).Distinct()
            .Should().Contain(
                [
                    QuickSettingsSceneSlots.SignedOutLabel,
                    QuickSettingsSceneSlots.UnconfiguredLabel,
                    QuickSettingsSceneSlots.QuickSettingsDisabledLabel,
                ],
                "every call-to-action label must be REACHED by the cases above — a guard that inspects a projection " +
                "carrying none of them passes forever");
    }

    [Fact]
    public void The_clickability_guard_flags_a_degraded_plate_nobody_thought_to_list()
    {
        const string fourthLabel = "Reeve needs an update";
        var fourth = new (string Case, IReadOnlyList<SceneSlotState> States)[]
        {
            ("a degradation added later", [new SceneSlotState(1, fourthLabel, TileState.Unavailable, IsArmed: false)]),
        };

        UnclickableOffenders(fourth, GenuinelyInertLabels).Should().ContainSingle(o => o.Contains(fourthLabel, StringComparison.Ordinal),
            "the offence is the STATE, not membership of a label allowlist — a label nobody enumerated must still be " +
            "caught, or the guard only ever protects the three plates that already existed when it was written");

        var clickable = new (string Case, IReadOnlyList<SceneSlotState> States)[]
        {
            ("the same plate, painted clickable", [new SceneSlotState(1, fourthLabel, TileState.Inactive, IsArmed: false)]),
        };
        UnclickableOffenders(clickable, GenuinelyInertLabels).Should().BeEmpty(
            "Inactive keeps OnClick reachable, which is all a call to action needs");

        UnclickableOffenders(fourth, [fourthLabel]).Should().BeEmpty(
            "declaring a plate genuinely inert is a deliberate, reviewable act — it is the only way past the guard");

        GenuinelyInertLabels.Should().BeEmpty(
            "there is no genuinely-inert plate today: every label Core produces is a scene name, Confirm?, or an " +
            "instruction, and all three need a click action");
    }

    [Fact]
    public async Task Arm_then_confirm_dispatches_the_captured_scene_id()
    {
        var h = new Harness();
        var id = await h.MapAsync(1, "Movie night");

        (await h.Sut.ArmAsync(1)).Should().Be(SceneSlotArmOutcome.Armed);
        h.Activated.Should().BeEmpty("tap 1 arms — it must NOT actuate (a first tap that actuates is the whole defect)");

        var runnable = h.Sut.Confirm(1);
        runnable.Should().NotBeNull("tap 2 inside the window confirms");
        await runnable!(CancellationToken.None);

        h.Activated.Should().Equal(id);
        h.Sut.IsArmed(1).Should().BeFalse("a confirmed arm is consumed");
    }

    [Fact]
    public async Task An_armed_slot_renders_the_confirm_affordance_rather_than_arming_invisibly()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        await h.Sut.ArmAsync(1);

        var states = await h.Sut.GetSlotStatesAsync();

        states.Single(s => s.Slot == 1).Should().BeEquivalentTo(
            new { Label = "Confirm?", TileState = TileState.Active, IsArmed = true },
            "the affordance half — 'a first tap that arms invisibly is a violation even though it does not actuate'. " +
            "Tile.SetLabel/SetState are API 24, so the tile CAN draw this and therefore must.");
        states.Single(s => s.Slot == 2).IsArmed.Should().BeFalse("the arm is keyed on the SLOT");
    }

    [Fact]
    public async Task Arm_then_expiry_dispatches_nothing()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        await h.Sut.ArmAsync(1);

        h.Clock.Advance(Window + TimeSpan.FromSeconds(1));

        h.Sut.Confirm(1).Should().BeNull("the bounded window lapsed, so the second tap is a fresh first tap — never a dispatch");
        h.Activated.Should().BeEmpty();
        h.Sut.IsArmed(1).Should().BeFalse();
    }

    [Fact]
    public async Task Arm_then_remap_then_confirm_still_dispatches_the_scene_captured_at_arm_time()
    {
        var h = new Harness();
        var armed = await h.MapAsync(1, "Movie night");
        await h.Sut.ArmAsync(1);

        var remapped = await h.MapAsync(1, "All off");
        remapped.Should().NotBe(armed);

        var runnable = h.Sut.Confirm(1);
        await runnable!(CancellationToken.None);

        h.Activated.Should().Equal([armed], "Confirm dispatches the STORED id CAPTURED at arm time, never a re-read");
    }

    [Fact]
    public async Task Arming_another_slot_disarms_the_first()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        await h.MapAsync(2, "Bedtime");

        await h.Sut.ArmAsync(1);
        await h.Sut.ArmAsync(2);

        h.Sut.IsArmed(1).Should().BeFalse("a tap on another tile disarms the first");
        h.Sut.IsArmed(2).Should().BeTrue();
        h.Sut.Confirm(1).Should().BeNull();
        h.Activated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_slot_cannot_be_armed_while_signed_out_or_while_quick_settings_is_off()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");

        h.Session.IsAuthenticated = false;
        (await h.Sut.ArmAsync(1)).Should().Be(SceneSlotArmOutcome.Refused,
            "a signed-out tile must not actuate. REFUSED, not Superseded — this is the cannot-act case and the head " +
            "routes it to Settings");
        h.Sut.IsArmed(1).Should().BeFalse();

        h.Session.IsAuthenticated = true;
        await h.Settings.SetShowInQuickSettingsEnabledAsync(false);
        (await h.Sut.ArmAsync(1)).Should().Be(SceneSlotArmOutcome.Refused,
            "the enforcement half — a false preference cannot actuate, and the tap belongs in Settings");
        h.Sut.IsArmed(1).Should().BeFalse();

        (await h.Sut.ArmAsync(2)).Should().Be(SceneSlotArmOutcome.Refused,
            "slot 2 is unconfigured — there is nothing to capture, and the picker is in Settings");
        h.Activated.Should().BeEmpty();
    }

    [Fact]
    public async Task DisarmAll_clears_every_armed_slot()
    {
        var h = new Harness();
        await h.MapAsync(2, "Bedtime");
        await h.Sut.ArmAsync(2);
        h.Sut.IsArmed(2).Should().BeTrue();

        h.Sut.DisarmAll();

        h.Sut.IsArmed(2).Should().BeFalse();
        h.Sut.Confirm(2).Should().BeNull();
        h.Activated.Should().BeEmpty();
        (await h.Sut.GetSlotStatesAsync()).Single(s => s.Slot == 2).Label
            .Should().Be("Bedtime", "the restored label is the scene name, not a stale Confirm?");
    }

    [Fact]
    public async Task DisarmAll_while_ArmAsync_is_still_suspended_abandons_the_arm()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Settings.SceneSlotReadGate = _ =>
        {
            suspended.TrySetResult();
            return release.Task;
        };

        var armTask = h.Sut.ArmAsync(1);
        await suspended.Task;

        h.Sut.DisarmAll();
        release.SetResult();

        (await armTask).Should().Be(
            SceneSlotArmOutcome.Superseded,
            "the arm must not outlive the shade: installing it after DisarmAll ran leaves the slot " +
            "armed with OnStopListening already past, so reopening the shade inside the window paints Confirm? with ONE " +
            "tap left to run a scene — verbatim the sequence DisarmAll exists to prevent. And it is SUPERSEDED, not " +
            "Refused: the head must stay silent here, because the user who dismissed the shade did not ask for " +
            "the app to be launched on the Quick Settings settings screen");

        h.Settings.SceneSlotReadGate = null;
        h.Sut.IsArmed(1).Should().BeFalse();
        h.Sut.Confirm(1).Should().BeNull("a slot that was never armed cannot be confirmed by a single later tap");
        h.Activated.Should().BeEmpty();
        (await h.Sut.GetSlotStatesAsync()).Single(s => s.Slot == 1).Should().BeEquivalentTo(
            new { Label = "Movie night", TileState = TileState.Inactive, IsArmed = false },
            "the reopened tile must be back at rest, not showing a resurrected Confirm?");
    }

    [Fact]
    public async Task An_arm_suspended_past_a_DisarmAll_never_reaches_the_marshalled_write()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");

        h.Dispatcher.Defer = true;

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Settings.SceneSlotReadGate = _ =>
        {
            suspended.TrySetResult();
            return release.Task;
        };

        var armTask = h.Sut.ArmAsync(1);
        await suspended.Task;

        h.Sut.DisarmAll();
        release.SetResult();

        (await armTask).Should().Be(SceneSlotArmOutcome.Superseded);
        h.Dispatcher.PostCount.Should().Be(1, "only DisarmAll's clear may be posted — the abandoned arm posts no write at all");

        h.Dispatcher.DrainPending();
        h.Sut.IsArmed(1).Should().BeFalse("draining the UI queue must not resurrect the arm the closed shade disarmed");
        h.Sut.Confirm(1).Should().BeNull();
        h.Activated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_raced_disarm_is_reported_as_superseded_and_a_real_refusal_as_refused()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Settings.SceneSlotReadGate = _ =>
        {
            suspended.TrySetResult();
            return release.Task;
        };

        var raced = h.Sut.ArmAsync(1);
        await suspended.Task;
        h.Sut.DisarmAll();
        release.SetResult();

        var racedOutcome = await raced;
        h.Settings.SceneSlotReadGate = null;

        var refusedOutcome = await h.Sut.ArmAsync(2);

        racedOutcome.Should().Be(SceneSlotArmOutcome.Superseded,
            "the shade was dismissed mid-arm. The head must silently no-op: the user swiped the shade away, and " +
            "answering that by launching Reeve on the Quick Settings settings screen is an action nobody asked for " +
            "on the highest-blast-radius surface");
        refusedOutcome.Should().Be(SceneSlotArmOutcome.Refused,
            "an unmapped slot is the cannot-act case — the tile really cannot act, and Settings is where that is fixed");
        racedOutcome.Should().NotBe(refusedOutcome,
            "this is the point: while both were `false` the head could not tell a teardown from a refusal, " +
            "so it took the refusal action for both");

        h.Sut.IsArmed(1).Should().BeFalse();
        h.Sut.Confirm(1).Should().BeNull();
        h.Activated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_disarm_arriving_from_the_arm_repaint_is_superseded_not_refused()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");

        h.Sut.ArmStateChanged += (_, e) =>
        {
            if (e.IsArmed)
            {
                h.Sut.DisarmAll();
            }
        };

        (await h.Sut.ArmAsync(1)).Should().Be(SceneSlotArmOutcome.Superseded,
            "the second post-await epoch check guards the expiry install, and it is reached by a disarm — not by " +
            "anything wrong with the tile. Reporting Refused here sends a user who just closed the shade into the " +
            "app");
    }

    [Fact]
    public async Task An_arm_racing_a_concurrent_DisarmAll_never_leaves_the_slot_armed()
    {
        for (var round = 0; round < 250; round++)
        {
            var settings = new FakeSettingsService();
            var session = new FakeSessionService { IsAuthenticated = true };
            var api = new FakeReeveApiClient();
            var sceneId = Guid.NewGuid();
            await settings.SetSceneSlotAsync(1, sceneId);

            api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(
                [Scene(sceneId, "Movie night")]);

            using var sut = new QuickSettingsSceneSlots(
                settings, session, api, mainThreadDispatcher: null, TimeProvider.System, TimeSpan.FromMinutes(5));

            var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            settings.SceneSlotReadGate = _ =>
            {
                suspended.TrySetResult();
                return release.Task;
            };

            var arm = Task.Run(() => sut.ArmAsync(1));
            await suspended.Task;

            using var start = new Barrier(2);
            var resume = Task.Run(() =>
            {
                start.SignalAndWait();
                release.SetResult();
            });
            var dismiss = Task.Run(() =>
            {
                start.SignalAndWait();
                sut.DisarmAll();
            });

            await Task.WhenAll(arm, resume, dismiss);
            settings.SceneSlotReadGate = null;

            sut.IsArmed(1).Should().BeFalse(
                "the shade closed after this arm began, so round {0} left a slot armed with OnStopListening already " +
                "past — reopening the shade inside the window paints Confirm? with ONE tap left to run a scene", round);
            sut.Confirm(1).Should().BeNull("a lost disarm must not leave a single later tap able to dispatch");
        }
    }

    [Fact]
    public async Task An_arm_disarmed_while_it_is_still_being_taken_reports_superseded_and_leaves_no_pending_expiry()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");

        var disarmed = false;
        h.Sut.ArmStateChanged += (_, e) =>
        {
            if (!e.IsArmed || disarmed)
            {
                return;
            }

            disarmed = true;
            h.Sut.DisarmAll();
        };

        (await h.Sut.ArmAsync(1)).Should().Be(
            SceneSlotArmOutcome.Superseded,
            "the shade closed before the arm was fully taken, so reporting a successful arm is an affordance lie — and " +
            "reporting Refused would send the head to Settings for a tile that could have armed perfectly well");

        disarmed.Should().BeTrue("the interleaving under test is the disarm arriving from the repaint");
        h.Sut.IsArmed(1).Should().BeFalse();
        h.Sut.Confirm(1).Should().BeNull();
        h.Clock.ActiveTimerCount.Should().Be(0,
            "an expiry belongs to the epoch that claimed it — installing one for an epoch a disarm already superseded " +
            "leaks a callback that can only disarm somebody else's arm");
    }

    [Fact]
    public async Task A_confirmed_arm_survives_a_window_lapse_during_the_unlock_and_dispatches_exactly_once()
    {
        var h = new Harness();
        var id = await h.MapAsync(1, "Movie night");
        await h.Sut.ArmAsync(1);

        var runnable = h.Sut.Confirm(1);
        runnable.Should().NotBeNull();

        h.Clock.Advance(Window * 10);
        h.Sut.IsArmed(1).Should().BeFalse("the arm was consumed by tap 2");

        await runnable!(CancellationToken.None);
        await runnable(CancellationToken.None);

        h.Activated.Should().Equal([id], "the captured scene dispatches EXACTLY once, however many times UnlockAndRun runs it");
    }

    [Fact]
    public async Task Window_expiry_pushes_a_change_signal_without_anyone_polling()
    {
        var h = new Harness();
        await h.MapAsync(3, "Bedtime");

        var signals = new List<(int Slot, bool IsArmed)>();
        h.Sut.ArmStateChanged += (_, e) => signals.Add((e.Slot, e.IsArmed));

        await h.Sut.ArmAsync(3);
        signals.Should().Equal((3, true));
        signals.Clear();

        h.Clock.Advance(Window + TimeSpan.FromSeconds(1));

        signals.Should().Equal([(3, false)], "the lapse raises the change signal so the tile can be repainted");
    }

    [Fact]
    public async Task Confirm_does_not_leave_a_pending_expiry_that_disarms_a_later_arm()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        await h.MapAsync(2, "Bedtime");

        await h.Sut.ArmAsync(1);
        h.Sut.Confirm(1).Should().NotBeNull();

        await h.Sut.ArmAsync(2);
        h.Clock.Advance(Window - TimeSpan.FromSeconds(1));

        h.Sut.IsArmed(2).Should().BeTrue("a superseded window must not disarm the arm that replaced it");
    }

    [Fact]
    public async Task A_disarm_is_honoured_by_Confirm_before_its_marshalled_clear_has_drained()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        await h.Sut.ArmAsync(1);
        h.Sut.IsArmed(1).Should().BeTrue();

        h.Dispatcher.Defer = true;

        h.Sut.DisarmAll();

        h.Sut.Confirm(1).Should().BeNull(
            "the arm was disarmed — by the shade closing or by the sign-out scrub — and the fact that its repaint " +
            "has not reached the main looper yet cannot make it live again. ClearSlotsAsync books surface 2a on the " +
            "strength of the disarm having HAPPENED, so a tap in this window running a scene is the disarm guarantee failing " +
            "in the dangerous direction");
        h.Activated.Should().BeEmpty();

        h.Dispatcher.DrainPending();
        h.Sut.IsArmed(1).Should().BeFalse("the marshalled clear then takes the rendered affordance down too");
        h.Sut.Confirm(1).Should().BeNull();
        h.Activated.Should().BeEmpty();
    }

    [Fact]
    public async Task Back_to_back_confirms_hand_back_exactly_one_dispatch_even_before_the_clear_drains()
    {
        var h = new Harness();
        var id = await h.MapAsync(1, "Movie night");
        await h.Sut.ArmAsync(1);

        h.Dispatcher.Defer = true;

        var first = h.Sut.Confirm(1);
        first.Should().NotBeNull("the first tap 2 confirms");

        var second = h.Sut.Confirm(1);
        second.Should().BeNull(
            "the arm is consumed by the FIRST confirm. A second closure over the same scene id is a second " +
            "dispatch of an N-device scene the user authorised once");

        await first!(CancellationToken.None);
        h.Activated.Should().Equal([id], "one arm, one dispatch");
    }

    [Fact]
    public async Task A_lapsed_window_cannot_be_confirmed_by_a_tap_queued_behind_the_marshalled_clear()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        await h.Sut.ArmAsync(1);

        h.Dispatcher.Defer = true;
        var postsBeforeLapse = h.Dispatcher.PostCount;

        h.Clock.Advance(Window + TimeSpan.FromSeconds(1));

        h.Dispatcher.PostCount.Should().Be(postsBeforeLapse + 1,
            "the lapse only POSTS its clear — which is exactly why the lapse itself has to take effect " +
            "synchronously");
        h.Sut.Confirm(1).Should().BeNull(
            "the 5 s window has provably lapsed. A tap sitting on the main thread behind the lapse's own clear " +
            "would otherwise dispatch a scene from a single effective tap, with the two-tap gate's window over");
        h.Activated.Should().BeEmpty();

        h.Dispatcher.DrainPending();
        h.Sut.IsArmed(1).Should().BeFalse();
        h.Activated.Should().BeEmpty();
    }

    [Fact]
    public async Task Dispose_while_ArmAsync_is_suspended_abandons_the_arm_and_installs_no_orphan_expiry()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Settings.SceneSlotReadGate = _ =>
        {
            suspended.TrySetResult();
            return release.Task;
        };

        var armTask = h.Sut.ArmAsync(1);
        await suspended.Task;

        h.Sut.Dispose();
        release.SetResult();

        (await armTask).Should().Be(
            SceneSlotArmOutcome.Superseded,
            "the instance was disposed mid-arm, so the marshalled write can never land — reporting a successful " +
            "arm is an affordance lie in the direction the two-tap gate exists to prevent. Disposal is a teardown, " +
            "not a refusal, so the head stays silent rather than launching Settings out of a dying process");

        h.Clock.ActiveTimerCount.Should().Be(0,
            "an expiry installed after Dispose is owned by nothing: CancelExpiryTimer is reachable only from the " +
            "three transition paths and none of them will run again");

        h.Settings.SceneSlotReadGate = null;
        h.Sut.IsArmed(1).Should().BeFalse();
        h.Sut.Confirm(1).Should().BeNull();
        h.Activated.Should().BeEmpty();
    }

    [Fact]
    public async Task Dispose_clears_an_arm_it_finds_rather_than_leaving_Confirm_painted_for_ever()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        await h.MapAsync(2, "Bedtime");

        (await h.Sut.ArmAsync(2)).Should().Be(SceneSlotArmOutcome.Armed);
        h.Sut.IsArmed(2).Should().BeTrue("the arm is written BEFORE the disposal — that is the whole case");

        h.Sut.Dispose();

        h.Sut.IsArmed(2).Should().BeFalse(
            "Post drops anything a disposed instance queues, so the clear has to happen inside Dispose's own lock — " +
            "otherwise the arm outlives the instance with a retired generation and IsArmed keeps saying yes");

        var states = await h.Sut.GetSlotStatesAsync();
        states.Single(s => s.Slot == 2).Should().BeEquivalentTo(
            new { Label = "Bedtime", TileState = TileState.Inactive, IsArmed = false },
            "the projection takes the `arm?.Slot == slot` branch off the SAME field, so a surviving arm paints " +
            "Confirm?/Active on a gate that will refuse every tap — the rendered affordance must match the gate");
        states.Should().NotContain(s => s.Label == QuickSettingsSceneSlots.ConfirmLabel);
        states.Should().NotBeEmpty().And.OnlyContain(s => !s.IsArmed);

        h.Sut.Confirm(2).Should().BeNull("a disposed instance dispatches nothing, which was already true");
        h.Activated.Should().BeEmpty();
    }

    [Fact]
    public async Task Sign_out_clears_every_slot_mapping_and_disarms()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        await h.MapAsync(2, "Bedtime");
        await h.MapAsync(3, "Away");
        await h.Sut.ArmAsync(1);

        await h.Sut.ClearSlotsAsync();

        h.Sut.IsArmed(1).Should().BeFalse();
        (await h.Settings.GetSceneSlotAsync(1)).Should().BeNull();
        (await h.Settings.GetSceneSlotAsync(2)).Should().BeNull();
        (await h.Settings.GetSceneSlotAsync(3)).Should().BeNull();

        var states = await h.Sut.GetSlotStatesAsync();
        states.Should().NotBeEmpty().And.OnlyContain(s => s.TileState == TileState.Inactive,
            "the scrubbed tiles read 'Sign in to Reeve' / 'Choose a scene in Reeve', and both are instructions the " +
            "user must be able to tap");
        states.Should().NotContain(s => s.Label == "Movie night" || s.Label == "Bedtime" || s.Label == "Away");
    }

    [Fact]
    public async Task A_throwing_arm_repaint_does_not_skip_the_persisted_slot_unmap()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        await h.MapAsync(2, "Bedtime");
        await h.Sut.ArmAsync(1);

        h.Sut.ArmStateChanged += (_, _) => throw new InvalidOperationException("QsTile peer is dead");

        await h.Sut.ClearSlotsAsync();

        h.Settings.SceneSlotClears.Should().Be(1,
            "the persisted unmap is the only half of surface 2a that survives process death, and it is the half " +
            "that closes the leak — it must not be conditional on a tile repaint succeeding");
        (await h.Settings.GetSceneSlotAsync(1)).Should().BeNull();
        (await h.Settings.GetSceneSlotAsync(2)).Should().BeNull();

        h.Logs.Should().ContainSingle(l => l.Contains("disarm", StringComparison.OrdinalIgnoreCase),
            "swallowed is not the same as silent — the failed disarm still has to be reported");
    }

    [Fact]
    public async Task Arm_confirm_and_expiry_mutations_marshal_through_the_main_thread_dispatcher()
    {
        var h = new Harness();
        await h.MapAsync(1, "Movie night");
        h.Dispatcher.Defer = true;

        (await h.Sut.ArmAsync(1)).Should().Be(SceneSlotArmOutcome.Armed);
        h.Dispatcher.PostCount.Should().Be(1, "the arm mutation must be POSTED, not applied inline");
        h.Sut.IsArmed(1).Should().BeFalse("bound state must stay untouched until the marshalled callback runs");
        h.Dispatcher.DrainPending();
        h.Sut.IsArmed(1).Should().BeTrue();

        var runnable = h.Sut.Confirm(1);
        runnable.Should().NotBeNull();
        h.Dispatcher.PostCount.Should().Be(2, "the disarm-on-confirm mutation must also be POSTED");
        h.Sut.IsArmed(1).Should().BeTrue("the Confirm? affordance stays lit until the marshalled disarm runs on the UI thread");
        h.Dispatcher.DrainPending();
        h.Sut.IsArmed(1).Should().BeFalse();

        await h.Sut.ArmAsync(1);
        h.Dispatcher.DrainPending();
        var postsBeforeLapse = h.Dispatcher.PostCount;

        h.Clock.Advance(Window + TimeSpan.FromSeconds(1));

        h.Dispatcher.PostCount.Should().Be(postsBeforeLapse + 1,
            "the expiry timer callback must route its mutation through IMainThreadDispatcher.Post");
        h.Sut.IsArmed(1).Should().BeTrue("the timer callback only POSTS the lapse — it must not touch bound state itself");

        h.Dispatcher.DrainPending();
        h.Sut.IsArmed(1).Should().BeFalse("once the marshalled lapse runs on the UI thread the affordance expires");
    }
}
