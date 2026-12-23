using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts.Automations;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Facade;
using Reeve.PluginHost.Types;
using Reeve.PluginPackaging.Loading;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.PluginHost.Tests.Types;

public sealed class PoolScriptHostServicesTests
{
    private const string TypeId = "csharp-script";

    private static readonly DateTimeOffset HostTime = new(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider local = new(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly ScriptedPoolCaller caller = new();
    private readonly Guid subjectId = Guid.NewGuid();

    [Fact]
    public void The_script_clock_starts_at_the_host_time_and_moves_with_local_elapsed_time()
    {
        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost));

        var first = host.Time.GetUtcNow();
        local.Advance(TimeSpan.FromSeconds(7));
        var second = host.Time.GetUtcNow();

        first.Should().Be(HostTime);
        second.Should().Be(HostTime + TimeSpan.FromSeconds(7));
    }

    [Fact]
    public void The_script_host_is_offered_only_to_a_scope_granted_the_script_host_permission()
    {
        var granted = Context(Grant(PluginPermissions.WorkflowsScriptHost)).HostServices!;
        var refused = Context(Grant()).HostServices!;

        granted.TryGet<IScriptHostServices>().Should().NotBeNull();
        granted.Has<IScriptHostServices>().Should().BeTrue();
        refused.TryGet<IScriptHostServices>().Should().BeNull();
        refused.Has<IScriptHostServices>().Should().BeFalse();
    }

    [Fact]
    public void The_script_host_names_the_run_the_block_executes_in()
    {
        var request = Request();
        using var cancellation = new CancellationTokenSource();

        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost), request, cancellation.Token);

        host.OwnerUserId.Should().Be(request.UserId);
        host.ExecutionId.Should().Be(request.ExecutionId);
        host.CancellationToken.Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task A_host_call_carries_the_scope_subject_under_the_type_owner_with_the_call_deadline()
    {
        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost));
        caller.Script(ScriptHostTargets.HelpersIncrement, _ => new PoolEmpty());
        var helperId = Guid.NewGuid();

        await host.IncrementHelperAsync(helperId, 4);

        var call = caller.CallsTo(ScriptHostTargets.HelpersIncrement).Single();
        call.RequestAs<ScriptHelperIncrementRequest>().Should().Be(new ScriptHelperIncrementRequest(subjectId, helperId, 4));
        call.Options.Owner.Should().Be(PoolOwners.Type(TypeId));
        call.Options.Deadline.Should().Be(PoolDeadlines.Call);
    }

    [Fact]
    public async Task A_missing_helper_reads_as_null()
    {
        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost));
        caller.Script(ScriptHostTargets.HelpersGet, _ => new ScriptValueResponse(null));

        var helper = await host.GetHelperValueAsync(Guid.NewGuid());

        helper.Should().BeNull();
    }

    [Fact]
    public async Task A_trigger_waits_without_a_deadline_under_its_own_owner_and_answers_the_outputs()
    {
        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost));
        var workflowId = Guid.NewGuid();
        caller.Script(ScriptHostTargets.WorkflowsTrigger, _ => new ScriptTriggerResponse(
            new Dictionary<string, JsonElement> { ["Count"] = JsonElement.Parse("3"), ["Name"] = JsonElement.Parse("\"porch\""), ["Nothing"] = JsonElement.Parse("null") },
            null,
            null));

        var outputs = await host.TriggerWorkflowAsync(workflowId, new Dictionary<string, object?> { ["Level"] = 2 });

        outputs.Should().BeEquivalentTo(new Dictionary<string, object?> { ["Count"] = 3L, ["Name"] = "porch", ["Nothing"] = null });
        var call = caller.CallsTo(ScriptHostTargets.WorkflowsTrigger).Single();
        call.Options.Deadline.Should().BeNull();
        call.Options.Lane.Should().BeNull();
        call.Options.Owner.Should().Be(PoolOwners.TypeWork(TypeId, PoolWork.ScriptTriggers));
        call.Options.Work.Should().Be(PoolWork.ScriptTriggers);
        var sent = call.RequestAs<ScriptTriggerRequest>();
        sent.SubjectId.Should().Be(subjectId);
        sent.WorkflowId.Should().Be(workflowId);
        sent.Inputs!["Level"].GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task A_refused_start_is_the_same_exception_the_built_in_script_sees()
    {
        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost));
        var workflowId = Guid.NewGuid();
        caller.Script(ScriptHostTargets.WorkflowsTrigger, _ => new ScriptTriggerResponse(
            null, new ScriptStartRefusal(workflowId, WorkflowStartRefusalReason.QueueFull, "The queue is full.", null), null));

        var refused = await Assert.ThrowsAsync<WorkflowStartRefusedException>(() => host.TriggerWorkflowAsync(workflowId));

        refused.WorkflowId.Should().Be(workflowId);
        refused.Reason.Should().Be(WorkflowStartRefusalReason.QueueFull);
        refused.Message.Should().Be("The queue is full.");
    }

    [Fact]
    public async Task A_version_refusal_carries_the_refused_version_and_its_problems()
    {
        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost));
        var workflowId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        IReadOnlyList<WorkflowCompilationDiagnostic> problems =
        [
            new WorkflowCompilationDiagnostic
            {
                RuleId = "R12",
                Message = "The port is unbound.",
                NodeId = "node-3",
                PortName = "In",
                CanvasPath = [new WorkflowCanvasPathSegment { NodeId = "loop-1", BranchName = "Body" }],
                BlockSource = null,
            },
        ];
        caller.Script(ScriptHostTargets.WorkflowsTrigger, _ => new ScriptTriggerResponse(
            null,
            new ScriptStartRefusal(workflowId, WorkflowStartRefusalReason.DoesNotCompile, "It does not compile.", new ScriptRefusedVersion(childId, versionId, PoolContractJson.ToElement(problems))),
            null));

        var refused = await Assert.ThrowsAsync<WorkflowVersionRefusedException>(() => host.TriggerWorkflowAsync(workflowId));

        refused.WorkflowId.Should().Be(workflowId);
        refused.Reason.Should().Be(WorkflowStartRefusalReason.DoesNotCompile);
        refused.RefusedWorkflowId.Should().Be(childId);
        refused.RefusedVersionId.Should().Be(versionId);
        refused.Problems.Should().BeEquivalentTo(problems);
    }

    [Fact]
    public async Task A_parked_run_is_the_parked_exception_with_its_run()
    {
        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost));
        var workflowId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        caller.Script(ScriptHostTargets.WorkflowsTrigger, _ => new ScriptTriggerResponse(null, null, new ScriptParkedRun(workflowId, executionId)));

        var parked = await Assert.ThrowsAsync<WorkflowParkedException>(() => host.TriggerWorkflowAsync(workflowId));

        parked.WorkflowId.Should().Be(workflowId);
        parked.ExecutionId.Should().Be(executionId);
    }

    [Fact]
    public async Task An_answer_naming_two_outcomes_is_refused_as_malformed()
    {
        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost));
        var workflowId = Guid.NewGuid();
        caller.Script(ScriptHostTargets.WorkflowsTrigger, _ => new ScriptTriggerResponse(
            new Dictionary<string, JsonElement>(), null, new ScriptParkedRun(workflowId, Guid.NewGuid())));

        var failure = await Assert.ThrowsAsync<HostCallFailedException>(() => host.TriggerWorkflowAsync(workflowId));

        failure.Code.Should().Be(PoolCallCodes.MalformedResponse);
    }

    [Fact]
    public async Task A_scope_without_a_run_refuses_the_script_with_an_invalid_operation()
    {
        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost));
        caller.Script(ScriptHostTargets.HomeGet, call =>
        {
            call.Fail(new PoolCallException(ScriptHostCodes.NoRunContext, "not served on a forwarded execution"));
            return null;
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => host.GetHomeInfoAsync());

        failure.Message.Should().Contain("forwarded execution");
    }

    [Fact]
    public void An_http_client_needs_the_outbound_grant()
    {
        var host = Script(Grant(PluginPermissions.WorkflowsScriptHost));

        var act = () => host.CreateHttpClient();

        act.Should().Throw<InvalidOperationException>().Where(error => error.Message.Contains(PluginPermissions.HttpOutbound));
    }

    private static ScopeGrant Grant(params string[] permissions) =>
        new(TypeId, "path", "sha", "replica", permissions, true, [], 0, [], null, 10_000, null);

    private static BlockExecuteRequest Request() =>
        new("CSharpScript", new Dictionary<string, JsonElement>(), "node-1", Guid.NewGuid(), Guid.NewGuid(), [], null, null, HostTime);

    private IScriptHostServices Script(ScopeGrant grant, BlockExecuteRequest? request = null, CancellationToken cancellationToken = default) =>
        new PoolScriptHostServices(Scope(grant), request ?? Request(), cancellationToken);

    private WorkflowBlockContext Context(ScopeGrant grant) => PoolBlockContext.Build(Scope(grant), Request(), CancellationToken.None);

    private PoolTypeScope Scope(ScopeGrant grant)
    {
        var bindingId = Guid.NewGuid();
        var logs = new RecordingLoggerFactory();
        var services = new PoolHostServices(new HostCallIdentity(subjectId, bindingId, PoolOwners.Type(TypeId), ForInstance: false), grant, caller, NoHostReplicas.Instance, local, logs);
        return new PoolTypeScope(bindingId, subjectId, Fixture.Value, services, grant, logs.CreateLogger("script-test"));
    }

    private static readonly Lazy<PoolTypeContext> Fixture = new(() =>
    {
        var path = PoolFixtureAssemblies.PathOf("PluginForPool");
        var loadContext = PluginLoadContext.Open(path, "script-host-test");
        return new PoolTypeContext(TypeId, "sha", null, new AssemblyCode(PoolFactoryScan.LoadAssembly(loadContext, path), loadContext), new AnyClaims());
    });

    private sealed class AnyClaims : IPoolTypeClaims
    {
        public bool TryClaim(PoolTypeContext context) => true;

        public void Release(PoolTypeContext context)
        {
        }
    }
}
