using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed partial class WorkflowDefinitionsInMemoryTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowDefinitionsInMemoryTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task A_warm_start_and_the_activation_of_its_run_read_no_definition_and_no_enabled_state()
    {
        var workflowId = await CreateAsync("Warm", SeededWorkflow.OneBlock);
        await RunAsync(workflowId, expected: 1);
        using var statements = new Statements(factory.PostgresConnectionString);

        await RunAsync(workflowId, expected: 2);

        statements.Taken().Should().NotBeEmpty().And.NotContain(sql => ReadsADefinition(sql));
    }

    [Fact]
    public async Task A_warm_start_that_calls_a_sub_workflow_reads_no_definition_and_no_enabled_state()
    {
        var calleeId = await CreateAsync("Callee", SeededWorkflow.OneBlock);
        var workflowId = await CreateAsync("Caller", Calling(calleeId));
        factory.Services.GetRequiredService<WorkflowBlockRegistry>().Find(WorkflowScriptingSwitch.ScriptBlockTypeId)
            .Should().BeNull("a start walks the called workflows while no script block is registered");
        await RunAsync(workflowId, expected: 1);
        using var statements = new Statements(factory.PostgresConnectionString);

        await RunAsync(workflowId, expected: 2);

        statements.Taken().Should().NotBeEmpty().And.NotContain(sql => ReadsADefinition(sql));
    }

    [Fact]
    public async Task The_next_start_runs_what_was_just_published_and_obeys_what_was_just_switched()
    {
        var workflowId = await CreateAsync("Published", SeededWorkflow.OneBlock);
        await RunAsync(workflowId, expected: 1);

        var published = await PublishAsync(workflowId, "expr:2 + 2");
        var started = await StartAsync(factory.Services, workflowId);

        (await VersionOfAsync(started)).Should().Be(published);
        await SetEnabledAsync(workflowId, false);
        var refused = () => StartAsync(factory.Services, workflowId);
        (await refused.Should().ThrowAsync<WorkflowStartRefusedException>()).Which.Code.Should().Be("workflow-disabled");
    }

    [Fact]
    public async Task A_second_replica_follows_a_publish_and_a_switch_once_it_is_told()
    {
        var workflowId = await CreateAsync("Followed", SeededWorkflow.OneBlock);
        await using var peer = await ReplicaHost.StartServingAsync(factory, name: "definitions-peer");
        var view = peer.Services.GetRequiredService<IConfigView<WorkflowDefinitionState>>();
        await Waits.UntilAsync(() => view.TryGet()?.Find(workflowId) is not null, "the peer holds the workflow");

        var published = await PublishAsync(workflowId, "expr:3 + 3");

        await Waits.UntilAsync(() => view.Current.Find(workflowId)?.CurrentVersionId == published, "the peer holds the published version");
        (await VersionOfAsync(await StartAsync(peer.Services, workflowId))).Should().Be(published);
        await SetEnabledAsync(workflowId, false);
        await Waits.UntilAsync(() => !view.Current.IsEnabled(workflowId), "the peer holds the switch");
        var refused = () => StartAsync(peer.Services, workflowId);
        await refused.Should().ThrowAsync<WorkflowStartRefusedException>();
    }

    [Fact]
    public async Task A_workflow_the_replica_has_not_loaded_is_read_from_the_database()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(factory.PostgresConnectionString);
        await connection.OpenAsync();
        await using var insert = new NpgsqlCommand(
            "INSERT INTO automation.workflows (id, name, created_by_user_id, created_at_utc, updated_at_utc) VALUES (@id, 'Unannounced', gen_random_uuid(), now(), now())",
            connection);
        insert.Parameters.AddWithValue("id", workflowId);
        await insert.ExecuteNonQueryAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowStore>();

        (await store.LoadAsync(workflowId, CancellationToken.None))!.Name.Should().Be("Unannounced");
        (await store.LoadAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_draft_is_read_each_time_and_a_published_version_once()
    {
        var workflowId = await CreateAsync("Kept", SeededWorkflow.OneBlock);
        var publishedId = factory.Services.GetRequiredService<IConfigView<WorkflowDefinitionState>>()
            .Current.Find(workflowId)!.CurrentVersionId!.Value;
        var draftId = await SaveDraftAsync(workflowId, "expr:4 + 4");
        (await LoadVersionAsync(draftId))!.DefinitionJson.Should().Contain("4 + 4");

        (await SaveDraftAsync(workflowId, "expr:5 + 5")).Should().Be(draftId);

        (await LoadVersionAsync(draftId))!.DefinitionJson.Should().Contain("5 + 5");
        await LoadVersionAsync(publishedId);
        using var statements = new Statements(factory.PostgresConnectionString);
        (await LoadVersionAsync(publishedId))!.IsPublished.Should().BeTrue();
        statements.Taken().Should().NotContain(sql => ReadsADefinition(sql));
    }

    [Fact]
    public async Task Saving_a_draft_reloads_no_workflow_and_publishing_it_reloads_them_once()
    {
        var workflowId = await CreateAsync("Reloads", SeededWorkflow.OneBlock);
        using var statements = new Statements(factory.PostgresConnectionString);

        await SaveDraftAsync(workflowId, "expr:6 + 6");
        statements.Taken().Count(sql => GroupLoad().IsMatch(sql)).Should().Be(0);
        (await client.PostAsync($"api/workflows/{workflowId}/publish", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        statements.Taken().Count(sql => GroupLoad().IsMatch(sql)).Should().Be(1);
    }

    private static bool ReadsADefinition(string sql) => DefinitionRead().IsMatch(sql) && !MaintenanceScan().IsMatch(sql);

    [GeneratedRegex("ILIKE")]
    private static partial Regex MaintenanceScan();

    [GeneratedRegex("definition_json|current_version_id|workflow_versions|workflow_enabled_states")]
    private static partial Regex DefinitionRead();

    [GeneratedRegex(@"FROM automation\.workflow_enabled_states AS \w+\s+ORDER BY")]
    private static partial Regex GroupLoad();

    private async Task<Guid> CreateAsync(string name, string definition)
    {
        await factory.SeedHouseholdMemberAsync();
        using var created = await client.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest(name, null, definition, null, null));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadCreatedWorkflowAsync())!.Id;
    }

    private static string Calling(Guid calleeId) => SeededWorkflow.WellFormed(JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in", blockTypeId = "WorkflowInput", configuration = new { } },
            new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = calleeId } },
        },
        edges = new object[] { new { id = "c0", sourceNodeId = "in", targetNodeId = "call", mappings = new { } } },
    }));

    private async Task<Guid> SaveDraftAsync(Guid workflowId, string expression)
    {
        var name = factory.Services.GetRequiredService<IConfigView<WorkflowDefinitionState>>().Current.Find(workflowId)!.Name;
        using var saved = await client.PutAsJsonAsync(
            $"api/workflows/{workflowId}",
            new UpdateWorkflowRequest(name, null, SeededWorkflow.OneBlock.Replace("expr:1 + 1", expression), null, null, AutoPublish: false));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore().Workflows.AsNoTracking()
            .Where(workflow => workflow.Id == workflowId)
            .Select(workflow => workflow.DraftVersionId!.Value)
            .SingleAsync();
    }

    private async Task<Guid> PublishAsync(Guid workflowId, string expression)
    {
        var draftId = await SaveDraftAsync(workflowId, expression);
        using var published = await client.PostAsync($"api/workflows/{workflowId}/publish", null);
        published.StatusCode.Should().Be(HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        return draftId;
    }

    private async Task SetEnabledAsync(Guid workflowId, bool enabled) =>
        (await client.PutAsJsonAsync($"api/workflows/{workflowId}/enabled", new SetEnabledRequest(enabled)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

    private async Task<ReeveWorkflow.Core.Model.WorkflowVersion?> LoadVersionAsync(Guid versionId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkflowStore>().LoadVersionAsync(versionId, CancellationToken.None);
    }

    private static async Task<Guid> StartAsync(IServiceProvider services, Guid workflowId)
    {
        var result = await services.GetRequiredService<IWorkflowStarts>()
            .StartAsync(new WorkflowStartCommand(workflowId), CancellationToken.None);
        return result.Should().BeOfType<WorkflowStartResult.Started>().Which.ExecutionId;
    }

    private async Task RunAsync(Guid workflowId, int expected)
    {
        await StartAsync(factory.Services, workflowId);
        await Waits.UntilAsync(
            async () => (await MachineRunProbe.RunsOfAsync(factory.Services, workflowId))
                .Count(run => run is { State: "Finished", Outcome: "Completed" }) == expected,
            "the run succeeds");
    }

    private async Task<Guid> VersionOfAsync(Guid executionId) =>
        (await MachineRunProbe.HistoryAsync(factory.Services, executionId)).WorkflowVersionId;

    private sealed class Statements : IDisposable
    {
        private readonly ConcurrentQueue<string> texts = new();
        private readonly ActivityListener listener;

        public Statements(string connectionString)
        {
            var database = new NpgsqlConnectionStringBuilder(connectionString).Database;
            listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.TagObjects.Any(tag => Equals(tag.Value, database))
                        && activity.TagObjects.FirstOrDefault(tag => tag.Key is "db.query.text" or "db.statement").Value is string text)
                    {
                        texts.Enqueue(text);
                    }
                },
            };
            ActivitySource.AddActivityListener(listener);
        }

        public IReadOnlyList<string> Taken()
        {
            var taken = new List<string>();
            while (texts.TryDequeue(out var text))
            {
                taken.Add(text);
            }

            return taken;
        }

        public void Dispose() => listener.Dispose();
    }
}
