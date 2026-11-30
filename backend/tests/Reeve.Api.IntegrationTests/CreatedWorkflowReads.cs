using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.IntegrationTests;

internal static class CreatedWorkflowReads
{
    public static async Task<WorkflowResponse> ReadCreatedWorkflowAsync(this HttpContent content)
    {
        var created = (await content.ReadFromJsonAsync<CreateWorkflowResponse>())!;
        created.Outcome.Should().Be(WorkflowSaveOutcome.Published,
            "the fixture is meant to compile; diagnostics: {0}",
            string.Join("; ", created.Diagnostics.Select(d => $"{d.RuleId} at {d.NodeId}: {d.Message}")));
        return created.Workflow;
    }

    public static async Task<WorkflowResponse> ReadCreatedDraftAsync(this HttpContent content)
    {
        var created = (await content.ReadFromJsonAsync<CreateWorkflowResponse>())!;
        created.Outcome.Should().Be(WorkflowSaveOutcome.DraftDoesNotCompile);
        return created.Workflow;
    }
}
