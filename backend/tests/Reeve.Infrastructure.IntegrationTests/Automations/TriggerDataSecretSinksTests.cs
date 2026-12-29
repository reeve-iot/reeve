using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.IntegrationTests.Automations.Fires;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class TriggerDataSecretSinksTests
{
    private static readonly string[] Secrets = ["TOP-SECRET", "NESTED-SECRET", "DEEP-SECRET", "ARRAY-SECRET"];

    private static Dictionary<string, object?> FirePayload() => new()
    {
        ["token"] = "TOP-SECRET",
        ["auth"] = new Dictionary<string, object?> { ["user"] = "bob", ["password"] = "NESTED-SECRET" },
        ["outer"] = new Dictionary<string, object?>
        {
            ["middle"] = new Dictionary<string, object?>
            {
                ["inner"] = new Dictionary<string, object?> { ["X-Api-Key"] = "DEEP-SECRET", ["label"] = "kept" }
            }
        },
        ["list"] = new object[] { new Dictionary<string, object?> { ["apiKey"] = "ARRAY-SECRET", ["n"] = 1 } },
    };

    [Fact]
    public async Task No_secret_in_a_trigger_payload_reaches_the_runs_a_fire_wakes()
    {
        var dbName = nameof(No_secret_in_a_trigger_payload_reaches_the_runs_a_fire_wakes);
        var db = TestDbContextFactory.Create(dbName);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "TriggerDataSecrets", null, SeededWorkflow.StartOnly, null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        var triggerId = Guid.NewGuid();
        await db.SeedWaitableTriggerAsync(workflow.Id, userId, triggerId);
        var trigger = await db.AutomationTriggers.AsNoTracking().SingleAsync(row => row.Id == triggerId);
        await using var services = FiresForTests.Services(db.Database.GetConnectionString()!);
        var starts = Substitute.For<IAutomationRunStarts>();
        starts.StartAsync(Arg.Any<AutomationRunStart>(), Arg.Any<CancellationToken>()).Returns(AutomationFireResult.Started);
        var waker = new RecordingWaker();
        using var fires = FiresForTests.Over(services.GetRequiredService<IServiceScopeFactory>(), starts, waker);

        await fires.FireAsync(
            new AutomationFire(
                trigger.AutomationId, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson, DateTimeOffset.UtcNow,
                FirePayload(), null, null),
            CancellationToken.None);

        var delivered = waker.Delivered.Should().ContainSingle().Which;
        delivered.Should().Contain("bob", "the payload reached the wake, so what it lacks is the masking's doing");
        foreach (var secret in Secrets)
            delivered.Should().NotContain(secret, "everything a run shows is read from what the wake delivered");
    }

    private sealed class RecordingWaker : IWorkflowRunWaker
    {
        public List<string> Delivered { get; } = [];

        public Task<IReadOnlyList<Guid>> FireAsync(
            Guid triggerId,
            Func<IReadOnlyDictionary<string, object?>?> payload,
            Func<CancellationToken, Task<bool>> shouldWake,
            CancellationToken cancellationToken)
        {
            Delivered.Add(JsonSerializer.Serialize(payload()));
            return Task.FromResult<IReadOnlyList<Guid>>([]);
        }

        public Task<int> ReportAsync(
            Guid deviceId,
            IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
            IReadOnlyList<WaitingRun> waitingRuns,
            IWorkflowOwnerDeviceView ownerDeviceView,
            CancellationToken cancellationToken) =>
            Task.FromResult(0);
    }
}
