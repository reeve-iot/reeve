using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.Automations;

internal static class WaitableTriggerSeed
{
    public static async Task<string> CreateAsync(HttpClient client)
    {
        var hostWorkflow = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("Trigger host", null, SeededWorkflow.StartOnly, null, null));
        hostWorkflow.StatusCode.Should().Be(HttpStatusCode.Created);
        var workflow = await hostWorkflow.Content.ReadCreatedWorkflowAsync();

        var automation = await client.PostAsJsonAsync("api/automations",
            new CreateAutomationRequest("Trigger host", null, workflow!.Id, null,
                [new CreateAutomationTriggerRequest("Cron", "{\"cronExpression\":\"0 0 1 1 *\"}")]));
        automation.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await automation.Content.ReadFromJsonAsync<AutomationResponse>();
        return created!.Triggers.Single().Id.ToString("D");
    }
}
