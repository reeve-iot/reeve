using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmCallCancellationProbeTests(ITestOutputHelper output)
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
    public async Task A_call_cancelled_while_the_guest_is_inside_a_host_import_is_a_cancellation_and_does_not_crash_the_host()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime);

        using var cts = new CancellationTokenSource();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns(new CancellingCache(cts));

        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms(PluginPermissions.Cache), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        IReadOnlyCollection<NotificationChannelResult>? results = null;
        var thrown = await Record.ExceptionAsync(async () =>
        {
            results = await plugin.TestNotificationAsync("t", "m", cancellationToken: cts.Token);
        });

        var channels = string.Join(", ", (results ?? []).Select(r => $"channel={r.ChannelName} success={r.Success} error={r.ErrorMessage}"));
        output.WriteLine($"thrown={thrown?.GetType().FullName} message={thrown?.Message} results=[{channels}]");

        cts.IsCancellationRequested.Should().BeTrue("the guest reached the host import, which cancelled the token");
        thrown.Should().BeAssignableTo<OperationCanceledException>()
            .Which.CancellationToken.Should().Be(cts.Token);
        results.Should().BeNull();
    }

    private sealed class CancellingCache(CancellationTokenSource cts) : IPluginDistributedCache
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string key, CancellationToken ct)
            => Task.FromResult(_store.TryGetValue(key, out var v) ? v : null);

        public Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
        {
            cts.Cancel();
            Thread.Sleep(200);
            _store[key] = value;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
            => Task.FromResult(_store.TryAdd(key, value));

        public Task<string?> GetDeleteAsync(string key, CancellationToken ct)
        {
            _store.Remove(key, out var v);
            return Task.FromResult(v);
        }

        public Task RemoveAsync(string key, CancellationToken ct)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
    }
}
