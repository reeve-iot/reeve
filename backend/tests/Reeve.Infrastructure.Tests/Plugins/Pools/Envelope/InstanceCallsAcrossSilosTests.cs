using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Hosting;
using Orleans.Providers;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class InstanceCallsAcrossSilosTests : IAsyncLifetime
{
    private const string Cluster = "pool:garage";
    private const int MaxInstancesTried = 64;

    private readonly List<Guid> ranOnSecond = [];
    private readonly List<Guid> ranOnFirst = [];
    private readonly ScopeGrant grant = new("fixture.plugin", "Plugin.dll", "sha", "replica-a", [], true, [], 0, [], null, 100, null);
    private IHost first = null!;
    private IHost second = null!;

    public async ValueTask InitializeAsync()
    {
        var (firstSilo, firstGateway, secondSilo, secondGateway) = FreePorts();
        first = await StartAsync(firstSilo, firstGateway, null, ranOnFirst);
        second = await StartAsync(secondSilo, secondGateway, new IPEndPoint(IPAddress.Loopback, firstSilo), ranOnSecond);
    }

    public async ValueTask DisposeAsync()
    {
        await second.StopAsync();
        second.Dispose();
        await first.StopAsync();
        first.Dispose();
    }

    [Fact]
    public async Task An_action_step_asked_on_one_silo_runs_in_the_instance_s_own_handler_on_the_other_silo()
    {
        var calls = new GrainInstanceCalls(first.Services.GetRequiredService<IGrainFactory>());

        var instance = await FindInstanceOnSecondSiloAsync(async candidate =>
        {
            var answer = await calls.CallAsync(
                candidate,
                FlowTargets.InstanceActionSubmit,
                ActionStep(candidate),
                PoolPluginJson.Default.InstanceActionSubmitRequest,
                PoolPluginJson.Default.FlowResultWire,
                null,
                CancellationToken.None);
            answer.Message.Should().Be("action-step-ran");
        });

        lock (ranOnSecond)
        {
            ranOnSecond.Should().Contain(instance);
        }
    }

    [Fact]
    public async Task A_refusal_of_a_repair_step_on_the_other_silo_reaches_the_asking_silo_with_its_code()
    {
        var calls = new GrainInstanceCalls(first.Services.GetRequiredService<IGrainFactory>());

        await FindInstanceOnSecondSiloAsync(async candidate =>
        {
            var refused = async () => await calls.CallAsync(
                candidate,
                FlowTargets.InstanceRepairStart,
                new InstanceRepairStartRequest(candidate, "fixture.plugin", new RepairStartRequest("fix")),
                PoolPluginJson.Default.InstanceRepairStartRequest,
                PoolPluginJson.Default.FlowStepAnswer,
                null,
                CancellationToken.None);
            (await refused.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.CapabilityMissing);
        });
    }

    private async Task<Guid> FindInstanceOnSecondSiloAsync(Func<Guid, Task> ask)
    {
        for (var attempt = 0; attempt < MaxInstancesTried; attempt++)
        {
            var candidate = Guid.NewGuid();
            await ask(candidate);
            lock (ranOnSecond)
            {
                if (ranOnSecond.Contains(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new InvalidOperationException($"None of {MaxInstancesTried} instances was activated on the second silo.");
    }

    private InstanceActionSubmitRequest ActionStep(Guid instanceId) =>
        new(
            instanceId,
            new ActionSubmitRequest(instanceId, "pair", "start", new Dictionary<string, System.Text.Json.JsonElement>(), new ActionContextWire("flow", Guid.NewGuid(), new Dictionary<string, IReadOnlyDictionary<string, System.Text.Json.JsonElement>>())),
            new StepScope(Guid.NewGuid(), null, null, grant));

    private static async Task<IHost> StartAsync(int siloPort, int gatewayPort, IPEndPoint? primary, List<Guid> ran)
    {
        var instances = new PoolHandlerRegistry();
        instances.Handle(
            FlowTargets.InstanceActionSubmit,
            PoolPluginJson.Default.InstanceActionSubmitRequest,
            PoolPluginJson.Default.FlowResultWire,
            (request, _, _) =>
            {
                lock (ran)
                {
                    ran.Add(request.InstanceId);
                }

                return Task.FromResult(new FlowResultWire(FlowResultKind.Retry, null, null, "action-step-ran", null, null));
            });
        instances.Handle(
            FlowTargets.InstanceRepairStart,
            PoolPluginJson.Default.InstanceRepairStartRequest,
            PoolPluginJson.Default.FlowStepAnswer,
            (request, _, _) =>
            {
                lock (ran)
                {
                    ran.Add(request.InstanceId);
                }

                throw new PoolCallException(PluginCallCodes.CapabilityMissing, "The instance publishes no repair flows.");
            });
        instances.Seal();
        var scopes = new PoolHandlerRegistry();
        scopes.Seal();
        var lifecycle = new PoolHandlerRegistry();
        lifecycle.Seal();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        builder.UseOrleans(orleans =>
        {
            orleans.UseLocalhostClustering(siloPort, gatewayPort, primary, Cluster, Cluster);
            orleans.AddMemoryGrainStorage(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME);
            orleans.AddPoolEnvelope(_ => new PoolEnvelopeRuntime(instances, scopes, lifecycle, new BindingHomes(), TimeProvider.System, NullLogger.Instance, ScriptedLifecycle.Idle(), InertScopeHost.Instance));
        });
        var started = builder.Build();
        await started.StartAsync();
        _ = started.Services.GetRequiredService<PoolEnvelopeRuntime>();
        return started;
    }

    private static (int FirstSilo, int FirstGateway, int SecondSilo, int SecondGateway) FreePorts()
    {
        var listeners = Enumerable.Range(0, 4).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToArray();
        try
        {
            foreach (var listener in listeners)
            {
                listener.Start();
            }

            var ports = listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port).ToArray();
            return (ports[0], ports[1], ports[2], ports[3]);
        }
        finally
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }
        }
    }
}
