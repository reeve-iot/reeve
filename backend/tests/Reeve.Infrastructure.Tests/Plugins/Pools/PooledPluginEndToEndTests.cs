using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledPluginEndToEndTests(PoolTransport transport) : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    protected static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    protected static readonly OAuthRefreshContext RefreshContext = new("https://provider.example/token", "fixture-client", "fixture-secret");

    private readonly InMemoryRedis redis = new();
    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private protected PoolHostContainer container = null!;
    private protected PluginInstanceManager manager = null!;
    private IServiceScopeFactory scopes = null!;

    public async ValueTask InitializeAsync()
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions { Transport = transport, PluginsDirectory = _root });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture([PluginPermissions.DevicesRead, PluginPermissions.Cache, PluginPermissions.Settings]);
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
        }
        finally
        {
            try
            {
                await container.DisposeAsync();
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }
            }
        }
    }

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddScoped<IIntegrationSettingsStore>(provider => provider.GetRequiredService<IntegrationSettingsStore>());
        services.AddScoped(_ => Substitute.For<IInstanceConfigWriteCoordinator>());
        services.AddSingleton(provider => new PluginOAuthClientTokenStore(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IDataProtectionProvider>(),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry()));
        return scopes = base.ScopeFactory(services);
    }

    private protected void RealHostServicesGranting(params string[] storedCodes)
    {
        var factory = EndToEndHostServices.Create(scopes, new FixedGrantStore(storedCodes), redis.Connection);
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call => factory.CreateAsync(call.Arg<PluginHostServicesContext>(), call.Arg<CancellationToken>()));
    }

    private static async Task Guarded(Task waited, string waitedFor)
    {
        try
        {
            await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException) when (!waited.IsCompleted)
        {
            throw new TimeoutException($"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    private protected static async Task<T> Awaited<T>(Task<T> waited, string waitedFor, ProbeFile? probe = null)
    {
        try
        {
            return await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException exception) when (!waited.IsCompleted)
        {
            throw new TimeoutException(
                $"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}; the probe holds: {string.Join(" | ", probe?.Lines() ?? [])}",
                exception);
        }
    }

    private protected static async Task Awaited(Task waited, string waitedFor, ProbeFile? probe = null)
    {
        try
        {
            await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException exception) when (!waited.IsCompleted)
        {
            throw new TimeoutException(
                $"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}; the probe holds: {string.Join(" | ", probe?.Lines() ?? [])}",
                exception);
        }
    }

    private protected async Task StartInstanceAsync(ProbeFile probe)
    {
        var result = await Awaited(manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None), "the instance to start in the pool", probe);
        try
        {
            RequireOk(result);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException($"{exception.Message}; the probe holds: {string.Join(" | ", probe.Lines())}");
        }
    }

    private protected static string FacadeArgument(Guid instanceId) =>
        JsonSerializer.Serialize(
            new { instanceId, context = RefreshContext, key = "k", value = "v", ttlSeconds = (double?)null },
            JsonSerializerOptions.Web);

    private protected ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    [Fact]
    public async Task A_listed_plugin_runs_in_the_pool_process_and_its_device_event_reaches_the_backend_sink()
    {
        var probe = NewProbe();
        SetConfig(("emit", "discover"), ("probe", probe.Path));
        var replica = await container.ReplicaAsync().WaitAsync(HangGuard);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        RequireOk(result);
        await host.Events.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "fixture-1"), Arg.Any<CancellationToken>());
        replica.ProcessId.Should().NotBe(Environment.ProcessId);
        probe.Lines().Should().Contain($"started {replica.ProcessId}");
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_granted_facade_works_in_the_pool_process_and_an_ungranted_one_is_null()
    {
        RealHostServicesGranting(PluginPermissions.Cache);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("facade", "devices.has-read,cache.set,cache.try-set"), ("facade-arg", FacadeArgument(_instanceId)));

        await StartInstanceAsync(probe);

        var outcomes = FacadeOutcome.Of(probe);
        outcomes.Should().HaveCount(3, string.Join(" | ", probe.Lines()));
        outcomes.Should().OnlyContain(outcome => !outcome.Failed, string.Join(" | ", probe.Lines()));
        outcomes.Select(outcome => outcome.Json).Should().Equal("false", "\"set\"", "false");
        redis.Find($"plugin:{_instanceId:D}:k").Should().Be("v");
    }

    [Fact]
    public async Task A_permission_denial_raised_by_the_real_wiring_reaches_the_plugin_typed()
    {
        RealHostServicesGranting(PluginPermissions.Settings);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("facade", "settings.foreign"), ("facade-arg", "other-plugin"));

        await StartInstanceAsync(probe);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle(string.Join(" | ", probe.Lines())).Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(PluginPermissionDeniedException));
        outcome.Field("code").Should().Be(PluginPermissions.Settings);
    }

    [Fact]
    public async Task A_refresh_context_registered_by_a_pooled_plugin_is_used_by_the_refresh_runner()
    {
        RealHostServicesGranting();
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("facade", "oauth.register"), ("facade-arg", FacadeArgument(_instanceId)));
        using var tokens = new RecordedTokenRequests();
        var runner = NewRefreshRunner(tokens);

        await StartInstanceAsync(probe);
        await SeedDueTokenAsync();
        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        tokens.Requests.Should().Equal(new RecordedTokenRequest(RefreshContext.TokenEndpoint, RefreshContext.ClientId));
        (await Awaited(manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None), "the instance to stop", probe))
            .Should().BeOfType<CallResult.Stopped>();
        PluginOAuthRefreshContexts.TryGet(_instanceId, out _).Should().BeFalse();
        await SeedDueTokenAsync();
        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        tokens.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_pooled_plugins_counter_reaches_a_backend_meter_of_the_same_name()
    {
        var probe = NewProbe();
        var instance = _instanceId.ToString("D");
        SetConfig(("probe", probe.Path), ("meter", "on"), ("meter-instance", instance));
        var heard = new TaskCompletionSource<(long Value, object? Command)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, subscriber) =>
        {
            if (instrument.Name == "reeve_pool_fixture_commands_total"
                && instrument.Meter.Name.StartsWith(Reeve.Application.Telemetry.PluginTelemetry.MeterNamePrefix, StringComparison.Ordinal)
                && instrument.Meter.Tags!.Any(tag => tag.Key == "instance_id" && Equals(tag.Value, instance)))
            {
                subscriber.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            heard.TrySetResult((value, tags.ToArray().Where(tag => tag.Key == "command").Select(tag => tag.Value).SingleOrDefault())));
        listener.Start();
        await StartInstanceAsync(probe);

        await Awaited(manager.GetInputPlugin(_instanceId)!.SendDeviceCommandAsync("fixture-1", "echo", "{}", CancellationToken.None), "the fixture to handle a command", probe);
        var measurement = await Awaited(heard.Task, "the backend mirror of the fixture's counter to record a measurement", probe);

        measurement.Value.Should().Be(1);
        measurement.Command.Should().Be("echo");
    }

    private OAuthClientTokenRefreshRunner NewRefreshRunner(RecordedTokenRequests tokens)
    {
        var httpClients = Substitute.For<IHttpClientFactory>();
        httpClients.CreateClient(OAuthClientTokenRefreshRunner.RefreshClientName).Returns(_ => tokens.NewClient());
        return new OAuthClientTokenRefreshRunner(
            scopes,
            httpClients,
            Options.Create(new PluginOAuthOptions { RefreshAheadSeconds = 300, MaxTransientRefreshFailures = 3, MinSecondsBetweenRefreshAttempts = 0 }),
            new SafeModeState(false, null),
            new OAuthReauthAlert(
                Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>(), scopes, NullLogger<OAuthReauthAlert>.Instance),
            NullLogger<OAuthClientTokenRefreshRunner>.Instance);
    }

    private async Task SeedDueTokenAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PluginOAuthClientTokenStore>().SaveAsync(
            _instanceId,
            new OAuthClientTokenSet("access", "refresh", DateTimeOffset.UtcNow.AddMinutes(1), "read"),
            CancellationToken.None);
    }

    private sealed record RecordedTokenRequest(string Endpoint, string? ClientId);

    private sealed class RecordedTokenRequests : HttpMessageHandler
    {
        private readonly Lock gate = new();
        private readonly List<RecordedTokenRequest> requests = [];
        private readonly List<HttpClient> clients = [];

        public HttpClient NewClient()
        {
            var client = new HttpClient(this, disposeHandler: false);
            lock (gate)
            {
                clients.Add(client);
            }

            return client;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (gate)
                {
                    foreach (var client in clients)
                    {
                        client.Dispose();
                    }
                }
            }

            base.Dispose(disposing);
        }

        public IReadOnlyList<RecordedTokenRequest> Requests
        {
            get
            {
                lock (gate)
                {
                    return requests.ToList();
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
            lock (gate)
            {
                requests.Add(new RecordedTokenRequest(request.RequestUri!.ToString(), form["client_id"]));
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"access_token\":\"renewed\",\"expires_in\":3600,\"token_type\":\"Bearer\"}", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}

public sealed class PooledPluginEndToEndTestsOverPipes() : PooledPluginEndToEndTests(PoolTransport.Pipes)
{
    [Fact]
    public async Task Instances_restart_on_the_next_replica_after_the_pool_is_killed()
    {
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));
        var first = await container.PoolDirectory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {first.ProcessId}");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedManager = Substitute.For<IPluginInstanceManager>();
        gatedManager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await gate.Task;
                var result = await manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
                restarted.TrySetResult(result);
                return result;
            });
        var observed = new ObservedReplicas(container.PoolDirectory);
        var recovery = container.NewLossRecovery(gatedManager, observed);
        await recovery.StartAsync(CancellationToken.None);
        await observed.FirstServedAsync(HangGuard);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = first.Lost.Register(() => lost.TrySetResult());

        using (var child = Process.GetProcessById(first.ProcessId))
        {
            child.Kill();
        }

        await lost.Task.WaitAsync(HangGuard);
        var faulted = manager.GetHealth(_instanceId);
        gate.SetResult();
        RequireOk(await restarted.Task.WaitAsync(HangGuard));
        var second = await container.PoolDirectory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);

        faulted.Status.Should().Be(PluginHealthStatus.Faulted);
        faulted.Message.Should().Be(PooledPlugin.PoolNotRunningMessage);
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Healthy);
        second.ProcessId.Should().NotBe(first.ProcessId);
        probe.Lines().Should().Contain($"started {second.ProcessId}");
    }

    [Fact]
    public async Task Facade_calls_work_again_after_the_pool_is_killed_and_relaunched()
    {
        RealHostServicesGranting(PluginPermissions.Cache);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("facade", "cache.set,oauth.register"), ("facade-arg", FacadeArgument(_instanceId)));
        var first = await Awaited(container.PoolDirectory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None), "the first pool replica to serve", probe);
        await StartInstanceAsync(probe);
        PluginOAuthRefreshContexts.TryGet(_instanceId, out var registered).Should().BeTrue();
        registered!.TokenEndpoint.Should().Be(RefreshContext.TokenEndpoint);
        registered.ClientId.Should().Be(RefreshContext.ClientId);
        var contextAtRestart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observingManager = Substitute.For<IPluginInstanceManager>();
        observingManager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                contextAtRestart.TrySetResult(PluginOAuthRefreshContexts.TryGet(call.Arg<Guid>(), out _));
                var result = await manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
                restarted.TrySetResult(result);
                return result;
            });
        var observed = new ObservedReplicas(container.PoolDirectory);
        var recovery = container.NewLossRecovery(observingManager, observed);
        await recovery.StartAsync(CancellationToken.None);
        await observed.FirstServedAsync(HangGuard);

        container.Launcher.KillAll();

        (await Awaited(contextAtRestart.Task, "the loss recovery to restart the instance", probe)).Should().BeFalse();
        RequireOk(await Awaited(restarted.Task, "the instance to restart in the relaunched pool", probe));
        var second = await Awaited(container.PoolDirectory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None), "the relaunched pool replica to serve", probe);
        second.ProcessId.Should().NotBe(first.ProcessId);
        var lines = probe.Lines();
        var relaunched = lines.Skip(lines.ToList().IndexOf($"started {first.ProcessId}") + 1).ToList();
        relaunched.Should().Contain($"started {second.ProcessId}", string.Join(" | ", lines));
        relaunched.FindLastIndex(line => line.StartsWith("facade-result:", StringComparison.Ordinal))
            .Should().BeLessThan(relaunched.IndexOf($"started {second.ProcessId}"), string.Join(" | ", lines));
        var outcomes = FacadeOutcome.Of(probe);
        outcomes.Should().HaveCount(4, string.Join(" | ", lines));
        outcomes.Should().OnlyContain(outcome => !outcome.Failed, string.Join(" | ", lines));
        relaunched.Count(line => line.StartsWith("facade-result:", StringComparison.Ordinal)).Should().Be(2, string.Join(" | ", lines));
        PluginOAuthRefreshContexts.TryGet(_instanceId, out var registeredAgain).Should().BeTrue();
        registeredAgain!.TokenEndpoint.Should().Be(RefreshContext.TokenEndpoint);
        registeredAgain.ClientId.Should().Be(RefreshContext.ClientId);
    }
}

public sealed class PooledPluginEndToEndTestsOverWebSocket() : PooledPluginEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task A_listed_plugin_runs_in_the_connecting_process()
    {
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));

        await StartInstanceAsync(probe);

        var replica = await container.ReplicaAsync().WaitAsync(HangGuard);
        replica.PoolId.Should().Be(PoolHostContainer.ConnectingPoolId);
        replica.ProcessId.Should().Be(container.ConnectedProcess!.ProcessId);
        probe.Lines().Should().Contain($"started {replica.ProcessId}");
    }
}
