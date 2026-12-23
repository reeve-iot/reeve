using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.Contracts.Automations;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Household;
using Reeve.Contracts.Scenes;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using ReeveWorkflow.Abstractions;
using Xunit;
using BlockExecuteRequest = Reeve.PluginHost.Protocol.Plugins.BlockExecuteRequest;
using BlockExecuteResponse = Reeve.PluginHost.Protocol.Plugins.BlockExecuteResponse;

namespace Reeve.PluginHost.Native.Tests;

public sealed class ScriptTests(NativeBuild build) : BehaviourTests(build)
{
    private const string Trigger = "script.workflows.trigger";
    private const string HttpCheck = "script.http_check";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly Guid Id = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid OtherId = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static readonly Dictionary<string, HostCall> HostCalls = new()
    {
        ["script.devices.control"] = Value<DeviceCommandRequest, DeviceCommandResult>(
            new(Id, new CanonicalDeviceCommandRequest(DeviceType.Light, [DeviceCommandValue.Toggle("isOn", true)])), ScriptHostTargets.DevicesControl),
        ["script.devices.raw_properties"] = Value<DeviceRawPropertiesRequest, DeviceCommandResult>(
            new(Id, Elements(("mode", "\"eco\""), ("step", "0.5"), ("off", "null"))), ScriptHostTargets.DevicesRawProperties),
        ["script.devices.get"] = Value<DeviceIdRequest, DeviceDetail>(new(Id), ScriptHostTargets.DevicesGet),
        ["script.devices.list"] = Values<Empty, DeviceSummary>(Empty.Value, ScriptHostTargets.DevicesList),
        ["script.devices.many"] = Values<DeviceIdsRequest, DeviceDetail>(new([Id, OtherId]), ScriptHostTargets.DevicesMany),
        ["script.devices.history"] = Value<DeviceHistoryRequest, DeviceHistory>(
            new(Id, new DeviceHistoryFilter { MetricName = "power", FromUtc = DateTimeOffset.UnixEpoch, Limit = 7 }), ScriptHostTargets.DevicesHistory),
        ["script.scenes.activate"] = Value<SceneIdRequest, SceneActivation>(new(Id), ScriptHostTargets.ScenesActivate),
        ["script.scenes.list"] = Values<Empty, SceneSummary>(Empty.Value, ScriptHostTargets.ScenesList),
        ["script.scenes.get"] = Value<SceneIdRequest, SceneDetail>(new(Id), ScriptHostTargets.ScenesGet),
        ["script.workflows.list"] = Values<Empty, WorkflowSummaryResponse>(Empty.Value, ScriptHostTargets.WorkflowsList),
        ["script.workflows.get"] = Value<WorkflowIdRequest, WorkflowResponse>(new(Id), ScriptHostTargets.WorkflowsGet),
        ["script.helpers.get"] = Value<HelperIdRequest, ScriptHelperValue>(new(Id), ScriptHostTargets.HelpersGet),
        ["script.helpers.list"] = Value<HelperListRequest, IReadOnlyList<ScriptHelperValue>>(new(OtherId), ScriptHostTargets.HelpersList),
        ["script.rooms"] = Values<Empty, Room>(Empty.Value, ScriptHostTargets.RoomsList),
        ["script.home"] = Value<Empty, Home>(Empty.Value, ScriptHostTargets.HomeGet),
        ["script.helpers.set"] = Nothing(new HelperSetRequest(Id, """{"on": true}"""), ScriptHostTargets.HelpersSet),
        ["script.helpers.increment"] = Nothing(new HelperIncrementRequest(Id, -4), ScriptHostTargets.HelpersIncrement),
        ["script.notify"] = Nothing(new NotificationRequest("Door", "It is öpen.", "warning", OtherId), ScriptHostTargets.Notify),
        [Trigger] = new HostCall(NativeJson.Write(new WorkflowTriggerRequest(Id)), ScriptHostTargets.WorkflowsTrigger, _ => Started(new ScriptTriggerResponse(Elements(), null, null))),
    };

    private static readonly Dictionary<string, (ScriptTriggerResponse Answer, string Code)> Starts = new()
    {
        ["queue full"] = (Refused(WorkflowStartRefusalReason.QueueFull), NativeErrorCodes.WorkflowRefused),
        ["not found"] = (Refused(WorkflowStartRefusalReason.WorkflowNotFound), NativeErrorCodes.WorkflowRefused),
        ["does not compile"] = (Refused(WorkflowStartRefusalReason.DoesNotCompile, Sample.Of<WorkflowCompilationDiagnostic>(true), Sample.Of<WorkflowCompilationDiagnostic>(false)), NativeErrorCodes.WorkflowRefused),
        ["compilation unanswered"] = (Refused(WorkflowStartRefusalReason.CompilationUnanswered, []), NativeErrorCodes.WorkflowRefused),
        ["parked"] = (new ScriptTriggerResponse(null, null, new ScriptParkedRun(Id, OtherId)), NativeErrorCodes.WorkflowParked),
        ["two outcomes"] = (new ScriptTriggerResponse(Elements(), null, new ScriptParkedRun(Id, OtherId)), NativeErrorCodes.Failed),
        ["no outcome"] = (new ScriptTriggerResponse(null, null, null), NativeErrorCodes.Failed),
        ["no version"] = (Refused(WorkflowStartRefusalReason.DoesNotCompile), NativeErrorCodes.Failed),
    };

    public static TheoryData<string> Operations => new(HostCalls.Keys);

    public static TheoryData<string> StartNames => new(Starts.Keys);

    public static TheoryData<string, string?, string> Refusals => new()
    {
        { HostFaultCodes.PermissionDenied, PluginPermissions.WorkflowsScriptHost, NativeErrorCodes.PermissionDenied },
        { HostFaultCodes.PermissionDenied, null, NativeErrorCodes.Failed },
        { HostFaultCodes.ArgumentInvalid, null, NativeErrorCodes.InvalidArgument },
        { PluginCallCodes.ValueNotCarried, null, NativeErrorCodes.InvalidArgument },
        { PoolCallCodes.RequestTooLarge, null, NativeErrorCodes.InvalidArgument },
        { HostFaultCodes.InvalidOperation, null, NativeErrorCodes.InvalidOperation },
        { ScriptHostCodes.NoRunContext, null, NativeErrorCodes.InvalidOperation },
        { HostFaultCodes.NotSupported, null, NativeErrorCodes.NotSupported },
        { HostFaultCodes.LimitReached, null, NativeErrorCodes.LimitReached },
        { HostFaultCodes.HostCancelled, null, NativeErrorCodes.Cancelled },
        { PoolCallCodes.DeadlineExceeded, null, NativeErrorCodes.Timeout },
        { HostFaultCodes.HostFailed, null, NativeErrorCodes.Failed },
        { PoolCallCodes.Busy, null, NativeErrorCodes.Failed },
    };

    private static IEnumerable<string> ScriptOperationNames =>
        NativeOperations.All.Select(operation => operation.Name).Where(name => name.StartsWith("script.", StringComparison.Ordinal));

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task An_operation_asks_the_host_and_answers_every_member(string operation)
    {
        var call = HostCalls[operation];

        var lines = await SameAsync(async plugin =>
        {
            await OpenAsync(plugin);
            foreach (var filled in new[] { true, false })
            {
                plugin.Host.Answer(call.Target, _ => call.Answer(filled));
                await ExecuteAsync(plugin, Request("raise", (operation, call.Request)));
            }
        });

        lines.Count(line => line.StartsWith($"host {call.Target}", StringComparison.Ordinal)).Should().Be(2);
        lines.Count(line => line.StartsWith($"answer {BlockTargets.Execute}", StringComparison.Ordinal)).Should().Be(2);
    }

    [Theory]
    [InlineData("script.helpers.get", """{"helperId":"44444444-4444-4444-4444-444444444444"}""", ScriptHostTargets.HelpersGet, "null", """{"answer":{}}""")]
    [InlineData("script.helpers.list", "{}", ScriptHostTargets.HelpersList, "[]", """{"answer":{"helpers":[]}}""")]
    [InlineData("script.devices.many", """{"deviceIds":[]}""", ScriptHostTargets.DevicesMany, "[]", """{"answer":{"devices":[]}}""")]
    [InlineData("script.devices.history", """{"deviceId":"44444444-4444-4444-4444-444444444444"}""", ScriptHostTargets.DevicesHistory, "[]", "\"message\":")]
    [InlineData("script.home", "{}", ScriptHostTargets.HomeGet, "null", "\"message\":")]
    [InlineData("script.home", "{}", ScriptHostTargets.HomeGet, "{}", "\"message\":")]
    [InlineData("script.notify", """{"title":"Door","message":"open"}""", ScriptHostTargets.Notify, "null", """{"answer":{}}""")]
    public async Task What_is_left_out_means_the_same(string operation, string request, string target, string given, string expected) =>
        (await SameAsync(async plugin =>
        {
            plugin.Host.Answer(target, _ => new ScriptValueResponse(given == "null" ? null : JsonElement.Parse(given)));
            await OpenAsync(plugin);
            await ExecuteAsync(plugin, Request("handle", (operation, request)));
        }))[^1].Should().Contain(expected);

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_refusal_of_the_host_reads_the_same_for_every_operation(string fault, string? permission, string code)
    {
        var data = permission is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [HostFaultData.Permission] = permission };

        await SameAsync(async plugin =>
        {
            await OpenAsync(plugin);
            foreach (var (operation, call) in HostCalls)
            {
                plugin.Host.Answer(call.Target, _ => throw new PoolCallException(fault, $"The host refuses {operation}.", data));
                await ExecuteAsync(plugin, Request("handle", (operation, call.Request)));
                await ExecuteAsync(plugin, Request("raise", (operation, call.Request)));
            }
        });

        await using var native = await StartNativeAsync();
        await OpenAsync(native);
        foreach (var (operation, call) in HostCalls)
        {
            native.Host.Answer(call.Target, _ => throw new PoolCallException(fault, $"The host refuses {operation}.", data));
            (await CodesAsync(native, (operation, call.Request))).Should().Equal(code);
        }
    }

    [Fact]
    public async Task A_trigger_hands_inputs_over_and_answers_the_outputs()
    {
        var request = NativeJson.Write(new WorkflowTriggerRequest(
            Id, Elements(("Level", "2"), ("Ratio", "2.5"), ("Name", "\"pörch\""), ("On", "false"), ("Nothing", "null"), ("List", "[1,null]"), ("Map", """{"Deep":{"a":1}}"""))));
        var outputs = Elements(("Count", "3"), ("Large", "9007199254740993"), ("Ratio", "0.25"), ("Name", "\"porch\""), ("On", "true"), ("Nothing", "null"), ("List", "[1,null]"), ("Map", """{"Deep":{"a":1}}"""));

        var lines = await SameAsync(async plugin =>
        {
            plugin.Host.Answer(ScriptHostTargets.WorkflowsTrigger, _ => Started(new ScriptTriggerResponse(outputs, null, null)));
            await OpenAsync(plugin);
            await ExecuteAsync(plugin, Request("raise", (Trigger, request)));
        });

        lines[^1].Should().Contain("\"Large\":9007199254740993").And.Contain("\"Nothing\":null").And.Contain("""{"Deep":{"a":1}}""");
    }

    [Theory]
    [MemberData(nameof(StartNames))]
    public async Task A_trigger_without_outputs_fails_with_what_happened(string start)
    {
        var (answer, code) = Starts[start];
        var call = (Trigger, HostCalls[Trigger].Request);

        await SameAsync(async plugin =>
        {
            plugin.Host.Answer(ScriptHostTargets.WorkflowsTrigger, _ => Started(answer));
            await OpenAsync(plugin);
            await ExecuteAsync(plugin, Request("handle", call));
            await ExecuteAsync(plugin, Request("raise", call));
        });

        await using var native = await StartNativeAsync();
        native.Host.Answer(ScriptHostTargets.WorkflowsTrigger, _ => Started(answer));
        await OpenAsync(native);
        (await CodesAsync(native, call)).Should().Equal(code);
    }

    [Theory]
    [InlineData(Trigger)]
    [InlineData("script.home")]
    public async Task A_run_that_is_given_up_gives_up_its_host_call(string operation)
    {
        var call = HostCalls[operation];
        await SameAsync(async plugin =>
        {
            var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            plugin.Host.Answer(call.Target, async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                givenUp.SetResult();
                throw new OperationCanceledException(token);
            });
            await OpenAsync(plugin);
            using var cancel = new CancellationTokenSource();
            var running = ExecuteAsync(plugin, Request("handle", (operation, call.Request)), cancel.Token);
            await plugin.WaitForAsync($"host {call.Target}");

            await cancel.CancelAsync();

            await running.WaitAsync(HangGuard);
            await givenUp.Task.WaitAsync(HangGuard);
        });
    }

    [Fact]
    public async Task The_clock_starts_at_the_time_of_the_host()
    {
        await using var plugin = await StartNativeAsync();
        await OpenAsync(plugin);

        await ExecuteAsync(plugin, Request("raise", ("script.clock", "{}")));

        plugin.Lines[^1].Should().Contain("\"utcNow\":\"2031-06-01T08:");
    }

    [Fact]
    public async Task Without_the_permission_no_operation_reaches_the_host()
    {
        var calls = ScriptOperationNames.Select(name => (name, RequestOf(name))).ToArray();

        var lines = await SameAsync(async plugin =>
        {
            plugin.Facades = [HostFacades.HttpEgress];
            await plugin.OpenScopeAsync();
            await ExecuteAsync(plugin, Request("handle", calls));
        });

        lines.Should().NotContain(line => line.StartsWith("host ", StringComparison.Ordinal));
        await using var native = await StartNativeAsync();
        await native.OpenScopeAsync();
        (await CodesAsync(native, calls)).Should().HaveSameCount(calls).And.OnlyContain(code => code == NativeErrorCodes.ServiceUnavailable);
    }

    [Fact]
    public async Task Outside_of_a_run_every_operation_is_refused()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.StartAsync();

        foreach (var operation in ScriptOperationNames)
        {
            (await plugin.HostAsync(operation))!.Body.Should().StartWith(NativeErrorCodes.WrongScope);
        }
    }

    [Theory]
    [InlineData("script.devices.get", "{}")]
    [InlineData("script.devices.control", """{"deviceId":"44444444-4444-4444-4444-444444444444"}""")]
    [InlineData("script.helpers.increment", """{"helperId":"44444444-4444-4444-4444-444444444444","delta":"many"}""")]
    [InlineData(HttpCheck, "{}")]
    public async Task A_request_that_does_not_read_does_not_reach_the_host(string operation, string request)
    {
        await using var plugin = await StartNativeAsync();
        await OpenAsync(plugin);

        (await CodesAsync(plugin, (operation, request))).Should().Equal(NativeErrorCodes.InvalidJson);

        plugin.Lines.Should().NotContain(line => line.StartsWith("host ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_address_the_host_admits_may_be_called_and_is_asked_for_once()
    {
        var lines = await CheckAsync(
            _ => new EgressAdmitResponse(true), "http://bücher.test/a", "http://bücher.test/b", "http://bücher.test:8080/");

        lines[^1].Split("""{"allowed":true}""").Should().HaveCount(4);
        lines.Count(line => line.StartsWith($"host {EgressTargets.Admit}", StringComparison.Ordinal)).Should().Be(2);
    }

    [Fact]
    public async Task An_address_the_host_does_not_admit_may_not_be_called_for_the_reason_dotnet_gives() =>
        (await CheckAsync(_ => new EgressAdmitResponse(false), "https://bücher.test/"))[^1].Should().Contain("\"allowed\":false,\"reason\":");

    [Fact]
    public async Task An_address_the_host_cannot_be_asked_about_fails_the_check() =>
        (await CheckAsync(_ => throw new PoolCallException(HostFaultCodes.HostFailed, "The backend failed."), "http://granted.test/"))[^1]
            .Should().StartWith($"failure {BlockTargets.Execute}").And.Contain($"{BlockFaults.KindKey}={BlockFaults.KindHttp}");

    [Fact]
    public async Task Without_outbound_http_no_address_may_be_called() =>
        (await SameAsync(async plugin =>
        {
            await OpenAsync(plugin);
            await ExecuteAsync(plugin, Request("raise", (HttpCheck, RequestOf(HttpCheck))));
        }))[^1].Should().Contain("\"allowed\":false").And.Contain(PluginPermissions.HttpOutbound);

    private static HostCall Value<TRequest, TValue>(TRequest request, string target)
        where TValue : class =>
        new(NativeJson.Write(request), target, filled => new ScriptValueResponse(PoolContractJson.ToElement(Sample.Of<TValue>(filled))));

    private static HostCall Values<TRequest, TValue>(TRequest request, string target)
        where TValue : class =>
        new(NativeJson.Write(request), target, filled => new ScriptValueResponse(PoolContractJson.ToElement<IReadOnlyCollection<TValue>>([Sample.Of<TValue>(filled)])));

    private static HostCall Nothing<TRequest>(TRequest request, string target) => new(NativeJson.Write(request), target, _ => new { });

    private static object Started(ScriptTriggerResponse answer) => JsonSerializer.SerializeToElement(answer, PoolScriptJson.Default.ScriptTriggerResponse);

    private static ScriptTriggerResponse Refused(WorkflowStartRefusalReason reason) =>
        new(null, new ScriptStartRefusal(Id, reason, $"The workflow does not start: {reason}.", null), null);

    private static ScriptTriggerResponse Refused(WorkflowStartRefusalReason reason, params IReadOnlyList<WorkflowCompilationDiagnostic> problems) =>
        new(null, new ScriptStartRefusal(Id, reason, $"The workflow does not start: {reason}.", new ScriptRefusedVersion(OtherId, Id, PoolContractJson.ToElement(problems))), null);

    private static Dictionary<string, JsonElement> Elements(params (string Name, string Json)[] values) =>
        values.OrderBy(value => value.Name, StringComparer.Ordinal).ToDictionary(value => value.Name, value => JsonElement.Parse(value.Json));

    private static string RequestOf(string operation) =>
        operation == HttpCheck ? CheckOf("http://granted.test/") : HostCalls.GetValueOrDefault(operation)?.Request ?? "{}";

    private static string CheckOf(string url) => new JsonObject { ["url"] = url }.ToJsonString();

    private static BlockExecuteRequest Request(string mode, params (string Operation, string Request)[] calls)
    {
        var asked = calls.Select(call => (JsonNode)new JsonObject { ["operation"] = call.Operation, ["request"] = JsonNode.Parse(call.Request) });
        return new BlockExecuteRequest(
            "script.call",
            Elements(("calls", new JsonArray([.. asked]).ToJsonString()), ("raise", mode == "raise" ? "true" : "false"), ("codes", mode == "codes" ? "true" : "false")),
            "node-1",
            Id,
            OtherId,
            [],
            null,
            null,
            new DateTimeOffset(2031, 6, 1, 8, 0, 0, TimeSpan.Zero));
    }

    private static Task OpenAsync(Side plugin)
    {
        plugin.Permissions = [PluginPermissions.WorkflowsScriptHost];
        return plugin.OpenScopeAsync();
    }

    private static Task<BlockExecuteResponse?> ExecuteAsync(Side plugin, BlockExecuteRequest request, CancellationToken cancellationToken = default) =>
        plugin.CallAsync(BlockTargets.Execute, request, PoolPluginJson.Default.BlockExecuteRequest, PoolPluginJson.Default.BlockExecuteResponse, cancellationToken, Side.ScopeId);

    private static async Task<IReadOnlyList<string?>> CodesAsync(NativeSide plugin, params (string Operation, string Request)[] calls)
    {
        var answer = await ExecuteAsync(plugin, Request("codes", calls));
        return [.. answer!.Outputs["answers"].EnumerateArray().Select(one => one.GetProperty("code").GetString())];
    }

    private async Task<IReadOnlyList<string>> CheckAsync(Func<JsonElement, object> admit, params string[] urls)
    {
        await using var twin = new TwinSide();
        await using var native = await StartNativeAsync();
        foreach (var plugin in new Side[] { twin, native })
        {
            plugin.Facades = [HostFacades.HttpEgress];
            plugin.Egress = new PoolEgressSettings("127.0.0.1", 1, "user", "password", 5000, 1_048_576);
            plugin.Host.Answer(EgressTargets.Admit, admit);
            await OpenAsync(plugin);
            await ExecuteAsync(plugin, Request("raise", [.. urls.Select(url => (HttpCheck, CheckOf(url)))]));
        }

        native.Lines.Should().Equal(twin.Lines.Where(line => !line.StartsWith("log ", StringComparison.Ordinal)));
        return native.Lines;
    }

    private sealed record HostCall(string Request, string Target, Func<bool, object> Answer);

    private static class Sample
    {
        public static T Of<T>(bool filled)
            where T : class => NativeJson.Read<T>(Node(typeof(T), filled)!.ToJsonString());

        private static JsonNode? Node(Type type, bool filled)
        {
            var given = Nullable.GetUnderlyingType(type) ?? type;
            return given.IsEnum ? Enum.GetNames(given)[^1] : Plain(given) ?? Composed(NativeJson.Options.GetTypeInfo(given), filled);
        }

        private static JsonNode? Plain(Type type) =>
            type switch
            {
                _ when type == typeof(string) => "tëxt",
                _ when type == typeof(bool) => true,
                _ when type == typeof(int) || type == typeof(long) || type == typeof(byte) => 3,
                _ when type == typeof(double) => 0.5,
                _ when type == typeof(Guid) => OtherId.ToString(),
                _ when type == typeof(DateTimeOffset) => "2024-01-02T03:04:05.678+02:00",
                _ when type == typeof(object) => 21.5,
                _ when type == typeof(JsonElement) => new JsonObject { ["Deep"] = new JsonArray(1, null, "a") },
                _ => null,
            };

        private static JsonNode Composed(JsonTypeInfo info, bool filled) =>
            info.Kind switch
            {
                JsonTypeInfoKind.Enumerable => new JsonArray(Node(info.ElementType!, filled)),
                JsonTypeInfoKind.Dictionary => new JsonObject { ["Some Key"] = Node(info.ElementType!, filled) },
                JsonTypeInfoKind.Object => new JsonObject(info.Properties
                    .Where(property => filled || !property.IsGetNullable)
                    .Select(property => KeyValuePair.Create(property.Name, Node(property.PropertyType, filled)))),
                _ => throw new NotSupportedException(info.Type.Name),
            };
    }
}
