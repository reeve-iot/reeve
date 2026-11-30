using System.Collections.Generic;
using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmHttpEndpointProxyTests
{
    private const string PluginTypeId = "acme.endpoint";

    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    private static (IWasmRuntime Runtime, IWasmModule Module, WasmHttpEndpointProxy Proxy) Build()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.CallAsync(module, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(string.Empty);
        return (runtime, module, new WasmHttpEndpointProxy(runtime, module, PluginTypeId));
    }

    [Fact]
    public async Task StartAsync_instantiates_via_describe_and_reports_healthy()
    {
        var (runtime, module, proxy) = Build();

        proxy.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);

        await proxy.StartAsync(CancellationToken.None);

        await runtime.Received(1).CallAsync(module, "describe", string.Empty, Arg.Any<CancellationToken>());
        proxy.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task HandleRequestAsync_marshals_request_to_the_handle_request_export()
    {
        var (runtime, module, proxy) = Build();
        runtime.CallAsync(module, "handle_request", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("{\"status\":200,\"headers\":{},\"body\":\"pong\"}");

        var headers = new Dictionary<string, string> { ["X-Trace"] = "abc" };
        var request = new HttpEndpointRequest("GET", "ping", "n=1", headers, null);

        var response = await proxy.HandleRequestAsync(request, CancellationToken.None);

        await runtime.Received(1).CallAsync(
            module,
            "handle_request",
            Arg.Is<string>(json =>
                json.Contains("GET") && json.Contains("ping") &&
                json.Contains("n=1") && json.Contains("X-Trace")),
            Arg.Any<CancellationToken>());
        response.Status.Should().Be(200);
        response.Body.Should().Be("pong");
    }

    [Fact]
    public async Task HandleRequestAsync_returns_response_headers_from_the_guest()
    {
        var (runtime, module, proxy) = Build();
        runtime.CallAsync(module, "handle_request", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("{\"status\":201,\"headers\":{\"Content-Type\":\"application/json\"},\"body\":\"{}\"}");

        var response = await proxy.HandleRequestAsync(
            new HttpEndpointRequest("POST", "items", null, NoHeaders, "{}"), CancellationToken.None);

        response.Status.Should().Be(201);
        response.Headers.Should().ContainKey("Content-Type").WhoseValue.Should().Be("application/json");
    }

    [Fact]
    public async Task HandleRequestAsync_turns_guest_error_into_a_500_response()
    {
        var (runtime, module, proxy) = Build();
        runtime.CallAsync(module, "handle_request", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WasmInvocationException("boom"));

        var response = await proxy.HandleRequestAsync(
            new HttpEndpointRequest("GET", "x", null, NoHeaders, null), CancellationToken.None);

        response.Status.Should().Be(500);
    }

    [Fact]
    public async Task HandleRequestAsync_turns_malformed_guest_json_into_a_500_response()
    {
        var (runtime, module, proxy) = Build();
        runtime.CallAsync(module, "handle_request", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("not json at all");

        var response = await proxy.HandleRequestAsync(
            new HttpEndpointRequest("GET", "x", null, NoHeaders, null), CancellationToken.None);

        response.Status.Should().Be(500);
    }

    [Fact]
    public async Task DisposeAsync_disposes_the_module_and_blocks_further_use()
    {
        var (runtime, module, proxy) = Build();

        await proxy.DisposeAsync();

        runtime.Received(1).Evict(module);
        var act = () => proxy.HandleRequestAsync(
            new HttpEndpointRequest("GET", "x", null, NoHeaders, null), CancellationToken.None);
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task DisposeAsync_retires_a_module_only_after_an_in_flight_call_returns()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = new GatedModule();
        var runtime = new GatedRuntime(module, entered, release);
        var proxy = new WasmHttpEndpointProxy(runtime, module, PluginTypeId);

        var call = proxy.HandleRequestAsync(
            new HttpEndpointRequest("GET", "x", null, NoHeaders, null), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await proxy.DisposeAsync();

        module.Disposed.Should().BeFalse();
        release.SetResult();
        await call.WaitAsync(TimeSpan.FromSeconds(10));
        module.Disposed.Should().BeTrue();
        var later = () => proxy.HandleRequestAsync(
            new HttpEndpointRequest("GET", "x", null, NoHeaders, null), CancellationToken.None);
        await later.Should().ThrowAsync<ObjectDisposedException>();
    }

    private sealed class GatedModule : IWasmModule
    {
        public string SourcePath => "gated";
        public bool Disposed { get; set; }
    }

    private sealed class GatedRuntime(
        GatedModule module,
        TaskCompletionSource entered,
        TaskCompletionSource release) : IWasmRuntime
    {
        private int _active;
        private bool _retired;
        public IWasmModule LoadModule(string wasmFilePath, WasmModuleOptions options) => module;
        public void Evict(IWasmModule candidate)
        {
            candidate.Should().BeSameAs(module);
            _retired = true;
            if (Volatile.Read(ref _active) == 0) module.Disposed = true;
        }
        public async Task<string> CallAsync(IWasmModule candidate, string exportName, string inputJson, CancellationToken ct)
        {
            if (_retired) throw new ObjectDisposedException(nameof(IWasmModule));
            Interlocked.Increment(ref _active);
            entered.TrySetResult();
            try
            {
                await release.Task.WaitAsync(ct);
                return "{\"status\":200}";
            }
            finally
            {
                if (Interlocked.Decrement(ref _active) == 0 && _retired) module.Disposed = true;
            }
        }
        public Task<WasmPluginDescriptor> DescribeAsync(IWasmModule candidate, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
