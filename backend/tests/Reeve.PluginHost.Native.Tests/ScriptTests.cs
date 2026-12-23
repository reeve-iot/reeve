using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts.Automations;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Household;
using Reeve.Contracts.Scenes;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.PluginHost.Tests.Facade;
using Reeve.PluginNative;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;
using BlockExecuteRequest = Reeve.PluginHost.Protocol.Plugins.BlockExecuteRequest;
using DeviceListResponse = Reeve.PluginNative.DeviceListResponse;
using SceneListResponse = Reeve.PluginNative.SceneListResponse;

namespace Reeve.PluginHost.Native.Tests;

public sealed class ScriptTests
{
    private const string TypeId = "native-fixture";
    private const string Trigger = "script.workflows.trigger";
    private const string HttpCheck = "script.http_check";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset HostTime = new(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid SubjectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Id = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid OtherId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static readonly OpenScopeRequest Scope = new(
        Guid.Parse("44444444-4444-4444-4444-444444444444"),
        SubjectId,
        new ScopeGrant(TypeId, "path", "sha", "replica", [PluginPermissions.WorkflowsScriptHost], true, [], 0, [], null, 10_000, null));

    private static readonly Dictionary<string, HostCall> HostCalls = new()
    {
        ["script.devices.control"] = Value(
            new DeviceCommandRequest(Id, new CanonicalDeviceCommandRequest(DeviceType.Light, [Sample.Of<DeviceCommandValue>(true)])), ScriptHostTargets.DevicesControl, (DeviceCommandResult answer) => answer),
        ["script.devices.raw_properties"] = Value(
            new DeviceRawPropertiesRequest(Id, Elements(("mode", "\"eco\""), ("step", "0.5"), ("off", "null"))), ScriptHostTargets.DevicesRawProperties, (DeviceCommandResult answer) => answer),
        ["script.devices.get"] = Value(new DeviceIdRequest(Id), ScriptHostTargets.DevicesGet, (DeviceDetail answer) => answer),
        ["script.devices.list"] = Value(
            Empty.Value, ScriptHostTargets.DevicesList, (DeviceListResponse answer) => (IReadOnlyCollection<DeviceSummary>)answer.Devices),
        ["script.devices.many"] = Value(
            new DeviceIdsRequest([Id, OtherId]), ScriptHostTargets.DevicesMany, (DeviceDetailsResponse answer) => (IReadOnlyCollection<DeviceDetail>)answer.Devices),
        ["script.devices.history"] = Value(
            new DeviceHistoryRequest(Id, new DeviceHistoryFilter { MetricName = "power", FromUtc = HostTime, Limit = 7 }), ScriptHostTargets.DevicesHistory, (DeviceHistory answer) => answer),
        ["script.scenes.activate"] = Value(new SceneIdRequest(Id), ScriptHostTargets.ScenesActivate, (SceneActivation answer) => answer),
        ["script.scenes.list"] = Value(
            Empty.Value, ScriptHostTargets.ScenesList, (SceneListResponse answer) => (IReadOnlyCollection<SceneSummary>)answer.Scenes),
        ["script.scenes.get"] = Value(new SceneIdRequest(Id), ScriptHostTargets.ScenesGet, (SceneDetail answer) => answer),
        ["script.workflows.list"] = Value(
            Empty.Value, ScriptHostTargets.WorkflowsList, (WorkflowListResponse answer) => (IReadOnlyCollection<WorkflowSummaryResponse>)answer.Workflows),
        ["script.workflows.get"] = Value(new WorkflowIdRequest(Id), ScriptHostTargets.WorkflowsGet, (WorkflowResponse answer) => answer),
        ["script.helpers.get"] = Value(new HelperIdRequest(Id), ScriptHostTargets.HelpersGet, (HelperGetResponse answer) => answer.Helper!, Sample.Of<ScriptHelperValue>),
        ["script.helpers.list"] = Value(new HelperListRequest(OtherId), ScriptHostTargets.HelpersList, (HelperListResponse answer) => answer.Helpers),
        ["script.rooms"] = Value(Empty.Value, ScriptHostTargets.RoomsList, (RoomListResponse answer) => (IReadOnlyCollection<Room>)answer.Rooms),
        ["script.home"] = Value(Empty.Value, ScriptHostTargets.HomeGet, (Home answer) => answer),
        ["script.helpers.set"] = Nothing(new HelperSetRequest(Id, """{"on": true}"""), ScriptHostTargets.HelpersSet),
        ["script.helpers.increment"] = Nothing(new HelperIncrementRequest(Id, -4), ScriptHostTargets.HelpersIncrement),
        ["script.notify"] = Nothing(new NotificationRequest("Door", "It is öpen.", "warning", OtherId), ScriptHostTargets.Notify),
        [Trigger] = new HostCall(NativeJson.Write(new WorkflowTriggerRequest(Id)), ScriptHostTargets.WorkflowsTrigger, _ => Outputs(), null),
    };

    private readonly ScriptedPoolCaller twinHost = new();
    private readonly ScriptedPoolCaller nativeHost = new();

    public static TheoryData<string, bool> Values()
    {
        var values = new TheoryData<string, bool>();
        foreach (var (operation, call) in HostCalls.Where(call => call.Value.Carried is not null))
        {
            values.Add(operation, true);
            values.Add(operation, false);
        }

        return values;
    }

    public static TheoryData<string, string?, string> Refusals() => new()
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
        { PoolCallCodes.SessionEnded, null, NativeErrorCodes.Failed },
    };

    public static TheoryData<string> Starts() => new(StartRefusals.Keys);

    private static Dictionary<string, (ScriptTriggerResponse Answer, string Code)> StartRefusals { get; } = new()
    {
        ["queue full"] = (Refused(WorkflowStartRefusalReason.QueueFull), NativeErrorCodes.WorkflowRefused),
        ["not found"] = (Refused(WorkflowStartRefusalReason.WorkflowNotFound), NativeErrorCodes.WorkflowRefused),
        ["does not compile"] = (Refused(WorkflowStartRefusalReason.DoesNotCompile, Problem(true), Problem(false)), NativeErrorCodes.WorkflowRefused),
        ["compilation unanswered"] = (Refused(WorkflowStartRefusalReason.CompilationUnanswered, []), NativeErrorCodes.WorkflowRefused),
        ["parked"] = (new ScriptTriggerResponse(null, null, new ScriptParkedRun(Id, OtherId)), NativeErrorCodes.WorkflowParked),
        ["two outcomes"] = (new ScriptTriggerResponse(Elements(), null, new ScriptParkedRun(Id, OtherId)), NativeErrorCodes.Failed),
        ["no outcome"] = (new ScriptTriggerResponse(null, null, null), NativeErrorCodes.Failed),
        ["no version"] = (Refused(WorkflowStartRefusalReason.DoesNotCompile), NativeErrorCodes.Failed),
        ["no problems"] = (Refused(WorkflowStartRefusalReason.DoesNotCompile, []), NativeErrorCodes.Failed),
    };

    [Fact]
    public void Every_script_operation_is_served() =>
        BehaviourScope.Served.Where(name => name.StartsWith("script.", StringComparison.Ordinal)).Should().BeEquivalentTo(
            NativeOperations.All.Select(operation => operation.Name).Where(name => name.StartsWith("script.", StringComparison.Ordinal)));

    [Theory]
    [MemberData(nameof(Values))]
    public async Task An_answer_carries_every_member(string operation, bool filled)
    {
        var call = HostCalls[operation];
        var given = (ScriptValueResponse)call.Answer(filled);
        Script(call.Target, given);

        var answer = await AnswerAsync(operation, call.Request);

        call.Carried!(answer).Should().Match<JsonElement>(carried => JsonElement.DeepEquals(carried, given.Value!.Value));
    }

    [Theory]
    [InlineData("script.helpers.set")]
    [InlineData("script.helpers.increment")]
    [InlineData("script.notify")]
    public async Task An_operation_without_a_result_answers_an_empty_object(string operation)
    {
        var call = HostCalls[operation];
        Script(call.Target, call.Answer(true));

        (await AnswerAsync(operation, call.Request)).Should().Be("{}");
    }

    [Theory]
    [InlineData("script.helpers.get", """{"helperId":"22222222-2222-2222-2222-222222222222"}""", ScriptHostTargets.HelpersGet, "null", "{}")]
    [InlineData("script.helpers.list", "{}", ScriptHostTargets.HelpersList, "[]", """{"helpers":[]}""")]
    [InlineData("script.devices.many", """{"deviceIds":[]}""", ScriptHostTargets.DevicesMany, "[]", """{"devices":[]}""")]
    [InlineData("script.workflows.list", "{}", ScriptHostTargets.WorkflowsList, "[]", """{"workflows":[]}""")]
    public async Task What_is_not_there_is_left_out_or_empty(string operation, string request, string target, string given, string expected)
    {
        var value = JsonElement.Parse(given);
        Script(target, new ScriptValueResponse(value.ValueKind == JsonValueKind.Null ? null : value));

        (await AnswerAsync(operation, request)).Should().Be(expected);
    }

    [Theory]
    [InlineData("script.devices.history", """{"deviceId":"22222222-2222-2222-2222-222222222222"}""")]
    [InlineData("script.notify", """{"title":"Door","message":"open"}""")]
    public async Task What_a_request_leaves_out_has_the_value_a_block_in_dotnet_leaves_out(string operation, string request)
    {
        var call = HostCalls[operation];
        Script(call.Target, call.Answer(true));

        await AnswerAsync(operation, request);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    public async Task An_answer_that_does_not_read_fails(string given)
    {
        var value = JsonElement.Parse(given);
        Script(ScriptHostTargets.HomeGet, new ScriptValueResponse(value.ValueKind == JsonValueKind.Null ? null : value));

        await RefusedAsync("script.home", "{}", NativeErrorCodes.Failed);
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_refusal_of_the_host_reads_the_same_for_every_operation(string fault, string? permission, string code)
    {
        var data = permission is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [HostFaultData.Permission] = permission };
        foreach (var (operation, call) in HostCalls)
        {
            Fail(call.Target, new PoolCallException(fault, $"The host refuses {operation}.", data));

            await RefusedAsync(operation, call.Request, code);
        }
    }

    [Fact]
    public async Task A_trigger_hands_inputs_over_and_answers_the_outputs()
    {
        var request = NativeJson.Write(new WorkflowTriggerRequest(
            Id, Elements(("Level", "2"), ("Ratio", "2.5"), ("Name", "\"pörch\""), ("On", "false"), ("Nothing", "null"), ("List", "[1,null]"), ("Map", """{"Deep":{"a":1}}"""))));
        Script(ScriptHostTargets.WorkflowsTrigger, new ScriptTriggerResponse(
            Elements(("Count", "3"), ("Large", "9007199254740993"), ("Ratio", "0.25"), ("Name", "\"porch\""), ("On", "true"), ("Nothing", "null"), ("List", "[1,null]"), ("Map", """{"Deep":{"a":1}}""")), null, null));

        var answer = await AnswerAsync(Trigger, request);

        NativeJson.Read<WorkflowTriggerResponse>(answer).Outputs.Should().HaveCount(8).And.ContainKey("Nothing").WhoseValue.ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_trigger_has_no_deadline_and_work_of_its_own()
    {
        var call = HostCalls[Trigger];
        Script(call.Target, call.Answer(true));

        await AnswerAsync(Trigger, call.Request);

        var options = nativeHost.CallsTo(call.Target).Single().Options;
        options.Deadline.Should().BeNull();
        options.Owner.Should().Be(PoolOwners.TypeWork(TypeId, PoolWork.ScriptTriggers));
        options.Work.Should().Be(PoolWork.ScriptTriggers);
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task A_trigger_without_outputs_fails_with_what_happened(string start)
    {
        var (answer, code) = StartRefusals[start];
        Script(ScriptHostTargets.WorkflowsTrigger, answer);

        await RefusedAsync(Trigger, HostCalls[Trigger].Request, code);
    }

    [Theory]
    [InlineData(Trigger)]
    [InlineData("script.home")]
    public async Task A_run_that_is_given_up_gives_up_its_host_call(string operation)
    {
        foreach (var side in Enum.GetValues<PluginSide>())
        {
            using var run = new CancellationTokenSource();
            var host = HostOf(side);
            await using var scope = await BehaviourScope.OpenAsync(side, Scope, host, new FakeTimeProvider());

            var running = scope.ExecuteAsync(Request(false, (operation, HostCalls[operation].Request)), run.Token);
            var asked = await host.WaitForCallAsync(HostCalls[operation].Target);
            await run.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(HangGuard));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.Completion.Task.WaitAsync(HangGuard));
        }
    }

    [Fact]
    public async Task The_clock_starts_at_the_time_of_the_host_and_goes_on_with_the_elapsed_time()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var home = HostCalls["script.home"];
        Script(home.Target, home.Answer(true), () => time.Advance(TimeSpan.FromSeconds(7)));

        var answers = await SameAsync(Scope, time, ("script.clock", "{}"), ("script.home", "{}"), ("script.clock", "{}"));

        ClockOf(answers[0]).Should().Be(HostTime);
        ClockOf(answers[2]).Should().Be(HostTime.AddSeconds(7));

        static DateTimeOffset ClockOf(JsonElement answer) => NativeJson.Read<ClockResponse>(answer.GetProperty("answer").GetString()).UtcNow;
    }

    [Fact]
    public async Task Without_the_permission_no_operation_reaches_the_host()
    {
        var ungranted = Scope with { Grant = Scope.Grant with { GrantedPermissions = [] } };
        foreach (var operation in BehaviourScope.Served.Where(name => name.StartsWith("script.", StringComparison.Ordinal)))
        {
            var request = operation == HttpCheck ? CheckOf("http://granted.test/") : HostCalls.GetValueOrDefault(operation)?.Request ?? "{}";

            var answers = await RunAsync(PluginSide.Native, ungranted, new FakeTimeProvider(), false, (operation, request));
            var twin = await Assert.ThrowsAsync<PoolCallException>(() => RunAsync(PluginSide.Twin, ungranted, new FakeTimeProvider(), false, (operation, request)));

            answers[0].GetProperty("code").GetString().Should().Be(NativeErrorCodes.ServiceUnavailable);
            answers[0].GetProperty("message").GetString().Should().Contain(PluginPermissions.WorkflowsScriptHost);
            twin.Message.Should().Be("The block is offered no script host.");
        }

        nativeHost.Calls.Should().BeEmpty();
        twinHost.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Outside_of_a_run_every_operation_is_refused()
    {
        foreach (var operation in BehaviourScope.Served.Where(name => name.StartsWith("script.", StringComparison.Ordinal)))
        {
            (await BehaviourScope.RefusedOutsideARunAsync(operation, HostCalls.GetValueOrDefault(operation)?.Request ?? "{}")).Code
                .Should().Be(NativeErrorCodes.WrongScope);
        }
    }

    [Theory]
    [InlineData("script.devices.get", "{}")]
    [InlineData("script.devices.get", "no json")]
    [InlineData("script.devices.control", """{"deviceId":"22222222-2222-2222-2222-222222222222"}""")]
    [InlineData("script.helpers.increment", """{"helperId":"22222222-2222-2222-2222-222222222222","delta":"many"}""")]
    [InlineData(HttpCheck, "{}")]
    public async Task A_request_that_does_not_read_does_not_reach_the_host(string operation, string request)
    {
        var answers = await RunAsync(PluginSide.Native, Scope, new FakeTimeProvider(), false, (operation, request));

        answers[0].GetProperty("code").GetString().Should().Be(NativeErrorCodes.InvalidJson);
        nativeHost.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_address_the_host_admits_may_be_called_and_is_asked_for_once()
    {
        await using var target = new LoopbackHttpServer(_ => LoopbackHttpServer.ServedResponse.Ok());
        await using var proxy = new RecordingSocksServer(_ => SocksAnswer.Relay(target.EndPoint));
        Script(EgressTargets.Admit, new EgressAdmitResponse(true));

        var answers = await SameAsync(
            WithEgress(proxy.Port), new FakeTimeProvider(), (HttpCheck, CheckOf("http://bücher.test/a")), (HttpCheck, CheckOf("http://bücher.test/b")), (HttpCheck, CheckOf("http://bücher.test:8080/")));

        answers.Select(answer => answer.GetProperty("answer").GetString()).Should().AllBe("""{"allowed":true}""");
        nativeHost.CallsTo(EgressTargets.Admit).Select(call => call.RequestAs<EgressAdmitRequest>()).Should().Equal(
            new EgressAdmitRequest(SubjectId, "xn--bcher-kva.test", 80), new EgressAdmitRequest(SubjectId, "xn--bcher-kva.test", 8080));
    }

    [Fact]
    public async Task An_address_the_host_does_not_admit_may_not_be_called_for_the_reason_a_block_in_dotnet_reads()
    {
        Script(EgressTargets.Admit, new EgressAdmitResponse(false));
        var scope = WithEgress(1);
        var check = (HttpCheck, CheckOf("https://bücher.test/"));

        var native = await RunAsync(PluginSide.Native, scope, new FakeTimeProvider(), false, check);
        var twin = await RunAsync(PluginSide.Twin, scope, new FakeTimeProvider(), false, check);

        CheckIn(native[0]).Should().Be(new HttpCheckResponse(false, twin[0].GetProperty("message").GetString()));
        CallsOf(nativeHost).Should().Equal(CallsOf(twinHost));
        await SameFailureAsync(scope, check);
    }

    [Fact]
    public async Task Without_outbound_http_no_address_may_be_called()
    {
        var check = (HttpCheck, CheckOf("http://granted.test/"));

        var native = await RunAsync(PluginSide.Native, Scope, new FakeTimeProvider(), false, check);
        var twin = await RunAsync(PluginSide.Twin, Scope, new FakeTimeProvider(), false, check);

        CheckIn(native[0]).Should().Be(new HttpCheckResponse(false, twin[0].GetProperty("message").GetString()));
        nativeHost.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_address_the_host_cannot_be_asked_about_fails_the_check()
    {
        Fail(EgressTargets.Admit, new PoolCallException(HostFaultCodes.HostFailed, "The backend failed."));

        var failure = await RefusedAsync(HttpCheck, CheckOf("http://granted.test/"), NativeErrorCodes.Failed, WithEgress(1));

        failure.Data.Should().Contain(BlockFaults.KindKey, BlockFaults.KindHttp);
    }

    private static HostCall Value<TRequest, TResponse, TValue>(TRequest request, string target, Func<TResponse, TValue> valueOf, Func<bool, TValue>? sample = null)
        where TResponse : class =>
        new(
            NativeJson.Write(request),
            target,
            filled => new ScriptValueResponse(PoolContractJson.ToElement(sample is null ? valueOf(Sample.Of<TResponse>(filled)) : sample(filled))),
            answer => PoolContractJson.ToElement(valueOf(NativeJson.Read<TResponse>(answer))));

    private static HostCall Nothing<TRequest>(TRequest request, string target) => new(NativeJson.Write(request), target, _ => new PoolEmpty(), null);

    private static ScriptTriggerResponse Outputs() => new(Elements(), null, null);

    private static ScriptTriggerResponse Refused(WorkflowStartRefusalReason reason) =>
        new(null, new ScriptStartRefusal(Id, reason, $"The workflow does not start: {reason}.", null), null);

    private static ScriptTriggerResponse Refused(WorkflowStartRefusalReason reason, params IReadOnlyList<WorkflowCompilationDiagnostic> problems) =>
        new(null, new ScriptStartRefusal(Id, reason, $"The workflow does not start: {reason}.", new ScriptRefusedVersion(OtherId, SubjectId, PoolContractJson.ToElement(problems))), null);

    private static WorkflowCompilationDiagnostic Problem(bool filled) => Sample.Of<WorkflowCompilationDiagnostic>(filled);

    private static Dictionary<string, JsonElement> Elements(params (string Name, string RawJson)[] values) =>
        values.ToDictionary(value => value.Name, value => JsonElement.Parse(value.RawJson));

    private static string CheckOf(string url) => new JsonObject { ["url"] = url }.ToJsonString();

    private static HttpCheckResponse CheckIn(JsonElement answer) => NativeJson.Read<HttpCheckResponse>(answer.GetProperty("answer").GetString());

    private static OpenScopeRequest WithEgress(int proxyPort) =>
        Scope with
        {
            Grant = Scope.Grant with
            {
                Facades = [HostFacades.HttpEgress],
                Egress = new PoolEgressSettings("127.0.0.1", proxyPort, "user", "password", 5000, 1_048_576),
            },
        };

    private static BlockExecuteRequest Request(bool raise, params (string Operation, string Request)[] calls)
    {
        var asked = calls.Select(call => (JsonNode)new JsonObject { ["operation"] = call.Operation, ["request"] = call.Request });
        return new BlockExecuteRequest(
            "script.call",
            Elements(("calls", new JsonArray([.. asked]).ToJsonString()), ("raise", raise ? "true" : "false")),
            "node-1",
            Id,
            OtherId,
            [],
            null,
            null,
            HostTime);
    }

    private static List<string> CallsOf(ScriptedPoolCaller host) =>
        host.Calls.Select(call => $"{call.Target} {JsonSerializer.Serialize(call.Request, call.Request.GetType(), JsonSerializerOptions.Web)} {call.Options}").ToList();

    private static string? TextOf(JsonElement answer, string member) =>
        answer.TryGetProperty(member, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetRawText() : null;

    private static bool SameJson(string? left, string? right) =>
        left is null || right is null ? left == right : JsonElement.DeepEquals(JsonElement.Parse(left), JsonElement.Parse(right));

    private ScriptedPoolCaller HostOf(PluginSide side) => side == PluginSide.Native ? nativeHost : twinHost;

    private void Script(string target, object answer, Action? asked = null)
    {
        foreach (var host in new[] { twinHost, nativeHost })
        {
            host.Script(target, _ =>
            {
                asked?.Invoke();
                return answer;
            });
        }
    }

    private void Fail(string target, PoolCallException fault)
    {
        foreach (var host in new[] { twinHost, nativeHost })
        {
            host.Script(target, _ => throw fault);
        }
    }

    private async Task<string> AnswerAsync(string operation, string request) =>
        (await SameAsync(Scope, new FakeTimeProvider(), (operation, request)))[0].GetProperty("answer").GetString()!;

    private async Task<PoolCallException> RefusedAsync(string operation, string request, string code, OpenScopeRequest? scope = null)
    {
        var answers = await SameAsync(scope ?? Scope, new FakeTimeProvider(), (operation, request));
        answers[0].GetProperty("code").GetString().Should().Be(code);
        return await SameFailureAsync(scope ?? Scope, (operation, request));
    }

    private async Task<PoolCallException> SameFailureAsync(OpenScopeRequest scope, (string Operation, string Request) call)
    {
        var twin = await Assert.ThrowsAsync<PoolCallException>(() => RunAsync(PluginSide.Twin, scope, new FakeTimeProvider(), true, call));
        var native = await Assert.ThrowsAsync<PoolCallException>(() => RunAsync(PluginSide.Native, scope, new FakeTimeProvider(), true, call));
        native.Code.Should().Be(twin.Code);
        native.Message.Should().Be(twin.Message);
        native.Data.Should().BeEquivalentTo(twin.Data);
        return native;
    }

    private async Task<JsonElement[]> SameAsync(OpenScopeRequest scope, TimeProvider time, params (string Operation, string Request)[] calls)
    {
        var twin = await RunAsync(PluginSide.Twin, scope, time, false, calls);
        var native = await RunAsync(PluginSide.Native, scope, time, false, calls);
        CallsOf(nativeHost).Should().Equal(CallsOf(twinHost));
        native.Should().HaveSameCount(twin);
        foreach (var (given, expected) in native.Zip(twin))
        {
            TextOf(given, "message").Should().Be(TextOf(expected, "message"));
            TextOf(given, "details").Should().Match(details => SameJson(details, TextOf(expected, "details")));
            TextOf(given, "answer").Should().Be(TextOf(expected, "answer"));
        }

        return native;
    }

    private async Task<JsonElement[]> RunAsync(PluginSide side, OpenScopeRequest scope, TimeProvider time, bool raise, params (string Operation, string Request)[] calls)
    {
        await using var opened = await BehaviourScope.OpenAsync(side, scope, HostOf(side), time);
        var outputs = await opened.ExecuteAsync(Request(raise, calls), CancellationToken.None).WaitAsync(HangGuard);
        return [.. outputs["answers"].EnumerateArray()];
    }

    private sealed record HostCall(string Request, string Target, Func<bool, object> Answer, Func<string, JsonElement>? Carried);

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
                _ when type == typeof(DateTimeOffset) => "2026-01-02T03:04:05.678+02:00",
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
