using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DistributedExecutionPgConcurrencyTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public DistributedExecutionPgConcurrencyTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    private async Task<WorkflowResponse> CreateAndSeedWorkflowAsync(string name)
    {
        await factory.SeedHouseholdMemberAsync();
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
                new { id = "delay", blockTypeId = "WaitForDuration", configuration = new { DurationMs = 100 } }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "delay", mappings = Array.Empty<object>() }
            }
        });
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest(name, null, SeededWorkflow.WellFormed(definition), null, null));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = (await response.Content.ReadCreatedWorkflowAsync())!;
        created.CurrentVersionId.Should().NotBeNull("the fixture must compile, or the workflow is a draft that never runs");
        return created;
    }

    [Fact]
    public async Task TransitionAsync_under_100_concurrent_writers_exactly_one_wins()
    {
        var workflow = await CreateAndSeedWorkflowAsync("CAS Contention");

        var stateStore = factory.Services.GetRequiredService<IWorkflowExecutionStateStore>();

        var executionId = await stateStore.BeginAsync(
            workflow.Id, workflowVersion: 1, variablesJson: "{}",
            triggerSource: "cas-contention-test", ownedByReplicaId: "seeder");

        var before = (await stateStore.GetByIdAsync(executionId))!;
        before.Status.Should().Be(WorkflowExecutionStateStatus.Running);
        var initialVersion = before.Version;

        const int concurrency = 100;
        using var releaseGate = new SemaphoreSlim(0, concurrency);
        var winners = 0;
        var losers = 0;
        var unexpectedExceptions = new ConcurrentBag<Exception>();

        var tasks = Enumerable.Range(0, concurrency).Select(async i =>
        {
            await releaseGate.WaitAsync();
            try
            {
                await stateStore.TransitionAsync(new TransitionRequest
                {
                    ExecutionId = executionId,
                    FromStatus = WorkflowExecutionStateStatus.Running,
                    ToStatus = WorkflowExecutionStateStatus.Sleeping,
                    CurrentBlockPath = $"contender-{i}",
                    VariablesJson = "{}",
                    WaitUntilUtc = DateTimeOffset.UtcNow.AddMinutes(1),
                    OwnedByReplicaId = $"replica-{i}"
                });
                Interlocked.Increment(ref winners);
            }
            catch (StateMismatchException)
            {
                Interlocked.Increment(ref losers);
            }
            catch (Exception ex)
            {
                unexpectedExceptions.Add(ex);
            }
        }).ToArray();

        releaseGate.Release(concurrency);
        await Task.WhenAll(tasks);

        unexpectedExceptions.Should().BeEmpty(because: "only StateMismatchException is acceptable; any other exception indicates a CAS bug");
        winners.Should().Be(1, because: "exactly one CAS must win against 100 concurrent transitions");
        losers.Should().Be(concurrency - 1);

        var after = (await stateStore.GetByIdAsync(executionId))!;
        after.Status.Should().Be(WorkflowExecutionStateStatus.Sleeping);
        after.Version.Should().Be(initialVersion + 1,
            because: "exactly one CAS must have run; the row must be at version+1, not version+N");
    }
}
