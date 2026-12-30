using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Application.BabyMonitor;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BabyMonitorEvaluatorApiTests : IDisposable
{
    private const string Root = "/api/baby-monitor/profiles";
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;

    public BabyMonitorEvaluatorApiTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = _defaultUserId;

    [Fact]
    public async Task Sound_reaches_member_and_state_exposes_profile_commit_time()
    {
        var (profile, member, camera, session) = await StartMonitorAsync("evaluator-alert");
        await PublishSoundAsync(camera);

        var delivered = await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.UserId == member && item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Alert,
            1, TimeSpan.FromSeconds(15));
        delivered.Should().ContainSingle().Which.Message.Trigger.Should().Be(BabyMonitorTriggers.Sound);

        var heartbeat = await _client.PutAsync($"{Root}/{profile}/sessions/{session}/heartbeat", null);
        heartbeat.StatusCode.Should().Be(HttpStatusCode.OK);
        (await heartbeat.Content.ReadFromJsonAsync<BabyMonitorStateResponse>())!.EvaluatorLastCommittedAtUtc.Should().NotBeNull();
        var state = await GetStateAsync(profile, member);
        state.Episode.Should().NotBeNull();
        state.Episode!.Acknowledged.Should().BeFalse();
        state.EvaluatorLastCommittedAtUtc.Should().NotBeNull();
        (state.ServerTimeUtc - state.EvaluatorLastCommittedAtUtc!.Value).Should().BeLessThan(TimeSpan.FromSeconds(10));
        session.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task The_answer_to_a_session_start_already_says_that_the_monitor_works()
    {
        var manager = await _factory.CreateUserAsync("first-answer-manager", SeedIds.PowerUserRoleId);
        var member = await _factory.CreateUserAsync("first-answer-member", SeedIds.FamilyMemberRoleId);
        var profile = await _factory.CreateProfileAsync(manager, await _factory.CreateCameraAsync(), [member]);

        var started = await _client.StartSessionAsync(member, profile, "first-answer-phone");

        started.State.EvaluatorLastCommittedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task A_profile_created_a_moment_ago_hears_the_very_next_sound()
    {
        var (_, _, earlierCamera, _) = await StartMonitorAsync("earlier-profile");
        await PublishSoundAsync(earlierCamera);
        var (profile, member, camera, _) = await StartMonitorAsync("new-profile");

        await PublishSoundAsync(camera);

        var delivered = await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.UserId == member && item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Alert,
            1, TimeSpan.FromSeconds(15));
        delivered.Should().ContainSingle();
    }

    [Fact]
    public async Task A_sound_and_a_sign_of_listening_find_their_profiles_without_a_statement()
    {
        var (_, _, camera, _) = await StartMonitorAsync("no-statement");
        var listening = _factory.Services.GetRequiredService<IBabyMonitorListeningIngest>();
        using var statements = new DatabaseStatements(new NpgsqlConnectionStringBuilder(_factory.PostgresConnectionString).Database!);

        await listening.OnListeningAsync(camera, null, CancellationToken.None);
        await PublishSoundAsync(camera);

        statements.Taken().Should().NotContain(text => text.Contains("baby_monitor_profiles"));
    }

    [Fact]
    public async Task A_sign_of_listening_that_names_the_sound_rings_when_it_is_repeated()
    {
        var manager = await _factory.CreateUserAsync("repeated-sound-manager", SeedIds.PowerUserRoleId);
        var member = await _factory.CreateUserAsync("repeated-sound-member", SeedIds.FamilyMemberRoleId);
        var camera = await _factory.CreateCameraAsync();
        var profile = await _factory.CreateProfileAsync(manager, camera, [member], ["crying"], "medium");
        await _client.StartSessionAsync(member, profile, "repeated-sound-phone");
        var listening = _factory.Services.GetRequiredService<IBabyMonitorListeningIngest>();
        using var enough = new CancellationTokenSource();

        var beats = Task.Run(async () =>
        {
            using var every = new PeriodicTimer(TimeSpan.FromSeconds(3));
            do
            {
                await listening.OnListeningAsync(camera, "crying", CancellationToken.None);
            }
            while (!enough.IsCancellationRequested && await every.WaitForNextTickAsync(CancellationToken.None));
        });
        var delivered = await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.UserId == member && item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Alert,
            1, TimeSpan.FromSeconds(30));
        await enough.CancelAsync();
        await beats;

        delivered.Should().ContainSingle().Which.Message.SoundClass.Should().Be("crying");
    }

    [Fact]
    public async Task Episode_survives_last_session_and_is_returned_to_a_new_session()
    {
        var (profile, member, camera, session) = await StartMonitorAsync("episode-survives-session");
        await PublishSoundAsync(camera);
        await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.UserId == member && item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Alert,
            1, TimeSpan.FromSeconds(15));

        TestAuthHandler.UserId = member;
        (await _client.DeleteAsync($"{Root}/{profile}/sessions/{session}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var afterDelete = await GetStateAsync(profile, member);
        var committedAfterDelete = false;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(100);
            var next = await GetStateAsync(profile, member);
            if (next.EvaluatorLastCommittedAtUtc > afterDelete.EvaluatorLastCommittedAtUtc)
            {
                committedAfterDelete = true;
                next.Episode.Should().NotBeNull();
                break;
            }
        }
        committedAfterDelete.Should().BeTrue("the owner must commit a tick after the last session is deleted");

        var started = await _client.PostAsJsonAsync($"{Root}/{profile}/sessions", new BabyMonitorStartSessionRequest("reconnected-phone"));
        started.StatusCode.Should().Be(HttpStatusCode.Created);
        var response = (await started.Content.ReadFromJsonAsync<BabyMonitorSessionResponse>())!;
        response.State.Episode.Should().NotBeNull();
        response.State.Episode!.EpisodeId.Should().Be((await GetStateAsync(profile, member)).Episode!.EpisodeId);
    }

    [Fact]
    public async Task One_acknowledgement_reaches_both_members_once_and_a_stale_episode_is_refused()
    {
        var (profile, camera, a, b, _, _) = await StartTwoMembersAsync("shared-ack");
        await PublishSoundAsync(camera);
        var alerts = await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Alert, 2, TimeSpan.FromSeconds(15));
        alerts.Select(item => item.UserId).Should().BeEquivalentTo([a, b]);
        var episode = alerts[0].Message.EpisodeId!.Value;

        var first = await Acknowledge(a, profile, episode);
        var acknowledged = await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Acknowledged, 2, TimeSpan.FromSeconds(15));
        var second = await Acknowledge(b, profile, episode);
        await _client.WaitForEvaluatorToAdvanceAsync(a, profile, TimeSpan.FromSeconds(2));
        var stale = await Acknowledge(a, profile, Guid.NewGuid());

        first.StatusCode.Should().Be(HttpStatusCode.Accepted);
        acknowledged.Select(item => item.UserId).Should().BeEquivalentTo([a, b]);
        acknowledged.Should().NotBeEmpty().And.OnlyContain(item => item.Message.EpisodeId == episode && item.Message.SubjectUserId == a);
        second.StatusCode.Should().Be(HttpStatusCode.Accepted);
        _factory.BabyMonitorMessages.Matching(item => item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Acknowledged)
            .Should().HaveCount(2, "the second acknowledgement of an acknowledged episode is accepted and ignored");
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.ErrorCodeAsync()).Should().Be(BabyMonitorEpisodeNotCurrentException.ErrorCode);
    }

    [Fact]
    public async Task A_test_alert_reaches_only_its_own_session_is_rate_limited_and_cannot_use_another_users_session()
    {
        var (profile, _, a, b, sessionA, _) = await StartTwoMembersAsync("test-alert");

        var first = await TestAlert(a, profile, sessionA);
        var delivered = await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Test, 1, TimeSpan.FromSeconds(15));
        var second = await TestAlert(a, profile, sessionA);
        var foreign = await TestAlert(b, profile, sessionA);

        first.StatusCode.Should().Be(HttpStatusCode.Accepted);
        delivered.Should().ContainSingle().Which.Should().Match<(Guid UserId, BabyMonitorMessage Message)>(item => item.UserId == a && item.Message.SessionId == sessionA);
        second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await second.ErrorCodeAsync()).Should().Be(BabyMonitorTestAlertRateLimitedException.ErrorCode);
        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.ErrorCodeAsync()).Should().Be(BabyMonitorSessionUnknownException.ErrorCode);
        await _client.WaitForEvaluatorToAdvanceAsync(a, profile, TimeSpan.FromSeconds(2));
        _factory.BabyMonitorMessages.Matching(item => item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Test)
            .Should().ContainSingle("neither the rate-limited nor the foreign request reached the owner");
    }

    [Fact]
    public async Task Sustained_motion_on_an_online_camera_raises_a_motion_alert()
    {
        var (profile, member, camera, _) = await StartMotionMonitorAsync("motion-online", online: true);
        await using var moving = _factory.KeepCameraMovingAsync(camera);

        var delivered = await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.UserId == member && item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Alert,
            1, TimeSpan.FromSeconds(20));

        delivered.Should().ContainSingle().Which.Message.Trigger.Should().Be(BabyMonitorTriggers.Motion);
    }

    [Fact]
    public async Task Sustained_motion_on_an_offline_camera_still_raises_a_motion_alert()
    {
        var (profile, member, camera, _) = await StartMotionMonitorAsync("motion-offline", online: false);
        await using var moving = _factory.KeepCameraMovingAsync(camera);

        var delivered = await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.UserId == member && item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Alert,
            1, TimeSpan.FromSeconds(20));

        delivered.Should().ContainSingle().Which.Message.Trigger.Should().Be(BabyMonitorTriggers.Motion, "the gate's counted stretch is motion whatever the owning plugin's availability says");
    }

    [Fact]
    public async Task A_camera_the_gate_reports_no_motion_for_raises_no_alert()
    {
        var (profile, member, _, _) = await StartMotionMonitorAsync("motion-none", online: true);

        await _client.WaitForEvaluatorToAdvanceAsync(member, profile, TimeSpan.FromSeconds(15));

        _factory.BabyMonitorMessages.Matching(item => item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Alert)
            .Should().BeEmpty("a camera nobody reports moving has no stretch to count, however its stored state reads");
    }

    [Fact]
    public async Task Camera_fault_appears_in_state_and_clears_without_a_health_message()
    {
        var (profile, member, camera, session) = await StartMonitorAsync("camera-health");
        await _factory.SetCameraOfflineAsync(camera);
        BabyMonitorStateResponse state = null!;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(500);
            state = await GetStateAsync(profile, member);
            if (state.Health.Contains(BabyMonitorReasons.CameraOffline)) break;
        }
        state.Health.Should().Contain(BabyMonitorReasons.CameraOffline);
        (await HeartbeatStateAsync(profile, member, session)).Health.Should().Contain(BabyMonitorReasons.CameraOffline);
        _factory.BabyMonitorMessages.Matching(item => item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Health).Should().BeEmpty();

        await _factory.SetCameraOnlineAsync(camera);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await Task.Delay(500);
            state = await GetStateAsync(profile, member);
            if (!state.Health.Contains(BabyMonitorReasons.CameraOffline)) break;
        }
        state.Health.Should().NotContain(BabyMonitorReasons.CameraOffline);
        (await HeartbeatStateAsync(profile, member, session)).Health.Should().NotContain(BabyMonitorReasons.CameraOffline);
        _factory.BabyMonitorMessages.Matching(item => item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Health).Should().BeEmpty();
    }

    [Fact]
    public async Task Ending_the_last_session_resets_camera_health_until_a_new_session_runs_for_sixty_seconds()
    {
        var (profile, member, camera, session) = await StartMonitorAsync("camera-health-session");
        await _factory.SetCameraOfflineAsync(camera);
        await WaitForHealthAsync(profile, member, BabyMonitorReasons.CameraOffline, expected: true);
        TestAuthHandler.UserId = member;
        (await _client.DeleteAsync($"{Root}/{profile}/sessions/{session}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await WaitForHealthAsync(profile, member, BabyMonitorReasons.CameraOffline, expected: false);

        var started = await _client.PostAsJsonAsync($"{Root}/{profile}/sessions", new BabyMonitorStartSessionRequest("camera-health-reconnect"));
        started.StatusCode.Should().Be(HttpStatusCode.Created);
        var response = (await started.Content.ReadFromJsonAsync<BabyMonitorSessionResponse>())!;
        response.State.Health.Should().NotContain(BabyMonitorReasons.CameraOffline);
        await WaitForHealthAsync(profile, member, BabyMonitorReasons.CameraOffline, expected: true);
    }

    [Fact]
    public async Task Disabling_the_camera_plugin_lists_the_camera_as_offline_without_a_health_message()
    {
        var (profile, member, camera, session) = await StartMonitorAsync("camera-health-disabled");
        await _factory.DisableCameraPluginAsync(camera);
        await WaitForHealthAsync(profile, member, BabyMonitorReasons.CameraOffline, expected: true);
        (await HeartbeatStateAsync(profile, member, session)).Health.Should().Contain(BabyMonitorReasons.CameraOffline);
        _factory.BabyMonitorMessages.Matching(item => item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Health).Should().BeEmpty();
    }

    private async Task<BabyMonitorStateResponse> HeartbeatStateAsync(Guid profile, Guid member, Guid session)
    {
        TestAuthHandler.UserId = member;
        var response = await _client.PutAsync($"{Root}/{profile}/sessions/{session}/heartbeat", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<BabyMonitorStateResponse>())!;
    }

    private async Task WaitForHealthAsync(Guid profile, Guid member, string reason, bool expected)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var hasReason = (await GetStateAsync(profile, member)).Health.Contains(reason);
            if (hasReason == expected) return;
            await Task.Delay(500);
        }
        (await GetStateAsync(profile, member)).Health.Contains(reason).Should().Be(expected);
    }

    private async Task<(Guid Profile, Guid Member, Guid Camera, Guid Session)> StartMotionMonitorAsync(string name, bool online)
    {
        var manager = await _factory.CreateUserAsync($"{name}-manager", SeedIds.PowerUserRoleId);
        var member = await _factory.CreateUserAsync($"{name}-member", SeedIds.FamilyMemberRoleId);
        var camera = await _factory.CreateCameraAsync();
        if (!online) await _factory.SetCameraOfflineAsync(camera);
        var profile = await _factory.CreateProfileAsync(manager, camera, [member], ["crying"], "high", motionEnabled: true, motionMinSeconds: 5);
        return (profile, member, camera, (await _client.StartSessionAsync(member, profile, $"{name}-phone")).SessionId);
    }

    private async Task<(Guid Profile, Guid Camera, Guid MemberA, Guid MemberB, Guid SessionA, Guid SessionB)> StartTwoMembersAsync(string name)
    {
        var manager = await _factory.CreateUserAsync($"{name}-manager", SeedIds.PowerUserRoleId);
        var a = await _factory.CreateUserAsync($"{name}-a", SeedIds.FamilyMemberRoleId);
        var b = await _factory.CreateUserAsync($"{name}-b", SeedIds.FamilyMemberRoleId);
        var camera = await _factory.CreateCameraAsync();
        var profile = await _factory.CreateProfileAsync(manager, camera, [a, b], ["crying"], "high");
        var sessionA = (await _client.StartSessionAsync(a, profile, $"{name}-phone-a")).SessionId;
        var sessionB = (await _client.StartSessionAsync(b, profile, $"{name}-phone-b")).SessionId;
        return (profile, camera, a, b, sessionA, sessionB);
    }

    private Task<HttpResponseMessage> Acknowledge(Guid user, Guid profile, Guid episode)
    {
        TestAuthHandler.UserId = user;
        return _client.PostAsync($"{Root}/{profile}/episodes/{episode}/acknowledge", null);
    }

    private Task<HttpResponseMessage> TestAlert(Guid user, Guid profile, Guid session)
    {
        TestAuthHandler.UserId = user;
        return _client.PostAsync($"{Root}/{profile}/sessions/{session}/test-alert", null);
    }

    private async Task<(Guid Profile, Guid Member, Guid Camera, Guid Session)> StartMonitorAsync(string userName)
    {
        var manager = await _factory.CreateUserAsync($"{userName}-manager", SeedIds.PowerUserRoleId);
        var member = await _factory.CreateUserAsync($"{userName}-member", SeedIds.FamilyMemberRoleId);
        var camera = await _factory.CreateCameraAsync();
        var profile = await _factory.CreateProfileAsync(manager, camera, [member], ["crying"], "high");
        TestAuthHandler.UserId = member;
        var start = await _client.PostAsJsonAsync($"{Root}/{profile}/sessions", new BabyMonitorStartSessionRequest($"{userName}-phone"));
        start.StatusCode.Should().Be(HttpStatusCode.Created);
        return (profile, member, camera, (await start.Content.ReadFromJsonAsync<BabyMonitorSessionResponse>())!.SessionId);
    }

    private async Task<BabyMonitorStateResponse> GetStateAsync(Guid profile, Guid member)
    {
        TestAuthHandler.UserId = member;
        var response = await _client.GetAsync($"{Root}/{profile}/state");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<BabyMonitorStateResponse>())!;
    }

    private Task PublishSoundAsync(Guid camera) => _factory.Services.PublishCryingAsync(camera);
}
