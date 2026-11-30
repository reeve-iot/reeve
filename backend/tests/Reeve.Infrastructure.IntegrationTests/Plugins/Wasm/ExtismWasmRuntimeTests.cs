using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Wasm;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class ExtismWasmRuntimeTests
{
    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "workflow-block-hello.wasm"));

    private static readonly WasmModuleOptions DefaultOptions = new();

    private static ExtismWasmRuntime NewRuntime() => new(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

    [Fact]
    public void Fixture_is_present()
    {
        File.Exists(FixturePath).Should().BeTrue(
            $"the committed WASM fixture must exist at {FixturePath}");
    }

    [Fact]
    public async Task Describe_raw_json_matches_wire_contract()
    {
        using var runtime = NewRuntime();
        var module = runtime.LoadModule(FixturePath, DefaultOptions);

        var json = await runtime.CallAsync(module, "describe", "", CancellationToken.None);

        json.Should().NotBeNullOrWhiteSpace();
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("schemaVersion").GetString().Should().Be("1.0.0");
        var block = doc.RootElement.GetProperty("workflowBlocks")[0];
        block.GetProperty("blockTypeId").GetString().Should().Be("hello");
        block.GetProperty("inputs")[0].GetProperty("valueType").GetString().Should().Be("String");
    }

    [Fact]
    public async Task DescribeAsync_deserializes_into_descriptor_with_hello_block()
    {
        using var runtime = NewRuntime();
        var module = runtime.LoadModule(FixturePath, DefaultOptions);

        var descriptor = await runtime.DescribeAsync(module, CancellationToken.None);

        descriptor.Should().NotBeNull();
        descriptor.SchemaVersion.Should().Be("1.0.0");
        descriptor.WorkflowBlocks.Should().ContainSingle();

        var block = descriptor.WorkflowBlocks[0];
        block.BlockTypeId.Should().Be("hello");
        block.DisplayName.Should().Be("Hello");
        block.IsIdempotent.Should().BeTrue();

        block.Inputs.Should().ContainSingle();
        block.Inputs[0].Name.Should().Be("name");
        block.Inputs[0].Type.Should().Be(PortValueType.String);
        block.Inputs[0].IsRequired.Should().BeTrue();

        block.Outputs.Should().ContainSingle();
        block.Outputs[0].Name.Should().Be("greeting");
        block.Outputs[0].Type.Should().Be(PortValueType.String);
    }

    [Fact]
    public async Task Execute_returns_greeting()
    {
        using var runtime = NewRuntime();
        var module = runtime.LoadModule(FixturePath, DefaultOptions);

        var json = await runtime.CallAsync(
            module, "execute", "{\"blockTypeId\":\"hello\",\"inputs\":{\"name\":\"World\"}}",
            CancellationToken.None);

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("outputs").GetProperty("greeting").GetString()
            .Should().Be("Hello, World!");
    }

    [Fact]
    public async Task Execute_unknown_blockTypeId_throws_WasmInvocationException()
    {
        using var runtime = NewRuntime();
        var module = runtime.LoadModule(FixturePath, DefaultOptions);

        var act = async () => await runtime.CallAsync(
            module, "execute", "{\"blockTypeId\":\"nope\",\"inputs\":{\"name\":\"World\"}}",
            CancellationToken.None);

        (await act.Should().ThrowAsync<WasmInvocationException>())
            .Which.Message.Should().Contain("unknown blockTypeId");
    }

    [Fact]
    public async Task Execute_missing_required_input_throws_WasmInvocationException()
    {
        using var runtime = NewRuntime();
        var module = runtime.LoadModule(FixturePath, DefaultOptions);

        var act = async () => await runtime.CallAsync(
            module, "execute", "{\"blockTypeId\":\"hello\",\"inputs\":{}}",
            CancellationToken.None);

        (await act.Should().ThrowAsync<WasmInvocationException>())
            .Which.Message.Should().Contain("missing required input");
    }

    [Fact]
    public async Task Call_nonexistent_export_throws_cleanly_without_host_crash()
    {
        using var runtime = NewRuntime();
        var module = runtime.LoadModule(FixturePath, DefaultOptions);

        var act = async () => await runtime.CallAsync(
            module, "does_not_exist", "", CancellationToken.None);

        await act.Should().ThrowAsync<WasmInvocationException>();
    }

    [Fact]
    public async Task A_well_behaved_guest_runs_under_tight_sandbox_limits()
    {
        using var runtime = new ExtismWasmRuntime(
            NullLoggerFactory.Instance,
            new Reeve.Tests.Shared.Fakes.TestMeterFactory(),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry(),
            new WasmSandboxLimits { MaxMemoryPages = 64, CallTimeout = TimeSpan.FromSeconds(5) });
        var limited = runtime.LoadModule(FixturePath, DefaultOptions);

        var json = await runtime.CallAsync(limited, "describe", "", CancellationToken.None);
        json.Should().Contain("\"hello\"");
    }

    [Fact]
    public async Task Concurrent_calls_on_same_module_succeed_via_pool()
    {
        using var runtime = NewRuntime();
        var module = runtime.LoadModule(FixturePath, new WasmModuleOptions { MaxPoolSize = 4 });

        var tasks = Enumerable.Range(0, 8).Select(i => runtime.CallAsync(
            module, "execute",
            $"{{\"blockTypeId\":\"hello\",\"inputs\":{{\"name\":\"N{i}\"}}}}",
            CancellationToken.None));

        var results = await Task.WhenAll(tasks);

        for (var i = 0; i < results.Length; i++)
        {
            using var doc = JsonDocument.Parse(results[i]);
            doc.RootElement.GetProperty("outputs").GetProperty("greeting").GetString()
                .Should().Be($"Hello, N{i}!");
        }
    }
}
