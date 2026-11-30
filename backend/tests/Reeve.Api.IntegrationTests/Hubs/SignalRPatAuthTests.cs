using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;
using Xunit;

namespace Reeve.Api.IntegrationTests.Hubs;

[Collection("IntegrationTests")]
public sealed class SignalRPatAuthTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public SignalRPatAuthTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }

    private async Task<(Guid UserId, string RawToken)> ArrangeFreshUserWithPatAsync(string tokenName)
    {
        var userId = await factory.CreateUserAsync($"pat-signalr-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var createRequest = new CreatePersonalAccessTokenRequest(tokenName, null);
        var createResponse = await client.PostAsJsonAsync("/api/users/me/tokens", createRequest);
        createResponse.EnsureSuccessStatusCode();
        var issued = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        return (userId, issued!.Token);
    }

    private IDeviceRealtimeNotifier ResolveRealNotifier()
    {
        var sp = factory.Services;
        return new SignalRDeviceRealtimeNotifier(
            sp.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<DeviceUpdatesHub>>(),
            sp.GetRequiredService<IDeviceViewerSnapshotProvider>(),
            sp.GetRequiredService<DomainMetrics>());
    }

    private HubConnection BuildPatAuthenticatedHubConnection(string rawToken)
    {
        return new HubConnectionBuilder()
            .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(rawToken);
                options.UseTestServer(factory.Server);
            })
            .Build();
    }

    private static DeviceStateChangedEvent BuildStateChangedEvent(Guid deviceId)
    {
        var now = DateTimeOffset.UtcNow;
        return new DeviceStateChangedEvent(
            deviceId,
            JsonDocument.Parse("{\"on\":true}").RootElement,
            now,
            now,
            "Fresh");
    }

    private static async Task WaitForCountAsync(Func<int> getCount, int expected, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (getCount() >= expected)
            {
                return;
            }
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task PAT_authenticates_SignalR_connection_and_delivers_subscribed_event()
    {
        var (_, rawToken) = await ArrangeFreshUserWithPatAsync("signalr");
        var roomId = await factory.CreateRoomAsync("Living");
        var deviceA = await factory.CreateDeviceAsync("dev-a", "Lamp A", roomId, controllable: false);

        var connection = BuildPatAuthenticatedHubConnection(rawToken);
        var received = new List<Guid>();
        connection.On<DeviceStateChangedEvent>(DeviceUpdatesHub.DeviceStateChangedMethod, evt =>
        {
            lock (received) { received.Add(evt.DeviceId); }
        });

        await connection.StartAsync();
        try
        {
            connection.State.Should().Be(HubConnectionState.Connected,
                "the PAT-authenticated client must complete the negotiate handshake");

            await connection.InvokeAsync("SetDeviceStream", true);

            var notifier = ResolveRealNotifier();
            await notifier.NotifyDeviceStateChangedAsync(BuildStateChangedEvent(deviceA));

            await WaitForCountAsync(() => { lock (received) return received.Count; }, 1, TimeSpan.FromSeconds(5));
            lock (received)
            {
                received.Should().BeEquivalentTo(new[] { deviceA },
                    "the PAT-authenticated SignalR client must receive the device event");
            }
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task PAT_authenticated_connection_receives_all_authorized_devices_like_a_cookie_connection()
    {
        var (_, rawToken) = await ArrangeFreshUserWithPatAsync("signalr-filter");
        var roomId = await factory.CreateRoomAsync("Living");
        var deviceA = await factory.CreateDeviceAsync("dev-a", "Lamp A", roomId, controllable: false);
        var deviceB = await factory.CreateDeviceAsync("dev-b", "Lamp B", roomId, controllable: false);
        var sentinel = await factory.CreateDeviceAsync("dev-sentinel", "Lamp Last", roomId, controllable: false);

        var connection = BuildPatAuthenticatedHubConnection(rawToken);
        var received = new List<Guid>();
        var sentinelSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<DeviceStateChangedEvent>(DeviceUpdatesHub.DeviceStateChangedMethod, evt =>
        {
            if (evt.DeviceId == sentinel) { sentinelSeen.TrySetResult(); return; }
            lock (received) { received.Add(evt.DeviceId); }
        });

        await connection.StartAsync();
        try
        {
            await connection.InvokeAsync("SetDeviceStream", true);

            var notifier = ResolveRealNotifier();
            await notifier.NotifyDeviceStateChangedAsync(BuildStateChangedEvent(deviceA));
            await notifier.NotifyDeviceStateChangedAsync(BuildStateChangedEvent(deviceB));
            await notifier.NotifyDeviceStateChangedAsync(BuildStateChangedEvent(sentinel));

            await sentinelSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));

            lock (received)
            {
                received.Should().BeEquivalentTo(new[] { deviceA, deviceB },
                    "delivery is identical for PAT- and cookie-authenticated connections; both receive all authorized devices");
            }
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task Revoked_PAT_is_rejected_at_SignalR_handshake()
    {
        var (_, rawToken) = await ArrangeFreshUserWithPatAsync("signalr-revoked");

        var listResponse = await client.GetAsync("/api/users/me/tokens");
        var tokens = await listResponse.Content.ReadFromJsonAsync<List<PersonalAccessTokenResponse>>();
        tokens.Should().HaveCount(1);
        var tokenId = tokens![0].Id;
        var revoke = await client.DeleteAsync($"/api/users/me/tokens/{tokenId}");
        revoke.EnsureSuccessStatusCode();

        var connection = BuildPatAuthenticatedHubConnection(rawToken);
        try
        {
            var act = async () => await connection.StartAsync();
            await act.Should().ThrowAsync<Exception>(
                "a revoked PAT must be rejected by the PAT handler at the negotiate step");
            connection.State.Should().NotBe(HubConnectionState.Connected);
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task Same_PAT_works_for_SignalR_and_REST_concurrently()
    {
        var (_, rawToken) = await ArrangeFreshUserWithPatAsync("signalr-rest");

        var connection = BuildPatAuthenticatedHubConnection(rawToken);
        await connection.StartAsync();
        try
        {
            connection.State.Should().Be(HubConnectionState.Connected);

            var patClient = factory.CreateClient();
            patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");
            var devicesResponse = await patClient.GetAsync("/api/devices");
            devicesResponse.IsSuccessStatusCode.Should().BeTrue(
                "the PAT must remain valid for REST calls while a SignalR connection holds it");

            connection.State.Should().Be(HubConnectionState.Connected);
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }
}
