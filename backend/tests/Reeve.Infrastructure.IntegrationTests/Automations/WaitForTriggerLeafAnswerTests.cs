#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WaitForTriggerLeafAnswerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    private sealed record Seeded(WorkflowBlockContext Context, Guid OwnTriggerId, Guid SecondOwnTriggerId, Guid ForeignTriggerId);

    private static async Task<Seeded> SeedAsync(string dbName)
    {
        var db = TestDbContextFactory.Create(dbName);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        await db.SeedUserAsync(owner);
        await db.SeedUserAsync(other);
        var own = await SeedTriggerAsync(db, owner);
        var secondOwn = await SeedTriggerAsync(db, owner);
        var foreign = await SeedTriggerAsync(db, other);
        var services = new ServiceCollection()
            .AddScoped(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false))
            .BuildServiceProvider();
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = owner,
            Logger = NullLogger.Instance,
            Services = services,
        };
        return new Seeded(context, own, secondOwn, foreign);
    }

    private static async Task<Guid> SeedTriggerAsync(ReeveDbContext db, Guid ownerId)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Trigger host", null, "{}", null, null, true, ownerId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        var triggerId = Guid.NewGuid();
        await db.SeedWaitableTriggerAsync(workflow.Id, ownerId, triggerId);
        return triggerId;
    }

    private static Dictionary<string, object?> Inputs(string triggerIds, long timeoutSeconds = 90) => new()
    {
        ["TriggerIds"] = triggerIds,
        ["TimeoutSeconds"] = timeoutSeconds,
    };

    private static async Task<WorkflowWaitTrigger> AnswerAsync(Seeded seeded, string triggerIds, FakeTimeProvider time)
    {
        var answer = await new WaitForTriggerBlock(time).ExecuteOrWaitAsync(Inputs(triggerIds), seeded.Context, CancellationToken.None);

        return answer.Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Which.Request
            .Should().BeOfType<WorkflowWaitTrigger>().Subject;
    }

    [Fact]
    public async Task The_answer_waits_on_every_trigger_id_in_the_form_a_fire_looks_up_and_never_on_a_check()
    {
        var seeded = await SeedAsync(nameof(The_answer_waits_on_every_trigger_id_in_the_form_a_fire_looks_up_and_never_on_a_check));
        var ids = $"{{{seeded.OwnTriggerId.ToString().ToUpperInvariant()}}}, {seeded.SecondOwnTriggerId:N}";

        var wait = await AnswerAsync(seeded, ids, new FakeTimeProvider(Now));

        wait.Keys.Should().Equal(seeded.OwnTriggerId.ToString("D"), seeded.SecondOwnTriggerId.ToString("D"));
        wait.Check.Should().BeNull();
        wait.HostJson.Should().BeNull();
    }

    [Fact]
    public async Task The_answer_times_out_after_exactly_the_timeout_seconds()
    {
        var seeded = await SeedAsync(nameof(The_answer_times_out_after_exactly_the_timeout_seconds));

        var wait = await AnswerAsync(seeded, seeded.OwnTriggerId.ToString(), new FakeTimeProvider(Now));

        wait.Timeout.Should().Be(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task Each_path_reads_the_clock_once_and_agrees_on_the_instant_the_wait_times_out()
    {
        var seeded = await SeedAsync(nameof(Each_path_reads_the_clock_once_and_agrees_on_the_instant_the_wait_times_out));
        var time = new FakeTimeProvider(Now) { AutoAdvanceAmount = TimeSpan.FromSeconds(1) };
        var wait = await AnswerAsync(seeded, seeded.OwnTriggerId.ToString(), time);

        var parked = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => new WaitForTriggerBlock(time).ExecuteAsync(Inputs(seeded.OwnTriggerId.ToString()), seeded.Context, CancellationToken.None));

        wait.Timeout.Should().Be(TimeSpan.FromSeconds(90));
        parked.SuspendResult.TimeoutAtUtc.Should().Be(Now.AddSeconds(1 + 90));
    }

    [Fact]
    public async Task A_trigger_of_another_owner_is_refused_on_the_machine_path_with_the_one_x_text()
    {
        var seeded = await SeedAsync(nameof(A_trigger_of_another_owner_is_refused_on_the_machine_path_with_the_one_x_text));

        var act = () => new WaitForTriggerBlock(new FakeTimeProvider(Now)).ExecuteOrWaitAsync(
            Inputs(seeded.ForeignTriggerId.ToString()), seeded.Context, CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>())
            .WithMessage($"Trigger '{seeded.ForeignTriggerId}' is not a trigger of this workflow owner's automations.");
    }

    [Fact]
    public async Task No_trigger_id_is_refused_on_the_machine_path()
    {
        var seeded = await SeedAsync(nameof(No_trigger_id_is_refused_on_the_machine_path));

        var act = () => new WaitForTriggerBlock(new FakeTimeProvider(Now)).ExecuteOrWaitAsync(
            Inputs(string.Empty), seeded.Context, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
