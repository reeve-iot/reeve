using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.BabyMonitor;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BabyMonitorRevokedApiTests : IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly Guid _priorUser = TestAuthHandler.UserId;

    public BabyMonitorRevokedApiTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = _priorUser;

    [Fact]
    public async Task A_member_who_lost_the_camera_gets_one_revoked_instead_of_the_alert_and_their_session_is_gone()
    {
        using var host = Host("Authorization:Cache:AccessContextTtl", "00:00:00.100");
        using var client = host.CreateClient();
        var (profile, camera, a, b, _, sessionB) = await StartMembersAsync(client, "revoked");
        await _factory.HideAsync(b, camera);

        await host.Services.PublishCryingAsync(camera);
        var alert = await _factory.BabyMonitorMessages.WaitForAsync(item => item.UserId == a && Of(profile, item, BabyMonitorMessageKinds.Alert), 1, TimeSpan.FromSeconds(15));
        var revoked = await _factory.BabyMonitorMessages.WaitForAsync(item => item.UserId == b && Of(profile, item, BabyMonitorMessageKinds.Revoked), 1, TimeSpan.FromSeconds(15));
        await client.WaitForEvaluatorToAdvanceAsync(a, profile, TimeSpan.FromSeconds(2));

        alert.Should().ContainSingle();
        revoked.Should().ContainSingle().Which.Message.Reason.Should().Be(BabyMonitorReasons.Access);
        _factory.BabyMonitorMessages.Matching(item => item.UserId == b && item.Message.ProfileId == profile)
            .Select(item => item.Message.Kind).Should().Equal(BabyMonitorMessageKinds.Revoked);
        _factory.BabyMonitorMessages.Matching(item => Of(profile, item, BabyMonitorMessageKinds.Health)).Should().BeEmpty();
        TestAuthHandler.UserId = b;
        using var heartbeat = await client.PutAsync($"/api/baby-monitor/profiles/{profile}/sessions/{sessionB}/heartbeat", null);
        heartbeat.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await heartbeat.ErrorCodeAsync()).Should().Be(BabyMonitorSessionUnknownException.ErrorCode);
    }

    [Fact]
    public async Task A_revoked_members_session_is_deleted_not_left_to_lapse()
    {
        using var host = Host("Authorization:Cache:AccessContextTtl", "00:00:00.100");
        using var client = host.CreateClient();
        var (profile, camera, _, b, _, sessionB) = await StartMembersAsync(client, "revoked-lapse");
        await _factory.HideAsync(b, camera);
        await host.Services.PublishCryingAsync(camera);

        await _factory.BabyMonitorMessages.WaitForAsync(item => item.UserId == b && Of(profile, item, BabyMonitorMessageKinds.Revoked), 1, TimeSpan.FromSeconds(15));

        var redis = host.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < until && await redis.KeyExistsAsync(BabyMonitorRedisKeys.Session(profile, sessionB))) await Task.Delay(50);
        (await redis.KeyExistsAsync(BabyMonitorRedisKeys.Session(profile, sessionB))).Should().BeFalse();
        (await redis.HashExistsAsync(BabyMonitorRedisKeys.SessionIndex(profile), sessionB.ToString("N"))).Should().BeFalse();
    }

    private WebApplicationFactory<Program> Host(params string[] settings)
        => _factory.WithWebHostBuilder(builder =>
        {
            for (var index = 0; index < settings.Length; index += 2) builder.UseSetting(settings[index], settings[index + 1]);
        });

    private async Task<(Guid Profile, Guid Camera, Guid MemberA, Guid MemberB, Guid SessionA, Guid SessionB)> StartMembersAsync(HttpClient client, string name)
    {
        var manager = await _factory.CreateUserAsync($"{name}-manager", SeedIds.PowerUserRoleId);
        var a = await _factory.CreateUserAsync($"{name}-a", SeedIds.FamilyMemberRoleId);
        var b = await _factory.CreateUserAsync($"{name}-b", SeedIds.FamilyMemberRoleId);
        var camera = await _factory.CreateCameraAsync();
        var profile = await _factory.CreateProfileAsync(manager, camera, [a, b], ["crying"], "high");
        var sessionA = (await client.StartSessionAsync(a, profile, $"{name}-phone-a")).SessionId;
        var sessionB = (await client.StartSessionAsync(b, profile, $"{name}-phone-b")).SessionId;
        return (profile, camera, a, b, sessionA, sessionB);
    }

    private static bool Of(Guid profile, (Guid UserId, BabyMonitorMessage Message) item, string kind)
        => item.Message.ProfileId == profile && item.Message.Kind == kind;
}
