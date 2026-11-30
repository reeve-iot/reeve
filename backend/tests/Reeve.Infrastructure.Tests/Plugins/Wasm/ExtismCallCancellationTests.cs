using Extism.Sdk;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class ExtismCallCancellationTests
{
    private const string PluginTypeId = "reeve.example.cache-probe";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "cache-probe.wasm"));

    private static void RequireRealFixture()
    {
        var isRealModule = false;
        try
        {
            using var fs = File.OpenRead(FixturePath);
            var header = new byte[4];
            isRealModule = fs.Read(header, 0, 4) == 4
                && header[0] == 0x00 && header[1] == 0x61 && header[2] == 0x73 && header[3] == 0x6D;
        }
        catch (IOException)
        {
        }

        Assert.True(isRealModule, $"WASM fixture '{Path.GetFileName(FixturePath)}' is missing or not a WebAssembly module.");
    }

    [Fact]
    public void A_failure_once_the_calls_token_is_cancelled_is_a_cancellation_carrying_that_token()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var extism = new ExtismException("timeout");

        var failure = ExtismWasmRuntime.CallFailure("test", extism, cts.Token);

        failure.Should().BeOfType<OperationCanceledException>().Which.CancellationToken.Should().Be(cts.Token);
        failure.InnerException.Should().BeSameAs(extism);
    }

    [Fact]
    public void A_timeout_while_the_calls_token_is_live_is_the_guests_failure()
    {
        var failure = ExtismWasmRuntime.CallFailure("test", new ExtismException("timeout"), CancellationToken.None);

        var invocation = failure.Should().BeOfType<WasmInvocationException>().Which;
        invocation.ExportName.Should().Be("test");
        invocation.Message.Should().Contain("timeout");
    }

    [Fact]
    public void A_guest_error_while_the_calls_token_is_live_is_the_guests_failure()
    {
        var failure = ExtismWasmRuntime.CallFailure(
            "test", new ExtismException("Plugin-originated error: boom"), CancellationToken.None);

        failure.Should().BeOfType<WasmInvocationException>().Which.Message.Should().Contain("boom");
    }

    [Fact]
    public async Task A_call_whose_token_is_cancelled_inside_a_host_import_throws_a_cancellation_carrying_that_token()
    {
        RequireRealFixture();

        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        using var cts = new CancellationTokenSource();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns(new CancellingCache(cts));

        var module = runtime.LoadModule(FixturePath, new WasmModuleOptions { HostServices = host });
        await using var sink = new WasmNotificationSinkProxy(runtime, module, PluginTypeId);

        var act = () => sink.TestNotificationAsync("t", "m", cancellationToken: cts.Token);

        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(cts.Token);
        cts.IsCancellationRequested.Should().BeTrue("the guest reached the host import, which cancelled the token");
    }

    [Fact]
    public async Task A_call_that_overruns_the_modules_own_timeout_is_the_guests_failure()
    {
        RequireRealFixture();

        using var runtime = new ExtismWasmRuntime(
            NullLoggerFactory.Instance,
            new Reeve.Tests.Shared.Fakes.TestMeterFactory(),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry(),
            WasmSandboxLimits.Default with { CallTimeout = TimeSpan.FromMilliseconds(200) });
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns(new SlowCache());

        var module = runtime.LoadModule(FixturePath, new WasmModuleOptions { HostServices = host });
        await using var sink = new WasmNotificationSinkProxy(runtime, module, PluginTypeId);

        var results = await sink.TestNotificationAsync("t", "m", cancellationToken: CancellationToken.None);

        results.Should().ContainSingle().Which.Success.Should().BeFalse();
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

    private sealed class SlowCache : IPluginDistributedCache
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string key, CancellationToken ct)
            => Task.FromResult(_store.TryGetValue(key, out var v) ? v : null);

        public Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
        {
            Thread.Sleep(1000);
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
