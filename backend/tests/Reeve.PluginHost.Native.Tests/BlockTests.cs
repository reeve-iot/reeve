using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class BlockTests(NativeBuild build) : BehaviourTests(build)
{
    private const string Id = "\"0b1f2a3c-1111-2222-3333-444455556666\"";
    private const string Headers = """{"Authorization":"stored","Größe":"ü"}""";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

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
        { "unknown", "[1.0,{\"a\":2}]", null, "[1.0,{\"a\":2}]" },
        { "unknown", "1.0", null, "1" },
        { "unknown", "9223372036854775808", null, "9.223372036854776E18" },
        { "unknown", "\"grün \\u0001\\\" 😀\"", null, "grün" },
        { "unknown", "{\"a\":1,\"a\":2}", "Map<String,Int>", "{\"a\":2}" },
        { "unknown", Id, "LightDevice", Id },
    };

    public static TheoryData<string, string?, string> Failures => new()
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
    public async Task Every_value_reaches_the_block_under_every_type()
    {
        var cases = Types().SelectMany(_ => Values(), (type, value) => (Type: type, Value: value)).ToList();
        cases.Should().HaveCount(5760);

        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            foreach (var (type, value) in cases)
            {
                await ExecuteAsync(plugin, Echo("v", value, type));
            }
        });

        var refused = lines.Count(line => line.Contains("does not hold a value of its declared type", StringComparison.Ordinal));
        var answered = lines.Count(line => line.StartsWith($"answer {BlockTargets.Execute}", StringComparison.Ordinal));
        (refused + answered).Should().Be(5760);
        refused.Should().BePositive();
        answered.Should().BePositive();
    }

    [Theory]
    [MemberData(nameof(DeclaredInputs))]
    public async Task An_input_has_the_type_of_the_run_or_else_the_declared_one(string name, string value, string? type, string expected) =>
        (await SameRunAsync(Echo(name, value, type))).Should().Contain(expected);

    [Fact]
    public async Task A_run_names_its_node_its_owner_and_the_time_of_the_host()
    {
        var request = Request("block.run") with { DeclaredOutputs = ["Second", "First"] };

        var outcome = await SameRunAsync(request);

        outcome.Should().Contain("\"node-1\"").And.Contain(request.ExecutionId.ToString()).And.Contain(request.UserId.ToString())
            .And.Contain("[\"Second\",\"First\"]").And.Contain("\"year\":2031");
        (await SameRunAsync(request with { NodeId = null, DeclaredOutputs = [] })).Should().Contain("\"nodeId\":null");
    }

    [Theory]
    [InlineData("typed", "\"nothing\":null")]
    [InlineData("uncarried", BlockFaults.OutputNotCarried)]
    public async Task The_outputs_of_a_block_are_carried_by_name(string mode, string expected) =>
        (await SameRunAsync(Request("block.outputs", ("mode", Text(mode))))).Should().Contain(expected);

    [Theory]
    [InlineData("nothing")]
    [InlineData("list")]
    [InlineData("empty")]
    public async Task An_answer_without_outputs_fails_that_block_alone(string mode) =>
        (await NativeRunAsync(Request("block.outputs", ("mode", Text(mode)))))
            .Should().Contain("INVALID_JSON").And.Contain("The plugin's answer to block.execute cannot be read:");

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_failed_block_keeps_its_kind_its_code_and_its_message(string kind, string? code, string type) =>
        (await SameRunAsync(Fail(kind, code, type))).Should()
            .StartWith($"failure {BlockTargets.Execute} {BlockFaults.Failed}: The lamp is broken.").And.Contain($"{BlockFaults.ExceptionTypeKey}={type}");

    [Theory]
    [InlineData("Plain", "LAMP_BROKEN", "LAMP_BROKEN", "The lamp is broken.")]
    [InlineData("Plain", "INVALID_OPERATION", "InvalidOperationException", "The lamp is broken.")]
    [InlineData("Panic", null, "PANIC", "The plugin panicked.")]
    [InlineData("Unreadable", null, "FAILED", "The lamp is broken.")]
    public async Task A_failure_without_readable_details_fails_that_block_alone(string kind, string? code, string type, string message) =>
        (await NativeRunAsync(Fail(kind, code, null))).Should()
            .StartWith($"failure {BlockTargets.Execute} {BlockFaults.Failed}: {message}").And.Contain($"{BlockFaults.ExceptionTypeKey}={type}");

    [Fact]
    public async Task A_block_the_plugin_does_not_declare_is_unknown() =>
        (await SameRunAsync(Request("block.nowhere"))).Should().Contain(BlockFaults.Unknown).And.Contain("'block.nowhere'");

    [Theory]
    [InlineData(true, true, "plain", 1)]
    [InlineData(true, false, "stored", 1)]
    [InlineData(false, true, "stored", 0)]
    public async Task A_secret_input_is_revealed_by_the_host_when_the_run_has_a_handle(bool handle, bool answered, string expected, int calls)
    {
        var request = Secret();
        var lines = await SameAsync(async plugin =>
        {
            plugin.Host.Answer(BlockHostTargets.RevealSecret, _ => Revealed(answered));
            await plugin.OpenScopeAsync();
            await ExecuteAsync(plugin, handle ? request : request with { RevealHandle = null });
        });

        lines[^1].Should().Contain($"\"Authorization\":\"{expected}\"");
        lines.Count(line => line.StartsWith($"host {BlockHostTargets.RevealSecret}", StringComparison.Ordinal)).Should().Be(calls);
    }

    [Theory]
    [MemberData(nameof(RefusedReveals))]
    public async Task A_refused_secret_fails_the_block_or_is_handled_by_it(string code, string? workflowCode)
    {
        var data = new Dictionary<string, string> { [HostFaultData.Permission] = "secrets" };
        if (workflowCode is not null)
        {
            data[BlockFaults.WorkflowCodeKey] = workflowCode;
        }

        var requests = new[] { Secret(("raise", "true")), Secret() };
        var lines = await SameAsync(async plugin =>
        {
            plugin.Host.Answer(BlockHostTargets.RevealSecret, _ => throw new PoolCallException(code, "The secret was refused.", data));
            await plugin.OpenScopeAsync();
            foreach (var request in requests)
            {
                await ExecuteAsync(plugin, request);
            }
        });

        lines.Should().ContainSingle(line => line.StartsWith($"failure {BlockTargets.Execute}", StringComparison.Ordinal));
        lines[^1].Should().Contain($"\"workflowCode\":{(string.IsNullOrWhiteSpace(workflowCode) ? "null" : Text(workflowCode))}");
    }

    [Fact]
    public async Task Two_secrets_of_one_run_are_revealed_one_after_the_other()
    {
        var request = Secret(("twice", "true"));

        await SameAsync(async plugin =>
        {
            var (running, most) = (0, 0);
            plugin.Host.Answer(BlockHostTargets.RevealSecret, async (_, _) =>
            {
                most = Math.Max(most, Interlocked.Increment(ref running));
                await Task.Yield();
                Interlocked.Decrement(ref running);
                return Revealed(true);
            });
            await plugin.OpenScopeAsync();

            await ExecuteAsync(plugin, request);

            most.Should().Be(1);
        });
    }

    [Fact]
    public async Task A_cancelled_run_is_answered_at_once_and_its_late_answer_is_dropped()
    {
        var (waiting, echo) = (Request("block.wait"), Echo("count", "1", null));

        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await CancelAsync(plugin, waiting, () => plugin.WaitForAsync("waiting"));
            await ExecuteAsync(plugin, echo);
        });

        lines.Should().Contain($"cancelled {BlockTargets.Execute}");
    }

    [Fact]
    public async Task A_block_learns_that_its_run_was_cancelled()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.OpenScopeAsync();

        await CancelAsync(plugin, Request("block.wait", ("log", "true")), () => plugin.WaitForAsync("waiting"));

        await plugin.WaitForAsync("given up: true");
    }

    [Fact]
    public async Task A_cancelled_run_does_not_wait_for_a_block_that_does_not_look()
    {
        var meeting = Request("block.meet", ("count", "2"));

        var lines = await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync();
            await CancelAsync(plugin, meeting, () => plugin.WaitForAsync("arrived"));
            await ExecuteAsync(plugin, meeting).WaitAsync(HangGuard);
        });

        lines[^1].Should().Contain("\"met\":true");
    }

    [Fact]
    public async Task A_secret_asked_for_when_the_run_is_cancelled_is_given_up_at_the_host_too()
    {
        var (secret, echo) = (Secret(), Echo("count", "1", null));

        await SameAsync(async plugin =>
        {
            var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            plugin.Host.Answer(BlockHostTargets.RevealSecret, async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                givenUp.SetResult();
                throw new OperationCanceledException(token);
            });
            await plugin.OpenScopeAsync();

            await CancelAsync(plugin, secret, () => plugin.WaitForAsync($"host {BlockHostTargets.RevealSecret}"));

            await givenUp.Task.WaitAsync(HangGuard);
            await ExecuteAsync(plugin, echo);
        });
    }

    [Fact]
    public async Task A_hundred_blocks_that_block_their_threads_run_at_once()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.OpenScopeAsync();

        var met = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => ExecuteAsync(plugin, Request("block.meet", ("count", "100"))))).WaitAsync(HangGuard);

        met.Should().OnlyContain(answer => answer!.Outputs["met"].GetBoolean());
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

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task An_instance_ends_properly_while_a_block_runs_at_the_end_of_the_pool(string forever)
    {
        await using var plugin = await StartNativeAsync();
        await plugin.StartAsync(("destroy", "log"));
        await plugin.OpenScopeAsync();
        var running = ExecuteAsync(plugin, Request("block.wait", ("forever", forever)));
        await plugin.WaitForAsync("waiting");

        await plugin.EndAsync();

        plugin.Lines.Should().Contain(line => line.StartsWith("host ") && line.Contains("\"online\":false"));
        plugin.Lines.Should().Contain("log Information Destroyed");
        await running;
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
        Request("block.secret", [("input", "\"headers\""), ("headers", Headers), .. more]) with { RevealHandle = Guid.NewGuid() };

    private static BlockSecretRevealResponse Revealed(bool answered) =>
        new(answered ? new Dictionary<string, string> { ["Authorization"] = "plain" } : null);

    private static string Text(string? value) => JsonSerializer.Serialize(value);

    private static async Task CancelAsync(Side plugin, BlockExecuteRequest request, Func<Task> running)
    {
        using var cancel = new CancellationTokenSource();
        var call = ExecuteAsync(plugin, request, cancel.Token);
        await running();
        await cancel.CancelAsync();
        await call.WaitAsync(HangGuard);
    }

    private static Task<BlockExecuteResponse?> ExecuteAsync(Side plugin, BlockExecuteRequest request, CancellationToken cancellationToken = default) =>
        plugin.CallAsync(BlockTargets.Execute, request, PoolPluginJson.Default.BlockExecuteRequest, PoolPluginJson.Default.BlockExecuteResponse, cancellationToken, Side.ScopeId);

    private async Task<string> SameRunAsync(BlockExecuteRequest request) =>
        (await SameAsync(async plugin =>
        {
            plugin.Permissions = [PluginPermissions.WorkflowsScriptHost];
            await plugin.OpenScopeAsync();
            await ExecuteAsync(plugin, request);
        }))[^1];

    private async Task<string> NativeRunAsync(BlockExecuteRequest request)
    {
        await using var plugin = await StartNativeAsync();
        await plugin.OpenScopeAsync();
        await ExecuteAsync(plugin, request);
        var outcome = plugin.Lines[^1];
        (await ExecuteAsync(plugin, Echo("count", "1", null)))!.Outputs["count"].GetInt32().Should().Be(1);
        return outcome;
    }
}
