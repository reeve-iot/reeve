using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Contracts;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BabyMonitorHubDeliveryTests : IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;

    public BabyMonitorHubDeliveryTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = _defaultUserId;

    [Fact]
    public async Task Cookie_user_receives_complete_message_but_other_user_and_same_users_pat_do_not()
    {
        var user = await _factory.CreateUserAsync($"monitor-hub-{Guid.NewGuid():N}", Reeve.Infrastructure.Persistence.SeedData.SeedIds.FamilyMemberRoleId);
        var otherUser = await _factory.CreateUserAsync($"monitor-hub-other-{Guid.NewGuid():N}", Reeve.Infrastructure.Persistence.SeedData.SeedIds.FamilyMemberRoleId);
        using var client = _factory.CreateClient();
        TestAuthHandler.UserId = user;
        var create = await client.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest("baby-monitor-hub", null));
        create.EnsureSuccessStatusCode();
        var pat = (await create.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>())!.Token;

        TestAuthHandler.UserId = user;
        var cookie = Connect();
        var cookieMessages = new List<BabyMonitorMessage>();
        var secondMessages = new List<BabyMonitorMessage>();
        var patMessages = new List<BabyMonitorMessage>();
        cookie.On<BabyMonitorMessage>(BabyMonitorMessage.HubMethod, message => { lock (cookieMessages) cookieMessages.Add(message); });
        await cookie.StartAsync();
        TestAuthHandler.UserId = otherUser;
        var secondUser = Connect();
        secondUser.On<BabyMonitorMessage>(BabyMonitorMessage.HubMethod, message => { lock (secondMessages) secondMessages.Add(message); });
        await secondUser.StartAsync();
        var patConnection = ConnectPat(pat);
        patConnection.On<BabyMonitorMessage>(BabyMonitorMessage.HubMethod, message => { lock (patMessages) patMessages.Add(message); });
        await patConnection.StartAsync();
        try
        {
            var message = new BabyMonitorMessage(Guid.NewGuid(), BabyMonitorMessageKinds.Alert, _factory.Clock.UtcNow)
            {
                ProfileName = "Nursery", EpisodeId = Guid.NewGuid(), RingCount = 3, Trigger = BabyMonitorTriggers.Motion,
                SoundClass = "crying", Reason = "quiet", SubjectUserId = otherUser, SubjectDisplayName = "Other", SessionId = Guid.NewGuid()
            };
            var sender = _factory.Services.GetRequiredService<SignalRBabyMonitorMessageSender>();
            await sender.SendAsync(user, message, CancellationToken.None);
            await WaitUntilAsync(() => { lock (cookieMessages) return cookieMessages.Count == 1; }, TimeSpan.FromSeconds(5));
            await Task.Delay(250);

            lock (cookieMessages) cookieMessages.Should().ContainSingle().Which.Should().BeEquivalentTo(message);
            lock (secondMessages) secondMessages.Should().BeEmpty();
            lock (patMessages) patMessages.Should().BeEmpty();
        }
        finally
        {
            await cookie.DisposeAsync();
            await secondUser.DisposeAsync();
            await patConnection.DisposeAsync();
        }
    }

    private HubConnection Connect(Guid? userId = null)
    {
        if (userId is { } id) TestAuthHandler.UserId = id;
        return new HubConnectionBuilder().WithUrl("http://localhost" + DeviceUpdatesHub.Route, options =>
        {
            options.UseTestServer(_factory.Server);
        }).Build();
    }

    private HubConnection ConnectPat(string pat) => new HubConnectionBuilder().WithUrl("http://localhost" + DeviceUpdatesHub.Route, options =>
    {
        options.AccessTokenProvider = () => Task.FromResult<string?>(pat);
        options.UseTestServer(_factory.Server);
    }).Build();

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var until = DateTimeOffset.UtcNow + timeout;
        while (!predicate() && DateTimeOffset.UtcNow < until) await Task.Delay(20);
        predicate().Should().BeTrue("the SignalR event should arrive within the delivery window");
    }
}
