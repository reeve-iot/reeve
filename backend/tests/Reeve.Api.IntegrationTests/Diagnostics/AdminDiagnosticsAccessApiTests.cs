using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Api.Diagnostics;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.IntegrationTests.Diagnostics;

[Collection("IntegrationTests")]
public sealed class AdminDiagnosticsAccessApiTests : IDisposable
{
    private const string Endpoint = "/api/admin/diagnostics/logs";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public AdminDiagnosticsAccessApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.Services.GetRequiredService<DiagnosticsLogBuffer>().Clear();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    [Fact]
    public async Task Anonymous_request_is_rejected_with_401()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.UserId = Guid.Empty;

        var response = await client.GetAsync(Endpoint);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Authenticated_user_missing_users_manage_is_rejected_with_403()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.UsersManage);

        var response = await client.GetAsync(Endpoint);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admin_in_Production_environment_is_rejected_with_403()
    {
        await factory.SeedHouseholdMemberAsync();
        using var prodFactory = factory.WithWebHostBuilder(b => b.UseEnvironment("Production"));
        using var prodClient = prodFactory.CreateClient();

        var response = await prodClient.GetAsync(Endpoint);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admin_in_Development_environment_is_allowed()
    {
        await factory.SeedHouseholdMemberAsync();
        var response = await client.GetAsync(Endpoint);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Admin_in_E2E_environment_is_allowed()
    {
        await factory.SeedHouseholdMemberAsync();
        using var e2eFactory = factory.WithWebHostBuilder(b => b.UseEnvironment("E2E"));
        using var e2eClient = e2eFactory.CreateClient();

        var response = await e2eClient.GetAsync(Endpoint);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Admin_in_Staging_environment_is_rejected_with_403()
    {
        await factory.SeedHouseholdMemberAsync();
        using var stagingFactory = factory.WithWebHostBuilder(b => b.UseEnvironment("Staging"));
        using var stagingClient = stagingFactory.CreateClient();

        var response = await stagingClient.GetAsync(Endpoint);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task MaxLines_above_hard_cap_is_silently_capped_at_5000()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"{Endpoint}?maxLines=10000");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "the endpoint must silently clamp rather than reject —the hard cap is 5000");
        var payload = await response.Content.ReadFromJsonAsync<DiagnosticsLogResponse>();
        payload.Should().NotBeNull();
        payload!.Lines.Count.Should().BeLessThanOrEqualTo(5000);
    }

    [Fact]
    public async Task MaxLines_within_hard_cap_is_honoured()
    {
        await factory.SeedHouseholdMemberAsync();
        var buffer = factory.Services.GetRequiredService<DiagnosticsLogBuffer>();
        for (var i = 0; i < 50; i++)
        {
            buffer.Append(new DiagnosticsLogEntry(
                DateTimeOffset.UtcNow,
                "Information",
                $"pump-{i}",
                null,
                new Dictionary<string, string?>(),
                50));
        }

        var response = await client.GetAsync($"{Endpoint}?maxLines=10");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<DiagnosticsLogResponse>();
        payload!.Lines.Should().HaveCount(10);
        payload.Truncated.Should().BeTrue();
    }

    [Fact]
    public async Task Malformed_since_returns_400()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"{Endpoint}?since=not-a-real-timestamp");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Since_filter_is_strict_greater_than_exact_match()
    {
        await factory.SeedHouseholdMemberAsync();
        var buffer = factory.Services.GetRequiredService<DiagnosticsLogBuffer>();
        var cursor = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        buffer.Append(new DiagnosticsLogEntry(cursor.AddSeconds(-1), "Information", "before", null, new Dictionary<string, string?>(), 50));
        buffer.Append(new DiagnosticsLogEntry(cursor, "Information", "at-cursor", null, new Dictionary<string, string?>(), 50));
        buffer.Append(new DiagnosticsLogEntry(cursor.AddSeconds(1), "Information", "after", null, new Dictionary<string, string?>(), 50));

        var sinceParam = Uri.EscapeDataString(cursor.ToString("o", CultureInfo.InvariantCulture));
        var response = await client.GetAsync($"{Endpoint}?since={sinceParam}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<DiagnosticsLogResponse>();
        payload!.Lines.Should().NotContain(e => e.Message == "before");
        payload.Lines.Should().NotContain(e => e.Message == "at-cursor");
        payload.Lines.Should().Contain(e => e.Message == "after");
    }

    [Fact]
    public async Task Since_in_far_future_returns_empty_lines()
    {
        await factory.SeedHouseholdMemberAsync();
        factory.Services.GetRequiredService<DiagnosticsLogBuffer>().Append(new DiagnosticsLogEntry(
            DateTimeOffset.UtcNow, "Information", "now-line", null, new Dictionary<string, string?>(), 50));

        var future = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var sinceParam = Uri.EscapeDataString(future.ToString("o", CultureInfo.InvariantCulture));
        var response = await client.GetAsync($"{Endpoint}?since={sinceParam}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<DiagnosticsLogResponse>();
        payload!.Lines.Should().BeEmpty();
    }

    [Fact]
    public async Task End_to_end_a_real_ILogger_emit_is_visible_via_the_endpoint()
    {
        await factory.SeedHouseholdMemberAsync();
        using var emitFactory = factory.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        using var emitClient = emitFactory.CreateClient();
        var buffer = emitFactory.Services.GetRequiredService<DiagnosticsLogBuffer>();
        buffer.Clear();
        var sentinel = $"sentinel-{Guid.NewGuid():N}";
        var logger = emitFactory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Emit");

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("integration sentinel: {Sentinel}", sentinel);
        }

        var bufferSnapshotAfterEmit = buffer.Snapshot(since: null, maxLines: 10_000, out _);
        bufferSnapshotAfterEmit.Should().Contain(e => e.Message.Contains(sentinel),
            "the diagnostics sink must capture log events emitted through the standard ILogger pipeline");

        var response = await emitClient.GetAsync($"{Endpoint}?maxLines=5000");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<DiagnosticsLogResponse>();
        payload!.Lines.Should().Contain(e =>
            e.Message.Contains(sentinel)
            || (e.Properties.ContainsKey("Sentinel") && e.Properties["Sentinel"] != null && e.Properties["Sentinel"]!.Contains(sentinel)));
    }

    [Fact]
    public async Task End_to_end_a_real_secret_string_is_not_redacted_by_the_sink()
    {
        await factory.SeedHouseholdMemberAsync();
        using var emitFactory = factory.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        using var emitClient = emitFactory.CreateClient();
        var buffer = emitFactory.Services.GetRequiredService<DiagnosticsLogBuffer>();
        buffer.Clear();
        var sentinel = $"pat_TESTSECRET_{Guid.NewGuid():N}";
        var logger = emitFactory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Secret");

        logger.LogWarning("token under test: {Token}", sentinel);

        var response = await emitClient.GetAsync($"{Endpoint}?maxLines=5000");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<DiagnosticsLogResponse>();
        var corpus = string.Join(
            "\n",
            payload!.Lines.Select(line =>
                line.Message + " | " + string.Join(",", line.Properties.Select(p => $"{p.Key}={p.Value}"))));
        corpus.Should().Contain(sentinel,
            "the sink is an inspection primitive — it deliberately does not redact, leaving redaction to upstream code");
    }
}
