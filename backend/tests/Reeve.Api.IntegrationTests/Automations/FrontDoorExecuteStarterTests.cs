#pragma warning disable RWMACHINE001

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Api.Workflows;
using Reeve.Contracts;
using Reeve.Tests.Shared;
using ReeveWorkflow.AspNetCore;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class FrontDoorExecuteStarterTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly WebApplicationFactory<Program> replica;
    private readonly HttpClient client;

    public FrontDoorExecuteStarterTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        replica = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddScoped<IWorkflowExecuteStarter, FrontDoorExecuteStarter>()));
        client = replica.CreateClient();
    }

    public void Dispose()
    {
        client.Dispose();
        replica.Dispose();
    }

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
