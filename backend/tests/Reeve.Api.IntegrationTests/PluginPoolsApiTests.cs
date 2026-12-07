using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginPoolsApiTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly Guid DefaultUserId = TestAuthHandler.UserId;
    private static readonly string DefaultUserName = TestAuthHandler.UserName;

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PluginPoolsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = DefaultUserId;
        TestAuthHandler.UserName = DefaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    [Fact]
    public async Task Create_list_rotate_delete_as_an_administrator()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();

        var create = await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Garage"));
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await create.Content.ReadFromJsonAsync<PluginPoolCreatedResponse>();
        created!.Pool.Id.Should().Be(poolId);
        created.Pool.ConnectsFromOutside.Should().BeTrue();
        created.Pool.Connected.Should().BeFalse();
        created.Token.Should().NotBeNullOrEmpty();

        var list = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        list!.Select(p => p.Id).Should().Contain(["default", poolId]);
        var listText = await client.GetStringAsync("/api/plugins/pools");
        listText.Contains(created.Token, StringComparison.Ordinal).Should().BeFalse("the list holds no token");

        var rotate = await client.PostAsync($"/api/plugins/pools/{poolId}/token", null);
        rotate.StatusCode.Should().Be(HttpStatusCode.OK);
        var rotated = await rotate.Content.ReadFromJsonAsync<PluginPoolTokenResponse>();
        (rotated!.Token == created.Token).Should().BeFalse("a rotation answers a new token");

        var duplicate = await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Garage"));
        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var delete = await client.DeleteAsync($"/api/plugins/pools/{poolId}");
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var afterDelete = await client.DeleteAsync($"/api/plugins/pools/{poolId}");
        afterDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var remaining = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        remaining!.Select(p => p.Id).Should().NotContain(poolId);
    }

    [Fact]
    public async Task A_user_without_integrations_manage_is_refused()
    {
        await ArrangeAdministratorAsync();
        TestAuthHandler.ExcludedPermissions.Add("integrations.manage");

        var responses = new[]
        {
            await client.GetAsync("/api/plugins/pools"),
            await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(NewPoolId(), "Garage")),
            await client.PostAsync($"/api/plugins/pools/{NewPoolId()}/token", null),
            await client.DeleteAsync($"/api/plugins/pools/{NewPoolId()}"),
        };

        responses.Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_pool_created_through_the_api_admits_a_dial_with_its_token_and_refuses_it_after_a_rotation()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();
        var create = await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Garage"));
        var first = (await create.Content.ReadFromJsonAsync<PluginPoolCreatedResponse>())!.Token;
        using var socket = await ConnectAsync(factory, poolId, first);
        await using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
        var ack = await PoolHandshake.SendHelloAsync(stream, stream, new PoolHello(PoolBuild.Current, poolId, Guid.NewGuid(), 4242), TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);
        ack.Accepted.Should().BeTrue();
        await factory.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync(poolId, CancellationToken.None).WaitAsync(HangGuard);
        await using var session = new PoolSession(stream, stream, new PoolSessionOptions(), TimeProvider.System, NullLogger.Instance);
        var run = session.RunAsync(CancellationToken.None);

        var rotate = await client.PostAsync($"/api/plugins/pools/{poolId}/token", null);
        rotate.StatusCode.Should().Be(HttpStatusCode.OK);
        var second = (await rotate.Content.ReadFromJsonAsync<PluginPoolTokenResponse>())!.Token;

        var end = await run.WaitAsync(HangGuard);
        end.Should().Be(PoolSessionEnd.PeerClosed);
        var oldDial = await FailureOfAsync(factory, poolId, first);
        oldDial.Should().Contain("401");
        (second == first).Should().BeFalse("a rotation answers a new token");
    }

    private async Task ArrangeAdministratorAsync()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
    }

    private static string NewPoolId() => $"pool-{Guid.NewGuid():N}"[..20];

    private static async Task<WebSocket> ConnectAsync(WebApplicationFactory<Program> host, string poolId, string? bearer)
    {
        var webSocketClient = host.Server.CreateWebSocketClient();
        if (bearer is not null)
        {
            webSocketClient.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {bearer}";
        }

        var baseAddress = host.Server.BaseAddress;
        var builder = new UriBuilder(baseAddress)
        {
            Scheme = baseAddress.Scheme == "https" ? "wss" : "ws",
            Path = $"{PoolGatewayRoute.Prefix}{poolId}",
        };
        return await webSocketClient.ConnectAsync(builder.Uri, CancellationToken.None);
    }

    private static async Task<string> FailureOfAsync(WebApplicationFactory<Program> host, string poolId, string? bearer)
    {
        try
        {
            using var socket = await ConnectAsync(host, poolId, bearer);
        }
        catch (InvalidOperationException exception)
        {
            return exception.Message;
        }

        return "the dial was accepted";
    }
}
