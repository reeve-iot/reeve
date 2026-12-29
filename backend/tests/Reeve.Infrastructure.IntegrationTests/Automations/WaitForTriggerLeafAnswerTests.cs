using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Reconciling;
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

    private sealed record Seeded(
        WorkflowBlockContext Context, Guid OwnTriggerId, Guid SecondOwnTriggerId, Guid ForeignTriggerId,
        ReeveDbContext Db, AutomationView View, CommandCounter Queries);

    private sealed class AutomationView : IConfigView<AutomationState>
    {
        public AutomationState? State { get; set; }

        public AutomationState? TryGet() => State;
    }

    private static async Task ProjectAsync(Seeded seeded)
    {
        var (automations, triggers) = await AutomationStateLoader.LoadAsync(seeded.Db, CancellationToken.None);
        seeded.View.State = AutomationState.Build(automations, triggers);
    }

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
        var queries = new CommandCounter();
        var view = new AutomationView();
        var services = new ServiceCollection()
            .AddSingleton<IConfigView<AutomationState>>(view)
            .AddScoped(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false, [queries]))
            .BuildServiceProvider();
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = owner,
            Logger = NullLogger.Instance,
            Services = services,
        };
        return new Seeded(context, own, secondOwn, foreign, db, view, queries);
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
    public async Task The_wait_times_out_exactly_the_timeout_after_one_reading_of_the_clock()
    {
        var seeded = await SeedAsync(nameof(The_wait_times_out_exactly_the_timeout_after_one_reading_of_the_clock));
        var time = new FakeTimeProvider(Now) { AutoAdvanceAmount = TimeSpan.FromSeconds(1) };

        var wait = await AnswerAsync(seeded, seeded.OwnTriggerId.ToString(), time);

        wait.Timeout.Should().Be(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task One_foreign_trigger_among_own_ones_refuses_the_whole_list()
    {
        var seeded = await SeedAsync(nameof(One_foreign_trigger_among_own_ones_refuses_the_whole_list));

        var act = () => new WaitForTriggerBlock(new FakeTimeProvider(Now)).ExecuteOrWaitAsync(
            Inputs($"{seeded.OwnTriggerId},{seeded.ForeignTriggerId}"), seeded.Context, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task An_unknown_trigger_id_is_refused()
    {
        var seeded = await SeedAsync(nameof(An_unknown_trigger_id_is_refused));

        var act = () => new WaitForTriggerBlock(new FakeTimeProvider(Now)).ExecuteOrWaitAsync(
            Inputs(Guid.NewGuid().ToString()), seeded.Context, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_trigger_of_another_owner_is_refused_on_the_machine_path_naming_it()
    {
        var seeded = await SeedAsync(nameof(A_trigger_of_another_owner_is_refused_on_the_machine_path_naming_it));

        var act = () => new WaitForTriggerBlock(new FakeTimeProvider(Now)).ExecuteOrWaitAsync(
            Inputs(seeded.ForeignTriggerId.ToString()), seeded.Context, CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>())
            .WithMessage($"Trigger '{seeded.ForeignTriggerId}' is not a trigger of this workflow owner's automations.");
    }

    [Fact]
    public async Task Triggers_the_projection_confirms_are_waited_on_without_a_query()
    {
        var seeded = await SeedAsync(nameof(Triggers_the_projection_confirms_are_waited_on_without_a_query));
        await ProjectAsync(seeded);

        var wait = await AnswerAsync(seeded, $"{seeded.OwnTriggerId},{seeded.SecondOwnTriggerId}", new FakeTimeProvider(Now));

        wait.Keys.Should().HaveCount(2);
        seeded.Queries.Total.Should().Be(0);
    }

    [Fact]
    public async Task A_trigger_the_projection_does_not_know_yet_is_accepted_from_its_row()
    {
        var seeded = await SeedAsync(nameof(A_trigger_the_projection_does_not_know_yet_is_accepted_from_its_row));
        seeded.View.State = AutomationState.Build([], []);

        var wait = await AnswerAsync(seeded, seeded.OwnTriggerId.ToString(), new FakeTimeProvider(Now));

        wait.Keys.Should().Equal(seeded.OwnTriggerId.ToString("D"));
        seeded.Queries.Total.Should().Be(1);
    }

    [Fact]
    public async Task A_trigger_the_projection_holds_for_another_owner_is_refused()
    {
        var seeded = await SeedAsync(nameof(A_trigger_the_projection_holds_for_another_owner_is_refused));
        await ProjectAsync(seeded);

        var act = () => new WaitForTriggerBlock(new FakeTimeProvider(Now)).ExecuteOrWaitAsync(
            Inputs(seeded.ForeignTriggerId.ToString()), seeded.Context, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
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
