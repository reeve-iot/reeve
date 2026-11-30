using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Api.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class CrossSiteSessionRequestTests : IDisposable
{
    private const string OtherPortOrigin = "http://localhost:8123";

    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly HttpClient client;

    public CrossSiteSessionRequestTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        client = factory.CreateClient();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        client.Dispose();
    }

    [Fact]
    public async Task A_write_another_site_sends_with_the_session_cookie_is_refused()
    {
        using var response = await client.SendAsync(RoomWrite("same-site"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(response)).Should().Be(CrossSiteSessionRequestMiddleware.ErrorCode);
    }

    [Fact]
    public async Task The_same_write_from_the_same_origin_is_not_refused()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("cross-site-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var response = await client.SendAsync(RoomWrite("same-origin"));

        (await ErrorCodeAsync(response)).Should().NotBe(CrossSiteSessionRequestMiddleware.ErrorCode);
        response.IsSuccessStatusCode.Should().BeTrue();
    }

    [Fact]
    public async Task A_hub_upgrade_another_site_sends_with_the_session_cookie_is_refused()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/hubs/devices");
        request.Headers.Add("Cookie", $"{SessionCookieDefaults.CookieName}=session-id");
        request.Headers.Add("Sec-Fetch-Site", "same-site");
        request.Headers.Add("Origin", OtherPortOrigin);
        request.Headers.Add("Connection", "Upgrade");
        request.Headers.Add("Upgrade", "websocket");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(response)).Should().Be(CrossSiteSessionRequestMiddleware.ErrorCode);
    }

    private static HttpRequestMessage RoomWrite(string fetchSite)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/rooms")
        {
            Content = JsonContent.Create(new CreateRoomRequest($"Attic {Guid.NewGuid():N}", 1, null)),
        };
        request.Headers.Add("Cookie", $"{SessionCookieDefaults.CookieName}=session-id");
        request.Headers.Add("Sec-Fetch-Site", fetchSite);
        request.Headers.Add("Origin", OtherPortOrigin);
        return request;
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        using var body = JsonDocument.Parse(text);
        return body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("errorCode", out var code)
            ? code.GetString()
            : null;
    }
}
