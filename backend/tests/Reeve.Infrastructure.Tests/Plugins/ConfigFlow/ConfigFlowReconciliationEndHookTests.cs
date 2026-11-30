using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed class ConfigFlowReconciliationEndHookTests
{
    private static readonly Guid UserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private sealed class Harness
    {
        public Guid ActionInstanceId { get; } = Guid.NewGuid();
        public bool ActionFlows { get; init; }
        public List<string> Due { get; } = [];
        public List<string> Asked { get; } = [];
        public HashSet<string> Lost { get; } = [];
        public HashSet<string> Failing { get; } = [];
        public int RequestedLimit { get; private set; }
        public DateTimeOffset RequestedNow { get; private set; }
        public FakeTimeProvider Clock { get; } = new();
        public ConfigFlowOptions Options { get; } = new();
        public IAuditWriter Audit { get; } = Substitute.For<IAuditWriter>();
        public IConfigFlowStore Store { get; } = Substitute.For<IConfigFlowStore>();
        public Action<string>? OnAsked { get; set; }
        public IConnectionMultiplexer Redis { get; } = Substitute.For<IConnectionMultiplexer>();
        public ConfigFlowReconciliationJob Service { get; }

        public Harness()
        {
            var store = Store;
            store.GetFlowsPastDeadlineAsync(Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    RequestedNow = call.Arg<DateTimeOffset>();
                    RequestedLimit = call.ArgAt<int>(1);
                    return Task.FromResult<IReadOnlyList<string>>(Due.Take(RequestedLimit).ToList());
                });
            store.GetActiveFlowIdsForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>([]));

            var orchestrator = Substitute.For<IConfigFlowOrchestrator>();
            orchestrator.EndExpiredAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var flowId = call.Arg<string>();
                    Asked.Add(flowId);
                    OnAsked?.Invoke(flowId);
                    if (Failing.Contains(flowId)) throw new InvalidOperationException("redis down");
                    return Task.FromResult<ConfigFlowEndTarget?>(Lost.Contains(flowId)
                        ? null
                        : ActionFlows
                            ? new ConfigFlowEndTarget(flowId, UserId, "matter", true, ActionInstanceId, "commission")
                            : new ConfigFlowEndTarget(flowId, UserId, "matter", false, null, null));
                });
            var services = new ServiceCollection()
                .AddSingleton(orchestrator)
                .AddSingleton(Audit)
                .BuildServiceProvider();

            Redis.GetEndPoints(Arg.Any<bool>()).Returns([]);
            Service = new ConfigFlowReconciliationJob(store, Redis, Microsoft.Extensions.Options.Options.Create(Options),
                services.GetRequiredService<IServiceScopeFactory>(), Clock, NullLogger<ConfigFlowReconciliationJob>.Instance);
        }
    }

    [Fact]
    public async Task A_flow_past_its_deadline_is_ended_and_audited_once()
    {
        var harness = new Harness { Due = { "flow-1" } };

        await harness.Service.ReconcileAsync(CancellationToken.None);

        harness.Asked.Should().Equal("flow-1");
        harness.RequestedNow.Should().Be(harness.Clock.GetUtcNow());
        await harness.Audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.configflow.expired"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_action_flow_past_its_deadline_is_audited_in_the_action_flow_family_on_its_instance()
    {
        var harness = new Harness { Due = { "flow-1" }, ActionFlows = true };

        await harness.Service.ReconcileAsync(CancellationToken.None);

        await harness.Audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "pluginactionflow.expired" && entry.EntityType == "PluginInstance"
                && entry.EntityId == harness.ActionInstanceId),
            Arg.Any<CancellationToken>());
        await harness.Audit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.configflow.expired"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_flow_whose_end_another_party_decided_is_not_audited_as_expired()
    {
        var harness = new Harness { Due = { "flow-1" }, Lost = { "flow-1" } };

        await harness.Service.ReconcileAsync(CancellationToken.None);

        harness.Asked.Should().Equal("flow-1");
        await harness.Audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task A_flow_that_fails_to_end_does_not_stop_the_others_and_is_asked_again_on_the_next_pass()
    {
        var harness = new Harness { Due = { "flow-1", "flow-2" }, Failing = { "flow-1" } };

        await harness.Service.ReconcileAsync(CancellationToken.None);
        harness.Failing.Clear();
        await harness.Service.ReconcileAsync(CancellationToken.None);

        harness.Asked.Should().Equal("flow-1", "flow-2", "flow-1", "flow-2");
        await harness.Audit.Received(3).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.configflow.expired"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task One_pass_ends_no_more_than_the_batch_size()
    {
        var harness = new Harness();
        harness.Options.SweepBatchSize = 3;
        harness.Due.AddRange(Enumerable.Range(0, 10).Select(i => $"flow-{i}"));

        await harness.Service.ReconcileAsync(CancellationToken.None);

        harness.Asked.Should().HaveCount(3);
        harness.RequestedLimit.Should().Be(3);
    }

    [Fact]
    public async Task A_stop_between_flows_ends_no_further_flow()
    {
        var harness = new Harness { Due = { "flow-1", "flow-2", "flow-3" } };
        using var stop = new CancellationTokenSource();
        harness.OnAsked = flowId => { if (flowId == "flow-1") stop.Cancel(); };

        var pass = () => harness.Service.ReconcileAsync(stop.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
        harness.Asked.Should().Equal("flow-1");
    }

    [Fact]
    public async Task A_stop_between_users_reconciles_no_further_slot_set()
    {
        var harness = new Harness();
        using var stop = new CancellationTokenSource();
        var users = new[] { Guid.NewGuid(), Guid.NewGuid() };
        harness.Redis.GetEndPoints(Arg.Any<bool>()).Returns([new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 6379)]);
        var server = Substitute.For<IServer>();
        harness.Redis.GetServer(Arg.Any<System.Net.EndPoint>(), Arg.Any<object?>()).Returns(server);
        server.KeysAsync(Arg.Any<int>(), Arg.Any<RedisValue>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>())
            .Returns(_ => UserKeys(users));
        harness.Store.ReconcileUserFlowSlotsAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                stop.Cancel();
                return Task.FromResult(0);
            });

        var pass = () => harness.Service.ReconcileAsync(stop.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
        await harness.Store.ReceivedWithAnyArgs(1).ReconcileUserFlowSlotsAsync(default, default!, default);
    }

    private static async IAsyncEnumerable<RedisKey> UserKeys(Guid[] users)
    {
        foreach (var user in users)
            yield return $"configflow:user:{user:N}:slots";
        await Task.CompletedTask;
    }
}
