using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.BabyMonitor;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BabyMonitorRetiredCameraApiTests : IDisposable
{
    private const string Root = "/api/baby-monitor/profiles";
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;

    public BabyMonitorRetiredCameraApiTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = _defaultUserId;

    [Fact]
    public async Task A_retired_camera_is_refused_on_create_update_and_a_rename_that_keeps_it()
    {
        var manager = await _factory.CreateUserAsync("retired-save-manager", SeedIds.PowerUserRoleId);
        var camera = await _factory.CreateCameraAsync();
        var spare = await _factory.CreateCameraAsync();
        var profile = await _factory.CreateProfileAsync(manager, camera, [manager]);
        await _factory.RetireCameraAsync(camera);
        TestAuthHandler.UserId = manager;

        (await _client.PostAsJsonAsync(Root, Request("New room", camera, manager))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.PutAsJsonAsync($"{Root}/{profile}", Request("Renamed", camera, manager))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.PutAsJsonAsync($"{Root}/{profile}", Request("Renamed", spare, manager))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Retirement_shows_the_replaced_finding_to_a_manager_only_and_saving_a_new_camera_clears_it()
    {
        var manager = await _factory.CreateUserAsync("retired-finding-manager", SeedIds.PowerUserRoleId);
        var member = await _factory.CreateUserAsync("retired-finding-member", SeedIds.FamilyMemberRoleId);
        var camera = await _factory.CreateCameraAsync();
        var replacement = await _factory.CreateCameraAsync();
        var profile = await _factory.CreateProfileAsync(manager, camera, [manager, member]);
        await _factory.RetireCameraAsync(camera);

        TestAuthHandler.UserId = manager;
        var open = await OpenFindingsAsync(profile);
        open.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        (await ListedFindingCountAsync(profile)).Should().Be(1);

        TestAuthHandler.UserId = member;
        (await _client.GetAsync($"/api/model-findings?objectType=babymonitor&objectId={profile}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        TestAuthHandler.UserId = manager;
        (await _client.PutAsJsonAsync($"{Root}/{profile}", Request("Nursery", replacement, manager))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await OpenFindingsAsync(profile)).Should().BeEmpty();
        (await ListedFindingCountAsync(profile)).Should().Be(0);
    }

    [Fact]
    public async Task Deleting_the_profile_clears_the_finding_a_retired_camera_raised_on_it()
    {
        var manager = await _factory.CreateUserAsync("retired-delete-manager", SeedIds.PowerUserRoleId);
        var camera = await _factory.CreateCameraAsync();
        var profile = await _factory.CreateProfileAsync(manager, camera, [manager]);
        await _factory.RetireCameraAsync(camera);
        TestAuthHandler.UserId = manager;
        (await OpenFindingsAsync(profile)).Should().ContainSingle();

        (await _client.DeleteAsync($"{Root}/{profile}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.DeviceModelFindings.AsNoTracking().Where(finding => finding.ObjectId == profile && finding.ClearedAtUtc == null).ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_live_session_is_refused_and_the_profile_leaves_the_members_list_once_the_camera_is_retired()
    {
        var manager = await _factory.CreateUserAsync("retired-use-manager", SeedIds.PowerUserRoleId);
        var member = await _factory.CreateUserAsync("retired-use-member", SeedIds.FamilyMemberRoleId);
        var camera = await _factory.CreateCameraAsync();
        var profile = await _factory.CreateProfileAsync(manager, camera, [member]);
        var session = (await _client.StartSessionAsync(member, profile, "retired-use-phone")).SessionId;
        (await _client.GetFromJsonAsync<List<BabyMonitorMyProfileResponse>>($"{Root}/mine")).Should().ContainSingle();

        await _factory.RetireCameraAsync(camera);

        using var heartbeat = await _client.PutAsync($"{Root}/{profile}/sessions/{session}/heartbeat", null);
        heartbeat.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await heartbeat.ErrorCodeAsync()).Should().Be(BabyMonitorAccessRevokedException.ErrorCode);
        (await _client.GetFromJsonAsync<List<BabyMonitorMyProfileResponse>>($"{Root}/mine")).Should().BeEmpty();
        (await _client.PostAsJsonAsync($"{Root}/{profile}/sessions", new BabyMonitorStartSessionRequest("retired-use-phone-2"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Retirement_ends_an_open_episode_as_profile_changed()
    {
        var manager = await _factory.CreateUserAsync("retired-episode-manager", SeedIds.PowerUserRoleId);
        var member = await _factory.CreateUserAsync("retired-episode-member", SeedIds.FamilyMemberRoleId);
        var camera = await _factory.CreateCameraAsync();
        var profile = await _factory.CreateProfileAsync(manager, camera, [member], ["crying"], "high");
        await _client.StartSessionAsync(member, profile, "retired-episode-phone");
        await _factory.Services.PublishCryingAsync(camera);
        await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.UserId == member && item.Message.ProfileId == profile && item.Message.Kind == BabyMonitorMessageKinds.Alert, 1, TimeSpan.FromSeconds(15));

        await _factory.RetireCameraAsync(camera);

        var ended = await _factory.BabyMonitorMessages.WaitForAsync(
            item => item.UserId == member && item.Message.ProfileId == profile
                && item.Message.Kind is BabyMonitorMessageKinds.Ended or BabyMonitorMessageKinds.Revoked, 1, TimeSpan.FromSeconds(20));
        var terminal = ended.First().Message;
        if (terminal.Kind == BabyMonitorMessageKinds.Ended) terminal.Reason.Should().Be(BabyMonitorReasons.ProfileChanged);
    }

    private async Task<IReadOnlyList<DeviceModelFindingDto>> OpenFindingsAsync(Guid profile) =>
        (await _client.GetFromJsonAsync<List<DeviceModelFindingDto>>($"/api/model-findings?objectType=babymonitor&objectId={profile}"))!
            .Where(finding => finding.ClearedAtUtc is null).ToArray();

    private async Task<int> ListedFindingCountAsync(Guid profile) =>
        (await _client.GetFromJsonAsync<List<BabyMonitorProfileResponse>>(Root))!.Single(listed => listed.Id == profile).ModelFindingCount;

    private static BabyMonitorProfileRequest Request(string name, Guid camera, Guid member)
        => new(name, camera, ["crying"], "medium", null, false, 20, 3, null, [member]);
}
