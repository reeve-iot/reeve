using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class RepositoryCredentialsApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public RepositoryCredentialsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }

    private async Task SeedAdministratorAsync(string userName = "repo-cred-admin")
    {
        var adminId = await factory.CreateUserAsync(userName, SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminId;
    }

    [Fact]
    public async Task List_IsEmpty_ByDefault()
    {
        await SeedAdministratorAsync();

        var response = await client.GetAsync("/api/repository-credentials");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = await response.Content.ReadFromJsonAsync<IReadOnlyList<RepositoryCredentialDto>>();
        rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_StoresMetadata_AndNeverReturnsToken()
    {
        await SeedAdministratorAsync();

        var create = await client.PostAsJsonAsync(
            "/api/repository-credentials",
            new CreateRepositoryCredentialRequest("github.com", "Acme private", "ghp_secret_value"));

        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await create.Content.ReadAsStringAsync();
        body.Should().NotContain("ghp_secret_value");

        var dto = await create.Content.ReadFromJsonAsync<RepositoryCredentialDto>();
        dto!.Host.Should().Be("github.com");
        dto.Label.Should().Be("Acme private");

        var list = await client.GetFromJsonAsync<IReadOnlyList<RepositoryCredentialDto>>("/api/repository-credentials");
        list.Should().ContainSingle(c => c.Id == dto.Id);
    }

    [Fact]
    public async Task Create_RejectsBlankToken()
    {
        await SeedAdministratorAsync();

        var response = await client.PostAsJsonAsync(
            "/api/repository-credentials",
            new CreateRepositoryCredentialRequest("github.com", "no token", ""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Delete_RemovesCredential()
    {
        await SeedAdministratorAsync();

        var dto = await (await client.PostAsJsonAsync(
            "/api/repository-credentials",
            new CreateRepositoryCredentialRequest("gitlab.com", "GL", "glpat_x")))
            .Content.ReadFromJsonAsync<RepositoryCredentialDto>();

        var delete = await client.DeleteAsync($"/api/repository-credentials/{dto!.Id}");
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var list = await client.GetFromJsonAsync<IReadOnlyList<RepositoryCredentialDto>>("/api/repository-credentials");
        list.Should().BeEmpty();
    }

    [Fact]
    public async Task Delete_UnknownId_Returns404()
    {
        await SeedAdministratorAsync();

        var response = await client.DeleteAsync($"/api/repository-credentials/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
