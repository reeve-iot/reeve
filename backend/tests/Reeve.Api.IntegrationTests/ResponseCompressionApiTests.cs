using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ResponseCompressionApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly ITestOutputHelper output;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public ResponseCompressionApiTests(ReeveApiFactory factory, ITestOutputHelper output)
    {
        this.factory = factory;
        this.output = output;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        client.Dispose();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? acceptEncoding, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        if (acceptEncoding is not null)
            request.Headers.TryAddWithoutValidation("Accept-Encoding", acceptEncoding);
        return await client.SendAsync(request);
    }

    private async Task SeedDevicesAsync(int count)
    {
        await factory.SeedHouseholdMemberAsync();
        for (var i = 0; i < count; i++)
        {
            await factory.CreateTypedDeviceAsync(
                Guid.NewGuid(),
                "Switch",
                "{\"deviceType\":\"Switch\",\"features\":{\"channels\":[{\"index\":1,\"name\":\"Left\",\"key\":\"state_left\"}]}}",
                "{\"state_left\":\"ON\",\"linkquality\":" + (100 + i) + "}");
        }
    }

    [Fact]
    public async Task Device_list_is_compressed_for_brotli_and_gzip_clients_and_decodes_to_the_same_json()
    {
        await SeedDevicesAsync(44);

        using var raw = await SendAsync(HttpMethod.Get, "api/devices", acceptEncoding: null);
        raw.EnsureSuccessStatusCode();
        raw.Content.Headers.ContentEncoding.Should().BeEmpty();
        var rawBytes = await raw.Content.ReadAsByteArrayAsync();

        using var br = await SendAsync(HttpMethod.Get, "api/devices", "br");
        br.EnsureSuccessStatusCode();
        br.Content.Headers.ContentEncoding.Should().Equal("br");
        br.Headers.Vary.Should().Contain("Accept-Encoding");
        var brBytes = await br.Content.ReadAsByteArrayAsync();
        Decode(brBytes, s => new BrotliStream(s, CompressionMode.Decompress)).Should().Equal(rawBytes);

        using var gzip = await SendAsync(HttpMethod.Get, "api/devices", "gzip");
        gzip.EnsureSuccessStatusCode();
        gzip.Content.Headers.ContentEncoding.Should().Equal("gzip");
        var gzipBytes = await gzip.Content.ReadAsByteArrayAsync();
        Decode(gzipBytes, s => new GZipStream(s, CompressionMode.Decompress)).Should().Equal(rawBytes);

        output.WriteLine($"GET /api/devices (44 devices): raw {rawBytes.Length} B, br {brBytes.Length} B, gzip {gzipBytes.Length} B");
    }

    [Fact]
    public async Task An_auth_response_is_not_compressed()
    {
        var adminId = await factory.CreateUserAsync("compression-me", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using var response = await SendAsync(HttpMethod.Get, "/api/auth/me", "br, gzip");

        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        response.Content.Headers.ContentEncoding.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/api/automations/webhooks")]
    [InlineData("/api/onboarding/offers")]
    public async Task A_read_that_can_carry_a_secret_is_not_compressed(string url)
    {
        var adminId = await factory.CreateUserAsync($"compression-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using var response = await SendAsync(HttpMethod.Get, url, "br, gzip");

        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        response.Content.Headers.ContentEncoding.Should().BeEmpty();
    }

    [Fact]
    public async Task A_minted_token_is_not_compressed()
    {
        var userId = await factory.CreateUserAsync($"compression-pat-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        using var response = await SendAsync(
            HttpMethod.Post,
            "/api/users/me/tokens",
            "br, gzip",
            JsonContent.Create(new CreatePersonalAccessTokenRequest("compression-token", null)));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Content.Headers.ContentEncoding.Should().BeEmpty();
        (await response.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>())!.Token.Should().StartWith("pat_");
    }

    [Fact]
    public async Task A_minted_pool_token_is_not_compressed()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync($"compression-pool-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        var poolId = PoolDial.NewPoolId();

        using var create = await SendAsync(
            HttpMethod.Post,
            "/api/plugins/pools",
            "br, gzip",
            JsonContent.Create(new PluginPoolCreateRequest(poolId, "Garage")));
        using var rotate = await SendAsync(HttpMethod.Post, $"/api/plugins/pools/{poolId}/token", "br, gzip");

        create.StatusCode.Should().Be(HttpStatusCode.Created);
        create.Content.Headers.ContentEncoding.Should().BeEmpty();
        (await create.Content.ReadFromJsonAsync<PluginPoolCreatedResponse>())!.Token.Should().NotBeNullOrEmpty();
        rotate.StatusCode.Should().Be(HttpStatusCode.OK);
        rotate.Content.Headers.ContentEncoding.Should().BeEmpty();
        (await rotate.Content.ReadFromJsonAsync<PluginPoolTokenResponse>())!.Token.Should().NotBeNullOrEmpty();
    }

    private static byte[] Decode(byte[] encoded, Func<Stream, Stream> decoder)
    {
        using var input = new MemoryStream(encoded);
        using var decoded = decoder(input);
        using var result = new MemoryStream();
        decoded.CopyTo(result);
        return result.ToArray();
    }
}
