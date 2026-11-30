using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Repairs;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.Repairs;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("RedisIntegration")]
public sealed class FlowAdoptionTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private IConnectionMultiplexer redis = null!;
    private RedisConfigFlowStore configFlows = null!;
    private RedisRepairFlowSessionStore repairFlows = null!;

    public async ValueTask InitializeAsync()
    {
        redis = await redisFixture.ConnectAsync();
        configFlows = new RedisConfigFlowStore(
            redis, Options.Create(new ConfigFlowOptions()), new SystemClock(),
            NullLogger<RedisConfigFlowStore>.Instance);
        repairFlows = new RedisRepairFlowSessionStore(redis, NullLogger<RedisRepairFlowSessionStore>.Instance);
    }

    public ValueTask DisposeAsync()
    {
        redis.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Of_several_processes_adopting_a_flow_from_one_owner_exactly_one_becomes_its_owner()
    {
        var gone = Process("gone");
        var flow = await SaveConfigFlowAsync(gone);
        var contenders = Enumerable.Range(0, 8).Select(i => Process($"peer-{i}")).ToList();

        var changes = await Task.WhenAll(contenders.Select(c => configFlows.ChangeOwnerAsync(flow.FlowId, gone, c, default)));

        changes.Count(c => c == FlowOwnerChange.Changed).Should().Be(1);
        changes.Where(c => c != FlowOwnerChange.Changed).Should().NotBeEmpty().And.OnlyContain(c => c == FlowOwnerChange.OwnedByAnother);
        var winner = contenders[Array.IndexOf(changes, FlowOwnerChange.Changed)];
        (await configFlows.GetAsync(flow.FlowId, default))!.Owner.Should().Be(winner);
    }

    [Fact]
    public async Task Adopting_a_flow_keeps_everything_else_about_it_including_how_long_it_is_kept()
    {
        var gone = Process("gone");
        var flow = await SaveConfigFlowAsync(gone);
        await redis.GetDatabase().KeyExpireAsync(RedisConfigFlowStore.FlowKey(flow.FlowId), TimeSpan.FromDays(7));
        var adopter = Process("adopter");

        (await configFlows.ChangeOwnerAsync(flow.FlowId, gone, adopter, default)).Should().Be(FlowOwnerChange.Changed);

        var adopted = await configFlows.GetAsync(flow.FlowId, default);
        adopted!.Owner.Should().Be(adopter);
        adopted.CurrentStepId.Should().Be(flow.CurrentStepId);
        (await redis.GetDatabase().KeyTimeToLiveAsync(RedisConfigFlowStore.FlowKey(flow.FlowId)))
            .Should().BeGreaterThan(TimeSpan.FromDays(6), "a flow adopted after its owner stopped must not expire sooner");
    }

    [Fact]
    public async Task A_flow_removed_before_it_is_adopted_stays_removed()
    {
        var gone = Process("gone");
        var flow = await SaveConfigFlowAsync(gone);
        await configFlows.DeleteAsync(flow.FlowId, default);

        (await configFlows.ChangeOwnerAsync(flow.FlowId, gone, Process("adopter"), default)).Should().Be(FlowOwnerChange.Gone);

        (await configFlows.GetAsync(flow.FlowId, default)).Should().BeNull("an aborted flow must not come back");
    }

    [Fact]
    public async Task A_flow_whose_owner_changed_since_it_was_read_is_left_to_its_new_owner()
    {
        var gone = Process("gone");
        var newOwner = Process("new-owner");
        var flow = await SaveConfigFlowAsync(gone);
        await configFlows.ChangeOwnerAsync(flow.FlowId, gone, newOwner, default);

        (await configFlows.ChangeOwnerAsync(flow.FlowId, gone, Process("late"), default))
            .Should().Be(FlowOwnerChange.OwnedByAnother);

        (await configFlows.GetAsync(flow.FlowId, default))!.Owner.Should().Be(newOwner);
    }

    [Fact]
    public async Task A_repair_flow_is_adopted_by_exactly_one_process_and_not_after_it_is_removed()
    {
        var gone = Process("gone");
        var session = NewRepairSession(gone);
        await repairFlows.CreateAsync(session, default);
        var contenders = Enumerable.Range(0, 8).Select(i => Process($"peer-{i}")).ToList();

        var changes = await Task.WhenAll(contenders.Select(c => repairFlows.ChangeOwnerAsync(session.FlowId, gone, c, default)));
        await repairFlows.RemoveAsync(session.FlowId, default);

        changes.Count(c => c == FlowOwnerChange.Changed).Should().Be(1);
        (await repairFlows.ChangeOwnerAsync(session.FlowId, null, Process("later"), default)).Should().Be(FlowOwnerChange.Gone);
        (await repairFlows.GetAsync(session.FlowId, default)).Should().BeNull();
    }

    [Fact]
    public async Task A_save_racing_the_removal_of_its_flow_never_brings_it_back()
    {
        var multiplexers = new List<IConnectionMultiplexer>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                multiplexers.Add(await redisFixture.ConnectAsync());
            }

            for (var round = 0; round < 50; round++)
            {
                var owner = Process("owner");
                var flow = await SaveConfigFlowAsync(owner);
                var read = (await configFlows.GetAsync(flow.FlowId, default))!;

                var saves = multiplexers.Select((m, i) => Task.Run(async () =>
                {
                    var store = new RedisConfigFlowStore(
                        m, Options.Create(new ConfigFlowOptions()), new SystemClock(),
                        NullLogger<RedisConfigFlowStore>.Instance);
                    try
                    {
                        await store.SaveStepAsync(read with { CurrentStepId = $"save-{i}" }, owner, default);
                    }
                    catch (ConfigFlowNotFoundException)
                    {
                    }
                }));
                var removal = Task.Run(() => configFlows.DeleteAsync(flow.FlowId, default));

                await Task.WhenAll(saves.Append(removal));

                (await configFlows.GetAsync(flow.FlowId, default)).Should().BeNull(
                    $"round {round}: a save must never recreate a removed flow");
            }
        }
        finally
        {
            foreach (var multiplexer in multiplexers)
            {
                multiplexer.Dispose();
            }
        }
    }

    [Fact]
    public async Task A_stale_owners_repair_step_write_is_refused_after_a_peer_adopted_the_session()
    {
        var stale = Process("stale");
        var adopter = Process("adopter");
        var session = NewRepairSession(stale);
        await repairFlows.CreateAsync(session, default);
        var readBeforeAdoption = await repairFlows.GetAsync(session.FlowId, default);
        await repairFlows.ChangeOwnerAsync(session.FlowId, stale, adopter, default);
        var before = await redis.GetDatabase().StringGetAsync(RedisRepairFlowSessionStore.SessionKey(session.FlowId));

        var write = () => repairFlows.SetAsync(readBeforeAdoption! with { CurrentStepId = "done" }, stale, default);

        await write.Should().ThrowAsync<FlowOwnerLostException>();
        (await redis.GetDatabase().StringGetAsync(RedisRepairFlowSessionStore.SessionKey(session.FlowId)))
            .Should().Be(before, "a refused write changes nothing in Redis");
        var saved = await repairFlows.GetAsync(session.FlowId, default);
        saved!.Owner.Should().Be(adopter);
        saved.CurrentStepId.Should().Be(session.CurrentStepId);
    }

    [Fact]
    public async Task The_owners_repair_step_write_lands_and_slides_the_session()
    {
        var owner = Process("owner");
        var session = NewRepairSession(owner);
        await repairFlows.CreateAsync(session, default);

        await repairFlows.SetAsync(session with { CurrentStepId = "done" }, owner, default);

        var saved = await repairFlows.GetAsync(session.FlowId, default);
        saved!.Owner.Should().Be(owner);
        saved.CurrentStepId.Should().Be("done");
    }

    [Fact]
    public async Task A_repair_step_write_for_a_session_with_no_recorded_owner_is_refused()
    {
        var session = NewRepairSession(Process("owner")) with { Owner = null };
        await repairFlows.CreateAsync(session, default);

        var write = () => repairFlows.SetAsync(session with { CurrentStepId = "done" }, Process("late"), default);

        await write.Should().ThrowAsync<FlowOwnerLostException>("a flow nobody owns is adopted before it runs a step");
        (await repairFlows.GetAsync(session.FlowId, default))!.CurrentStepId.Should().Be(session.CurrentStepId);
    }

    [Fact]
    public async Task A_stale_owners_config_step_write_is_refused_after_a_peer_adopted_the_flow()
    {
        var stale = Process("stale");
        var adopter = Process("adopter");
        var flow = await SaveConfigFlowAsync(stale);
        var readBeforeAdoption = (await configFlows.GetAsync(flow.FlowId, default))!;
        await configFlows.ChangeOwnerAsync(flow.FlowId, stale, adopter, default);
        var db = redis.GetDatabase();
        var before = await db.StringGetAsync(RedisConfigFlowStore.FlowKey(flow.FlowId));
        var deadlineBefore = await configFlows.GetDeadlineAsync(flow.FlowId, default);

        var write = () => configFlows.SaveStepAsync(readBeforeAdoption with { CurrentStepId = "next" }, stale, default);

        await write.Should().ThrowAsync<FlowOwnerLostException>();
        (await db.StringGetAsync(RedisConfigFlowStore.FlowKey(flow.FlowId))).Should().Be(before, "a refused write changes nothing in Redis");
        (await configFlows.GetDeadlineAsync(flow.FlowId, default)).Should().Be(deadlineBefore, "a refused write does not slide the flow's deadline");
        var saved = await configFlows.GetAsync(flow.FlowId, default);
        saved!.Owner.Should().Be(adopter);
        saved.CurrentStepId.Should().Be(flow.CurrentStepId);
    }

    [Fact]
    public async Task The_owners_config_step_write_lands_and_keeps_the_flow_alive()
    {
        var owner = Process("owner");
        var flow = await SaveConfigFlowAsync(owner);

        await configFlows.SaveStepAsync(flow with { CurrentStepId = "next" }, owner, default);

        var saved = await configFlows.GetAsync(flow.FlowId, default);
        saved!.Owner.Should().Be(owner);
        saved.CurrentStepId.Should().Be("next");
        (await redis.GetDatabase().KeyTimeToLiveAsync(RedisConfigFlowStore.FlowKey(flow.FlowId)))
            .Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_config_step_write_for_a_flow_with_no_recorded_owner_is_refused()
    {
        var flow = await SaveConfigFlowAsync(owner: null);

        var write = () => configFlows.SaveStepAsync(flow with { CurrentStepId = "next" }, Process("late"), default);

        await write.Should().ThrowAsync<FlowOwnerLostException>("a flow nobody owns is adopted before it runs a step");
        (await configFlows.GetAsync(flow.FlowId, default))!.CurrentStepId.Should().Be(flow.CurrentStepId);
    }

    [Fact]
    public async Task A_config_step_write_for_a_removed_flow_says_it_is_gone_and_brings_nothing_back()
    {
        var owner = Process("owner");
        var flow = await SaveConfigFlowAsync(owner);
        await configFlows.DeleteAsync(flow.FlowId, default);

        var write = () => configFlows.SaveStepAsync(flow with { CurrentStepId = "next" }, owner, default);

        await write.Should().ThrowAsync<ConfigFlowNotFoundException>();
        (await configFlows.GetAsync(flow.FlowId, default)).Should().BeNull();
    }

    [Fact]
    public async Task A_stale_step_write_racing_an_adoption_never_undoes_it_or_lands_after_it()
    {
        for (var round = 0; round < 50; round++)
        {
            var stale = Process("stale");
            var adopter = Process("adopter");
            var flow = await SaveConfigFlowAsync(stale);

            var step = Task.Run(async () =>
            {
                try
                {
                    await configFlows.SaveStepAsync(flow with { CurrentStepId = "next" }, stale, default);
                    return true;
                }
                catch (FlowOwnerLostException)
                {
                    return false;
                }
            });
            var adoption = Task.Run(() => configFlows.ChangeOwnerAsync(flow.FlowId, stale, adopter, default));
            await Task.WhenAll(step, adoption);

            (await adoption).Should().Be(FlowOwnerChange.Changed, $"round {round}: a step write cannot take the flow from the adopter");
            var saved = (await configFlows.GetAsync(flow.FlowId, default))!;
            saved.Owner.Should().Be(adopter, $"round {round}");
            saved.CurrentStepId.Should().Be(await step ? "next" : flow.CurrentStepId, $"round {round}: a refused step leaves the adopted flow as it was");
        }
    }

    [Fact]
    public async Task The_store_deletes_a_flow_whoever_owns_it()
    {
        var flow = await SaveConfigFlowAsync(Process("owner"));
        var session = NewRepairSession(Process("owner"));
        await repairFlows.CreateAsync(session, default);

        await configFlows.DeleteAsync(flow.FlowId, default);
        await repairFlows.RemoveAsync(session.FlowId, default);

        (await configFlows.GetAsync(flow.FlowId, default)).Should().BeNull();
        (await repairFlows.GetAsync(session.FlowId, default)).Should().BeNull();
    }

    [Fact]
    public async Task A_stale_owners_end_claim_is_refused_after_a_peer_adopted_the_flow()
    {
        var stale = Process("stale");
        var adopter = Process("adopter");
        var flow = await SaveConfigFlowAsync(stale);
        await configFlows.ChangeOwnerAsync(flow.FlowId, stale, adopter, default);
        var db = redis.GetDatabase();
        var before = await db.StringGetAsync(RedisConfigFlowStore.FlowKey(flow.FlowId));

        var claim = () => ClaimEndAsync(flow.FlowId, stale);

        await claim.Should().ThrowAsync<FlowOwnerLostException>();
        (await db.KeyExistsAsync(EndClaimKey(flow.FlowId))).Should().BeFalse("a refused claim decides nothing");
        (await db.StringGetAsync(RedisConfigFlowStore.FlowKey(flow.FlowId))).Should().Be(before);
    }

    [Fact]
    public async Task The_owners_end_claim_is_won_once_and_every_later_claim_is_lost()
    {
        var owner = Process("owner");
        var flow = await SaveConfigFlowAsync(owner);

        var first = await ClaimEndAsync(flow.FlowId, owner);
        var second = await ClaimEndAsync(flow.FlowId, owner);

        first.Should().BeTrue();
        second.Should().BeFalse("another end decided first");
        (await redis.GetDatabase().KeyTimeToLiveAsync(EndClaimKey(flow.FlowId))).Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task An_end_claim_for_a_flow_with_no_recorded_owner_is_refused()
    {
        var flow = await SaveConfigFlowAsync(owner: null);

        var claim = () => ClaimEndAsync(flow.FlowId, Process("late"));

        await claim.Should().ThrowAsync<FlowOwnerLostException>();
        (await redis.GetDatabase().KeyExistsAsync(EndClaimKey(flow.FlowId))).Should().BeFalse();
    }

    [Fact]
    public async Task An_end_claim_for_a_removed_flow_is_lost_and_claims_nothing()
    {
        var owner = Process("owner");
        var flow = await SaveConfigFlowAsync(owner);
        await configFlows.DeleteAsync(flow.FlowId, default);

        (await ClaimEndAsync(flow.FlowId, owner)).Should().BeFalse();

        (await redis.GetDatabase().KeyExistsAsync(EndClaimKey(flow.FlowId))).Should().BeFalse();
    }

    [Fact]
    public async Task A_stale_owners_repair_removal_is_refused_after_a_peer_adopted_the_session()
    {
        var stale = Process("stale");
        var adopter = Process("adopter");
        var session = NewRepairSession(stale);
        await repairFlows.CreateAsync(session, default);
        await repairFlows.ChangeOwnerAsync(session.FlowId, stale, adopter, default);

        var remove = () => repairFlows.RemoveAsOwnerAsync(session.FlowId, stale, default);

        await remove.Should().ThrowAsync<FlowOwnerLostException>();
        (await repairFlows.GetAsync(session.FlowId, default))!.Owner.Should().Be(adopter);
    }

    [Fact]
    public async Task The_owners_repair_removal_ends_the_session_and_repeating_it_changes_nothing()
    {
        var owner = Process("owner");
        var session = NewRepairSession(owner);
        await repairFlows.CreateAsync(session, default);

        await repairFlows.RemoveAsOwnerAsync(session.FlowId, owner, default);
        await repairFlows.RemoveAsOwnerAsync(session.FlowId, owner, default);

        (await repairFlows.GetAsync(session.FlowId, default)).Should().BeNull();
    }

    [Fact]
    public async Task A_repair_removal_for_a_session_with_no_recorded_owner_is_refused()
    {
        var session = NewRepairSession(Process("owner")) with { Owner = null };
        await repairFlows.CreateAsync(session, default);

        var remove = () => repairFlows.RemoveAsOwnerAsync(session.FlowId, Process("late"), default);

        await remove.Should().ThrowAsync<FlowOwnerLostException>();
        (await repairFlows.GetAsync(session.FlowId, default)).Should().NotBeNull();
    }

    [Fact]
    public async Task An_adoption_between_a_stale_step_writes_read_and_its_commit_refuses_the_write()
    {
        var stale = Process("stale");
        var adopter = Process("adopter");
        var flow = await SaveConfigFlowAsync(stale);
        var adopted = false;

        var write = await FlowAdoption.UpdateAsOwnerAsync(
            redis.GetDatabase(),
            RedisConfigFlowStore.FlowKey(flow.FlowId),
            flow with { CurrentStepId = "next" },
            TimeSpan.FromMinutes(30),
            raw =>
            {
                if (!adopted)
                {
                    adopted = true;
                    configFlows.ChangeOwnerAsync(flow.FlowId, stale, adopter, default).GetAwaiter().GetResult()
                        .Should().Be(FlowOwnerChange.Changed);
                }

                return JsonSerializer.Deserialize<ConfigFlowState>(raw, Web);
            },
            s => s.Owner,
            (s, o) => JsonSerializer.Serialize(s with { Owner = o }, Web),
            stale);

        write.Outcome.Should().Be(FlowWrite.NotOwner);
        write.Stored.Should().Be(adopter);
        var saved = (await configFlows.GetAsync(flow.FlowId, default))!;
        saved.Owner.Should().Be(adopter);
        saved.CurrentStepId.Should().Be(flow.CurrentStepId);
    }

    [Fact]
    public async Task An_adoption_between_a_stale_end_claims_read_and_its_commit_refuses_the_claim()
    {
        var stale = Process("stale");
        var adopter = Process("adopter");
        var flow = await SaveConfigFlowAsync(stale);
        var adopted = false;

        var claim = await FlowAdoption.ClaimEndAsOwnerAsync(
            redis.GetDatabase(),
            RedisConfigFlowStore.FlowKey(flow.FlowId),
            EndClaimKey(flow.FlowId),
            stale.ReplicaId,
            TimeSpan.FromMinutes(5),
            raw =>
            {
                if (!adopted)
                {
                    adopted = true;
                    configFlows.ChangeOwnerAsync(flow.FlowId, stale, adopter, default).GetAwaiter().GetResult()
                        .Should().Be(FlowOwnerChange.Changed);
                }

                return JsonSerializer.Deserialize<ConfigFlowState>(raw, Web);
            },
            s => s.Owner,
            stale);

        claim.Outcome.Should().Be(FlowWrite.NotOwner);
        (await redis.GetDatabase().KeyExistsAsync(EndClaimKey(flow.FlowId))).Should().BeFalse("the adopter's flow is not claimed ended");
        (await configFlows.GetAsync(flow.FlowId, default))!.Owner.Should().Be(adopter);
    }

    [Fact]
    public async Task An_adoption_between_a_stale_repair_removals_read_and_its_commit_refuses_the_removal()
    {
        var stale = Process("stale");
        var adopter = Process("adopter");
        var session = NewRepairSession(stale);
        await repairFlows.CreateAsync(session, default);
        var adopted = false;

        var removal = await FlowAdoption.RemoveAsOwnerAsync(
            redis.GetDatabase(),
            RedisRepairFlowSessionStore.SessionKey(session.FlowId),
            raw =>
            {
                if (!adopted)
                {
                    adopted = true;
                    repairFlows.ChangeOwnerAsync(session.FlowId, stale, adopter, default).GetAwaiter().GetResult()
                        .Should().Be(FlowOwnerChange.Changed);
                }

                return JsonSerializer.Deserialize<RepairFlowSession>(raw, Web);
            },
            s => s.Owner,
            stale);

        removal.Outcome.Should().Be(FlowWrite.NotOwner);
        (await repairFlows.GetAsync(session.FlowId, default))!.Owner.Should().Be(adopter);
    }

    [Fact]
    public async Task A_refused_step_write_logs_the_flow_the_recorded_owner_and_this_process()
    {
        var stale = Process("stale");
        var adopter = Process("adopter");
        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger<RedisConfigFlowStore>>();
        logger.IsEnabled(Arg.Any<Microsoft.Extensions.Logging.LogLevel>()).Returns(true);
        var store = new RedisConfigFlowStore(redis, Options.Create(new ConfigFlowOptions()), new SystemClock(), logger);
        var flow = await SaveConfigFlowAsync(stale);
        await store.ChangeOwnerAsync(flow.FlowId, stale, adopter, default);

        var write = () => store.SaveStepAsync(flow with { CurrentStepId = "next" }, stale, default);

        await write.Should().ThrowAsync<FlowOwnerLostException>();
        var warning = logger.ReceivedCalls().Single(call => call.GetMethodInfo().Name == nameof(Microsoft.Extensions.Logging.ILogger.Log)
            && (Microsoft.Extensions.Logging.LogLevel)call.GetArguments()[0]! == Microsoft.Extensions.Logging.LogLevel.Warning);
        var text = warning.GetArguments()[2]!.ToString()!;
        text.Should().Contain(flow.FlowId).And.Contain("adopter").And.Contain("stale");
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static string EndClaimKey(string flowId) => $"configflow:tombstone:{flowId}";

    private Task<bool> ClaimEndAsync(string flowId, ReplicaProcess owner) =>
        configFlows.ClaimEndAsOwnerAsync(flowId, owner, EndClaimKey(flowId), owner.ReplicaId, TimeSpan.FromMinutes(5), default);

    private static RepairFlowSession NewRepairSession(ReplicaProcess owner) => new()
    {
        FlowId = Guid.NewGuid().ToString("N"),
        UserId = Guid.NewGuid(),
        IssueId = Guid.NewGuid(),
        PluginInstanceId = Guid.NewGuid(),
        PluginTypeId = "test",
        RepairFlowId = "rejoin",
        CurrentStepId = "confirm",
        PriorStepAnswers = new Dictionary<string, Dictionary<string, object?>>(),
        LastTouchedAtUtc = DateTimeOffset.UtcNow,
        Owner = owner,
    };

    private async Task<ConfigFlowState> SaveConfigFlowAsync(ReplicaProcess? owner)
    {
        var state = new ConfigFlowState
        {
            FlowId = Guid.NewGuid().ToString("N"),
            PluginTypeId = "test",
            CurrentStepId = "commission",
            UserId = Guid.NewGuid(),
            CreatedAtUtc = DateTimeOffset.UtcNow,
            StepAnswers = new Dictionary<string, Dictionary<string, object?>>(),
            Owner = owner,
        };
        await configFlows.CreateAsync(state, default);
        return state;
    }

    private static ReplicaProcess Process(string replicaId) => new(replicaId, Guid.NewGuid());
}
