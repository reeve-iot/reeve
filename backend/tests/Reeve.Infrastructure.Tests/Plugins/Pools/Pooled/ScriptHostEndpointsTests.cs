using System.Collections.Immutable;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Automations;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class ScriptHostEndpointsTests
{
    private static readonly Guid Subject = Guid.Parse("6f2d8a41-3c5b-4e97-b0a6-1d9e7c2f5b38");
    private static readonly Guid Target = Guid.Parse("b81c4e2a-7d35-4a90-9f6e-3c5a1d8b2e47");
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid execution = Guid.NewGuid();

    public static TheoryData<string> Targets => new(Calls().Keys.OrderBy(name => name));

    private static Dictionary<string, (Func<Guid, JsonElement> Request, string Method)> Calls()
    {
        var json = PoolScriptJson.Default;
        var command = PoolContractJson.ToElement(new CanonicalDeviceCommandRequest(DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]));
        var filter = PoolContractJson.ToElement(new DeviceHistoryFilter { MetricName = "power" });
        static Func<Guid, JsonElement> Of<T>(Func<Guid, T> build, JsonTypeInfo<T> info) => subject => JsonSerializer.SerializeToElement(build(subject), info);

        return new Dictionary<string, (Func<Guid, JsonElement>, string)>
        {
            [ScriptHostTargets.DevicesControl] = (Of(s => new ScriptDeviceCommandRequest(s, Target, command), json.ScriptDeviceCommandRequest), nameof(IScriptHostServices.ControlDeviceAsync)),
            [ScriptHostTargets.DevicesRawProperties] = (Of(s => new ScriptRawPropertiesRequest(s, Target, new Dictionary<string, JsonElement> { ["mode"] = JsonElement.Parse("\"eco\"") }), json.ScriptRawPropertiesRequest), nameof(IScriptHostServices.SetRawPropertiesAsync)),
            [ScriptHostTargets.DevicesGet] = (Of(s => new ScriptIdRequest(s, Target), json.ScriptIdRequest), nameof(IScriptHostServices.GetDeviceAsync)),
            [ScriptHostTargets.DevicesList] = (Of(s => new ScriptSubjectRequest(s), json.ScriptSubjectRequest), nameof(IScriptHostServices.ListDevicesAsync)),
            [ScriptHostTargets.DevicesMany] = (Of(s => new ScriptDevicesRequest(s, [Target]), json.ScriptDevicesRequest), nameof(IScriptHostServices.GetDevicesAsync)),
            [ScriptHostTargets.DevicesHistory] = (Of(s => new ScriptHistoryRequest(s, Target, filter), json.ScriptHistoryRequest), nameof(IScriptHostServices.GetDeviceHistoryAsync)),
            [ScriptHostTargets.ScenesActivate] = (Of(s => new ScriptIdRequest(s, Target), json.ScriptIdRequest), nameof(IScriptHostServices.ActivateSceneAsync)),
            [ScriptHostTargets.ScenesList] = (Of(s => new ScriptSubjectRequest(s), json.ScriptSubjectRequest), nameof(IScriptHostServices.GetScenesAsync)),
            [ScriptHostTargets.ScenesGet] = (Of(s => new ScriptIdRequest(s, Target), json.ScriptIdRequest), nameof(IScriptHostServices.GetSceneAsync)),
            [ScriptHostTargets.WorkflowsList] = (Of(s => new ScriptSubjectRequest(s), json.ScriptSubjectRequest), nameof(IScriptHostServices.ListWorkflowsAsync)),
            [ScriptHostTargets.WorkflowsGet] = (Of(s => new ScriptIdRequest(s, Target), json.ScriptIdRequest), nameof(IScriptHostServices.GetWorkflowAsync)),
            [ScriptHostTargets.WorkflowsTrigger] = (Of(s => new ScriptTriggerRequest(s, Target, null), json.ScriptTriggerRequest), nameof(IScriptHostServices.TriggerWorkflowAsync)),
            [ScriptHostTargets.HelpersGet] = (Of(s => new ScriptIdRequest(s, Target), json.ScriptIdRequest), nameof(IScriptHostServices.GetHelperValueAsync)),
            [ScriptHostTargets.HelpersList] = (Of(s => new ScriptHelpersRequest(s, null), json.ScriptHelpersRequest), nameof(IScriptHostServices.ListHelpersAsync)),
            [ScriptHostTargets.HelpersSet] = (Of(s => new ScriptHelperSetRequest(s, Target, "42"), json.ScriptHelperSetRequest), nameof(IScriptHostServices.SetHelperValueAsync)),
            [ScriptHostTargets.HelpersIncrement] = (Of(s => new ScriptHelperIncrementRequest(s, Target, 2), json.ScriptHelperIncrementRequest), nameof(IScriptHostServices.IncrementHelperAsync)),
            [ScriptHostTargets.Notify] = (Of(s => new ScriptNotifyRequest(s, "t", "m", null, null), json.ScriptNotifyRequest), nameof(IScriptHostServices.SendNotificationAsync)),
            [ScriptHostTargets.RoomsList] = (Of(s => new ScriptSubjectRequest(s), json.ScriptSubjectRequest), nameof(IScriptHostServices.ListRoomsAsync)),
            [ScriptHostTargets.HomeGet] = (Of(s => new ScriptSubjectRequest(s), json.ScriptSubjectRequest), nameof(IScriptHostServices.GetHomeInfoAsync)),
        };
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task Every_target_runs_as_the_owner_of_the_run_the_binding_carries(string target)
    {
        await using var rig = await ScopeRig.StartAsync();
        rig.ScriptHosts.Host.TriggerWorkflowAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?>());
        var scope = await OpenAsync(rig, Run());
        var (request, method) = Calls()[target];

        await CallAsync(rig, target, request(Subject), scope);

        rig.ScriptHosts.Created.Should().Equal((owner, execution));
        rig.ScriptHosts.Host.ReceivedCalls().Select(call => call.GetMethodInfo().Name).Should().Equal(method);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task Every_target_refuses_a_binding_whose_grant_lacks_the_script_host_permission(string target)
    {
        await using var rig = await ScopeRig.StartAsync();
        var scope = await OpenAsync(rig, Run(), permissions: ["devices.read"]);
        var (request, _) = Calls()[target];

        var fault = await Assert.ThrowsAsync<PoolCallException>(() => CallAsync(rig, target, request(Subject), scope));

        fault.Code.Should().Be(HostFaultCodes.PermissionDenied);
        fault.Data[HostFaultData.Permission].Should().Be(PluginPermissions.WorkflowsScriptHost);
        rig.ScriptHosts.Created.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task Every_target_refuses_a_binding_that_carries_no_run(string target)
    {
        await using var rig = await ScopeRig.StartAsync();
        var scope = await OpenAsync(rig, run: null);
        var (request, _) = Calls()[target];

        var fault = await Assert.ThrowsAsync<PoolCallException>(() => CallAsync(rig, target, request(Subject), scope));

        fault.Code.Should().Be(ScriptHostCodes.NoRunContext);
        fault.Message.Should().Contain("a trigger, an alert subscriber or a flow");
        rig.ScriptHosts.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_missing_device_answers_invalid_operation_and_logs_no_error()
    {
        await using var rig = await ScopeRig.StartAsync();
        rig.ScriptHosts.Host.GetDeviceAsync(Target, Arg.Any<CancellationToken>()).ThrowsAsync(new Reeve.Application.Devices.DeviceNotFoundException(Target));
        var scope = await OpenAsync(rig, Run());
        var (request, _) = Calls()[ScriptHostTargets.DevicesGet];

        var fault = await Assert.ThrowsAsync<PoolCallException>(() => CallAsync(rig, ScriptHostTargets.DevicesGet, request(Subject), scope));

        fault.Code.Should().Be(HostFaultCodes.InvalidOperation);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task An_unexpected_exception_answers_host_failed_and_logs_an_error()
    {
        await using var rig = await ScopeRig.StartAsync();
        rig.ScriptHosts.Host.GetDeviceAsync(Target, Arg.Any<CancellationToken>()).ThrowsAsync(new IOException("The disk is gone."));
        var scope = await OpenAsync(rig, Run());
        var (request, _) = Calls()[ScriptHostTargets.DevicesGet];

        var fault = await Assert.ThrowsAsync<PoolCallException>(() => CallAsync(rig, ScriptHostTargets.DevicesGet, request(Subject), scope));

        fault.Code.Should().Be(HostFaultCodes.HostFailed);
        rig.Logs.Categorized.Should().ContainSingle(entry => entry.Level == LogLevel.Error && entry.Category.EndsWith(nameof(HostEndpoints), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_device_adapter_timeout_answers_host_failed_and_logs_a_warning_only()
    {
        await using var rig = await ScopeRig.StartAsync();
        rig.ScriptHosts.Host.GetDeviceAsync(Target, Arg.Any<CancellationToken>()).ThrowsAsync(new Reeve.Application.Devices.DeviceCommandTimeoutException(Target, "acme.lamp"));
        var scope = await OpenAsync(rig, Run());
        var (request, _) = Calls()[ScriptHostTargets.DevicesGet];

        var fault = await Assert.ThrowsAsync<PoolCallException>(() => CallAsync(rig, ScriptHostTargets.DevicesGet, request(Subject), scope));

        fault.Code.Should().Be(HostFaultCodes.HostFailed);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
        rig.Logs.Categorized.Should().ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Category.EndsWith(nameof(HostEndpoints), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_trigger_answers_the_outputs_and_hands_the_inputs_over_as_values()
    {
        await using var rig = await ScopeRig.StartAsync();
        IReadOnlyDictionary<string, object?>? received = null;
        rig.ScriptHosts.Host.TriggerWorkflowAsync(Target, Arg.Do<IReadOnlyDictionary<string, object?>?>(inputs => received = inputs), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["Count"] = 3, ["Name"] = "porch", ["Nothing"] = null });
        var scope = await OpenAsync(rig, Run());

        var answer = await TriggerAsync(rig, scope, new Dictionary<string, JsonElement> { ["Level"] = JsonElement.Parse("2"), ["Room"] = JsonElement.Parse("\"hall\"") });

        received.Should().BeEquivalentTo(new Dictionary<string, object?> { ["Level"] = 2L, ["Room"] = "hall" });
        answer.Refused.Should().BeNull();
        answer.Parked.Should().BeNull();
        answer.Outputs!["Count"].GetInt32().Should().Be(3);
        answer.Outputs["Name"].GetString().Should().Be("porch");
        answer.Outputs["Nothing"].ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_refused_start_answers_its_reason()
    {
        await using var rig = await ScopeRig.StartAsync();
        rig.ScriptHosts.Host.TriggerWorkflowAsync(Target, Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkflowStartRefusedException(Target, WorkflowStartRefusalReason.QueueFull, "The queue is full.", null));
        var scope = await OpenAsync(rig, Run());

        var answer = await TriggerAsync(rig, scope);

        answer.Outputs.Should().BeNull();
        answer.Parked.Should().BeNull();
        answer.Refused.Should().Be(new ScriptStartRefusal(Target, WorkflowStartRefusalReason.QueueFull, "The queue is full.", null));
    }

    [Fact]
    public async Task A_refused_version_answers_the_version_and_its_problems()
    {
        await using var rig = await ScopeRig.StartAsync();
        var childId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        IReadOnlyList<WorkflowCompilationDiagnostic> problems =
        [
            new WorkflowCompilationDiagnostic { RuleId = "R7", Message = "Unbound.", NodeId = "n-1", PortName = "In", CanvasPath = [], BlockSource = null },
        ];
        rig.ScriptHosts.Host.TriggerWorkflowAsync(Target, Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkflowVersionRefusedException(Target, WorkflowStartRefusalReason.DoesNotCompile, childId, versionId, problems, "It does not compile.", null));
        var scope = await OpenAsync(rig, Run());

        var answer = await TriggerAsync(rig, scope);

        var refused = answer.Refused!;
        refused.Reason.Should().Be(WorkflowStartRefusalReason.DoesNotCompile);
        refused.Version!.WorkflowId.Should().Be(childId);
        refused.Version.VersionId.Should().Be(versionId);
        PoolContractJson.FromElement<IReadOnlyList<WorkflowCompilationDiagnostic>>(refused.Version.Problems).Should().BeEquivalentTo(problems);
    }

    [Fact]
    public async Task A_parked_run_answers_the_run()
    {
        await using var rig = await ScopeRig.StartAsync();
        var parkedRun = Guid.NewGuid();
        rig.ScriptHosts.Host.TriggerWorkflowAsync(Target, Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkflowParkedException(Target, parkedRun));
        var scope = await OpenAsync(rig, Run());

        var answer = await TriggerAsync(rig, scope);

        answer.Outputs.Should().BeNull();
        answer.Refused.Should().BeNull();
        answer.Parked.Should().Be(new ScriptParkedRun(Target, parkedRun));
    }

    [Fact]
    public async Task A_trigger_runs_on_the_trigger_chain_of_the_run_that_executes_the_block()
    {
        await using var rig = await ScopeRig.StartAsync();
        var chain = ImmutableStack<Guid>.Empty.Push(Guid.NewGuid()).Push(Guid.NewGuid());
        ImmutableStack<Guid>? seen = null;
        rig.ScriptHosts.Host.TriggerWorkflowAsync(Target, Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                seen = ScriptHostServices.CurrentTriggerChain;
                return new Dictionary<string, object?>();
            });
        var scope = await OpenAsync(rig, Run(chain));

        await TriggerAsync(rig, scope);

        seen.Should().Equal(chain);
    }

    [Fact]
    public async Task A_trigger_of_a_workflow_already_on_the_run_s_chain_is_refused_as_a_cycle()
    {
        await using var rig = await ScopeRig.StartAsync();
        using var provider = RealScripts(rig);
        var scope = await OpenAsync(rig, Run(ImmutableStack<Guid>.Empty.Push(Target)));

        var fault = await Assert.ThrowsAsync<PoolCallException>(() => TriggerAsync(rig, scope));

        fault.Code.Should().Be(HostFaultCodes.InvalidOperation);
        fault.Message.Should().Contain("cycle");
    }

    [Fact]
    public async Task A_run_carried_by_a_forward_serves_as_its_owner_and_keeps_its_chain_for_the_cycle_check()
    {
        await using var rig = await ScopeRig.StartAsync();
        using var provider = RealScripts(rig);
        var carried = PoolTypeForwardWire.ReadRequest(PoolTypeForwardWire.WriteRequest(new PoolTypeForwardRequest(
            Reeve.PluginHost.Protocol.PoolBuild.Current, "garage", Guid.NewGuid(), ScopeRig.TypeId, PoolTypeForwardOperations.BlockExecute,
            JsonElement.Parse("{}"), 1000, Run: PoolTypeForwardRun.Of(Run(ImmutableStack<Guid>.Empty.Push(Target).Push(Guid.NewGuid())))))).Run!;
        var scope = await OpenAsync(rig, carried.ToContext()!);

        var fault = await Assert.ThrowsAsync<PoolCallException>(() => TriggerAsync(rig, scope));

        fault.Code.Should().Be(HostFaultCodes.InvalidOperation);
        fault.Message.Should().Contain("cycle");
        rig.ScriptHosts.Created.Should().Equal((owner, execution));
    }

    [Fact]
    public async Task A_trigger_past_the_chain_depth_is_refused()
    {
        await using var rig = await ScopeRig.StartAsync();
        using var provider = RealScripts(rig);
        var chain = Enumerable.Range(0, 10).Aggregate(ImmutableStack<Guid>.Empty, (stack, _) => stack.Push(Guid.NewGuid()));
        var scope = await OpenAsync(rig, Run(chain));

        var fault = await Assert.ThrowsAsync<PoolCallException>(() => TriggerAsync(rig, scope));

        fault.Code.Should().Be(HostFaultCodes.InvalidOperation);
        fault.Message.Should().Contain("maximum depth");
    }

    [Fact]
    public async Task A_waiting_trigger_ends_when_its_binding_ends()
    {
        await using var rig = await ScopeRig.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.ScriptHosts.Host.TriggerWorkflowAsync(Target, Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, call.ArgAt<CancellationToken>(2));
                }
                catch (OperationCanceledException)
                {
                    ended.TrySetResult();
                    throw;
                }

                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            });
        var scope = await OpenAsync(rig, Run());
        var waiting = TriggerAsync(rig, scope);
        await entered.Task.WaitAsync(HangGuard);

        await ScopeRig.CloseAsync(scope);

        await ended.Task.WaitAsync(HangGuard);
        await Assert.ThrowsAnyAsync<Exception>(() => waiting.WaitAsync(HangGuard));
    }

    private PooledRunContext Run(ImmutableStack<Guid>? chain = null) => new(owner, execution, chain ?? ImmutableStack<Guid>.Empty);

    private static async Task<PooledScope> OpenAsync(ScopeRig rig, PooledRunContext? run, string[]? permissions = null)
    {
        var host = PoolHostFakes.Create().Host;
        host.GrantedPermissions.Returns(permissions ?? [PluginPermissions.WorkflowsScriptHost]);
        return await rig.OpenAsync(rig.RequestFor(host, subjectId: Subject) with { Run = run });
    }

    private static async Task<ScriptTriggerResponse> TriggerAsync(ScopeRig rig, PooledScope scope, IReadOnlyDictionary<string, JsonElement>? inputs = null)
    {
        var answer = await rig.HostCallAsync(
            ScriptHostTargets.WorkflowsTrigger, new ScriptTriggerRequest(Subject, Target, inputs), PoolScriptJson.Default.ScriptTriggerRequest, scope.BindingId);
        return answer.Deserialize(PoolScriptJson.Default.ScriptTriggerResponse)!;
    }

    private static Task<JsonElement> CallAsync(ScopeRig rig, string target, JsonElement request, PooledScope scope) =>
        rig.Pool.CallHostAsync(target, request, BindingMeta.Of(scope.BindingId)).WaitAsync(TimeSpan.FromSeconds(60));

    private static ServiceProvider RealScripts(ScopeRig rig)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Substitute.For<IWorkflowService>());
        services.AddHttpClient();
        var provider = services.BuildServiceProvider();
        rig.ScriptHosts.Real = new ScriptHostServicesFactory(provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IHttpClientFactory>());
        return provider;
    }
}
