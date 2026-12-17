using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolHostServicesTests
{
    private static readonly string[] AllFacadeNames =
    [
        HostFacades.DevicesRead,
        HostFacades.DevicesControl,
        HostFacades.DeviceEvents,
        HostFacades.Scenes,
        HostFacades.Settings,
        HostFacades.OAuthTokens,
        HostFacades.Cache,
        HostFacades.PushDevices,
        HostFacades.WorkloadCommands,
        HostFacades.WorkloadObservation,
        HostFacades.WorkloadEndpoints,
        HostFacades.Peers,
    ];

    [Fact]
    public async Task TryGet_answers_null_for_a_facade_the_backend_did_not_grant()
    {
        await using var services = NewServices([]);
        IPluginHostServices host = services;

        Carried(host).Should().OnlyContain(facade => facade == null);
        HeldCount(host).Should().Be(0);
    }

    [Fact]
    public async Task The_cache_of_a_binding_holds_no_more_entries_than_its_grant_allows()
    {
        await using var services = NewServices([], cacheMaxEntries: 1);
        IPluginHostServices host = services;

        host.Cache.Set("first", 1);
        host.Cache.TryGetValue("first", out _).Should().BeTrue();
        host.Cache.Set("second", 2);

        new[] { "first", "second" }.Count(key => host.Cache.TryGetValue(key, out _)).Should().BeLessThanOrEqualTo(1);
    }

    [Fact]
    public void A_grant_with_no_cache_room_is_refused()
    {
        var create = () => NewServices([], cacheMaxEntries: 0);

        create.Should().Throw<PoolCallException>().Which.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
    }

    [Fact]
    public async Task TryGet_answers_the_tls_trust_when_the_request_names_it_and_calls_nothing()
    {
        await using var services = NewServices([HostFacades.TlsTrust]);
        IPluginHostServices host = services;

        host.TryGet<IHostTlsTrust>().Should().NotBeNull();
        host.Has<IHostTlsTrust>().Should().BeTrue();
        host.TryGet<IHttpEgress>().Should().BeNull();
    }

    [Fact]
    public async Task TryGet_answers_the_http_egress_when_the_request_names_it_and_carries_proxy_settings_and_calls_nothing()
    {
        await using var services = NewServices([HostFacades.HttpEgress, HostFacades.TlsTrust], egress: Settings);
        IPluginHostServices host = services;

        host.TryGet<IHttpEgress>().Should().NotBeNull();
        host.Has<IHttpEgress>().Should().BeTrue();
        host.TryGet<IHttpEgress>().Should().BeSameAs(host.TryGet<IHttpEgress>());
    }

    [Fact]
    public async Task TryGet_answers_null_for_the_http_egress_when_the_request_does_not_name_it_even_with_proxy_settings()
    {
        await using var services = NewServices([HostFacades.TlsTrust], egress: Settings);
        IPluginHostServices host = services;

        host.TryGet<IHttpEgress>().Should().BeNull();
        host.Has<IHttpEgress>().Should().BeFalse();
    }

    [Fact]
    public void A_request_that_names_the_http_egress_without_proxy_settings_is_refused()
    {
        var create = () => NewServices([HostFacades.HttpEgress, HostFacades.TlsTrust]);

        create.Should().Throw<InvalidOperationException>().WithMessage("The backend granted http.egress without proxy settings.");
    }

    [Fact]
    public async Task A_granted_storage_facade_serves_the_object_storage_access_and_an_ungranted_one_does_not()
    {
        await using var granted = NewServices([HostFacades.Storage]);
        await using var ungranted = NewServices([]);

        ((IPluginHostServices)granted).TryGet<IObjectStorageAccess>().Should().NotBeNull();
        ((IPluginHostServices)granted).Has<IObjectStorageAccess>().Should().BeTrue();
        ((IPluginHostServices)ungranted).TryGet<IObjectStorageAccess>().Should().BeNull();
    }

    [Fact]
    public async Task TryGet_answers_the_registered_stub_when_the_request_names_its_facade()
    {
        await using var services = NewServices(["some.facade"]);
        services.Facades.Add("some.facade", () => new RecordingStub());
        IPluginHostServices host = services;

        host.TryGet<RecordingStub>().Should().NotBeNull();
        host.Has<RecordingStub>().Should().BeTrue();
    }

    [Fact]
    public async Task TryGet_answers_null_for_a_registered_stub_whose_facade_the_request_does_not_name()
    {
        var created = 0;
        await using var services = NewServices(["another.facade"]);
        services.Facades.Add("some.facade", () =>
        {
            created++;
            return new RecordingStub();
        });
        IPluginHostServices host = services;

        host.TryGet<RecordingStub>().Should().BeNull();
        host.Has<RecordingStub>().Should().BeFalse();
        created.Should().Be(0);
    }

    [Fact]
    public async Task TryGet_answers_the_same_stub_each_time()
    {
        var created = 0;
        await using var services = NewServices(["some.facade"]);
        services.Facades.Add("some.facade", () =>
        {
            created++;
            return new RecordingStub();
        });
        IPluginHostServices host = services;

        var first = host.TryGet<RecordingStub>();
        var second = host.TryGet<RecordingStub>();
        var has = host.Has<RecordingStub>();

        second.Should().BeSameAs(first);
        has.Should().BeTrue();
        created.Should().Be(1);
    }

    [Fact]
    public async Task Disposing_the_host_services_disposes_the_stubs_that_were_created_and_no_others()
    {
        var logs = new RecordingLoggerFactory();
        var services = NewServices(["a", "b", "c", "d"], logs);
        var syncStub = new SyncStub();
        var throwingStub = new ThrowingStub();
        var asyncStub = new AsyncStub();
        var unasked = new SyncStub2();
        services.Facades.Add("a", () => syncStub);
        services.Facades.Add("b", () => throwingStub);
        services.Facades.Add("c", () => asyncStub);
        services.Facades.Add("d", () => unasked);
        IPluginHostServices host = services;
        host.TryGet<SyncStub>();
        host.TryGet<ThrowingStub>();
        host.TryGet<AsyncStub>();

        await services.DisposeAsync();

        syncStub.Disposed.Should().Be(1);
        throwingStub.Disposed.Should().Be(1);
        asyncStub.AsyncDisposed.Should().Be(1);
        asyncStub.Disposed.Should().Be(0);
        unasked.Disposed.Should().Be(0);
        var failures = logs.Entries.Where(entry => entry.Level == LogLevel.Error).ToList();
        failures.Should().ContainSingle().Which.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("stub failed");
    }

    [Fact]
    public async Task A_stub_never_asked_for_before_the_host_services_are_disposed_is_not_created_afterwards()
    {
        var created = 0;
        var services = NewServices(["a"]);
        services.Facades.Add("a", () =>
        {
            created++;
            return new SyncStub();
        });
        await services.DisposeAsync();
        IPluginHostServices host = services;

        var ask = () => (host.TryGet<SyncStub>(), host.Has<SyncStub>());

        ask.Should().NotThrow().Subject.Should().Be((null, false));
        created.Should().Be(0);
    }

    [Fact]
    public async Task A_plugin_log_line_is_written_in_the_pool_under_the_binding_category_at_or_above_the_minimum_level()
    {
        var logs = new RecordingLoggerFactory();
        var instanceId = Guid.NewGuid();
        var request = new CreateInstanceRequest(instanceId, Guid.NewGuid(), new Dictionary<string, string>(), TestIdentity.GrantOf([]) with { MinimumLogLevel = (int)LogLevel.Warning });
        var failure = new InvalidOperationException("broken");
        await using var services = TestIdentity.Services(request, new UnusedCaller(), TimeProvider.System, logs);

        services.Logger.LogInformation("below the minimum");
        services.Logger.LogDebug("far below the minimum");
        services.Logger.LogWarning("at the minimum");
        services.Logger.LogError(failure, "above the minimum");

        logs.Entries.Where(entry => entry.Category == $"Plugin.type.{instanceId:N}").Select(entry => (entry.Level, entry.Message, entry.Exception))
            .Should().Equal((LogLevel.Warning, "at the minimum", null), (LogLevel.Error, "above the minimum", failure));
        logs.Entries.Should().NotContain(entry => entry.Message.Contains("minimum", StringComparison.Ordinal) && entry.Level < LogLevel.Warning);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(6)]
    [InlineData(42)]
    public async Task A_line_at_no_level_or_an_undefined_one_is_written_nowhere_and_does_not_throw(int level)
    {
        var logs = new RecordingLoggerFactory();
        var request = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), TestIdentity.GrantOf([]) with { MinimumLogLevel = (int)LogLevel.Trace });
        await using var services = TestIdentity.Services(request, new UnusedCaller(), TimeProvider.System, logs);

        var write = () => services.Logger.Log((LogLevel)level, "never written");

        write.Should().NotThrow();
        services.Logger.IsEnabled((LogLevel)level).Should().BeFalse();
        logs.Entries.Should().BeEmpty();
    }

    private static readonly PoolEgressSettings Settings = new("127.0.0.1", 1080, "user", "password", 5000, 1_048_576);

    private static PoolHostServices NewServices(IReadOnlyList<string> facades, ILoggerFactory? logs = null, PoolEgressSettings? egress = null, int cacheMaxEntries = 10_000)
    {
        var request = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("type", "path", "sha", "replica", [], true, [], 0, facades, egress, cacheMaxEntries, null));
        return TestIdentity.Services(request, new UnusedCaller(), TimeProvider.System, logs ?? new RecordingLoggerFactory());
    }

    private static object?[] Carried(IPluginHostServices host) =>
    [
        host.TryGet<IDeviceReadAccess>(),
        host.TryGet<IDeviceControlAccess>(),
        host.TryGet<IDeviceEventContribution>(),
        host.TryGet<ISceneControlAccess>(),
        host.TryGet<ISettingsStoreAccess>(),
        host.TryGet<IOAuthClientTokenAccess>(),
        host.TryGet<IPluginDistributedCache>(),
        host.TryGet<IPushDeviceAccess>(),
        host.TryGet<IWorkloadCommandSender>(),
        host.TryGet<IWorkloadObservationView>(),
        host.TryGet<IWorkloadEndpointResolver>(),
        host.TryGet<IPeerPluginInvoke>(),
    ];

    private static int HeldCount(IPluginHostServices host) =>
        new[]
        {
            host.Has<IDeviceReadAccess>(),
            host.Has<IDeviceControlAccess>(),
            host.Has<IDeviceEventContribution>(),
            host.Has<ISceneControlAccess>(),
            host.Has<ISettingsStoreAccess>(),
            host.Has<IOAuthClientTokenAccess>(),
            host.Has<IPluginDistributedCache>(),
            host.Has<IPushDeviceAccess>(),
            host.Has<IWorkloadCommandSender>(),
            host.Has<IWorkloadObservationView>(),
            host.Has<IWorkloadEndpointResolver>(),
            host.Has<IPeerPluginInvoke>(),
        }.Count(held => held);

    private sealed class RecordingStub;

    private sealed class SyncStub : IDisposable
    {
        public int Disposed { get; private set; }

        public void Dispose() => Disposed++;
    }

    private sealed class SyncStub2 : IDisposable
    {
        public int Disposed { get; private set; }

        public void Dispose() => Disposed++;
    }

    private sealed class ThrowingStub : IDisposable
    {
        public int Disposed { get; private set; }

        public void Dispose()
        {
            Disposed++;
            throw new InvalidOperationException("stub failed");
        }
    }

    private sealed class AsyncStub : IAsyncDisposable, IDisposable
    {
        public int Disposed { get; private set; }

        public int AsyncDisposed { get; private set; }

        public void Dispose() => Disposed++;

        public ValueTask DisposeAsync()
        {
            AsyncDisposed++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class UnusedCaller : IPoolCaller
    {
        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"The test made the unexpected host call {target}.");
    }
}
