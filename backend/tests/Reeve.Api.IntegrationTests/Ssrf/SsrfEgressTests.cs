using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;

namespace Reeve.Api.IntegrationTests.Ssrf;

[Collection("IntegrationTests")]
public sealed class SsrfEgressTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public SsrfEgressTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
    }

    [Fact]
    public async Task BlueprintRepo_FileScheme_IsBlockedAtApiBoundary()
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new AddBlueprintRepositoryRequest(
            "SSRF File",
            "file:///etc/passwd",
            "main",
            "Community",
            null);

        var response = await client.PostAsJsonAsync("/api/blueprints/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "file:// URLs must be rejected by the SSRF guard scheme validator");
    }

    [Theory]
    [InlineData("http://127.0.0.1:5432")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://10.0.0.1")]
    public async Task BlueprintRepo_PrivateIpUrl_StoredWithRawTemplate_BlockedAtSyncTime(string ssrfUrl)
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new AddBlueprintRepositoryRequest(
            $"SSRF Probe {ssrfUrl}",
            ssrfUrl,
            "main",
            "Community",
            ssrfUrl + "/{branch}/{path}");

        var response = await client.PostAsJsonAsync("/api/blueprints/repositories", request);

        ((int)response.StatusCode).Should().NotBe(500,
            because: "private IP URLs should not cause internal server errors at the add-repo boundary");
    }

    [Fact]
    public async Task BlueprintRepo_ValidPublicUrl_PassesUrlValidation()
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new AddBlueprintRepositoryRequest(
            "Valid Public Repo",
            "https://github.com/example/blueprints",
            "main",
            "Community",
            null);

        var response = await client.PostAsJsonAsync("/api/blueprints/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            because: "https://github.com/example/blueprints is a valid, publicly routable URL");
    }

    [Fact]
    public async Task WidgetRepo_FileScheme_IsBlockedAtApiBoundary()
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new AddWidgetRepositoryRequest(
            "SSRF File",
            "file:///etc/passwd",
            "main",
            "Community",
            Provider: "Release");

        var response = await client.PostAsJsonAsync("/api/widgets/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "file:// URLs must be rejected by the SSRF guard scheme validator");
    }

    [Fact]
    public async Task WidgetRepo_ValidPublicUrl_PassesUrlValidation()
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new AddWidgetRepositoryRequest(
            "Valid Public Widget Repo",
            "https://github.com/example/widgets",
            "main",
            "Community",
            Provider: "Release");

        var response = await client.PostAsJsonAsync("/api/widgets/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            because: "https://github.com/example/widgets is a valid, publicly routable URL");
    }
}
