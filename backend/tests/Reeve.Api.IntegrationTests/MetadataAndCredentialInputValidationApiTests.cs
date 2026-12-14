using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class MetadataAndCredentialInputValidationApiTests : IDisposable
{
    private const char NulByte = (char)0x0000;

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public MetadataAndCredentialInputValidationApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        client.Dispose();
    }

    private async Task AuthenticateAsAdminAsync(string userName)
    {
        var adminId = await factory.CreateUserAsync(userName, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
    }

    [Fact(DisplayName = "device metadata friendlyName with NUL byte returns 400 (not 500)")]
    public async Task UpdateMetadata_friendlyNameWithNulByte_returns_400()
    {
        await AuthenticateAsAdminAsync("input-meta-nul");
        var request = new UpdateDeviceMetadataRequest("bad" + NulByte + "name");

        var response = await client.PutAsJsonAsync($"/api/devices/{Guid.NewGuid()}/metadata", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "device metadata friendlyName longer than 200 chars returns 400")]
    public async Task UpdateMetadata_friendlyNameTooLong_returns_400()
    {
        await AuthenticateAsAdminAsync("input-meta-long");
        var request = new UpdateDeviceMetadataRequest(new string('N', 201));

        var response = await client.PutAsJsonAsync($"/api/devices/{Guid.NewGuid()}/metadata", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "repository credential host longer than 253 chars returns 400 (not 500)")]
    public async Task CreateRepositoryCredential_hostTooLong_returns_400()
    {
        await AuthenticateAsAdminAsync("input-cred-host");
        var request = new CreateRepositoryCredentialRequest(new string('h', 5000), "label", "token");

        var response = await client.PostAsJsonAsync("/api/repository-credentials", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory(DisplayName = "a refused repository credential host is explained by its accepted forms, not by the pattern")]
    [InlineData("gitlab.example.org/group/repo")]
    [InlineData("ftp://gitlab.example.org")]
    [InlineData("gitlab.example.org:99999")]
    public async Task CreateRepositoryCredential_refusedHost_names_the_accepted_forms(string host)
    {
        await AuthenticateAsAdminAsync("input-cred-host-form");
        var request = new CreateRepositoryCredentialRequest(host, "label", "token");

        var response = await client.PostAsJsonAsync("/api/repository-credentials", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>();
        var refusal = problem!.Errors.Should().ContainKey(nameof(CreateRepositoryCredentialRequest.Host)).WhoseValue.Should().ContainSingle().Which;
        refusal.Should().NotContain("regular expression").And.NotContain("[A-Za-z0-9]");
        refusal.Should().Contain("gitlab.example.org:8443").And.Contain("https://gitlab.example.org");
    }

    [Fact(DisplayName = "repository credential label with NUL byte returns 400 (not 500)")]
    public async Task CreateRepositoryCredential_labelWithNulByte_returns_400()
    {
        await AuthenticateAsAdminAsync("input-cred-label");
        var request = new CreateRepositoryCredentialRequest("github.com", "lab" + NulByte + "el", "token");

        var response = await client.PostAsJsonAsync("/api/repository-credentials", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "valid repository credential still creates (201)")]
    public async Task CreateRepositoryCredential_valid_returns_201()
    {
        await AuthenticateAsAdminAsync("input-cred-ok");
        var request = new CreateRepositoryCredentialRequest("github.com", "My GitHub PAT", "ghp_exampletoken");

        var response = await client.PostAsJsonAsync("/api/repository-credentials", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact(DisplayName = "resource index name longer than 200 chars returns 400 (not 500)")]
    public async Task AddResourceIndex_nameTooLong_returns_400()
    {
        await AuthenticateAsAdminAsync("input-index-long");
        var request = new AddResourceIndexRequest(new string('I', 50000), "https://github.com/x/y.json", null, null, null);

        var response = await client.PostAsJsonAsync("/api/resource-indexes", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact(DisplayName = "resource index name with NUL byte returns 400 (not 500)")]
    public async Task AddResourceIndex_nameWithNulByte_returns_400()
    {
        await AuthenticateAsAdminAsync("input-index-nul");
        var request = new AddResourceIndexRequest("ind" + NulByte + "ex", "https://github.com/x/y.json", null, null, null);

        var response = await client.PostAsJsonAsync("/api/resource-indexes", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
