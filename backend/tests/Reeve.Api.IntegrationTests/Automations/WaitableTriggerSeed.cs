using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Persistence;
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

    public static async Task<AutomationFireResult> FireAsync(
        IServiceProvider services, string triggerId, IReadOnlyDictionary<string, object?>? payload = null)
    {
        await using var scope = services.CreateAsyncScope();
        var id = Guid.Parse(triggerId);
        var trigger = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>()
            .AutomationTriggers.AsNoTracking().SingleAsync(row => row.Id == id);
        return await services.GetRequiredService<IAutomationFires>().FireAsync(
            new AutomationFire(
                trigger.AutomationId, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson, DateTimeOffset.UtcNow, payload, null, null),
            CancellationToken.None);
    }
}
