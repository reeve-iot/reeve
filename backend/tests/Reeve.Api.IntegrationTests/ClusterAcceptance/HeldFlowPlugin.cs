using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class FlowWorkLog
{
    private readonly ConcurrentQueue<(string FlowId, ReplicaProcess Process, string? Secret)> submits = new();

    public IReadOnlyList<string> SubmitsOf(string flowId) => [.. Of(flowId).Select(entry => entry.Process.ReplicaId)];

    public IReadOnlyList<ReplicaProcess> ProcessesOf(string flowId) => [.. Of(flowId).Select(entry => entry.Process)];

    public IReadOnlyList<string?> SecretsOf(string flowId) => [.. Of(flowId).Select(entry => entry.Secret)];

    internal void Add(string flowId, ReplicaProcess process, string? secret) => submits.Enqueue((flowId, process, secret));

    private IEnumerable<(string FlowId, ReplicaProcess Process, string? Secret)> Of(string flowId) => submits.Where(entry => entry.FlowId == flowId);
}

internal sealed class HeldFlowPlugin : IDisposable
{
    public const string StepId = "commission";

    public const string AnswerMarker = "ask-answer-marker-81d4e2";

    private readonly List<(IServiceProvider Host, PluginRegistry Registry, Copy Factory)> copies = [];
    private readonly bool secret;

    private HeldFlowPlugin(string pluginTypeId, bool secret)
    {
        PluginTypeId = pluginTypeId;
        this.secret = secret;
    }

    public string PluginTypeId { get; }

    public FlowWorkLog Log { get; } = new();

    public static HeldFlowPlugin RegisterOnEvery(IEnumerable<IServiceProvider> hosts, bool secret = false)
    {
        var plugin = new HeldFlowPlugin($"acceptance-flow-{Guid.NewGuid():N}", secret);
        foreach (var host in hosts)
        {
            plugin.RegisterOn(host);
        }

        return plugin;
    }

    public void RegisterOn(IServiceProvider host)
    {
        var copy = new Copy(this, host.GetRequiredService<IReplicaRequestRelay>().Local);
        var registry = host.GetRequiredService<PluginRegistry>();
        registry.TryRegister(copy, PluginFactoryOrigin.HotNativeInstall, null).Should().BeTrue("the history's plugin type is new on every host");
        copies.Add((host, registry, copy));
    }

    public void Forget(IServiceProvider host) => copies.RemoveAll(copy => copy.Host == host);

    public SubmitHold HoldNextOn(string replicaId)
    {
        var hold = new SubmitHold();
        copies.Single(copy => copy.Factory.Process.ReplicaId == replicaId).Factory.Hold(hold);
        return hold;
    }

    public async Task<string> StartAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/plugins/config-flow/start", new ConfigFlowStartRequest(PluginTypeId));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;
    }

    public static Task<HttpResponseMessage> SubmitAsync(HttpClient client, string flowId, string? secret = null) =>
        client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest(StepId, secret is null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["value"] = secret }));

    public static async Task<HttpResponseMessage> SubmitUntilAnsweredAsync(HttpClient client, string flowId, TimeSpan bound, string? secret = null)
    {
        var giveUpAt = DateTimeOffset.UtcNow + bound;
        while (true)
        {
            var response = await SubmitAsync(client, flowId, secret);
            if (response.StatusCode != HttpStatusCode.ServiceUnavailable || DateTimeOffset.UtcNow >= giveUpAt)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }

    public static async Task<ReplicaProcess?> StoredOwnerAsync(IServiceProvider host, string flowId)
    {
        var state = await host.GetRequiredService<IConfigFlowStore>().GetAsync(flowId, CancellationToken.None);
        return state?.Owner;
    }

    public static ReplicaProcess ProcessOf(IServiceProvider host) => host.GetRequiredService<IReplicaRequestRelay>().Local;

    public void Dispose()
    {
        foreach (var (_, registry, copy) in copies)
        {
            registry.Unregister(copy.PluginTypeId);
        }
    }

    internal sealed class SubmitHold
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ConfigFlowResult> result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => entered.Task;

        public void Release(ConfigFlowResult with) => result.TrySetResult(with);

        internal async Task<ConfigFlowResult> RunAsync()
        {
            entered.TrySetResult();
            return await result.Task;
        }
    }

    private sealed class Copy(HeldFlowPlugin owner, ReplicaProcess process) : IPluginFactory, IConfigFlowFactory
    {
        private SubmitHold? next;

        public ReplicaProcess Process { get; } = process;

        public void Hold(SubmitHold hold) => Volatile.Write(ref next, hold);

        public string PluginTypeId => owner.PluginTypeId;

        public string DisplayName => "Acceptance flow";

        public string Description => "A config flow whose submits a history can hold.";

        public PluginCategory Category => PluginCategory.Input;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ConfigFlowStep? StartStep => owner.secret
            ? ConfigFlowStep.ClientValue(StepId, "Commissioning", "acceptance-secret")
            : ConfigFlowStep.Polling(StepId, "Commissioning", pollIntervalMs: 100);

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("Never runs; only its config flow is exercised.");

        public async Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
        {
            owner.Log.Add(context.FlowId, Process, answers.TryGetValue("value", out var value) ? value as string : null);
            if (Interlocked.Exchange(ref next, null) is { } hold)
            {
                return await hold.RunAsync();
            }

            return owner.secret
                ? new ConfigFlowResult.NextStep(ConfigFlowStep.ClientValue(StepId, "Commissioning", "acceptance-secret", description: AnswerMarker))
                : new ConfigFlowResult.Poll(StepId, 100);
        }
    }
}
