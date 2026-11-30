using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmCacheCapabilityEndToEndTests
{
    private const string PluginTypeId = "reeve.example.cache-probe";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "cache-probe.wasm"));

    private static PluginManifestPermissions Perms(params string[] codes) =>
        new(codes, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static async Task<WasmPluginDescriptor> DescribeFixtureAsync(ExtismWasmRuntime runtime)
    {
        var probe = runtime.LoadModule(FixturePath, new WasmModuleOptions());
        return await runtime.DescribeAsync(probe, CancellationToken.None);
    }

    [Fact]
    public void Fixture_is_present()
    {
        File.Exists(FixturePath).Should().BeTrue($"the committed cache-probe fixture must exist at {FixturePath}");
    }

    [Fact]
    public async Task Describe_reports_a_cache_requesting_notification_sink()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var descriptor = await DescribeFixtureAsync(runtime);

        descriptor.Kind.Should().Be(WasmPluginKind.NotificationSink);
        descriptor.RequestedPermissions.Should().Contain("cache");
    }

    [Fact]
    public async Task Granted_cache_round_trips_set_then_get_through_real_libextism()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime);

        var cache = new FakeDistributedCache();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns(cache);

        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms(PluginPermissions.Cache), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        var results = await plugin.TestNotificationAsync("t", "m");

        results.Should().ContainSingle();
        var channel = results.Single();
        channel.Success.Should().BeTrue("the value must round-trip when the cache capability is granted");
        channel.ChannelName.Should().Be("cache:42");
        cache.Store.Should().ContainKey("probe").WhoseValue.Should().Be("42",
            "the guest's cacheSet must have written through to the host's IPluginDistributedCache");
    }

    [Fact]
    public async Task Ungranted_cache_is_denied_at_the_boundary()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime);

        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns((IPluginDistributedCache?)null);

        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms(), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        var results = await plugin.TestNotificationAsync("t", "m");

        results.Should().ContainSingle();
        var channel = results.Single();
        channel.Success.Should().BeFalse("an ungranted cache capability must be denied at the host boundary");
        channel.ErrorMessage.Should().Contain("permission_denied");
        channel.ErrorMessage.Should().Contain(PluginPermissions.Cache);
    }

    private sealed class FakeDistributedCache : IPluginDistributedCache
    {
        public Dictionary<string, string> Store { get; } = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string key, CancellationToken ct)
            => Task.FromResult(Store.TryGetValue(key, out var v) ? v : null);

        public Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
        {
            Store[key] = value;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
            => Task.FromResult(Store.TryAdd(key, value));

        public Task<string?> GetDeleteAsync(string key, CancellationToken ct)
        {
            Store.Remove(key, out var v);
            return Task.FromResult(v);
        }

        public Task RemoveAsync(string key, CancellationToken ct)
        {
            Store.Remove(key);
            return Task.CompletedTask;
        }
    }
}
