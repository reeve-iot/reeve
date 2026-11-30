using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmPythonCapabilityEndToEndTests
{
    private const string PluginTypeId = "reeve.python.cache-probe";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "python-cache-probe.wasm"));

    private static PluginManifestPermissions Perms(params string[] codes) =>
        new(codes, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static async Task<WasmPluginDescriptor> DescribeAsync(ExtismWasmRuntime runtime)
    {
        File.Exists(FixturePath).Should().BeTrue($"the committed python-cache-probe fixture must exist at {FixturePath}");
        var probe = runtime.LoadModule(FixturePath, new WasmModuleOptions());
        return await runtime.DescribeAsync(probe, CancellationToken.None);
    }

    [Fact]
    public async Task Describe_reports_a_cache_requesting_python_notification_sink()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var descriptor = await DescribeAsync(runtime);

        descriptor.Kind.Should().Be(WasmPluginKind.NotificationSink);
        descriptor.RequestedPermissions.Should().Contain(PluginPermissions.Cache);
    }

    [Fact]
    public async Task Granted_cache_round_trips_through_python_wasm()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeAsync(runtime);

        var cache = new FakeDistributedCache();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns(cache);

        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms(PluginPermissions.Cache), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        var results = await plugin.TestNotificationAsync("t", "m");

        results.Should().ContainSingle();
        results.Single().Success.Should().BeTrue("the cache capability is granted, so the host answers the guest's cache_get");
    }

    [Fact]
    public async Task Ungranted_cache_is_permission_denied_through_python_wasm()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeAsync(runtime);

        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns((IPluginDistributedCache?)null);

        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms(), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        var results = await plugin.TestNotificationAsync("t", "m");

        results.Should().ContainSingle();
        var channel = results.Single();
        channel.Success.Should().BeFalse("an ungranted cache capability must be denied at the host boundary");
        (channel.ErrorMessage ?? string.Empty).Should().Contain("permission_denied").And.Contain(PluginPermissions.Cache);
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
