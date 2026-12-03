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

public sealed class PooledPluginEndToEndTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly OAuthRefreshContext RefreshContext = new("https://provider.example/token", "fixture-client", "fixture-secret");

    private readonly CapturingPoolLauncher launcher = new();
    private readonly PooledInstances instances = new([new OAuthRefreshContextCleanup()], NullLogger<PooledInstances>.Instance);
    private readonly InMemoryRedis redis = new();
    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly List<IAsyncDisposable> started = [];
    private readonly List<ProbeFile> probes = [];
    private DefaultPoolSupervisor supervisor = null!;
    private PluginInstanceManager manager = null!;
    private IServiceScopeFactory scopes = null!;

    public async ValueTask InitializeAsync()
    {
        var pool = new DefaultPoolOptions
        {
            HostPath = Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"),
            RestartDelay = TimeSpan.FromMilliseconds(100),
        };
        supervisor = new DefaultPoolSupervisor(
            launcher,
            Options.Create(new PluginPoolsOptions { Default = pool }),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            HostEndpointSets(),
            new TestHostApplicationLifetime());
        var types = new PooledPluginTypes(
            StoredFixtureDescriptor(),
            supervisor,
            new PoolCalls(() => supervisor),
            instances,
            TimeProvider.System,
            Options.Create(new PluginPoolsOptions { Default = { Types = [FixtureTypeId] } }),
            PooledEgressParts.WithoutGates);
        manager = NewManager(pooledTypes: types);
        HostServicesAre(host.Host);
        InstallPoolFixture([PluginPermissions.DevicesRead, PluginPermissions.Cache, PluginPermissions.Settings]);
        await supervisor.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var service in started)
            {
                await service.DisposeAsync();
            }

            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
            await Guarded(supervisor.StopAsync(CancellationToken.None), "the supervisor to stop the pool process");
        }
        finally
        {
            await launcher.KillAllAndWaitAsync();
            supervisor.Dispose();
            foreach (var probe in probes)
            {
                probe.Dispose();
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

    private IPoolHostEndpoints[] HostEndpointSets()
    {
        var endpoints = new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance);
        return
        [
            new BaselineHostEndpoints(endpoints),
            new DeviceHostEndpoints(endpoints),
            new DataHostEndpoints(endpoints, instances),
            new WorkloadHostEndpoints(endpoints),
            new PeerHostEndpoints(endpoints),
        ];
    }

    private void RealHostServicesGranting(params string[] storedCodes)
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

    private static async Task<T> Awaited<T>(Task<T> waited, string waitedFor, ProbeFile? probe = null)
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

    private static async Task Awaited(Task waited, string waitedFor, ProbeFile? probe = null)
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

    private async Task StartInstanceAsync(ProbeFile probe)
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

    private static string FacadeArgument(Guid instanceId) =>
        JsonSerializer.Serialize(
            new { instanceId, context = RefreshContext, key = "k", value = "v", ttlSeconds = (double?)null },
            JsonSerializerOptions.Web);

    private ProbeFile NewProbe()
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
        var replica = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        RequireOk(result);
        await host.Events.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "fixture-1"), Arg.Any<CancellationToken>());
        replica.ProcessId.Should().NotBe(Environment.ProcessId);
        probe.Lines().Should().Contain($"started {replica.ProcessId}");
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task Instances_restart_on_the_next_replica_after_the_pool_is_killed()
    {
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));
        var first = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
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
        var observed = new ObservedReplicas(supervisor);
        var recovery = new PoolLossRecovery(observed, instances, gatedManager, NullLogger<PoolLossRecovery>.Instance);
        started.Add(new StoppedRecovery(recovery));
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
        var second = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);

        faulted.Status.Should().Be(PluginHealthStatus.Faulted);
        faulted.Message.Should().Be(PooledPlugin.PoolNotRunningMessage);
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Healthy);
        second.ProcessId.Should().NotBe(first.ProcessId);
        probe.Lines().Should().Contain($"started {second.ProcessId}");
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
    public async Task Facade_calls_work_again_after_the_pool_is_killed_and_relaunched()
    {
        RealHostServicesGranting(PluginPermissions.Cache);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("facade", "cache.set,oauth.register"), ("facade-arg", FacadeArgument(_instanceId)));
        var first = await Awaited(supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None), "the first pool replica to serve", probe);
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
        var recovery = new PoolLossRecovery(supervisor, instances, observingManager, NullLogger<PoolLossRecovery>.Instance);
        started.Add(new StoppedRecovery(recovery));
        await recovery.StartAsync(CancellationToken.None);

        launcher.KillAll();

        (await Awaited(contextAtRestart.Task, "the loss recovery to restart the instance", probe)).Should().BeFalse();
        RequireOk(await Awaited(restarted.Task, "the instance to restart in the relaunched pool", probe));
        var second = await Awaited(supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None), "the relaunched pool replica to serve", probe);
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

    private sealed class StoppedRecovery(PoolLossRecovery recovery) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await recovery.StopAsync(CancellationToken.None);
            recovery.Dispose();
        }
    }
}
