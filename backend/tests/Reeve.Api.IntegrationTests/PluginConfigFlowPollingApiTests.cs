using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Contracts;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginConfigFlowPollingApiTests : IAsyncLifetime
{
    private const string PollingPluginTypeId = "stub-polling-plugin";
    private const int PollIntervalMs = 250;
    private const int PollResponsesBeforeAdvance = 3;

    private readonly ReeveApiFactory factory;
    private HttpClient client = null!;
    private WebApplicationFactory<Program> derivedFactory = null!;

    public PluginConfigFlowPollingApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        StubPollingPluginFactory.ResetAll();

        derivedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<PluginRegistry>();
                services.AddSingleton<PluginRegistry>(_ =>
                {
                    var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
                    {
                        [PollingPluginTypeId] = new StubPollingPluginFactory(PollIntervalMs, PollResponsesBeforeAdvance),
                    };
                    return new PluginRegistry(factories, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
                });
            });
        });

        client = derivedFactory.CreateClient();
    }

    public ValueTask DisposeAsync()
    {
        client.Dispose();
        derivedFactory?.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Polling_flow_returns_Poll_three_times_then_advances_and_finishes()
    {
        var adminId = await factory.CreateUserAsync(
            "polling-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var startResp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(PollingPluginTypeId));
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var start = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        start.Should().NotBeNull();
        var flowId = start!.FlowId;
        start.Step.Id.Should().Be("wait-step");
        start.Step.Mode.Should().Be("Polling");
        start.Step.PollIntervalMs.Should().Be(PollIntervalMs);

        var submitTimestamps = new List<long>();
        var sw = Stopwatch.StartNew();
        bool done = false;
        Guid? pluginInstanceId = null;
        int safetyMax = PollResponsesBeforeAdvance + 5;

        for (int i = 0; i < safetyMax && !done; i++)
        {
            var submitResp = await client.PostAsJsonAsync(
                $"/api/plugins/config-flow/{flowId}/submit",
                new ConfigFlowSubmitRequest("wait-step", new Dictionary<string, object?>()));
            submitResp.StatusCode.Should().Be(HttpStatusCode.OK);
            submitTimestamps.Add(sw.ElapsedMilliseconds);

            var submit = await submitResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
            submit.Should().NotBeNull();

            if (submit!.Poll)
            {
                submit.PollIntervalMs.Should().Be(PollIntervalMs,
                    "server-supplied interval must be the plugin-declared interval");
                submit.StepId.Should().Be("wait-step");
                await Task.Delay(submit.PollIntervalMs!.Value);
                continue;
            }

            if (submit.Step is not null)
            {
                submit.Step.Id.Should().Be("finalise");
                var finishResp = await client.PostAsJsonAsync(
                    $"/api/plugins/config-flow/{flowId}/submit",
                    new ConfigFlowSubmitRequest("finalise", new Dictionary<string, object?>()));
                finishResp.StatusCode.Should().Be(HttpStatusCode.OK);
                var finish = await finishResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
                finish!.Done.Should().BeTrue();
                pluginInstanceId = finish.PluginInstanceId;
                done = true;
            }
            else if (submit.Done)
            {
                pluginInstanceId = submit.PluginInstanceId;
                done = true;
            }
        }

        done.Should().BeTrue("polling stub must eventually advance and finish");
        pluginInstanceId.Should().NotBeNull().And.NotBe(Guid.Empty);

        submitTimestamps.Should().HaveCountGreaterThanOrEqualTo(PollResponsesBeforeAdvance,
            "the orchestrator must report Poll for at least the configured number of cycles before advancing");

        for (int i = 1; i < submitTimestamps.Count; i++)
        {
            var delta = submitTimestamps[i] - submitTimestamps[i - 1];
            delta.Should().BeGreaterThanOrEqualTo(PollIntervalMs - 50,
                $"successive polling /submit calls must respect the server-supplied interval (call #{i - 1}→#{i})");
        }
    }

    private sealed class StubPollingPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> CallCounts = new();

        private readonly int pollIntervalMs;
        private readonly int pollResponsesBeforeAdvance;

        public StubPollingPluginFactory(int pollIntervalMs, int pollResponsesBeforeAdvance)
        {
            this.pollIntervalMs = pollIntervalMs;
            this.pollResponsesBeforeAdvance = pollResponsesBeforeAdvance;
        }

        public static void ResetAll() => CallCounts.Clear();

        public string PluginTypeId => PollingPluginTypeId;
        public string DisplayName => "Stub Polling Plugin";
        public string Description => "Polling integration test stub.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ConfigFlowStep? StartStep => ConfigFlowStep.Polling(
            id: "wait-step",
            title: "Waiting for external event",
            pollIntervalMs: pollIntervalMs,
            description: "Polling…");

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("Stub plugin does not run.");

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
        {
            if (stepId == "wait-step")
            {
                var count = CallCounts.AddOrUpdate(context.FlowId, 1, (_, c) => c + 1);
                if (count <= pollResponsesBeforeAdvance)
                {
                    return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Poll("wait-step", pollIntervalMs));
                }

                var next = ConfigFlowStep.InfoMessage("finalise", "Ready", "External event observed.");
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(next));
            }

            if (stepId == "finalise")
            {
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(
                    new Dictionary<string, object?> { ["completed"] = true }));
            }

            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("Unknown step."));
        }
    }
}
