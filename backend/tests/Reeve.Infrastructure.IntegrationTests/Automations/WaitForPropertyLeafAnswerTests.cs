#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.IntegrationTests.Machine;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WaitForPropertyLeafAnswerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    private readonly IWorkflowBlockExpressions expressions = Substitute.For<IWorkflowBlockExpressions>();
    private readonly FakeTimeProvider time = new(Now);

    private sealed record Seeded(WorkflowBlockContext Context, Guid DeviceId);

    private Seeded Seed(string databaseName, bool stateIsOn, bool holds, bool memberOfTheHousehold = true)
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(databaseName, memberOfTheHousehold);
        var deviceId = ReeveMachinePostgresWorlds.SeedLight(databaseName, brightness: 50, isOn: stateIsOn);
        expressions.Evaluate("Predicate", Arg.Any<IReadOnlyDictionary<string, object?>>()).Returns(holds);
        var services = new ServiceCollection()
            .AddSingleton<ISystemClock>(new TestClock(Now))
            .AddScoped(_ => TestDbContextFactory.Create(databaseName, ensureFresh: false, ensureCreated: false))
            .AddScoped<IAuthorizationService>(provider =>
            {
                var db = provider.GetRequiredService<ReeveDbContext>();
                return new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), provider.GetRequiredService<ISystemClock>());
            })
            .BuildServiceProvider();
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = owner.UserId,
            Logger = NullLogger.Instance,
            Services = services,
            Expressions = expressions,
        };
        return new Seeded(context, deviceId);
    }

    private static Dictionary<string, object?> Inputs(Guid deviceId, long? timeoutSeconds = null)
    {
        var inputs = new Dictionary<string, object?> { ["Target"] = new PropertyRef(deviceId, "light.isOn") };
        if (timeoutSeconds is not null)
            inputs["TimeoutSeconds"] = timeoutSeconds;
        return inputs;
    }

    private async Task<WorkflowLeafAnswer> AnswerAsync(string databaseName, bool stateIsOn, bool holds, long? timeoutSeconds = null)
    {
        var seeded = Seed(databaseName, stateIsOn, holds);
        return await new WaitForPropertyBlock(time).ExecuteOrWaitAsync(
            Inputs(seeded.DeviceId, timeoutSeconds), seeded.Context, CancellationToken.None);
    }

    [Fact]
    public async Task A_state_that_already_satisfies_the_predicate_answers_done_with_the_outputs_the_one_x_path_returns()
    {
        var seeded = Seed(nameof(A_state_that_already_satisfies_the_predicate_answers_done_with_the_outputs_the_one_x_path_returns), stateIsOn: true, holds: true);
        var block = new WaitForPropertyBlock(time);

        var answer = await block.ExecuteOrWaitAsync(Inputs(seeded.DeviceId), seeded.Context, CancellationToken.None);
        var oneX = await block.ExecuteAsync(Inputs(seeded.DeviceId), seeded.Context, CancellationToken.None);

        answer.Should().BeOfType<WorkflowLeafAnswer.DoneAnswer>().Which.Outputs.Should().BeEquivalentTo(oneX);
        oneX["Outcome"].Should().Be("satisfied");
    }

    [Fact]
    public async Task A_state_that_does_not_satisfy_answers_a_trigger_wait_on_the_device_and_the_property_key()
    {
        var seeded = Seed(nameof(A_state_that_does_not_satisfy_answers_a_trigger_wait_on_the_device_and_the_property_key), stateIsOn: false, holds: false);

        var answer = await new WaitForPropertyBlock(time).ExecuteOrWaitAsync(Inputs(seeded.DeviceId), seeded.Context, CancellationToken.None);

        var wait = answer.Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Which.Request
            .Should().BeOfType<WorkflowWaitTrigger>().Subject;
        var device = seeded.DeviceId.ToString("D");
        wait.Keys.Should().Equal(device, $"{device}/light.isOn");
        wait.Check.Should().Be(new WorkflowWaitCheck("Predicate"));
    }

    [Fact]
    public async Task The_wait_carries_the_property_target_as_host_data()
    {
        var seeded = Seed(nameof(The_wait_carries_the_property_target_as_host_data), stateIsOn: false, holds: false);

        var answer = await new WaitForPropertyBlock(time).ExecuteOrWaitAsync(Inputs(seeded.DeviceId), seeded.Context, CancellationToken.None);

        var wait = answer.Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Which.Request;
        System.Text.Json.JsonDocument.Parse(wait.HostJson!).RootElement.EnumerateObject()
            .Select(member => (member.Name, member.Value.GetString()))
            .Should().Equal(("deviceId", seeded.DeviceId.ToString("D")), ("key", "light.isOn"));
    }

    [Theory]
    [InlineData(null, 300)]
    [InlineData(45L, 45)]
    public async Task The_wait_times_out_after_the_timeout_seconds_or_the_default(long? given, int expectedSeconds)
    {
        var answer = await AnswerAsync($"{nameof(The_wait_times_out_after_the_timeout_seconds_or_the_default)}{expectedSeconds}", stateIsOn: false, holds: false, given);

        answer.Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Which.Request
            .Should().BeOfType<WorkflowWaitTrigger>().Which.Timeout.Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public async Task Each_path_reads_the_clock_once_and_agrees_on_the_instant_the_wait_times_out()
    {
        var seeded = Seed(nameof(Each_path_reads_the_clock_once_and_agrees_on_the_instant_the_wait_times_out), stateIsOn: false, holds: false);
        var block = new WaitForPropertyBlock(time);
        time.AutoAdvanceAmount = TimeSpan.FromSeconds(1);

        var answer = await block.ExecuteOrWaitAsync(Inputs(seeded.DeviceId, 60), seeded.Context, CancellationToken.None);
        var parked = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => block.ExecuteAsync(Inputs(seeded.DeviceId, 60), seeded.Context, CancellationToken.None));

        var wait = answer.Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Which.Request.Should().BeOfType<WorkflowWaitTrigger>().Subject;
        wait.Timeout.Should().Be(TimeSpan.FromSeconds(60));
        parked.SuspendResult.TimeoutAtUtc.Should().Be(Now.AddSeconds(1 + 60));
    }

    [Fact]
    public async Task A_device_the_owner_may_not_view_is_refused_on_the_machine_path_without_a_wait()
    {
        var seeded = Seed(nameof(A_device_the_owner_may_not_view_is_refused_on_the_machine_path_without_a_wait), stateIsOn: false, holds: false, memberOfTheHousehold: false);

        var act = () => new WaitForPropertyBlock(time).ExecuteOrWaitAsync(Inputs(seeded.DeviceId), seeded.Context, CancellationToken.None);

        await act.Should().ThrowAsync<DeviceTargetException>();
    }
}
