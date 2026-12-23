#pragma warning disable RWMACHINE001

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class FrontDoorExecuteStarterTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public FrontDoorExecuteStarterTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        client = factory.CreateClient();
    }

    public void Dispose() => client.Dispose();

    [Fact]
    public async Task The_execute_endpoint_answers_the_outputs_of_a_machine_run()
    {
        var workflowId = await CreateAsync(
            new
            {
                nodes = new object[]
                {
                    new { id = "in", blockTypeId = "WorkflowInput", configuration = new { } },
                    new { id = "work", blockTypeId = "Expression", configuration = new { Expression = "expr:1 + 1" } },
                    new { id = "out", blockTypeId = "WorkflowOutput", configuration = new { } },
                },
                edges = new object[]
                {
                    new { id = "c0", sourceNodeId = "in", targetNodeId = "work", mappings = new { } },
                    new
                    {
                        id = "c1",
                        sourceNodeId = "work",
                        targetNodeId = "out",
                        mappings = new { Number = new { type = "literal", literalValue = 7 } },
                    },
                },
            },
            """[{"name":"Number","type":"Number"}]""");

        var response = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain("Number").And.Contain("7");
        (await MachineRunsAsync(workflowId)).Should().Be(1);
    }

    [Fact]
    public async Task A_workflow_without_blocks_answers_400()
    {
        var workflowId = await CreateAsync(
            new
            {
                nodes = new object[] { new { id = "in", blockTypeId = "WorkflowInput", configuration = new { } } },
                edges = Array.Empty<object>(),
            },
            null);

        var response = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await MachineRunsAsync(workflowId)).Should().Be(0);
    }

    [Fact]
    public async Task A_script_call_answers_the_outputs_of_a_machine_run()
    {
        var workflowId = await CreateAsync(
            new
            {
                nodes = new object[]
                {
                    new { id = "in", blockTypeId = "WorkflowInput", configuration = new { } },
                    new { id = "work", blockTypeId = "Expression", configuration = new { Expression = "expr:1 + 1" } },
                    new { id = "out", blockTypeId = "WorkflowOutput", configuration = new { } },
                },
                edges = new object[]
                {
                    new { id = "c0", sourceNodeId = "in", targetNodeId = "work", mappings = new { } },
                    new
                    {
                        id = "c1",
                        sourceNodeId = "work",
                        targetNodeId = "out",
                        mappings = new { Number = new { type = "literal", literalValue = 7 } },
                    },
                },
            },
            """[{"name":"Number","type":"Number"}]""");
        var script = factory.Services.GetRequiredService<IScriptHostServicesFactory>()
            .Create(TestAuthHandler.UserId, Guid.NewGuid(), NullLogger.Instance, CancellationToken.None);

        var outputs = await script.TriggerWorkflowAsync(workflowId);

        outputs.Should().ContainKey("Number").WhoseValue!.ToString().Should().Be("7");
        (await MachineRunsAsync(workflowId)).Should().Be(1);
    }

    private async Task<Guid> CreateAsync(object definition, string? outputs)
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new CreateWorkflowRequest(
            "front door",
            "front door",
            SeededWorkflow.WellFormed(JsonSerializer.Serialize(definition)),
            null,
            outputs,
            Mode: "Parallel",
            MaxConcurrentRuns: 5,
            MaxQueuedRuns: 0,
            OverflowBehavior: "Drop");
        var response = await client.PostAsJsonAsync("/api/workflows", request);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadCreatedWorkflowAsync())!.Id;
    }

    private async Task<long> MachineRunsAsync(Guid workflowId)
    {
        await using var connection = new NpgsqlConnection(factory.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM automation.machine_runs WHERE workflow_id = @workflow", connection);
        command.Parameters.AddWithValue("workflow", workflowId);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
