using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Api.Controllers;
using Reeve.Api.Diagnostics;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Diagnostics;

[Collection("IntegrationTests")]
public sealed class AdminDiagnosticsApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public AdminDiagnosticsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    [Fact]
    public async Task GetLogs_returns_401_when_unauthenticated()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var response = await client.GetAsync("/api/admin/diagnostics/logs");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetLogs_returns_403_for_user_without_users_manage()
    {
        var memberId = await factory.CreateUserAsync("diagnostics-member", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.UsersManage);

        var response = await client.GetAsync("/api/admin/diagnostics/logs");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetLogs_returns_403_in_production_environment_even_for_admin()
    {
        using var productionFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
        });
        var productionClient = productionFactory.CreateClient();

        var adminId = await factory.CreateUserAsync("diagnostics-prod-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await productionClient.GetAsync("/api/admin/diagnostics/logs");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the diagnostics endpoint is gated off outside Development / E2E");
    }

    [Fact]
    public async Task GetLogs_returns_200_with_list_for_admin_in_development()
    {
        var adminId = await factory.CreateUserAsync("diagnostics-dev-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/admin/diagnostics/logs?maxLines=2000");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<DiagnosticsLogResponse>(JsonOptions);
        body.Should().NotBeNull();
        body!.Lines.Should().NotBeNull();
        body.Lines.Count.Should().BeLessThanOrEqualTo(2000);
    }

    [Fact]
    public async Task GetLogs_caps_max_lines_at_hard_limit()
    {
        var adminId = await factory.CreateUserAsync("diagnostics-cap-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/admin/diagnostics/logs?maxLines=999999");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<DiagnosticsLogResponse>(JsonOptions);
        body.Should().NotBeNull();
        body!.Lines.Count.Should().BeLessThanOrEqualTo(AdminDiagnosticsController.HardMaxLines);
    }

    [Fact]
    public async Task GetLogs_with_invalid_since_returns_400()
    {
        var adminId = await factory.CreateUserAsync("diagnostics-bad-since", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/admin/diagnostics/logs?since=not-a-date");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the model-binder must reject an unparseable timestamp before reaching the buffer");
    }

    [Fact]
    public async Task GetLogs_returns_only_entries_after_since()
    {
        var adminId = await factory.CreateUserAsync("diagnostics-since-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var cutoff = DateTimeOffset.UtcNow;
        await Task.Delay(50);

        using (var scope = factory.Services.CreateScope())
        {
            var logger = scope.ServiceProvider
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("DiagnosticsTest");
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("marker-{Id}", "test-since-marker");
            }
        }

        var sinceParam = Uri.EscapeDataString(cutoff.ToString("o"));
        var response = await client.GetAsync($"/api/admin/diagnostics/logs?since={sinceParam}&maxLines=500");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<DiagnosticsLogResponse>(JsonOptions);
        body.Should().NotBeNull();
        body!.Lines.Should().NotBeEmpty("the marker log line must surface in the dump");
        body.Lines.Should().Contain(line =>
                line.Message.Contains("test-since-marker", StringComparison.Ordinal),
            "the marker we just emitted must appear in the since-filtered window");
        body.Lines.Should().NotBeEmpty().And.OnlyContain(line => line.TimestampUtc > cutoff,
            "since is an exclusive filter — older entries must not leak through");
    }

    [Fact]
    public async Task GetLogs_returns_emitted_log_entry_with_structured_properties()
    {
        var adminId = await factory.CreateUserAsync("diagnostics-emit-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var marker = $"marker-{Guid.NewGuid():N}";
        using (var scope = factory.Services.CreateScope())
        {
            var logger = scope.ServiceProvider
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("DiagnosticsTest");
            logger.LogWarning("Forbidden token surfaced: {Token}", marker);
        }

        var response = await client.GetAsync("/api/admin/diagnostics/logs?maxLines=2000");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<DiagnosticsLogResponse>(JsonOptions);
        body.Should().NotBeNull();

        body!.Lines.Should().Contain(line =>
                line.Message.Contains(marker, StringComparison.Ordinal) ||
                line.Properties.Values.Any(v => v != null && v.Contains(marker, StringComparison.Ordinal)),
            "an e2e test grepping the dump for a forbidden secret must be able to find it whether it appeared in the message or in a structured property");
    }
}
