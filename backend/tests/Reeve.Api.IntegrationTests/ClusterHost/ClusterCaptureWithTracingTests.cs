using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenTelemetry.Trace;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class ClusterCaptureWithTracingTests(ReeveApiFactory factory)
{
    private const string TracesEndpoint = "http://127.0.0.1:4318/v1/traces";

    [Fact]
    public async Task A_plain_save_after_the_host_started_appends_one_change_log_row()
    {
        await factory.ResetDatabaseAsync();
        await using var host = await StartTracedHostAsync();
        var workflowId = Guid.NewGuid();
        var before = await MaxSeqAsync(host);

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.WorkflowEnabledStates.Add(new WorkflowEnabledState(workflowId, true));
            await db.SaveChangesAsync();
        }

        (await EntriesAfterAsync(host, before)).Should().Equal([("workflow", workflowId.ToString())]);
    }

    [Fact]
    public async Task A_save_inside_an_explicit_transaction_appends_one_change_log_row_once_it_commits()
    {
        await factory.ResetDatabaseAsync();
        await using var host = await StartTracedHostAsync();
        var workflowId = Guid.NewGuid();
        var before = await MaxSeqAsync(host);

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.WorkflowEnabledStates.Add(new WorkflowEnabledState(workflowId, true));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        (await EntriesAfterAsync(host, before)).Should().Equal([("workflow", workflowId.ToString())]);
    }

    [Fact]
    public async Task A_request_that_writes_a_mapped_entity_appends_one_change_log_row()
    {
        await factory.ResetDatabaseAsync();
        await using var host = await StartTracedHostAsync();
        var defaultUserId = TestAuthHandler.UserId;
        try
        {
            TestAuthHandler.UserId = await factory.CreateUserAsync("capture-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
            using var client = host.CreateClient();
            var before = await MaxSeqAsync(host);

            using var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist", new CreateEgressAllowlistRequest(
                [new EgressAllowlistEntryInput("Host", $"capture-{Guid.NewGuid():N}.example.org", null)]));
            response.EnsureSuccessStatusCode();

            (await EntriesAfterAsync(host, before)).Should().Equal([("egress", (string?)null)]);
        }
        finally
        {
            TestAuthHandler.UserId = defaultUserId;
        }
    }

    [Fact]
    public async Task Creating_and_publishing_a_workflow_over_http_has_its_entries_in_the_log_when_the_response_returns()
    {
        await factory.ResetDatabaseAsync();
        await using var host = await StartTracedHostAsync();
        await using var admin = await AdministratorAsync();
        using var client = host.CreateClient();
        var before = await MaxSeqAsync(host);

        using var created = await client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest("Captured over http", null, SeededWorkflow.StartOnly, null, null));
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<CreateWorkflowResponse>())!.Workflow.Id;

        var afterCreate = await EntriesAfterAsync(host, before);
        afterCreate.Should().Contain(("workflow", id.ToString()), "the insert is captured in the editor's own transaction");
        afterCreate.Should().Contain(("workflow", (string?)null), "the promote moved the current version with a statement nothing tracks");

        using var drafted = await client.PutAsJsonAsync($"/api/workflows/{id}", new UpdateWorkflowRequest(
            "Captured over http", null, SeededWorkflow.StartOnly.Replace("\"x\":0", "\"x\":40", StringComparison.Ordinal), null, null, AutoPublish: false));
        drafted.EnsureSuccessStatusCode();
        var beforePublish = await MaxSeqAsync(host);

        using var published = await client.PostAsync($"/api/workflows/{id}/publish", null);
        published.EnsureSuccessStatusCode();

        (await EntriesAfterAsync(host, beforePublish)).Should().Equal([("workflow", (string?)null)]);
    }

    [Fact]
    public async Task Importing_a_bundle_over_http_has_each_imported_workflow_in_the_log_when_the_response_returns()
    {
        await factory.ResetDatabaseAsync();
        await using var host = await StartTracedHostAsync();
        await using var admin = await AdministratorAsync();
        using var client = host.CreateClient();
        var before = await MaxSeqAsync(host);

        using var content = WorkflowBundleApiTests.BundleUpload(("first", SeededWorkflow.StartOnly), ("second", SeededWorkflow.StartOnly));
        using var response = await client.PostAsync("/api/workflows/bundle/import", content);
        response.EnsureSuccessStatusCode();
        var imported = (await response.Content.ReadFromJsonAsync<BundleBulkImportResult>())!;

        var entries = await EntriesAfterAsync(host, before);
        imported.WorkflowIds.Should().HaveCount(2);
        foreach (var workflow in imported.WorkflowIds)
            entries.Should().Contain(("workflow", workflow.ToString()));
    }

    [Fact]
    public async Task Deleting_a_workflow_over_http_has_it_in_the_log_when_the_response_returns()
    {
        await factory.ResetDatabaseAsync();
        await using var host = await StartTracedHostAsync();
        await using var admin = await AdministratorAsync();
        using var client = host.CreateClient();
        using var created = await client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest("Deleted over http", null, SeededWorkflow.StartOnly, null, null));
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<CreateWorkflowResponse>())!.Workflow.Id;
        var before = await MaxSeqAsync(host);

        using var deleted = await client.DeleteAsync($"/api/workflows/{id}");
        deleted.EnsureSuccessStatusCode();

        (await EntriesAfterAsync(host, before)).Should().Contain(("workflow", id.ToString()));
    }

    private async Task<IAsyncDisposable> AdministratorAsync()
    {
        var defaultUserId = TestAuthHandler.UserId;
        TestAuthHandler.UserId = await factory.CreateUserAsync($"capture-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        return new Restore(() => TestAuthHandler.UserId = defaultUserId);
    }

    private sealed class Restore(Action restore) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            restore();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<WebApplicationFactory<Program>> StartTracedHostAsync()
    {
        var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Workflow:Engine:ReplicaId", $"capture-{Guid.NewGuid():N}");
            builder.UseSetting("OpenTelemetry:TracesEndpoint", TracesEndpoint);
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["OpenTelemetry:TracesEndpoint"] = TracesEndpoint }));
        });
        try
        {
            await host.Services.WaitUntilServingAsync();
            host.Services.GetService<TracerProvider>().Should().NotBeNull("the point is a host whose EF events OpenTelemetry also listens to");
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static async Task<long> MaxSeqAsync(WebApplicationFactory<Program> host)
    {
        await using var connection = await OpenAsync(host);
        await using var command = new NpgsqlCommand("SELECT coalesce(max(seq), 0) FROM reeve_cluster.change_log", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<IReadOnlyList<(string Type, string? Key)>> EntriesAfterAsync(WebApplicationFactory<Program> host, long seq)
    {
        await using var connection = await OpenAsync(host);
        await using var command = new NpgsqlCommand(
            "SELECT aggregate_type, aggregate_key FROM reeve_cluster.change_log WHERE seq > @seq AND aggregate_type IN ('workflow', 'egress') ORDER BY seq",
            connection);
        command.Parameters.AddWithValue("seq", seq);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(string, string?)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        return rows;
    }

    private static async Task<NpgsqlConnection> OpenAsync(WebApplicationFactory<Program> host)
    {
        var connection = new NpgsqlConnection(host.Services.GetRequiredService<IConfiguration>().GetConnectionString("PrimaryDatabase"));
        await connection.OpenAsync();
        return connection;
    }
}
