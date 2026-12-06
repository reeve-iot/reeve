using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class ExtismWasmRuntimeEvictionTests : IDisposable
{
    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "cache-probe.wasm"));

    private static readonly string HttpProbePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "http-endpoint-cache-probe.wasm"));

    private readonly string _dir = Directory.CreateTempSubdirectory("reeve-wasm-evict-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static void RequireRealFixture(string? fixturePath = null)
    {
        fixturePath ??= FixturePath;
        var isRealModule = false;
        try
        {
            using var fs = File.OpenRead(fixturePath);
            var header = new byte[4];
            isRealModule = fs.Read(header, 0, 4) == 4
                && header[0] == 0x00 && header[1] == 0x61 && header[2] == 0x73 && header[3] == 0x6D;
        }
        catch (IOException)
        {
        }

        Assert.True(isRealModule, $"WASM fixture '{Path.GetFileName(fixturePath)}' is missing or not a WebAssembly module.");
    }

    private string Rebuild(int generation)
    {
        var path = Path.Combine(_dir, "plugin.wasm");
        File.Copy(FixturePath, path, overwrite: true);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(generation));
        return path;
    }

    [Fact]
    public async Task Replacing_a_plugin_repeatedly_leaves_one_cached_module_and_releases_every_replaced_one()
    {
        RequireRealFixture();
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        IWasmModule? previous = null;
        var replaced = new List<IWasmModule>();
        for (var generation = 1; generation <= 5; generation++)
        {
            var current = runtime.LoadModule(Rebuild(generation), new WasmModuleOptions());
            await runtime.DescribeAsync(current, CancellationToken.None);
            if (previous is not null)
            {
                runtime.Evict(previous);
                replaced.Add(previous);
            }

            previous = current;
            runtime.CachedModuleCount.Should().Be(1);
        }

        replaced.Should().NotBeEmpty().And.OnlyContain(m => ((ExtismWasmRuntime.ModuleHandle)m).IsDisposed);
        var act = () => runtime.CallAsync(replaced[0], "describe", string.Empty, CancellationToken.None);
        await act.Should().ThrowAsync<ObjectDisposedException>();
        (await runtime.DescribeAsync(previous!, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public void Evicting_the_last_module_empties_the_cache_and_evicting_it_again_changes_nothing()
    {
        RequireRealFixture();
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var module = runtime.LoadModule(Rebuild(1), new WasmModuleOptions());

        runtime.Evict(module);
        runtime.Evict(module);

        runtime.CachedModuleCount.Should().Be(0);
        ((ExtismWasmRuntime.ModuleHandle)module).IsDisposed.Should().BeTrue();
    }

    [Fact]
    public void Evicting_an_older_module_leaves_the_rebuilt_files_module_cached_and_usable()
    {
        RequireRealFixture();
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var older = runtime.LoadModule(Rebuild(1), new WasmModuleOptions());
        var newer = runtime.LoadModule(Rebuild(2), new WasmModuleOptions());

        runtime.Evict(older);

        runtime.CachedModuleCount.Should().Be(1);
        ((ExtismWasmRuntime.ModuleHandle)newer).IsDisposed.Should().BeFalse();
        runtime.LoadModule(Rebuild(2), new WasmModuleOptions()).Should().BeSameAs(newer);
    }

    [Fact]
    public async Task A_module_two_loads_share_survives_the_first_owner_releasing_it()
    {
        RequireRealFixture();
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var path = Rebuild(1);
        var first = runtime.LoadModule(path, new WasmModuleOptions());
        var second = runtime.LoadModule(path, new WasmModuleOptions());
        second.Should().BeSameAs(first);

        runtime.Evict(first);

        (await runtime.DescribeAsync(second, CancellationToken.None)).Should().NotBeNull();
        runtime.CachedModuleCount.Should().Be(1);
        runtime.Evict(second);
        runtime.CachedModuleCount.Should().Be(0);
        ((ExtismWasmRuntime.ModuleHandle)second).IsDisposed.Should().BeTrue();
    }

    [Fact]
    public void A_repeated_evict_of_an_old_handle_leaves_the_handle_recompiled_under_the_same_key()
    {
        RequireRealFixture();
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var path = Rebuild(1);

        var first = runtime.LoadModule(path, new WasmModuleOptions());
        runtime.Evict(first);
        var second = runtime.LoadModule(path, new WasmModuleOptions());
        runtime.Evict(first);

        second.Should().NotBeSameAs(first);
        runtime.CachedModuleCount.Should().Be(1);
        ((ExtismWasmRuntime.ModuleHandle)second).IsDisposed.Should().BeFalse();
        runtime.LoadModule(path, new WasmModuleOptions()).Should().BeSameAs(second);
    }

    [Fact]
    public void The_cached_module_gauge_reads_the_modules_in_the_cache()
    {
        RequireRealFixture();
        using var meters = new TestMeterFactory();
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, meters, new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var observed = new List<int>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == ExtismWasmRuntime.CachedModulesGauge && meters.Created.Contains(instrument.Meter))
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>((_, value, _, _) => observed.Add(value));
        listener.Start();

        var first = runtime.LoadModule(Rebuild(1), new WasmModuleOptions());
        var second = runtime.LoadModule(Rebuild(2), new WasmModuleOptions());
        listener.RecordObservableInstruments();
        runtime.Evict(first);
        listener.RecordObservableInstruments();

        observed.Should().Equal(2, 1);
        runtime.Evict(second);
    }

    [Fact]
    public async Task A_module_evicted_while_a_call_runs_is_released_only_after_that_call_returns()
    {
        RequireRealFixture();
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns(new HoldingCache(entered, release));
        var module = runtime.LoadModule(FixturePath, new WasmModuleOptions { HostServices = host });
        var handle = (ExtismWasmRuntime.ModuleHandle)module;
        await using var sink = new WasmNotificationSinkProxy(runtime, module, "reeve.example.cache-probe");

        var running = Task.Run(() => sink.TestNotificationAsync("t", "m"));
        try
        {
            entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the guest reached the host import");

            runtime.Evict(module);

            handle.IsDisposed.Should().BeFalse("a call is still running on it");
            var late = () => runtime.CallAsync(module, "describe", string.Empty, CancellationToken.None);
            await late.Should().ThrowAsync<ObjectDisposedException>("a retired module takes no new call");
        }
        finally
        {
            release.Set();
        }

        await running.WaitAsync(TimeSpan.FromSeconds(30));
        handle.IsDisposed.Should().BeTrue("the last call returned");
    }

    [Fact]
    public async Task Runtime_shutdown_with_an_in_flight_lease_defers_module_release_until_the_lease_is_released()
    {
        RequireRealFixture();
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var module = runtime.LoadModule(Rebuild(1), new WasmModuleOptions());
        var handle = (ExtismWasmRuntime.ModuleHandle)module;

        handle.TryEnter().Should().BeTrue("the lease starts");

        runtime.Dispose();

        handle.IsDisposed.Should().BeFalse("a lease is still held");

        var callAct = async () => await runtime.CallAsync(module, "describe", string.Empty, CancellationToken.None);
        await callAct.Should().ThrowAsync<ObjectDisposedException>();

        var loadAct = () => runtime.LoadModule(Rebuild(1), new WasmModuleOptions());
        loadAct.Should().Throw<ObjectDisposedException>();

        handle.Exit();

        handle.IsDisposed.Should().BeTrue("the last lease returned");

        runtime.Evict(module);
    }

    [Fact]
    public async Task Http_endpoint_proxy_disposed_mid_call_retires_the_module_only_after_that_call_returns()
    {
        RequireRealFixture(HttpProbePath);
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns(new HoldingCache(entered, release));
        var module = runtime.LoadModule(HttpProbePath, new WasmModuleOptions { HostServices = host });
        var handle = (ExtismWasmRuntime.ModuleHandle)module;
        await using var proxy = new WasmHttpEndpointProxy(runtime, module, "reeve.example.cache-probe-http");

        var running = Task.Run(() => proxy.HandleRequestAsync(
            new HttpEndpointRequest("GET", "test", null, new Dictionary<string, string>(), null),
            CancellationToken.None));
        try
        {
            entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the guest reached the host import");

            await proxy.DisposeAsync();

            handle.IsDisposed.Should().BeFalse("a call is still running on it");
            var late = () => proxy.HandleRequestAsync(
                new HttpEndpointRequest("GET", "x", null, new Dictionary<string, string>(), null),
                CancellationToken.None);
            await late.Should().ThrowAsync<ObjectDisposedException>("a retired module takes no new call");
        }
        finally
        {
            release.Set();
        }

        await running.WaitAsync(TimeSpan.FromSeconds(30));
        handle.IsDisposed.Should().BeTrue("the last call returned");
    }

    private sealed class HoldingCache(ManualResetEventSlim entered, ManualResetEventSlim release) : IPluginDistributedCache
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string key, CancellationToken ct)
            => Task.FromResult(_store.TryGetValue(key, out var v) ? v : null);

        public Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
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
