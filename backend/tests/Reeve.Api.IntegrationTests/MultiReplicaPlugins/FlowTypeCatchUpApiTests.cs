using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.MultiReplicaPlugins;

[Collection("IntegrationTests")]
public sealed class FlowTypeCatchUpApiTests : IAsyncLifetime
{
    private const string PluginTypeId = "late-polling";
    private const int PollsBeforeFinish = 3;

    private readonly MultiReplicaTotpTestFixture fixture = new();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly ConcurrentQueue<(string FlowId, string Replica)> starts = new();
    private readonly TaskCompletionSource typeArrives = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource catchUpStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool loadingDeclinesTheType;
    private TotpReplicaApiFactory loaded = null!;
    private TotpReplicaApiFactory loading = null!;

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();
        loaded = CreateReplica("loaded", typeLoaded: true);
        loading = CreateReplica("loading", typeLoaded: false);
        _ = loaded.Services;
        _ = loading.Services;

        var (adminId, _) = await loaded.SeedTestUserWithPasswordAsync(
            $"flow-catch-up-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, "FlowCatchUpAdmin!123");
        TestAuthHandler.UserId = adminId;
        await RecordInstallationAsync(adminId);
    }

    public async ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        typeArrives.TrySetResult();
        try { await loaded.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        try { await loading.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        await fixture.DisposeAsync();
    }

    [Fact]
    public async Task A_flow_taken_over_by_a_replica_still_loading_its_type_is_kept_and_finishes_there_once_it_has()
    {
        var flowId = await StartAsync(loaded);
        var first = await SubmitAsync(loaded, flowId);
        first.Status.Should().Be(HttpStatusCode.OK, first.Body);

        await loaded.DisposeAsync();
        var whileLoading = await SubmitAsync(loading, flowId);

        whileLoading.Status.Should().Be(HttpStatusCode.ServiceUnavailable, whileLoading.Body);
        whileLoading.ErrorCode.Should().Be(ConfigFlowErrorCodes.PluginTypeNotLoaded);
        (await OwnerAsync(flowId)).Should().NotBe(loading.Services.GetRequiredService<IReplicaRequestRelay>().Local,
            "a replica that could not run the flow must not have taken it over");

        typeArrives.TrySetResult();
        ConfigFlowSubmitResponse? last = null;
        for (var i = 0; i < PollsBeforeFinish + 1 && last?.Done != true; i++)
        {
            var response = await SubmitAsync(loading, flowId);
            response.Status.Should().Be(HttpStatusCode.OK, response.Body);
            last = JsonSerializer.Deserialize<ConfigFlowSubmitResponse>(response.Body, JsonSerializerOptions.Web);
            last!.Error.Should().BeFalse(last.Message);
        }

        last!.Done.Should().BeTrue("the flow the loading replica refused to run must still be there to finish");
        starts.Where(s => s.FlowId == flowId).Select(s => s.Replica).Should().Equal(["loaded", "loading"]);
    }

    [Fact]
    public async Task A_flow_whose_owner_is_gone_is_not_taken_over_and_ended_by_a_replica_that_cannot_load_its_type()
    {
        var flowId = await StartAsync(loaded);
        (await SubmitAsync(loaded, flowId)).Status.Should().Be(HttpStatusCode.OK);
        loadingDeclinesTheType = true;
        typeArrives.TrySetResult();

        await loaded.DisposeAsync();
        var refused = await SubmitAsync(loading, flowId);

        refused.Status.Should().Be(HttpStatusCode.ServiceUnavailable, refused.Body);
        refused.ErrorCode.Should().Be(ConfigFlowErrorCodes.PluginTypeNotLoaded);
        (await OwnerAsync(flowId)).Should().NotBe(loading.Services.GetRequiredService<IReplicaRequestRelay>().Local,
            "the flow stays for a replica that can run it");
    }

    [Fact]
    public async Task A_flow_started_on_a_replica_still_loading_its_type_waits_for_the_type_instead_of_answering_not_found()
    {
        var start = loading.CreateClient().PostAsJsonAsync("/api/plugins/config-flow/start", new ConfigFlowStartRequest(PluginTypeId));
        await catchUpStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        start.IsCompleted.Should().BeFalse("the type is still loading on this replica");

        typeArrives.TrySetResult();
        var response = await start;

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Every_way_into_a_flow_on_a_replica_that_cannot_load_its_type_in_time_answers_retry_later()
    {
        var instanceId = await SeedInstanceAsync();
        var client = loading.CreateClient();

        var answers = new[]
        {
            await client.PostAsJsonAsync("/api/plugins/config-flow/start", new ConfigFlowStartRequest(PluginTypeId)),
            await client.PostAsync($"/api/plugins/{instanceId}/options-flow/start", content: null),
        };

        foreach (var response in answers)
        {
            var answer = new Answer(response.StatusCode, await response.Content.ReadAsStringAsync());
            answer.Status.Should().Be(HttpStatusCode.ServiceUnavailable, $"{response.RequestMessage!.RequestUri}: {answer.Body}");
            answer.ErrorCode.Should().Be(ConfigFlowErrorCodes.PluginTypeNotLoaded);
            response.Headers.RetryAfter.Should().NotBeNull("the same request succeeds once the type has loaded");
        }
    }

    private async Task<ReplicaProcess?> OwnerAsync(string flowId)
    {
        using var scope = loading.Services.CreateScope();
        var state = await scope.ServiceProvider.GetRequiredService<IConfigFlowStore>().GetAsync(flowId, CancellationToken.None);
        return state!.Owner;
    }

    private TotpReplicaApiFactory CreateReplica(string name, bool typeLoaded)
    {
        var replica = new TotpReplicaApiFactory(fixture)
        {
            ConfigureReplicaServices = services =>
            {
                var factory = new LatePollingPluginFactory(name, starts);
                services.RemoveAll<PluginRegistry>();
                services.AddSingleton(_ => new PluginRegistry(
                    typeLoaded
                        ? new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [PluginTypeId] = factory }
                        : new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
                    new DiscoveryMatcherIndex([])));
                services.RemoveAll<IPluginFlows>();
                services.AddSingleton<IPluginFlows, DirectPluginFlows>();
                services.RemoveAll<IPluginInstallApplier>();
                services.AddSingleton<IPluginInstallApplier>(sp => new HeldInstallApplier(
                    sp.GetRequiredService<PluginRegistry>(), factory, catchUpStarted, typeArrives.Task, () => !loadingDeclinesTheType));
            },
        };
        replica.Settings["Workflow:Engine:ReplicaId"] = $"{name}-{Guid.NewGuid():N}";
        replica.Settings["Plugins:TypeCatchUpTimeout"] = "00:00:03";
        return replica;
    }

    private async Task RecordInstallationAsync(Guid userId)
    {
        using var scope = loaded.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, "octocat/late-polling", "Late polling repo", null, true, PluginRepositoryProvider.GitHub, userId, now));
        db.PluginInstallations.Add(new PluginInstallation(repositoryId, PluginTypeId, "1.0.0", userId, now));
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedInstanceAsync()
    {
        using var scope = loaded.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, PluginTypeId, "Late polling", false, now));
        await db.SaveChangesAsync();
        return instanceId;
    }

    private static async Task<string> StartAsync(TotpReplicaApiFactory replica)
    {
        var response = await replica.CreateClient().PostAsJsonAsync(
            "/api/plugins/config-flow/start", new ConfigFlowStartRequest(PluginTypeId));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;
    }

    private static async Task<Answer> SubmitAsync(TotpReplicaApiFactory replica, string flowId)
    {
        var giveUpAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(90);
        while (true)
        {
            var response = await replica.CreateClient().PostAsJsonAsync(
                $"/api/plugins/config-flow/{flowId}/submit",
                new ConfigFlowSubmitRequest("commission", new Dictionary<string, object?>()));
            var answer = new Answer(response.StatusCode, await response.Content.ReadAsStringAsync());
            if (answer.ErrorCode != ConfigFlowErrorCodes.FlowOwnerBusy || DateTimeOffset.UtcNow >= giveUpAt)
                return answer;
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }

    private sealed record Answer(HttpStatusCode Status, string Body)
    {
        public string? ErrorCode =>
            Status != HttpStatusCode.OK
            && JsonElement.Parse(Body).TryGetProperty(ConfigFlowErrorCodes.ErrorCodeExtensionKey, out var code)
                ? code.GetString()
                : null;
    }

    private sealed class HeldInstallApplier(
        PluginRegistry registry, IPluginFactory factory, TaskCompletionSource started, Task arrives, Func<bool> registers)
        : IPluginInstallApplier
    {
        public async Task<ActivationOutcome> ApplyInstallAsync(PluginInstallEvent installEvent, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await arrives.WaitAsync(cancellationToken);
            if (registers())
                registry.Register(factory, null);
            return ActivationOutcome.Ran(installEvent.Version, [], null, stopping: false);
        }
    }

    private sealed class LatePollingPluginFactory(string replica, ConcurrentQueue<(string FlowId, string Replica)> starts)
        : IPluginFactory, IConfigFlowFactory
    {
        private readonly ConcurrentDictionary<string, int> runs = new(StringComparer.Ordinal);

        public string PluginTypeId => FlowTypeCatchUpApiTests.PluginTypeId;
        public string DisplayName => "Late polling";
        public string Description => "Keeps each flow's work in memory.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public ConfigFlowStep? StartStep => ConfigFlowStep.Polling("commission", "Commissioning", pollIntervalMs: 100);

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("Never runs; only its config flow is exercised.");

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
        {
            var polls = runs.AddOrUpdate(
                context.FlowId,
                _ =>
                {
                    starts.Enqueue((context.FlowId, replica));
                    return 1;
                },
                (_, count) => count + 1);
            return Task.FromResult<ConfigFlowResult>(polls < PollsBeforeFinish
                ? new ConfigFlowResult.Poll("commission", 100)
                : new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
        }
    }
}
