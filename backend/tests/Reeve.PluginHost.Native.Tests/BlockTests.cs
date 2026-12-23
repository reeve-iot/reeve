using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class BlockTests
{
    private const string Id = "\"0b1f2a3c-1111-2222-3333-444455556666\"";
    private const string Headers = """{"Authorization":"stored","Größe":"ü"}""";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly Guid RevealHandle = Guid.Parse("7a1f2a3c-1111-2222-3333-444455556666");

    public static TheoryData<string, string, string?, string> DeclaredInputs => new()
    {
        { "count", "7", null, "7" },
        { "count", "7.0", null, "The input 'count' does not hold a value of its declared type Int." },
        { "count", "\"7\"", "String", "\"7\"" },
        { "ratio", "null", null, "null" },
        { "ratio", "1e2", null, "100" },
        { "names", "[\"a\",null]", null, "The input 'names' does not hold a value of its declared type String." },
        { "names", "[]", null, "[]" },
        { "device", "\"0B1F2A3C-1111-2222-3333-444455556666\"", null, Id },
        { "unknown", "[1.0,{\"b\":1,\"a\":2}]", null, "[1.0,{\"b\":1,\"a\":2}]" },
        { "unknown", "1.0", null, "1" },
        { "unknown", "9223372036854775808", null, "9.223372036854776E+18" },
        { "unknown", "\"grün \\u0001\\\" 😀\"", null, "gr" },
        { "unknown", "{\"a\":1,\"a\":2}", "Map<String,Int>", "{\"a\":2}" },
        { "unknown", Id, "LightDevice", Id },
        { "unknown", "1e400", "Number", "positive and negative infinity" },
    };

    public static TheoryData<string, string?, string?> Failures => new()
    {
        { "Coded", "lamp-offline", "TwinCodedException" },
        { "Coded", "", "TwinCodedException" },
        { "Coded", "  ", "TwinCodedException" },
        { "Http", null, "HttpRequestException" },
        { "TaskCancelled", null, "TaskCanceledException" },
        { "Other", null, "InvalidOperationException" },
    };

    public static TheoryData<string, string?> RefusedReveals => new()
    {
        { "reveal_refused", "secret-unresolved" },
        { "reveal_refused", " " },
        { "reveal_refused", null },
        { HostFaultCodes.PermissionDenied, null },
        { HostFaultCodes.ArgumentInvalid, null },
        { HostFaultCodes.InvalidOperation, null },
        { HostFaultCodes.NotSupported, null },
        { HostFaultCodes.LimitReached, null },
        { HostFaultCodes.HostCancelled, null },
        { PoolCallCodes.DeadlineExceeded, null },
    };

    [Fact]
    public async Task Every_value_reaches_a_native_block_under_every_type_as_it_reaches_a_dotnet_block()
    {
        await using var both = await BlockPair.StartAsync();
        var cases = Types().SelectMany(_ => Values(), (type, value) => (Type: type, Value: value)).ToList();
        var different = new List<string>();

        foreach (var some in cases.Chunk(64))
        {
            different.AddRange((await Task.WhenAll(some.Select(one => both.DifferenceAsync(Echo("v", one.Value, one.Type), $"{one.Type} <- {one.Value}")))).OfType<string>());
        }

        cases.Should().HaveCount(5760);
        different.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(DeclaredInputs))]
    public async Task An_input_has_the_type_of_the_run_or_else_the_declared_one(string name, string value, string? type, string expected)
    {
        await using var both = await BlockPair.StartAsync();

        (await both.OutcomeAsync(Echo(name, value, type))).Should().Contain(expected);
    }

    [Fact]
    public async Task A_run_names_its_node_its_owner_and_what_the_plugin_may_do()
    {
        await using var both = await BlockPair.StartAsync(permissions: ["devices.read", PluginPermissions.WorkflowsScriptHost]);
        var request = Request("block.run") with { DeclaredOutputs = ["Second", "First"] };

        var outcome = await both.OutcomeAsync(request);

        outcome.Should().Contain("\"node-1\"").And.Contain(request.ExecutionId.ToString()).And.Contain(request.UserId.ToString())
            .And.Contain("[\"Second\",\"First\"]").And.Contain("devices.read").And.Contain("2031");
        (await both.OutcomeAsync(request with { NodeId = null, DeclaredOutputs = [] })).Should().Contain("nodeId=null");
    }

    [Theory]
    [InlineData("typed", "nothing=null")]
    [InlineData("none", "The block answered no outputs.")]
    [InlineData("uncarried", BlockFaults.OutputNotCarried)]
    public async Task The_outputs_of_a_block_are_carried_by_name(string mode, string expected)
    {
        await using var both = await BlockPair.StartAsync();

        (await both.OutcomeAsync(Request("block.outputs", ("mode", Text(mode))))).Should().Contain(expected);
    }

    [Theory]
    [InlineData("null", "JsonException", "The answer of the block cannot be read: *")]
    [InlineData("list", "JsonException", "The answer of the block cannot be read: *")]
    [InlineData("empty", "JsonException", "The answer of the block cannot be read: *outputs*")]
    [InlineData("text", "JsonException", "The answer of the block cannot be read: *")]
    [InlineData("bytes", "INVALID_ARGUMENT", "*UTF-8*")]
    public async Task An_answer_that_cannot_be_read_fails_that_block_alone(string mode, string type, string message)
    {
        await using var native = await BlockPair.StartNativeAsync();

        var failure = await FailureAsync(native, Request("block.outputs", ("mode", Text(mode))));

        AssertFailed(failure, BlockFaults.KindOther, type);
        failure.Message.Should().Match(message);
        await AssertServesAsync(native);
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_failed_block_keeps_its_kind_its_code_and_its_message(string kind, string? code, string? type)
    {
        await using var both = await BlockPair.StartAsync();

        var outcome = await both.OutcomeAsync(Fail(kind, code, type));

        outcome.Should().StartWith(BlockFaults.Failed).And.Contain($"exceptionType={type}").And.EndWith(": The lamp is broken.");
    }

    [Theory]
    [InlineData("Plain", "LAMP_BROKEN", "LAMP_BROKEN", "The lamp is broken.")]
    [InlineData("Panic", null, "PANIC", "The lamp is broken.")]
    [InlineData("Unreadable", null, "JsonException", "The details of the block's failure 'The lamp is broken.' cannot be read: *")]
    public async Task A_failure_without_readable_details_fails_that_block_alone(string kind, string? code, string type, string message)
    {
        await using var native = await BlockPair.StartNativeAsync();

        var failure = await FailureAsync(native, Fail(kind, code, null));

        AssertFailed(failure, BlockFaults.KindOther, type);
        failure.Message.Should().Match(message);
        await AssertServesAsync(native);
    }

    [Fact]
    public async Task A_block_the_plugin_does_not_declare_is_unknown()
    {
        await using var both = await BlockPair.StartAsync();

        (await both.OutcomeAsync(Request("block.nowhere"))).Should().StartWith(BlockFaults.Unknown).And.Contain("'block.nowhere'");
    }

    [Theory]
    [InlineData(true, true, "plain", 1)]
    [InlineData(true, false, "stored", 1)]
    [InlineData(false, true, "stored", 0)]
    public async Task A_secret_input_is_revealed_by_the_host_when_the_run_has_a_handle(bool handle, bool answered, string expected, int calls)
    {
        await using var both = await BlockPair.StartAsync(host => host.Answer(
            BlockHostTargets.RevealSecret,
            PoolPluginJson.Default.BlockSecretRevealRequest,
            PoolPluginJson.Default.BlockSecretRevealResponse,
            (_, _) => Task.FromResult(new BlockSecretRevealResponse(answered ? new Dictionary<string, string> { ["Authorization"] = "plain" } : null))));

        var outcome = await both.OutcomeAsync(Secret() with { RevealHandle = handle ? RevealHandle : null });

        outcome.Should().Contain($"\"Authorization\":\"{expected}\"");
        both.Native.Host.Calls.Should().HaveCount(calls).And.Equal(both.Twin.Host.Calls);
    }

    [Theory]
    [MemberData(nameof(RefusedReveals))]
    public async Task A_refused_secret_fails_the_block_or_is_handled_by_it_like_in_dotnet(string code, string? workflowCode)
    {
        await using var both = await BlockPair.StartAsync(host => host.Answer(
            BlockHostTargets.RevealSecret,
            PoolPluginJson.Default.BlockSecretRevealRequest,
            PoolPluginJson.Default.BlockSecretRevealResponse,
            (_, _) => throw new PoolCallException(code, "The secret was refused.", DataOf(workflowCode))));

        var raised = await both.OutcomeAsync(Secret(("raise", "true")));
        var handled = await both.OutcomeAsync(Secret());

        raised.Should().StartWith(code == HostFaultCodes.HostCancelled ? PluginCallCodes.PluginFailed : BlockFaults.Failed);
        handled.Should().Contain($"workflowCode={(string.IsNullOrWhiteSpace(workflowCode) ? "null" : Text(workflowCode))}");
    }

    [Fact]
    public async Task Two_secrets_of_one_run_are_revealed_one_after_the_other()
    {
        var reveals = new Dictionary<HostScript, HeldReveal>();
        await using var both = await BlockPair.StartAsync(host => reveals[host] = new HeldReveal(host));

        foreach (var side in both.Sides)
        {
            var held = reveals[side.Host];
            var running = side.ExecuteAsync(Secret(("twice", "true")));
            await held.Entered.Task.WaitAsync(HangGuard);
            held.Calls.Should().Be(1);
            held.Release.SetResult();

            (await running.WaitAsync(HangGuard)).Outputs["values"].GetArrayLength().Should().Be(2);
            held.Calls.Should().Be(2);
            held.Most.Should().Be(1);
        }
    }

    [Fact]
    public async Task A_cancelled_run_is_answered_at_once_and_its_late_answer_is_dropped()
    {
        await using var both = await BlockPair.StartAsync();

        foreach (var side in both.Sides)
        {
            await CancelAsync(side, Request("block.wait"), side.WaitForLogAsync("waiting"));

            await side.WaitForLogAsync("cancelled");
            await AssertServesAsync(side);
        }
    }

    [Fact]
    public async Task A_cancelled_run_does_not_wait_for_a_block_that_does_not_look()
    {
        await using var both = await BlockPair.StartAsync();
        var meeting = Request("block.meet", ("count", "2"));

        foreach (var side in both.Sides)
        {
            await CancelAsync(side, meeting, side.WaitForLogAsync("arrived"));

            (await side.ExecuteAsync(meeting).WaitAsync(HangGuard)).Outputs["met"].GetBoolean().Should().BeTrue("the cancelled block still waits for the second one");
        }
    }

    [Fact]
    public async Task A_secret_asked_for_when_the_run_is_cancelled_is_given_up_at_the_host_too()
    {
        var reveals = new Dictionary<HostScript, HeldReveal>();
        await using var both = await BlockPair.StartAsync(host => reveals[host] = new HeldReveal(host));

        foreach (var side in both.Sides)
        {
            var held = reveals[side.Host];

            await CancelAsync(side, Secret(), held.Entered.Task);

            await held.Cancelled.Task.WaitAsync(HangGuard);
            await side.WaitForLogAsync("The secret was refused, the run was given up: True");
            await AssertServesAsync(side);
        }
    }

    [Fact]
    public async Task A_run_that_is_over_reveals_no_secret()
    {
        await using var native = await BlockPair.StartNativeAsync("block.secret_after_reply", "block.what_came_after_reply");

        await native.ExecuteAsync(Request("block.secret_after_reply") with { RevealHandle = RevealHandle });
        var after = await native.ExecuteAsync(Request("block.what_came_after_reply")).WaitAsync(HangGuard);

        after.Outputs["error"].GetString().Should().Be("INVALID_STATE");
        native.Host.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_hundred_blocks_that_block_their_threads_run_at_once()
    {
        await using var both = await BlockPair.StartAsync();

        foreach (var side in both.Sides)
        {
            var met = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => side.ExecuteAsync(Request("block.meet", ("count", "100"))))).WaitAsync(HangGuard);

            met.Should().OnlyContain(answer => answer.Outputs["met"].GetBoolean());
        }
    }

    private static IEnumerable<string> Types() =>
        from atom in new[] { "String", "Number", "Int", "Boolean", "DateTime", "Json", "Device", "Room", "Scene", "Whatever" }
        from nullable in new[] { false, true }
        let term = PortTerm.Atom(atom, nullable)
        from type in new[] { term, PortTerm.CollectionOf(term, false), PortTerm.MapOf(term, true), PortTerm.CollectionOf(PortTerm.CollectionOf(term, nullable), false) }
        select type.ToString();

    private static IEnumerable<string> Values()
    {
        string[] plain =
        [
            "null", "-9223372036854775808", "\"text\"", "\"\"", "1", "1.5", "1e2", "9223372036854775808", "true",
            "\"2026-01-02T03:04:05Z\"", "\"2026-01-02T03:04:05+02:00\"", "\"2026-01-02T03:04:05\"", "\"2026-01-02\"",
            Id, "\"0B1F2A3C111122223333444455556666\"", """{"a":1}""", "{}", "[]",
        ];
        return new Func<string, string>[] { value => value, value => $"[{value}]", value => $$"""{"k":{{value}}}""", value => $"[[{value}]]" }.SelectMany(plain.Select);
    }

    private static BlockExecuteRequest Request(string block, params (string Name, string Json)[] inputs) =>
        new(
            block,
            inputs.ToDictionary(input => input.Name, input => JsonElement.Parse(input.Json)),
            "node-1",
            Guid.NewGuid(),
            Guid.NewGuid(),
            [],
            null,
            null,
            new DateTimeOffset(2031, 6, 1, 8, 0, 0, TimeSpan.Zero));

    private static BlockExecuteRequest Echo(string name, string value, string? type) =>
        Request("block.echo", (name, value)) with { InputTypes = type is null ? null : new Dictionary<string, string> { [name] = type } };

    private static BlockExecuteRequest Fail(string kind, string? code, string? type) =>
        Request("block.fail", ("kind", Text(kind)), ("code", Text(code)), ("type", Text(type)), ("message", Text("The lamp is broken.")));

    private static BlockExecuteRequest Secret(params (string Name, string Json)[] more) =>
        Request("block.secret", [("input", "\"headers\""), ("headers", Headers), .. more]) with { RevealHandle = RevealHandle };

    private static string Text(string? value) => JsonSerializer.Serialize(value);

    private static Dictionary<string, string> DataOf(string? workflowCode)
    {
        var data = new Dictionary<string, string> { [HostFaultData.Permission] = "secrets" };
        if (workflowCode is not null)
        {
            data[BlockFaults.WorkflowCodeKey] = workflowCode;
        }

        return data;
    }

    private static async Task CancelAsync(PluginRig side, BlockExecuteRequest request, Task running)
    {
        using var cancel = new CancellationTokenSource();
        var call = side.ExecuteAsync(request, cancel.Token);
        await running.WaitAsync(HangGuard);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(HangGuard));
    }

    private static Task<PoolCallException> FailureAsync(PluginRig side, BlockExecuteRequest request) =>
        Assert.ThrowsAsync<PoolCallException>(() => side.ExecuteAsync(request));

    private static void AssertFailed(PoolCallException failure, string kind, string type)
    {
        failure.Code.Should().Be(BlockFaults.Failed);
        failure.Data.Should().BeEquivalentTo(new Dictionary<string, string> { [BlockFaults.KindKey] = kind, [BlockFaults.ExceptionTypeKey] = type });
    }

    private static async Task AssertServesAsync(PluginRig side) =>
        (await side.ExecuteAsync(Echo("count", "1", null))).Outputs["count"].GetInt32().Should().Be(1);

    private sealed class HeldReveal
    {
        private int calls;
        private int running;

        public HeldReveal(HostScript host) => host.Answer(
            BlockHostTargets.RevealSecret,
            PoolPluginJson.Default.BlockSecretRevealRequest,
            PoolPluginJson.Default.BlockSecretRevealResponse,
            AnswerAsync);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls => calls;

        public int Most { get; private set; }

        private async Task<BlockSecretRevealResponse> AnswerAsync(BlockSecretRevealRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            Most = Math.Max(Most, Interlocked.Increment(ref running));
            Entered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled.SetResult();
                throw;
            }

            Interlocked.Decrement(ref running);
            return new BlockSecretRevealResponse(new Dictionary<string, string> { ["Authorization"] = "plain" });
        }
    }
}

internal sealed class BlockPair(PluginRig twin, PluginRig native) : IAsyncDisposable
{
    public PluginRig Twin => twin;

    public PluginRig Native => native;

    public IReadOnlyList<PluginRig> Sides => [twin, native];

    public static async Task<BlockPair> StartAsync(Action<HostScript>? script = null, IReadOnlyList<string>? permissions = null)
    {
        var subject = Guid.NewGuid();
        return new BlockPair(
            await PluginRig.StartTwinAsync(script, subject, permissions ?? []),
            await PluginRig.StartNativeAsync(script, subject, permissions ?? []));
    }

    public static Task<PluginRig> StartNativeAsync(params string[] extraBlocks) =>
        PluginRig.StartNativeAsync(null, Guid.NewGuid(), [], extraBlocks);

    public async Task<string> OutcomeAsync(BlockExecuteRequest request)
    {
        var expected = await OutcomeAsync(twin, request);
        (await OutcomeAsync(native, request)).Should().Be(expected);
        return expected;
    }

    public async Task<string?> DifferenceAsync(BlockExecuteRequest request, string name)
    {
        var expected = await OutcomeAsync(twin, request);
        var actual = await OutcomeAsync(native, request);
        return expected == actual ? null : $"{name}: .NET {expected} | native {actual}";
    }

    public async ValueTask DisposeAsync()
    {
        await twin.DisposeAsync();
        await native.DisposeAsync();
    }

    private static async Task<string> OutcomeAsync(PluginRig side, BlockExecuteRequest request)
    {
        try
        {
            return Joined((await side.ExecuteAsync(request)).Outputs.Select(output => (output.Key, output.Value.GetRawText())));
        }
        catch (PoolCallException exception)
        {
            return $"{exception.Code} {Joined(exception.Data.Select(entry => (entry.Key, entry.Value)))}: {exception.Message}";
        }
    }

    private static string Joined(IEnumerable<(string Name, string Value)> entries) =>
        string.Join(", ", entries.OrderBy(entry => entry.Name, StringComparer.Ordinal).Select(entry => $"{entry.Name}={entry.Value}"));
}

internal static class BlockRuns
{
    public static Task<BlockExecuteResponse> ExecuteAsync(this PluginRig side, BlockExecuteRequest request, CancellationToken cancellationToken = default) =>
        side.CallAsync(BlockTargets.Execute, request, PoolPluginJson.Default.BlockExecuteRequest, PoolPluginJson.Default.BlockExecuteResponse, cancellationToken);
}
