using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BabyMonitorApiTests : IDisposable
{
    private const string Profiles = "/api/baby-monitor/profiles";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public BabyMonitorApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.Clock.Reset();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Fact]
    public async Task With_the_deployment_option_off_creating_a_profile_answers_with_the_disabled_code()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var camera = await factory.CreateCameraAsync();
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("BabyMonitor:Enabled", "false"));
        using var offClient = host.CreateClient();

        var response = await offClient.PostAsJsonAsync(Profiles, Request(camera, []));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("errorCode").GetString().Should().Be("baby-monitor-disabled");
    }

    [Fact]
    public async Task A_power_user_creates_a_profile_that_lists_with_its_camera_and_member_names_and_is_audited()
    {
        var managerId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var memberId = await factory.CreateUserAsync("jamie", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        TestAuthHandler.UserId = managerId;

        var created = await client.PostAsJsonAsync(Profiles, Request(camera, [managerId, memberId]));

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var listed = await client.GetFromJsonAsync<List<BabyMonitorProfileResponse>>(Profiles);
        var profile = listed!.Should().ContainSingle().Subject;
        profile.CameraName.Should().Be("Nursery");
        profile.Members.Select(m => m.DisplayName).Should().BeEquivalentTo(["pu", "jamie"]);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AuditEntries.AnyAsync(a => a.EventType == "babymonitor.profile.created")).Should().BeTrue();
    }

    [Fact]
    public async Task A_family_member_cannot_manage_profiles()
    {
        var camera = await factory.CreateCameraAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("jamie", SeedIds.FamilyMemberRoleId);

        var response = await client.PostAsJsonAsync(Profiles, Request(camera, []));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_manager_cannot_save_a_camera_hidden_from_them_nor_a_device_that_is_not_a_camera()
    {
        var managerId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var hiddenCamera = await factory.CreateCameraAsync();
        await factory.HideAsync(managerId, hiddenCamera);
        var light = await factory.CreateLogicalDeviceAsync("Light", "Lamp", null, await factory.CreatePluginInstanceAsync("fake-light", "Lights"), "light-1");
        TestAuthHandler.UserId = managerId;

        (await client.PostAsJsonAsync(Profiles, Request(hiddenCamera, []))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Profiles, Request(light, []))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_update_replaces_members_and_moves_the_version_on()
    {
        var managerId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var jamie = await factory.CreateUserAsync("jamie", SeedIds.FamilyMemberRoleId);
        var babysitter = await factory.CreateUserAsync("babysitter", SeedIds.GuestRoleId);
        var camera = await factory.CreateCameraAsync();
        TestAuthHandler.UserId = managerId;
        var created = await (await client.PostAsJsonAsync(Profiles, Request(camera, [managerId, jamie])))
            .Content.ReadFromJsonAsync<BabyMonitorProfileResponse>();

        var updated = await client.PutAsJsonAsync($"{Profiles}/{created!.Id}", Request(camera, [managerId, babysitter]));

        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await updated.Content.ReadFromJsonAsync<BabyMonitorProfileResponse>();
        body!.Members.Select(m => m.UserId).Should().BeEquivalentTo([managerId, babysitter]);
        body.Version.Should().BeGreaterThan(created.Version);
    }

    [Fact]
    public async Task A_member_that_is_not_an_active_user_is_refused()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var camera = await factory.CreateCameraAsync();

        var response = await client.PostAsJsonAsync(Profiles, Request(camera, [Guid.NewGuid()]));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Deleting_a_profile_removes_it_and_a_second_delete_is_not_found()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var camera = await factory.CreateCameraAsync();
        var created = await (await client.PostAsJsonAsync(Profiles, Request(camera, [])))
            .Content.ReadFromJsonAsync<BabyMonitorProfileResponse>();

        (await client.DeleteAsync($"{Profiles}/{created!.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"{Profiles}/{created.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Candidates_say_who_cannot_see_the_camera()
    {
        var managerId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var jamie = await factory.CreateUserAsync("jamie", SeedIds.FamilyMemberRoleId);
        var guest = await factory.CreateUserAsync("guest", SeedIds.GuestRoleId);
        var camera = await factory.CreateCameraAsync();
        await factory.HideAsync(guest, camera);
        TestAuthHandler.UserId = managerId;

        var candidates = await client.GetFromJsonAsync<List<BabyMonitorCandidateResponse>>(
            $"/api/baby-monitor/candidates?cameraDeviceId={camera}");

        candidates!.Single(c => c.UserId == jamie).CameraAccess.Should().Be(BabyMonitorCameraAccess.Full);
        candidates!.Single(c => c.UserId == guest).CameraAccess.Should().Be(BabyMonitorCameraAccess.None);
    }

    [Fact]
    public async Task Observed_sound_classes_are_the_distinct_recent_ones_of_that_camera_only()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var camera = await factory.CreateCameraAsync();
        var otherCamera = await factory.CreateCameraAsync();
        var now = factory.Clock.UtcNow;
        await LogSoundAsync(camera, "crying", now.AddMinutes(-5));
        await LogSoundAsync(camera, "crying", now.AddMinutes(-4));
        await LogSoundAsync(camera, "babbling", now.AddDays(-2));
        await LogSoundAsync(camera, "scream", now.AddDays(-45));
        await LogSoundAsync(otherCamera, "bark", now.AddMinutes(-1));

        var classes = await client.GetFromJsonAsync<List<string>>(
            $"/api/baby-monitor/sound-classes?cameraDeviceId={camera}");

        classes.Should().BeEquivalentTo(["babbling", "crying"]);
    }

    [Fact]
    public async Task Candidates_report_none_for_a_time_window_that_masks_no_permanent_access()
    {
        var managerId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var hiddenWithWindow = await factory.CreateUserAsync("hidden-window", SeedIds.FamilyMemberRoleId);
        var familyWithWindow = await factory.CreateUserAsync("family-window", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        await factory.HideAsync(hiddenWithWindow, camera);
        await factory.AddTimeWindowAsync(hiddenWithWindow, camera);
        await factory.AddTimeWindowAsync(familyWithWindow, camera);
        TestAuthHandler.UserId = managerId;

        var candidates = await client.GetFromJsonAsync<List<BabyMonitorCandidateResponse>>(
            $"/api/baby-monitor/candidates?cameraDeviceId={camera}");

        candidates!.Single(c => c.UserId == hiddenWithWindow).CameraAccess.Should().Be(BabyMonitorCameraAccess.None);
        candidates!.Single(c => c.UserId == familyWithWindow).CameraAccess.Should().Be(BabyMonitorCameraAccess.TimeLimited);
    }

    [Fact]
    public async Task A_disabled_member_already_on_the_profile_does_not_block_an_otherwise_unchanged_update()
    {
        var managerId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var memberId = await factory.CreateUserAsync("jamie", SeedIds.FamilyMemberRoleId);
        var camera = await factory.CreateCameraAsync();
        TestAuthHandler.UserId = managerId;
        var created = await (await client.PostAsJsonAsync(Profiles, Request(camera, [managerId, memberId])))
            .Content.ReadFromJsonAsync<BabyMonitorProfileResponse>();
        await factory.DisableUserAsync(memberId);

        var updated = await client.PutAsJsonAsync($"{Profiles}/{created!.Id}", Request(camera, [managerId, memberId]));

        updated.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_manager_outside_their_time_window_gets_no_camera_name_when_listing()
    {
        var adminId = await factory.CreateUserAsync("admin", SeedIds.AdministratorRoleId);
        var managerId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var camera = await factory.CreateCameraAsync();
        TestAuthHandler.UserId = adminId;
        (await client.PostAsJsonAsync(Profiles, Request(camera, []))).EnsureSuccessStatusCode();
        await factory.AddTimeWindowAsync(managerId, camera, DayOfWeek.Sunday);
        TestAuthHandler.UserId = managerId;

        var listed = await client.GetFromJsonAsync<List<BabyMonitorProfileResponse>>(Profiles);

        listed!.Should().ContainSingle().Which.CameraName.Should().BeNull();
    }

    [Fact]
    public async Task A_pat_scoped_away_from_the_camera_cannot_create_its_profile()
    {
        var managerId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var camera = await factory.CreateCameraAsync();
        var otherDevice = await factory.CreateCameraAsync();
        TestAuthHandler.UserId = managerId;
        var rawToken = await factory.MintScopedPatAsync(client, [PermissionCodes.BabyMonitorManage, PermissionCodes.DevicesView, PermissionCodes.DevicesControl], [otherDevice]);

        using var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");
        var response = await patClient.PostAsJsonAsync(Profiles, Request(camera, []));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var inScopeResponse = await patClient.PostAsJsonAsync(Profiles, Request(otherDevice, []));
        inScopeResponse.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task An_update_with_the_expected_version_succeeds_and_a_stale_version_conflicts()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var camera = await factory.CreateCameraAsync();
        var created = await (await client.PostAsJsonAsync(Profiles, Request(camera, [])))
            .Content.ReadFromJsonAsync<BabyMonitorProfileResponse>();

        var firstUpdate = await client.PutAsJsonAsync($"{Profiles}/{created!.Id}", Request(camera, []) with { Name = "Nursery", ExpectedVersion = created.Version });
        firstUpdate.StatusCode.Should().Be(HttpStatusCode.OK);

        var staleUpdate = await client.PutAsJsonAsync($"{Profiles}/{created.Id}", Request(camera, []) with { Name = "Bedroom", ExpectedVersion = created.Version });
        staleUpdate.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Creating_a_profile_with_a_duplicate_name_is_refused()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var camera = await factory.CreateCameraAsync();
        var otherCamera = await factory.CreateCameraAsync();
        (await client.PostAsJsonAsync(Profiles, Request(camera, []))).EnsureSuccessStatusCode();

        var response = await client.PostAsJsonAsync(Profiles, Request(otherCamera, []));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Update_and_delete_are_each_audited()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var camera = await factory.CreateCameraAsync();
        var created = await (await client.PostAsJsonAsync(Profiles, Request(camera, [])))
            .Content.ReadFromJsonAsync<BabyMonitorProfileResponse>();

        await client.PutAsJsonAsync($"{Profiles}/{created!.Id}", Request(camera, []) with { Name = "Nursery" });
        await client.DeleteAsync($"{Profiles}/{created.Id}");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AuditEntries.AnyAsync(a => a.EventType == "babymonitor.profile.updated")).Should().BeTrue();
        (await db.AuditEntries.AnyAsync(a => a.EventType == "babymonitor.profile.deleted")).Should().BeTrue();
    }

    [Fact]
    public async Task With_the_deployment_option_off_listing_profiles_and_candidates_is_blocked_too()
    {
        var managerId = await factory.CreateUserAsync("pu", SeedIds.PowerUserRoleId);
        var camera = await factory.CreateCameraAsync();
        TestAuthHandler.UserId = managerId;
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("BabyMonitor:Enabled", "false"));
        using var offClient = host.CreateClient();

        var listResponse = await offClient.GetAsync(Profiles);
        var candidatesResponse = await offClient.GetAsync($"/api/baby-monitor/candidates?cameraDeviceId={camera}");

        listResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        candidatesResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var listProblem = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync());
        listProblem.RootElement.GetProperty("errorCode").GetString().Should().Be("baby-monitor-disabled");
        using var candidatesProblem = JsonDocument.Parse(await candidatesResponse.Content.ReadAsStringAsync());
        candidatesProblem.RootElement.GetProperty("errorCode").GetString().Should().Be("baby-monitor-disabled");
    }

    private static BabyMonitorProfileRequest Request(Guid camera, IReadOnlyCollection<Guid> members)
        => new("Zosia's room", camera, ["crying"], "medium", null, true, 20, 3, null, members);

    private async Task LogSoundAsync(Guid camera, string soundClass, DateTimeOffset at)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DeviceEventLogs.Add(new DeviceEventLog(
            Guid.NewGuid(), camera, at, DeviceEventTypeTokens.CameraSoundDetected,
            null, null, null, null, null, null, null, null,
            soundClass: soundClass));
        await db.SaveChangesAsync();
    }
}
