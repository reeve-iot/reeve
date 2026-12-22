using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.BabyMonitor;
using Reeve.Domain.Entities;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BabyMonitorSessionApiTests : IDisposable
{
    private const string Root = "/api/baby-monitor";
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid priorUser = TestAuthHandler.UserId;

    public BabyMonitorSessionApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.Clock.Reset();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = priorUser;

    [Fact]
    public async Task With_the_deployment_option_off_every_baby_monitor_call_answers_disabled()
    {
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("BabyMonitor:Enabled", "false"));
        using var offClient = host.CreateClient();
        var manager = await factory.CreateUserAsync("monitor-manager", SeedIds.PowerUserRoleId);
        TestAuthHandler.UserId = manager;
        var missingProfile = Guid.NewGuid();

        var responses = new[]
        {
            await offClient.GetAsync($"{Root}/profiles/mine"),
            await offClient.PostAsJsonAsync($"{Root}/profiles/{missingProfile}/sessions", new BabyMonitorStartSessionRequest("phone-1")),
            await offClient.PutAsync($"{Root}/profiles/{missingProfile}/sessions/{Guid.NewGuid()}/heartbeat", null),
            await offClient.GetAsync($"{Root}/profiles/{missingProfile}/state"),
            await offClient.GetAsync($"{Root}/profiles"),
        };

        foreach (var response in responses)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            problem.RootElement.GetProperty("errorCode").GetString().Should().Be(BabyMonitorDisabledException.ErrorCode);
        }
    }

    [Fact]
    public async Task A_member_can_start_heartbeat_and_end_a_cookie_session()
    {
        var manager = await factory.CreateUserAsync("monitor-manager", SeedIds.PowerUserRoleId);
        var member = await factory.CreateUserAsync("monitor-member", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        var profile = await factory.CreateProfileAsync(manager, camera, [member]);
        TestAuthHandler.UserId = member;

        var start = await client.PostAsJsonAsync($"{Root}/profiles/{profile}/sessions", new BabyMonitorStartSessionRequest("phone-1"));
        start.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = (await start.Content.ReadFromJsonAsync<BabyMonitorSessionResponse>())!;
        var heartbeat = await client.PutAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}/heartbeat", null);
        heartbeat.StatusCode.Should().Be(HttpStatusCode.OK);
        (await heartbeat.Content.ReadFromJsonAsync<BabyMonitorStateResponse>())!.ServerTimeUtc.Should().NotBe(default);
        (await client.DeleteAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var afterEnd = await client.PutAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}/heartbeat", null);
        afterEnd.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var problem = JsonDocument.Parse(await afterEnd.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("errorCode").GetString().Should().Be(BabyMonitorSessionUnknownException.ErrorCode);
    }

    [Fact]
    public async Task A_manager_lists_the_live_sessions_of_a_profile_until_they_end()
    {
        var manager = await factory.CreateUserAsync("live-list-manager", SeedIds.PowerUserRoleId);
        var member = await factory.CreateUserAsync("live-list-member", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        var profile = await factory.CreateProfileAsync(manager, camera, [member]);
        var session = await client.StartSessionAsync(member, profile, "install-abcd1234");

        TestAuthHandler.UserId = manager;
        var listed = await client.GetAsync($"{Root}/profiles/{profile}/live-sessions");
        listed.StatusCode.Should().Be(HttpStatusCode.OK);
        var live = (await listed.Content.ReadFromJsonAsync<BabyMonitorLiveSessionResponse[]>())!;
        live.Should().ContainSingle().Which.Should().Match<BabyMonitorLiveSessionResponse>(item =>
            item.SessionId == session.SessionId && item.UserId == member && item.UserDisplayName == "live-list-member" && item.DeviceTag == "1234");

        TestAuthHandler.UserId = member;
        (await client.DeleteAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        TestAuthHandler.UserId = manager;
        var afterEnd = await client.GetFromJsonAsync<BabyMonitorLiveSessionResponse[]>($"{Root}/profiles/{profile}/live-sessions");
        afterEnd.Should().BeEmpty();

        TestAuthHandler.UserId = member;
        (await client.GetAsync($"{Root}/profiles/{profile}/live-sessions")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        TestAuthHandler.UserId = manager;
        (await client.GetAsync($"{Root}/profiles/{Guid.NewGuid()}/live-sessions")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Non_members_and_members_with_hidden_camera_access_cannot_start()
    {
        var manager = await factory.CreateUserAsync("monitor-manager", SeedIds.PowerUserRoleId);
        var member = await factory.CreateUserAsync("monitor-member", SeedIds.FamilyMemberRoleId);
        var outsider = await factory.CreateUserAsync("monitor-outsider", SeedIds.FamilyMemberRoleId);
        var hidden = await factory.CreateUserAsync("monitor-hidden", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        var profile = await factory.CreateProfileAsync(manager, camera, [member, hidden]);
        await factory.HideAsync(hidden, camera);

        TestAuthHandler.UserId = outsider;
        (await client.PostAsJsonAsync($"{Root}/profiles/{profile}/sessions", new BabyMonitorStartSessionRequest("outside"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        TestAuthHandler.UserId = hidden;
        (await client.PostAsJsonAsync($"{Root}/profiles/{profile}/sessions", new BabyMonitorStartSessionRequest("hidden"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_live_session_is_revoked_after_camera_access_becomes_hidden()
    {
        var manager = await factory.CreateUserAsync("hidden-heartbeat-manager", SeedIds.PowerUserRoleId);
        var member = await factory.CreateUserAsync("hidden-heartbeat-member", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        var profile = await factory.CreateProfileAsync(manager, camera, [member]);
        TestAuthHandler.UserId = member;
        var start = await client.PostAsJsonAsync($"{Root}/profiles/{profile}/sessions", new BabyMonitorStartSessionRequest("hidden-heartbeat"));
        var session = (await start.Content.ReadFromJsonAsync<BabyMonitorSessionResponse>())!;
        await factory.HideAsync(member, camera);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        HttpResponseMessage heartbeat;
        do
        {
            heartbeat = await client.PutAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}/heartbeat", null);
            if (heartbeat.StatusCode == HttpStatusCode.Forbidden) break;
            heartbeat.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        } while (DateTimeOffset.UtcNow < deadline);

        heartbeat.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using (var problem = JsonDocument.Parse(await heartbeat.Content.ReadAsStringAsync()))
            problem.RootElement.GetProperty("errorCode").GetString().Should().Be(BabyMonitorAccessRevokedException.ErrorCode);
        (await client.PutAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}/heartbeat", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task State_requires_a_usable_profile_and_returns_its_id_to_a_member()
    {
        var manager = await factory.CreateUserAsync("state-manager", SeedIds.PowerUserRoleId);
        var member = await factory.CreateUserAsync("state-member", SeedIds.FamilyMemberRoleId);
        var outsider = await factory.CreateUserAsync("state-outsider", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        var profile = await factory.CreateProfileAsync(manager, camera, [member]);

        TestAuthHandler.UserId = member;
        var success = await client.GetAsync($"{Root}/profiles/{profile}/state");
        success.StatusCode.Should().Be(HttpStatusCode.OK);
        (await success.Content.ReadFromJsonAsync<BabyMonitorStateResponse>())!.ProfileId.Should().Be(profile);
        TestAuthHandler.UserId = outsider;
        (await client.GetAsync($"{Root}/profiles/{profile}/state")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Start_rejects_an_invalid_installation_id()
    {
        var manager = await factory.CreateUserAsync("validation-manager", SeedIds.PowerUserRoleId);
        var member = await factory.CreateUserAsync("validation-member", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        var profile = await factory.CreateProfileAsync(manager, camera, [member]);
        TestAuthHandler.UserId = member;

        var response = await client.PostAsJsonAsync($"{Root}/profiles/{profile}/sessions", new BabyMonitorStartSessionRequest("bad installation"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Mine_lists_only_profiles_with_current_camera_access()
    {
        var manager = await factory.CreateUserAsync("mine-manager", SeedIds.PowerUserRoleId);
        var member = await factory.CreateUserAsync("mine-member", SeedIds.FamilyMemberRoleId);
        var viewer = await factory.CreateUserAsync("mine-viewer", SeedIds.ReadOnlyViewerRoleId);
        var outsider = await factory.CreateUserAsync("mine-outsider", SeedIds.FamilyMemberRoleId);
        var windowed = await factory.CreateUserAsync("mine-windowed", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        var profile = await factory.CreateProfileAsync(manager, camera, [member, viewer, windowed]);
        await factory.AddTimeWindowAsync(windowed, camera, factory.Clock.UtcNow.DayOfWeek);
        TestAuthHandler.UserId = member;

        (await client.GetFromJsonAsync<List<BabyMonitorMyProfileResponse>>($"{Root}/profiles/mine"))!
            .Should().ContainSingle(item => item.Id == profile && item.CameraName == "Nursery"
                && item.CanControlCamera && !item.CameraAccessTimeLimited);
        TestAuthHandler.UserId = viewer;
        (await client.GetFromJsonAsync<List<BabyMonitorMyProfileResponse>>($"{Root}/profiles/mine"))!
            .Should().ContainSingle(item => item.Id == profile && !item.CanControlCamera);
        TestAuthHandler.UserId = outsider;
        (await client.GetFromJsonAsync<List<BabyMonitorMyProfileResponse>>($"{Root}/profiles/mine"))!.Should().BeEmpty();
        TestAuthHandler.UserId = windowed;
        (await client.GetFromJsonAsync<List<BabyMonitorMyProfileResponse>>($"{Root}/profiles/mine"))!
            .Should().ContainSingle(item => item.Id == profile && item.CameraAccessTimeLimited);

        var outsideWindow = await factory.CreateUserAsync("mine-outside-window", SeedIds.FamilyMemberRoleId);
        var outsideProfile = await factory.CreateProfileAsync(manager, camera, [outsideWindow], ["scream"]);
        await factory.AddTimeWindowAsync(outsideWindow, camera, DayOfWeek.Monday);
        TestAuthHandler.UserId = outsideWindow;
        (await client.GetFromJsonAsync<List<BabyMonitorMyProfileResponse>>($"{Root}/profiles/mine"))!.Should().BeEmpty();
        (await client.PostAsJsonAsync($"{Root}/profiles/{outsideProfile}/sessions", new BabyMonitorStartSessionRequest("outside-window")))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        var hiddenMember = await factory.CreateUserAsync("mine-hidden", SeedIds.FamilyMemberRoleId);
        await factory.CreateProfileAsync(manager, camera, [hiddenMember], ["scream"]);
        await factory.HideAsync(hiddenMember, camera);
        TestAuthHandler.UserId = hiddenMember;
        (await client.GetFromJsonAsync<List<BabyMonitorMyProfileResponse>>($"{Root}/profiles/mine"))!.Should().BeEmpty();
    }

    [Fact]
    public async Task Revoked_or_disabled_members_lose_their_session_on_heartbeat()
    {
        var manager = await factory.CreateUserAsync("revoke-manager", SeedIds.PowerUserRoleId);
        var member = await factory.CreateUserAsync("revoke-member", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        var profile = await factory.CreateProfileAsync(manager, camera, [member]);
        TestAuthHandler.UserId = member;
        var start = await client.PostAsJsonAsync($"{Root}/profiles/{profile}/sessions", new BabyMonitorStartSessionRequest("phone-revoked"));
        var session = (await start.Content.ReadFromJsonAsync<BabyMonitorSessionResponse>())!;

        TestAuthHandler.UserId = manager;
        await client.PutAsJsonAsync($"{Root}/profiles/{profile}", new BabyMonitorProfileRequest("Baby monitor test", camera,
            ["crying"], "medium", null, false, 20, 3, null, []));
        TestAuthHandler.UserId = member;
        var heartbeat = await client.PutAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}/heartbeat", null);
        heartbeat.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using (var body = JsonDocument.Parse(await heartbeat.Content.ReadAsStringAsync()))
            body.RootElement.GetProperty("errorCode").GetString().Should().Be(BabyMonitorAccessRevokedException.ErrorCode);
        (await client.PutAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}/heartbeat", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var secondProfile = await factory.CreateProfileAsync(manager, camera, [member], ["scream"]);
        TestAuthHandler.UserId = member;
        var secondStart = await client.PostAsJsonAsync($"{Root}/profiles/{secondProfile}/sessions", new BabyMonitorStartSessionRequest("phone-disabled"));
        var secondSession = (await secondStart.Content.ReadFromJsonAsync<BabyMonitorSessionResponse>())!;
        await factory.DisableUserAsync(member);
        var disabledHeartbeat = await client.PutAsync($"{Root}/profiles/{secondProfile}/sessions/{secondSession.SessionId}/heartbeat", null);
        disabledHeartbeat.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using (var body = JsonDocument.Parse(await disabledHeartbeat.Content.ReadAsStringAsync()))
            body.RootElement.GetProperty("errorCode").GetString().Should().Be(BabyMonitorAccessRevokedException.ErrorCode);
        (await client.PutAsync($"{Root}/profiles/{secondProfile}/sessions/{secondSession.SessionId}/heartbeat", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetFromJsonAsync<List<BabyMonitorMyProfileResponse>>($"{Root}/profiles/mine"))!.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_users_session_is_not_disclosed_by_heartbeat_or_delete()
    {
        var manager = await factory.CreateUserAsync("owner-manager", SeedIds.PowerUserRoleId);
        var member = await factory.CreateUserAsync("owner-member", SeedIds.FamilyMemberRoleId);
        var stranger = await factory.CreateUserAsync("owner-stranger", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        var profile = await factory.CreateProfileAsync(manager, camera, [member]);
        TestAuthHandler.UserId = member;
        var start = await client.PostAsJsonAsync($"{Root}/profiles/{profile}/sessions", new BabyMonitorStartSessionRequest("phone-owner"));
        var session = (await start.Content.ReadFromJsonAsync<BabyMonitorSessionResponse>())!;
        TestAuthHandler.UserId = stranger;

        var strangerHeartbeat = await client.PutAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}/heartbeat", null);
        strangerHeartbeat.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using (var body = JsonDocument.Parse(await strangerHeartbeat.Content.ReadAsStringAsync()))
            body.RootElement.GetProperty("errorCode").GetString().Should().Be(BabyMonitorSessionUnknownException.ErrorCode);
        (await client.DeleteAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        TestAuthHandler.UserId = member;
        (await client.PutAsync($"{Root}/profiles/{profile}/sessions/{session.SessionId}/heartbeat", null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_bearer_token_is_refused_for_mine_and_session_start()
    {
        var manager = await factory.CreateUserAsync("monitor-manager", SeedIds.PowerUserRoleId);
        TestAuthHandler.UserId = manager;
        using var bearer = factory.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "x");

        (await bearer.GetAsync($"{Root}/profiles/mine")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await bearer.PostAsJsonAsync($"{Root}/profiles/{Guid.NewGuid()}/sessions", new BabyMonitorStartSessionRequest("phone"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await bearer.PutAsync($"{Root}/profiles/{Guid.NewGuid()}/sessions/{Guid.NewGuid()}/heartbeat", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
