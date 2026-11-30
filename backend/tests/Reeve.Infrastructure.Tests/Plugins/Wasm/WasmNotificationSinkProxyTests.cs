using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmNotificationSinkProxyTests
{
    private const string PluginTypeId = "acme.notify";

    private static (IWasmRuntime Runtime, IWasmModule Module, WasmNotificationSinkProxy Proxy) Build()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.CallAsync(module, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(string.Empty);
        return (runtime, module, new WasmNotificationSinkProxy(runtime, module, PluginTypeId));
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
    public async Task SendNotificationAsync_marshals_inputs_to_the_send_export()
    {
        var (runtime, module, proxy) = Build();
        var userId = Guid.NewGuid();

        await proxy.SendNotificationAsync("Title!", "Body!", "warning", userId, CancellationToken.None);

        await runtime.Received(1).CallAsync(
            module,
            "send",
            Arg.Is<string>(json =>
                json.Contains("Title!") && json.Contains("Body!") &&
                json.Contains("warning") && json.Contains(userId.ToString())),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendNotificationAsync_propagates_guest_delivery_failure()
    {
        var (runtime, module, proxy) = Build();
        runtime.CallAsync(module, "send", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WasmInvocationException("delivery failed"));

        var act = () => proxy.SendNotificationAsync("t", "m");

        await act.Should().ThrowAsync<WasmInvocationException>();
    }

    [Fact]
    public async Task TestNotificationAsync_parses_channel_results()
    {
        var (runtime, module, proxy) = Build();
        runtime.CallAsync(module, "test", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("[{\"channelName\":\"discord\",\"success\":true,\"errorMessage\":null}]");

        var results = await proxy.TestNotificationAsync("t", "m");

        results.Should().ContainSingle();
        results.Single().ChannelName.Should().Be("discord");
        results.Single().Success.Should().BeTrue();
    }

    [Fact]
    public async Task TestNotificationAsync_reports_guest_error_as_a_failed_channel_result()
    {
        var (runtime, module, proxy) = Build();
        runtime.CallAsync(module, "test", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WasmInvocationException("boom"));

        var results = await proxy.TestNotificationAsync("t", "m");

        results.Should().ContainSingle();
        results.Single().Success.Should().BeFalse();
        results.Single().ErrorMessage.Should().Contain("boom");
    }

    [Fact]
    public async Task DisposeAsync_disposes_the_module_and_blocks_further_use()
    {
        var (runtime, module, proxy) = Build();

        await proxy.DisposeAsync();

        runtime.Received(1).Evict(module);
        var act = () => proxy.SendNotificationAsync("t", "m");
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }
}
