using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class GlobalExceptionHandlerValidationTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public GlobalExceptionHandlerValidationTests(ReeveApiFactory factory)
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

    [Fact]
    public async Task Login_empty_password_returns_400_not_500()
    {
        var request = new LoginRequest("admin", "");

        var response = await client.PostAsJsonAsync("/api/auth/login", request);

        response.StatusCode.Should().BeOneOf(
            HttpStatusCode.BadRequest,
            HttpStatusCode.Unauthorized);
        response.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError);

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("StackTrace", because: "stack traces must never appear in responses");
        body.Should().NotContain("SQLException", because: "SQL errors must never leak to clients");
        body.Should().NotContain("at Reeve", because: "stack frame markers must never appear in responses");
    }

    [Fact]
    public async Task Login_whitespace_password_returns_400_or_401_not_500()
    {
        var request = new LoginRequest("admin", "   ");

        var response = await client.PostAsJsonAsync("/api/auth/login", request);

        response.StatusCode.Should().BeOneOf(
            HttpStatusCode.BadRequest,
            HttpStatusCode.Unauthorized);
        response.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError);

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("StackTrace", because: "stack traces must never appear in responses");
        body.Should().NotContain("at Reeve", because: "stack frame markers must never appear in responses");
    }

    [Fact]
    public async Task Login_null_password_returns_400_not_500()
    {
        var json = """{"userName":"admin","password":null}""";
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/api/auth/login", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "null password must be rejected by [Required] annotation as 400");
        response.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task AdminUsers_create_with_oversized_displayName_returns_400_not_500()
    {
        var adminId = await factory.CreateUserAsync("handler-validation-admin-user-c1", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var oversizedName = new string('A', 300);
        var request = new CreateAdminUserRequest(
            "handlertestuser1",
            oversizedName,
            null,
            "Active",
            "Password123!",
            null);

        var response = await client.PostAsJsonAsync("/api/admin/users", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "oversized displayName (300 chars, DB col is 200) must return 400 not 500");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("StackTrace", because: "stack traces must never appear in responses");
        body.Should().NotContain("column", because: "DB column info must never leak to clients");
        body.Should().NotContain("value too long", because: "DB error messages must never leak to clients");
    }

    [Fact]
    public async Task AdminUsers_create_with_oversized_userName_returns_400_not_500()
    {
        var adminId = await factory.CreateUserAsync("handler-validation-admin-user-c2", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var oversizedUserName = new string('u', 200);
        var request = new CreateAdminUserRequest(
            oversizedUserName,
            "Valid Name",
            null,
            "Active",
            "Password123!",
            null);

        var response = await client.PostAsJsonAsync("/api/admin/users", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "oversized userName (200 chars, DB col is 100) must return 400 not 500");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("StackTrace", because: "stack traces must never appear in responses");
        body.Should().NotContain("column", because: "DB column info must never leak to clients");
    }

    [Fact]
    public async Task Rooms_create_with_oversized_name_returns_400_not_500()
    {
        var adminId = await factory.CreateUserAsync("handler-validation-rooms-adm1", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var oversizedName = new string('R', 10_000);
        var request = new CreateRoomRequest(oversizedName, 1, null);

        var response = await client.PostAsJsonAsync("/api/rooms", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "oversized room name must return 400 not 500");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("StackTrace", because: "stack traces must never appear in responses");
        body.Should().NotContain("SQLException", because: "SQL errors must never leak to clients");
    }

    [Fact]
    public async Task Rooms_update_with_oversized_name_returns_400_not_500()
    {
        var adminId = await factory.CreateUserAsync("handler-validation-rooms-adm2", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var createResponse = await client.PostAsJsonAsync("/api/rooms", new CreateRoomRequest("ValidRoom", 1, null));
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<RoomResponse>();

        var oversizedName = new string('R', 10_000);
        var updateRequest = new UpdateRoomRequest(oversizedName, 1, null);

        var response = await client.PutAsJsonAsync($"/api/rooms/{created!.Id}", updateRequest);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "oversized room name on update must return 400 not 500");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("StackTrace", because: "stack traces must never appear in responses");
    }

    [Fact]
    public async Task Workflows_create_with_oversized_name_returns_400_not_500()
    {
        var adminId = await factory.CreateUserAsync("handler-validation-wf-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var oversizedName = new string('W', 10_000);
        var request = new CreateWorkflowRequest(
            oversizedName,
            null,
            SeededWorkflow.StartOnly,
            null,
            null);

        var response = await client.PostAsJsonAsync("/api/workflows", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "oversized workflow name must return 400 not 500");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("StackTrace", because: "stack traces must never appear in responses");
        body.Should().NotContain("SQLException", because: "SQL errors must never leak to clients");
    }

    [Fact]
    public async Task NotFound_domain_exception_maps_to_404()
    {
        var adminId = await factory.CreateUserAsync("handler-validation-nf-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var nonExistentId = Guid.NewGuid();

        var response = await client.PutAsJsonAsync($"/api/rooms/{nonExistentId}", new UpdateRoomRequest("AnyName", 1, null));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            because: "a domain not-found exception must be mapped to 404 by the global handler");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("StackTrace", because: "404 response must not leak internal details");
        body.Should().NotContain("SQLException", because: "SQL errors must never leak to clients");
    }

    [Fact]
    public async Task Permission_denied_maps_to_403_without_leaking_internals()
    {
        var viewerId = await factory.CreateUserAsync("handler-viewer", SeedIds.ReadOnlyViewerRoleId);
        TestAuthHandler.UserId = viewerId;

        var response = await client.PostAsJsonAsync("/api/rooms", new CreateRoomRequest("Forbidden Room", 1, null));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            because: "a missing-permission denial must map to 403 (PermissionDeniedException is still an UnauthorizedAccessException)");
        response.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError);

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("StackTrace", because: "403 responses must not leak stack traces");
        body.Should().NotContain("at Reeve", because: "stack frame markers must never appear in responses");
        body.Should().NotContain("Missing permission", because: "the EnsurePermissionAsync phrase must not leak");
        body.Should().NotContain("rooms.manage", because: "the raw permission code must not leak");
    }

    [Fact]
    public async Task Error_response_does_not_contain_stack_trace_or_db_column_info()
    {
        var request = new LoginRequest("admin", "   ");
        var response = await client.PostAsJsonAsync("/api/auth/login", request);

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("at Reeve",
            because: ".NET stack frame markers must never appear in response bodies");
        body.Should().NotContain("StackTrace",
            because: "the StackTrace property must never appear in response bodies");
        body.Should().NotContain("SQLException",
            because: "SQL error messages must never leak to clients");
        body.Should().NotContain("varchar",
            because: "DB column type info must never leak to clients");
    }

    [Fact]
    public async Task Validation_error_response_is_problem_details_format()
    {
        var adminId = await factory.CreateUserAsync("handler-validation-pd-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var oversizedName = new string('R', 10_000);
        var request = new CreateRoomRequest(oversizedName, 1, null);

        var response = await client.PostAsJsonAsync("/api/rooms", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().BeOneOf(
            "application/problem+json",
            "application/json");
    }
}
