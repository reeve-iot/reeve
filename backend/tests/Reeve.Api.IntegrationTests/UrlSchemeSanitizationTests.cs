using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class UrlSchemeSanitizationTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public UrlSchemeSanitizationTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    private static string MakeDefinitionWithLinkWidget(string href) => JsonSerializer.Serialize(new
    {
        version = 1,
        rootContainer = new
        {
            id = "root",
            layout = "leaf",
            sizes = Array.Empty<int>(),
            children = Array.Empty<object>(),
            widgets = new object[]
            {
                new { id = "w1", type = "link", label = "My Link", href, external = true }
            }
        }
    });

    private static string MakeDefinitionWithImageWidget(string url) => JsonSerializer.Serialize(new
    {
        version = 1,
        rootContainer = new
        {
            id = "root",
            layout = "leaf",
            sizes = Array.Empty<int>(),
            children = Array.Empty<object>(),
            widgets = new object[]
            {
                new { id = "w1", type = "image", label = "My Image", url }
            }
        }
    });

    private static string MakeDefinitionWithCameraWidget(string url) => JsonSerializer.Serialize(new
    {
        version = 1,
        rootContainer = new
        {
            id = "root",
            layout = "leaf",
            sizes = Array.Empty<int>(),
            children = Array.Empty<object>(),
            widgets = new object[]
            {
                new
                {
                    id = "w1",
                    type = "camera",
                    label = "My Camera",
                    url,
                    streamType = "snapshot",
                    refreshIntervalSeconds = 5
                }
            }
        }
    });

    private static string MakeDefinitionWithMapWidget(string tileUrl) => JsonSerializer.Serialize(new
    {
        version = 1,
        rootContainer = new
        {
            id = "root",
            layout = "leaf",
            sizes = Array.Empty<int>(),
            children = Array.Empty<object>(),
            widgets = new object[]
            {
                new
                {
                    id = "w1",
                    type = "map",
                    label = "Map",
                    centerLat = 52.2,
                    centerLng = 21.0,
                    zoom = 13,
                    showLocations = false,
                    showGeofences = false,
                    historyHours = 0,
                    tileUrl
                }
            }
        }
    });

    private async Task<(UserDashboardResponse dashboard, HttpResponseMessage createResp)> CreatePersonalDashboardAsync(string definitionJson)
    {
        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("Test Dashboard", definitionJson));
        UserDashboardResponse? dto = null;
        if (response.IsSuccessStatusCode)
            dto = await response.Content.ReadFromJsonAsync<UserDashboardResponse>();
        return (dto!, response);
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_LinkWidget_JavascriptHref_Returns400()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithLinkWidget("javascript:alert(1)");
        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("XSS Dashboard", definition));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "a link widget with a javascript: href must be rejected server-side");
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_LinkWidget_JavascriptHrefUppercase_Returns400()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithLinkWidget("JAVASCRIPT:alert(1)");
        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("XSS Dashboard", definition));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "scheme matching must be case-insensitive");
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_LinkWidget_JavascriptWithLeadingWhitespace_Returns400()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithLinkWidget("  javascript:alert(1)");
        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("Bypass Dashboard", definition));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "leading-whitespace bypass of javascript: must be rejected");
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_ImageWidget_DataUrl_Returns400()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithImageWidget("data:image/png;base64,iVBORw0K");
        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("Data URL Dashboard", definition));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "an image widget with a data: URL must be rejected server-side");
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_ImageWidget_DataUrlHtml_Returns400()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithImageWidget("data:text/html,<script>alert(1)</script>");
        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("Data HTML Dashboard", definition));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "data:text/html URLs must be rejected server-side");
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_LinkWidget_VbscriptHref_Returns400()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithLinkWidget("vbscript:MsgBox(1)");
        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("VBScript Dashboard", definition));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "a link widget with a vbscript: href must be rejected server-side");
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_ImageWidget_FileUrl_Returns400()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithImageWidget("file:///etc/passwd");
        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("File URL Dashboard", definition));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "an image widget with a file: URL must be rejected server-side");
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_CameraWidget_JavascriptUrl_Returns400()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithCameraWidget("javascript:void(0)");
        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("Camera JS Dashboard", definition));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "a camera widget url with a javascript: scheme must be rejected");
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_MapWidget_JavascriptTileUrl_Returns400()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithMapWidget("javascript:void(0)");
        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("Map JS Dashboard", definition));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "a map widget tileUrl with a javascript: scheme must be rejected");
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_LinkWidget_HttpsHref_Returns200()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithLinkWidget("https://example.com");
        var (dto, response) = await CreatePersonalDashboardAsync(definition);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "a link widget with a valid https: href must be accepted (must not break https URLs)");
        dto.Should().NotBeNull();
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_ImageWidget_HttpsUrl_Returns200()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithImageWidget("https://example.com/image.png");
        var (dto, response) = await CreatePersonalDashboardAsync(definition);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "an image widget with a valid https: URL must be accepted (must not break https URLs)");
        dto.Should().NotBeNull();
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_ImageWidget_HttpUrl_Returns200()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithImageWidget("http://192.168.1.10/snapshot.jpg");
        var (dto, response) = await CreatePersonalDashboardAsync(definition);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "a local http: camera snapshot URL must be accepted (targets dangerous schemes, not http)");
        dto.Should().NotBeNull();
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_LinkWidget_RelativePath_Returns200()
    {
        await factory.SeedPowerUserAsync();

        var definition = MakeDefinitionWithLinkWidget("/app/devices");
        var (dto, response) = await CreatePersonalDashboardAsync(definition);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "a relative-path link href must be accepted (does not block relative paths)");
        dto.Should().NotBeNull();
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_UpdatePersonalDashboard_JavascriptHref_Returns400()
    {
        await factory.SeedPowerUserAsync();

        var validDefinition = MakeDefinitionWithLinkWidget("https://example.com");
        var (created, _) = await CreatePersonalDashboardAsync(validDefinition);
        created.Should().NotBeNull("setup: initial dashboard must be created successfully");

        var maliciousDefinition = MakeDefinitionWithLinkWidget("javascript:alert(1)");
        var updateRequest = new UpdateUserDashboardRequest("Updated", maliciousDefinition, 1);
        var updateResponse = await client.PutAsJsonAsync($"api/dashboards/personal/{created.Id}", updateRequest);

        updateResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "a PUT update with a javascript: link href must also be rejected server-side");
    }

    [Fact]
    public async Task UrlScheme_Sanitiz_EmptyDefinitionJson_Returns200()
    {
        await factory.SeedPowerUserAsync();

        var response = await client.PostAsJsonAsync("api/dashboards/personal",
            new CreateUserDashboardRequest("Empty Definition", "{}"));

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "a dashboard with an empty definition JSON must not be rejected by the URL scheme validator");
    }
}
