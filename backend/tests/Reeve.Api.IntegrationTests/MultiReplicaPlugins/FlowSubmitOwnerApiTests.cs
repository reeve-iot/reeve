using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.MultiReplicaPlugins;

[Collection("IntegrationTests")]
public sealed class FlowSubmitOwnerApiTests : IAsyncLifetime
{
    private const string PluginTypeId = "stateful-polling";
    private const string RepairFlowId = "rejoin";
    private const int PollsBeforeFinish = 4;

    private readonly MultiReplicaTotpTestFixture fixture = new();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly WorkLog log = new();
    private TotpReplicaApiFactory a = null!;
    private TotpReplicaApiFactory b = null!;

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();
        a = CreateReplica("a");
        b = CreateReplica("b");
        _ = a.Services;
        _ = b.Services;

        var (adminId, _) = await a.SeedTestUserWithPasswordAsync(
            $"flow-owner-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, "FlowOwnerAdmin!123");
        TestAuthHandler.UserId = adminId;
    }

    public async ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        try { await a.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        try { await b.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        await fixture.DisposeAsync();
    }

    [Fact]
    public async Task Polls_alternating_between_replicas_run_the_plugins_work_once_on_the_replica_that_started_it()
    {
        var flowId = await StartConfigFlowAsync(a);

        var replicas = new[] { b, a };
        ConfigFlowSubmitResponse? last = null;
        for (var i = 0; i < PollsBeforeFinish + 2 && last?.Done != true; i++)
            last = await SubmitConfigFlowAsync(replicas[i % 2], flowId);

        last!.Done.Should().BeTrue("the flow must finish once the plugin's work does");
        log.Starts(flowId).Should().Equal(["a"], "a poll served by the peer must not start the work a second time");
        log.Submits(flowId).Should().NotBeEmpty().And.OnlyContain(replica => replica == "a",
            "every submit, whichever replica received it, must run on the replica holding the work");
    }

    [Fact]
    public async Task A_flow_whose_replica_stopped_continues_on_the_replica_that_serves_its_next_submit()
    {
        var flowId = await StartConfigFlowAsync(a);
        (await SubmitConfigFlowAsync(a, flowId)).Poll.Should().BeTrue();

        await a.DisposeAsync();

        ConfigFlowSubmitResponse? last = null;
        for (var i = 0; i < PollsBeforeFinish + 1 && last?.Done != true; i++)
            last = await SubmitConfigFlowAsync(b, flowId);

        last!.Done.Should().BeTrue("one replica keeps a flow across its own restart, and so must a cluster");
        log.Starts(flowId).Should().Equal(["a", "b"], "the work died with its replica, so the adopter starts it anew");
    }

    [Fact]
    public async Task A_repair_submit_served_by_the_peer_runs_on_the_replica_that_started_the_repair()
    {
        var issueId = await SeedIssueAsync();
        var start = await a.CreateClient().PostAsync($"/api/alerts/{issueId}/repair/start", content: null);
        start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync());
        var flowId = (await start.Content.ReadFromJsonAsync<RepairFlowStartResponse>())!.FlowId;

        var submit = await b.CreateClient().PostAsJsonAsync(
            $"/api/alerts/{issueId}/repair/{flowId}/submit",
            new RepairFlowSubmitRequest("confirm", new Dictionary<string, object?>()));

        submit.StatusCode.Should().Be(HttpStatusCode.OK, await submit.Content.ReadAsStringAsync());
        (await submit.Content.ReadFromJsonAsync<RepairFlowSubmitResponse>())!.Done.Should().BeTrue();
        log.Submits(flowId).Should().Equal(["a"]);
    }

    [Fact]
    public async Task A_forwarded_submit_answers_with_the_owners_status_and_body()
    {
        var flowId = await StartConfigFlowAsync(a);

        var response = await b.CreateClient().PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("not-a-step-of-this-flow", new Dictionary<string, object?>()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>();
        problem!["errorCode"]!.ToString().Should().Be(Reeve.Application.Plugins.ConfigFlow.ConfigFlowBackNotAllowedException.ErrorCode);
        log.Submits(flowId).Should().BeEmpty("the owner refused the step before calling the plugin");
    }

    private TotpReplicaApiFactory CreateReplica(string name)
    {
        var replica = new TotpReplicaApiFactory(fixture)
        {
            ConfigureReplicaServices = services =>
            {
                services.RemoveAll<PluginRegistry>();
                services.AddSingleton(_ => new PluginRegistry(
                    new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
                    {
                        [PluginTypeId] = new StatefulPollingPluginFactory(name, log),
                    },
                    new DiscoveryMatcherIndex([])));
                services.RemoveAll<IPluginFlows>();
                services.AddSingleton<IPluginFlows, DirectPluginFlows>();
            },
        };
        replica.Settings["Workflow:Engine:ReplicaId"] = $"{name}-{Guid.NewGuid():N}";
        return replica;
    }

    private static async Task<string> StartConfigFlowAsync(TotpReplicaApiFactory replica)
    {
        var response = await replica.CreateClient().PostAsJsonAsync(
            "/api/plugins/config-flow/start", new ConfigFlowStartRequest(PluginTypeId));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;
    }

    private static async Task<ConfigFlowSubmitResponse> SubmitConfigFlowAsync(TotpReplicaApiFactory replica, string flowId)
    {
        var giveUpAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(90);
        HttpResponseMessage response;
        while (true)
        {
            response = await replica.CreateClient().PostAsJsonAsync(
                $"/api/plugins/config-flow/{flowId}/submit",
                new ConfigFlowSubmitRequest("commission", new Dictionary<string, object?>()));
            if (response.StatusCode != HttpStatusCode.ServiceUnavailable || DateTimeOffset.UtcNow >= giveUpAt)
                break;
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        body!.Error.Should().BeFalse(body.Message);
        return body;
    }

    private async Task<Guid> SeedIssueAsync()
    {
        using var scope = a.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, PluginTypeId, "Stateful", false, now));
        await db.SaveChangesAsync();
        var fingerprint = Reeve.Domain.Alerts.PluginIssueAlerts.FingerprintOf(instanceId, "node-lost");
        await scope.ServiceProvider.GetRequiredService<Reeve.Application.Alerts.IAlertRegistry>().RaiseAsync(
            new Reeve.Application.Alerts.AlertRaiseRequest(fingerprint, Reeve.Domain.Entities.IssueSeverity.Warning,
                new Reeve.Domain.Alerts.AlertPayload("The node left the fabric.", null, RepairFlowId, null, null), now));
        var issueId = (await scope.ServiceProvider.GetRequiredService<Reeve.Application.Alerts.IAlertLookup>().FindAsync(fingerprint.Hash))!.Id;
        return issueId;
    }

    private sealed class WorkLog
    {
        private readonly ConcurrentQueue<(string FlowId, string Replica, string Event)> events = new();

        public void Add(string flowId, string replica, string @event) => events.Enqueue((flowId, replica, @event));

        public IReadOnlyList<string> Starts(string flowId) => Of(flowId, "start");

        public IReadOnlyList<string> Submits(string flowId) => Of(flowId, "submit");

        private List<string> Of(string flowId, string @event) =>
            events.Where(e => e.FlowId == flowId && e.Event == @event).Select(e => e.Replica).ToList();
    }

    private sealed class StatefulPollingPluginFactory(string replica, WorkLog log)
        : IPluginFactory, IConfigFlowFactory, IRepairFlowFactory
    {
        private readonly ConcurrentDictionary<string, int> runs = new(StringComparer.Ordinal);

        public string PluginTypeId => FlowSubmitOwnerApiTests.PluginTypeId;
        public string DisplayName => "Stateful polling";
        public string Description => "Keeps each flow's work in memory.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public ConfigFlowStep? StartStep => ConfigFlowStep.Polling("commission", "Commissioning", pollIntervalMs: 100);
        public IReadOnlyCollection<IRepairFlow> RepairFlows => [new RejoinFlow(replica, log)];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("Never runs; only its flows are exercised.");

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
        {
            log.Add(context.FlowId, replica, "submit");
            var polls = runs.AddOrUpdate(
                context.FlowId,
                _ =>
                {
                    log.Add(context.FlowId, replica, "start");
                    return 1;
                },
                (_, count) => count + 1);
            return Task.FromResult<ConfigFlowResult>(polls < PollsBeforeFinish
                ? new ConfigFlowResult.Poll("commission", 100)
                : new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
        }
    }

    private sealed class RejoinFlow(string replica, WorkLog log) : IRepairFlow
    {
        public string RepairFlowId => FlowSubmitOwnerApiTests.RepairFlowId;
        public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage("confirm", "Rejoin the node");

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers, RepairFlowContext context, CancellationToken cancellationToken)
        {
            log.Add(context.FlowId, replica, "submit");
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
        }
    }
}
