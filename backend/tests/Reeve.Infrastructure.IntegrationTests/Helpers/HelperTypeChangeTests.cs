#pragma warning disable RWMACHINE001
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperTypeChangeTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);
    private ServiceProvider _services = null!;
    private ReeveDbContext _seed = null!;
    private HelperService _helpers = null!;
    private Guid _userId;
    private readonly InfrastructureDeviceStateFeed _feed = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);

    public async ValueTask InitializeAsync()
    {
        var databaseName = "helper-type-change-" + Guid.NewGuid().ToString("n")[..12];
        _seed = TestDbContextFactory.Create(databaseName);
        _userId = Guid.NewGuid();
        await _seed.SeedUserAsync(_userId);

        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(databaseName, ensureFresh: false, ensureCreated: false));
        services.AddWorkflowContextOver(_seed.Database.GetConnectionString()!);
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddSingleton<IMachineRunStore>(sp => new EfMachineRunStore(sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddLogging();
        services.AddScoped<IWorkflowAuditSink, ReeveWorkflowAuditSink>();
        services.AddScoped(_ => TestWorkflowEngine.NoCapabilities);
        services.AddSingleton<IHelperResolver>(sp => new HelperResolver(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<HelperResolver>.Instance));
        services.AddSingleton(sp => TestWorkflowEngine.Compiler(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new WorkflowBlockRegistry([new SetHelperValueBlockFactory(), new IncrementHelperBlockFactory(), new WaitForTriggerBlockFactory(TimeProvider.System)], [], true),
            sp.GetRequiredService<IHelperResolver>()));
        _services = services.BuildServiceProvider();

        _helpers = ServiceOver(new TestClock(Now));
    }

    private HelperService ServiceOver(ISystemClock clock) =>
        new(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _feed,
            clock,
            Options.Create(new HelpersOptions { MaxHelpers = 500 }),
            NullLogger<HelperService>.Instance,
            NullLogger<HelperCoalescer>.Instance,
            ExpressionDependencyWalker.Instance,
            new NoOpHelperEvaluationQueue(),
            new HelperTypedTreeCache(),
            HomeConfigs.Default);

    public async ValueTask DisposeAsync()
    {
        await _helpers.DisposeAsync();
        await _services.DisposeAsync();
        await _seed.DisposeAsync();
    }

    private async Task<HelperDto> ValueHelperAsync(HelperType type, string name, string value) =>
        await _helpers.CreateAsync(new HelperCreateInput(Guid.NewGuid(), type, name, name, value, "{}", null, _userId), CancellationToken.None);

    private async Task<HelperDto> DerivedHelperAsync(string name, string body, string resultType) =>
        await _helpers.CreateAsync(
            new HelperCreateInput(Guid.NewGuid(), HelperType.ExpressionDerived, name, name, "null", "{}", null, _userId, body, ResultType: resultType),
            CancellationToken.None);

    private static HelperUpdateInput Retype(HelperDto helper, HelperType type, string? value = null) =>
        new(helper.DisplayName, "{}", Type: type, ValueJson: value);

    private sealed record Node(string Id, object Json);

    private static Node Writer(string id, Guid target, string term, object value) => new(id, new
    {
        id,
        blockTypeId = "SetHelperValue",
        configuration = new Dictionary<string, object?> { ["HelperId"] = target.ToString("D"), ["Value"] = value },
        typeArguments = new Dictionary<string, string> { ["T"] = term },
    });

    private static string Definition(params Node[] nodes) => JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "__workflow_input__", blockTypeId = "WorkflowInput" } }.Concat(nodes.Select(n => n.Json)).ToArray(),
        edges = nodes.Select((node, i) => new
        {
            id = "e" + i,
            sourceNodeId = i == 0 ? "__workflow_input__" : nodes[i - 1].Id,
            targetNodeId = node.Id,
        }).ToArray(),
    });

    private async Task<Workflow> WorkflowAsync(string name, string current, string? draft = null)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, current, null, null, true, _userId, Now);
        await _seed.SeedWorkflowAsync(workflow);
        if (draft is not null)
        {
            var version = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, SeededWorkflow.WellFormed(draft), null, null, _userId, Now);
            _seed.WorkflowStore().WorkflowVersions.Add(version);
            await _seed.WorkflowStore().SaveChangesAsync();
            workflow.SetDraftVersion(version, Now);
            await _seed.WorkflowStore().SaveChangesAsync();
        }

        return workflow;
    }

    private async Task CompilesAsync(string definition)
    {
        var answer = await _services.GetRequiredService<WorkflowCompilationService>()
            .CheckAsync(SeededWorkflow.WellFormed(definition), null, null, CancellationToken.None);
        answer.Diagnostics.Should().BeEmpty();
    }

    private async Task<HelperTypeChangeRefusedDomainException> RefusedAsync(Guid id, HelperUpdateInput input)
    {
        var act = async () => await _helpers.UpdateAsync(id, input, CancellationToken.None);
        return (await act.Should().ThrowAsync<HelperTypeChangeRefusedDomainException>()).Which;
    }

    private async Task<HelperDto> StoredAsync(Guid id) => (await _helpers.GetAsync(id, CancellationToken.None))!;

    private static Node Waiter(string id, params Guid[] triggers) => new(id, new
    {
        id,
        blockTypeId = "WaitForTrigger",
        configuration = new Dictionary<string, object?>
        {
            ["TriggerIds"] = string.Join(",", triggers.Select(t => t.ToString("D"))),
            ["TimeoutSeconds"] = 60,
        },
    });

    private static Node InLoop(string id, Node inner) => new(id, new
    {
        id,
        blockTypeId = "ForEach",
        subCanvases = new Dictionary<string, object>
        {
            ["body"] = new { nodes = new[] { inner.Json }, edges = Array.Empty<object>() },
        },
    });

    private async Task<Guid> TriggerAsync(
        Workflow workflow, Guid helperId, string? toValue = null, string? fromValue = null, string type = "StateChange", string automation = "Vacation watch")
    {
        var config = new Dictionary<string, string> { ["helperId"] = helperId.ToString("D") };
        if (toValue is not null)
            config["toValue"] = toValue;
        if (fromValue is not null)
            config["fromValue"] = fromValue;
        var owner = new Automation(Guid.NewGuid(), automation, null, workflow.Id, null, true, false, _userId, Now);
        _seed.Automations.Add(owner);
        var trigger = new AutomationTrigger(Guid.NewGuid(), owner.Id, type, JsonSerializer.Serialize(config), true, Now);
        _seed.AutomationTriggers.Add(trigger);
        await _seed.SaveChangesAsync();
        return trigger.Id;
    }

    private async Task RawTriggerAsync(Workflow workflow, string type, string configurationJson)
    {
        var owner = new Automation(Guid.NewGuid(), "Vacation watch", null, workflow.Id, null, true, false, _userId, Now);
        _seed.Automations.Add(owner);
        _seed.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), owner.Id, type, configurationJson, true, Now));
        await _seed.SaveChangesAsync();
    }

    private Task AddStateAsync(Workflow workflow, int version, string status, string? pinned = null)
    {
        _seed.WorkflowStore().WorkflowExecutionStates.Add(new WorkflowExecutionState(
            Guid.NewGuid(), workflow.Id, version, status, "{}", null, "replica", Now, pinned));
        return _seed.WorkflowStore().SaveChangesAsync();
    }

    [Fact]
    public async Task A_type_change_is_accepted_when_every_dependent_version_compiles_and_the_new_value_is_stored_graded()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var hot = await ValueHelperAsync(HelperType.Boolean, "hot", "false");
        var heating = Definition(Writer("w", hot.Id, "Boolean", "expr:${helper.level} > 3"));
        await WorkflowAsync("Heating", heating, draft: heating);
        await CompilesAsync(heating);

        var changed = await _helpers.UpdateAsync(level.Id, Retype(level, HelperType.Counter, "7"), CancellationToken.None);

        changed.Type.Should().Be("Counter");
        changed.ValueJson.Should().Be("7");
        (await StoredAsync(level.Id)).Type.Should().Be("Counter");
    }

    [Fact]
    public async Task A_dependent_version_that_no_longer_compiles_refuses_the_change_by_name_and_leaves_the_helper_alone()
    {
        var flag = await ValueHelperAsync(HelperType.Boolean, "flag", "true");
        var mirror = await ValueHelperAsync(HelperType.Boolean, "mirror", "false");
        var definition = Definition(Writer("w", mirror.Id, "Boolean", "expr:${helper.flag}"));
        await WorkflowAsync("Mirroring", definition);
        await CompilesAsync(definition);

        var refused = await RefusedAsync(flag.Id, Retype(flag, HelperType.Number, "1"));

        var blocker = refused.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.VersionDoesNotCompile);
        blocker.Subject.Should().Contain("Mirroring");
        var stored = await StoredAsync(flag.Id);
        (stored.Type, stored.ValueJson).Should().Be(("Boolean", "true"));
        var path = new HelperPath(new[] { "flag" });
        var answers = await _services.GetRequiredService<IHelperResolver>().CheckAsync([path], CancellationToken.None);
        answers[path].Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Boolean"), "the proposed term is answered only while the request runs");
    }

    [Fact]
    public async Task A_draft_that_reads_the_helper_and_no_longer_compiles_refuses_the_change()
    {
        var flag = await ValueHelperAsync(HelperType.Boolean, "flag", "true");
        var mirror = await ValueHelperAsync(HelperType.Boolean, "mirror", "false");
        await WorkflowAsync("Draft only", SeededWorkflow.StartOnly, draft: Definition(Writer("w", mirror.Id, "Boolean", "expr:${helper.flag}")));

        var refused = await RefusedAsync(flag.Id, Retype(flag, HelperType.Number, "1"));

        refused.Blockers.Should().ContainSingle().Which.Subject.Should().Contain("draft");
    }

    [Fact]
    public async Task A_version_that_does_not_read_the_helper_never_holds_the_change_up()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var broken = Definition(new Node("w", new { id = "w", blockTypeId = "NoSuchBlock" }));
        var workflow = await WorkflowAsync("Unrelated and broken", broken);
        await AddStateAsync(workflow, 1, "Running");

        var changed = await _helpers.UpdateAsync(level.Id, Retype(level, HelperType.Counter, "1"), CancellationToken.None);

        changed.Type.Should().Be("Counter");
    }

    [Fact]
    public async Task An_unfinished_run_of_a_dependent_version_refuses_the_change_and_a_finished_one_does_not()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var hot = await ValueHelperAsync(HelperType.Boolean, "hot", "false");
        var workflow = await WorkflowAsync("Heating", Definition(Writer("w", hot.Id, "Boolean", "expr:${helper.level} > 3")));
        await AddStateAsync(workflow, 1, "Completed");
        await AddStateAsync(workflow, 1, "Failed");
        await AddStateAsync(workflow, 1, "Sleeping");

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));

        var blocker = refused.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.UnfinishedRun);
        blocker.Detail.Should().Contain("1 unfinished");
        (await StoredAsync(level.Id)).Type.Should().Be("Number");
    }

    [Fact]
    public async Task A_pin_manifest_that_names_an_older_dependent_version_refuses_the_change()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var hot = await ValueHelperAsync(HelperType.Boolean, "hot", "false");
        var callee = await WorkflowAsync("Callee", Definition(Writer("w", hot.Id, "Boolean", "expr:${helper.level} > 3")));
        var olderVersion = callee.CurrentVersionId!.Value;
        var newer = new WorkflowVersion(Guid.NewGuid(), callee.Id, 2, SeededWorkflow.WellFormed(SeededWorkflow.StartOnly), null, null, _userId, Now,
            isPublished: true, publishedAtUtc: Now);
        _seed.WorkflowStore().WorkflowVersions.Add(newer);
        await _seed.WorkflowStore().SaveChangesAsync();
        callee.SetCurrentVersion(newer, Now);
        await _seed.WorkflowStore().SaveChangesAsync();
        var caller = await WorkflowAsync("Caller", SeededWorkflow.StartOnly);
        await AddStateAsync(caller, 1, "Suspended", JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [callee.Id] = olderVersion }));

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));

        var blocker = refused.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.UnfinishedRun);
        blocker.Subject.Should().Contain("Callee").And.Contain("version 1");
    }

    [Fact]
    public async Task An_unfinished_machine_run_that_pins_a_dependent_callee_version_refuses_the_change_until_it_ends()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var hot = await ValueHelperAsync(HelperType.Boolean, "hot", "false");
        var callee = await WorkflowAsync("Callee", Definition(Writer("w", hot.Id, "Boolean", "expr:${helper.level} > 3")));
        var olderVersion = callee.CurrentVersionId!.Value;
        var newer = new WorkflowVersion(Guid.NewGuid(), callee.Id, 2, SeededWorkflow.WellFormed(SeededWorkflow.StartOnly), null, null, _userId, Now,
            isPublished: true, publishedAtUtc: Now);
        _seed.WorkflowStore().WorkflowVersions.Add(newer);
        await _seed.WorkflowStore().SaveChangesAsync();
        callee.SetCurrentVersion(newer, Now);
        await _seed.WorkflowStore().SaveChangesAsync();
        var caller = await WorkflowAsync("Caller", SeededWorkflow.StartOnly);
        var machineRuns = _services.GetRequiredService<IMachineRunStore>();
        var run = Guid.NewGuid();
        await machineRuns.AdmitAsync(new MachineRunAdmission(
            run, caller.Id, "{}"u8.ToArray(), "{}", _userId, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, Now,
            [new MachineRunPin(caller.Id, caller.CurrentVersionId!.Value), new MachineRunPin(callee.Id, olderVersion)]));

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));
        await machineRuns.CancelPendingAsync(run, Now);
        await _helpers.UpdateAsync(level.Id, Retype(level, HelperType.Counter, "1"), CancellationToken.None);

        var blocker = refused.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.UnfinishedRun);
        blocker.Subject.Should().Contain("Callee").And.Contain("version 1");
        (await StoredAsync(level.Id)).Type.Should().Be("Counter");
    }

    [Fact]
    public async Task A_parked_suspension_of_a_dependent_version_refuses_the_change()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var hot = await ValueHelperAsync(HelperType.Boolean, "hot", "false");
        var workflow = await WorkflowAsync("Heating", Definition(Writer("w", hot.Id, "Boolean", "expr:${helper.level} > 3")));
        var log = new WorkflowExecutionLog(Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value, null, WorkflowExecutionStatus.Running, Now);
        _seed.WorkflowStore().WorkflowExecutionLogs.Add(log);
        await _seed.WorkflowStore().SaveChangesAsync();
        var payload = JsonSerializer.Serialize(new WorkflowSuspensionStatePayload
        {
            VariablesJson = "{}",
            PreviousOutputsJson = "{}",
            TriggerEnvelopeJson = "{}",
            ExecutionStateId = null,
        });
        _seed.WorkflowStore().WorkflowSuspensions.Add(new WorkflowSuspension(
            Guid.NewGuid(), log.Id, workflow.Id, "wait", WorkflowSuspensionKind.WaitForTrigger, "{}", payload, Now, Now.AddHours(1)));
        await _seed.WorkflowStore().SaveChangesAsync();

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));

        refused.Blockers.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.ParkedSuspension);
    }

    [Fact]
    public async Task A_SetHelperValue_node_that_names_the_helper_refuses_the_change_though_the_workflow_compiles()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var definition = Definition(Writer("reset", level.Id, "Number", 0));
        await WorkflowAsync("Reset", definition);
        await CompilesAsync(definition);

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));

        var blocker = refused.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.SetHelperValueNode);
        blocker.Subject.Should().Contain("Reset");
    }

    [Fact]
    public async Task An_expression_helper_that_reads_the_helper_and_no_longer_types_refuses_the_change()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        await DerivedHelperAsync("big", "${helper.level} > 3", "Boolean");
        await DerivedHelperAsync("echo", "${helper.level}", "Number");

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));

        var blocker = refused.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.ReadingHelperDoesNotType);
        blocker.Subject.Should().Contain("echo");
    }

    [Fact]
    public async Task An_expression_helper_that_reads_the_helper_and_still_types_does_not_hold_the_change_up()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        await DerivedHelperAsync("big", "${helper.level} > 3", "Boolean");

        var changed = await _helpers.UpdateAsync(level.Id, Retype(level, HelperType.Counter, "1"), CancellationToken.None);

        changed.Type.Should().Be("Counter");
    }

    [Theory]
    [InlineData("run")]
    [InlineData("suspension")]
    public async Task A_change_that_leaves_the_term_alone_is_still_held_up_by_a_run_or_suspension_of_a_version_that_reads_the_helper(string held)
    {
        var counter = await ValueHelperAsync(HelperType.Counter, "presses", "3");
        var hot = await ValueHelperAsync(HelperType.Boolean, "hot", "false");
        var workflow = await WorkflowAsync("Watching", Definition(Writer("w", hot.Id, "Boolean", "expr:${helper.presses} > 3")));
        if (held == "run")
            await AddStateAsync(workflow, 1, "Running");
        else
            await ParkAsync(workflow, null);

        var refused = await RefusedAsync(counter.Id, Retype(counter, HelperType.DateTime, "1760000000"));

        refused.Blockers.Should().ContainSingle().Which.Code.Should().Be(held == "run" ? HelperTypeChangeBlocker.UnfinishedRun : HelperTypeChangeBlocker.ParkedSuspension);
    }

    [Theory]
    [InlineData("7.5")]
    [InlineData("\"seven\"")]
    [InlineData(null)]
    public async Task A_type_change_needs_a_value_that_grades_as_a_literal_of_the_new_type(string? value)
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");

        var act = async () => await _helpers.UpdateAsync(level.Id, Retype(level, HelperType.Counter, value), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>();
        var stored = await StoredAsync(level.Id);
        (stored.Type, stored.ValueJson).Should().Be(("Number", "5"));
    }

    [Fact]
    public async Task A_value_helper_does_not_become_an_expression_helper()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");

        var act = async () => await _helpers.UpdateAsync(level.Id, Retype(level, HelperType.ExpressionDerived, "1"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>();
    }

    [Fact]
    public async Task A_new_result_type_is_accepted_when_nothing_depends_on_it_and_the_stored_value_goes_with_the_old_one()
    {
        var score = await DerivedHelperAsync("score", "1 + 2", "Int");

        var changed = await _helpers.UpdateAsync(score.Id, new HelperUpdateInput("score", "{}", ResultType: "Int?"), CancellationToken.None);

        changed.ResultType.Should().Be("Int?");
        changed.ValueJson.Should().Be("null");
    }

    [Fact]
    public async Task A_new_result_type_is_refused_while_a_dependent_version_does_not_compile_against_it()
    {
        var score = await DerivedHelperAsync("score", "1 + 2", "Int");
        var total = await ValueHelperAsync(HelperType.Counter, "total", "0");
        var totalling = Definition(Writer("w", total.Id, "Int", "expr:${helper.score}"));
        await WorkflowAsync("Totalling", totalling);
        await CompilesAsync(totalling);

        var refused = await RefusedAsync(score.Id, new HelperUpdateInput("score", "{}", ResultType: "Int?"));

        refused.Blockers.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.VersionDoesNotCompile);
        (await StoredAsync(score.Id)).ResultType.Should().Be("Int");
    }

    [Fact]
    public async Task A_value_is_refused_where_the_type_does_not_change()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");

        var act = async () => await _helpers.UpdateAsync(level.Id, new HelperUpdateInput("level", "{}", ValueJson: "6"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>();
    }

    [Fact]
    public async Task An_IncrementHelper_node_naming_a_counter_refuses_its_change_to_Number()
    {
        var presses = await ValueHelperAsync(HelperType.Counter, "presses", "3");
        await WorkflowAsync("Counting", Definition(new Node("inc", new
        {
            id = "inc",
            blockTypeId = "IncrementHelper",
            configuration = new Dictionary<string, object?> { ["HelperId"] = presses.Id.ToString("D") },
        })));

        var refused = await RefusedAsync(presses.Id, Retype(presses, HelperType.Number, "3"));

        refused.Blockers.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.IncrementHelperNode);
    }

    [Fact]
    public async Task A_SetHelperValue_node_refuses_a_Counter_to_DateTime_change_though_the_term_stays()
    {
        var counter = await ValueHelperAsync(HelperType.Counter, "presses", "3");
        var definition = Definition(Writer("reset", counter.Id, "Int", 0));
        await WorkflowAsync("Reset", definition);
        await CompilesAsync(definition);

        var refused = await RefusedAsync(counter.Id, Retype(counter, HelperType.DateTime, "1760000000"));

        refused.Blockers.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.SetHelperValueNode);
        (await StoredAsync(counter.Id)).Type.Should().Be("Counter");
    }

    [Fact]
    public async Task A_SetHelperValue_node_inside_a_sub_canvas_refuses_the_change()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        await WorkflowAsync("Looping", Definition(new Node("loop", new
        {
            id = "loop",
            blockTypeId = "ForEach",
            subCanvases = new Dictionary<string, object>
            {
                ["body"] = new { nodes = new[] { Writer("reset", level.Id, "Number", 0).Json }, edges = Array.Empty<object>() },
            },
        })));

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));

        refused.Blockers.Should().Contain(b => b.Code == HelperTypeChangeBlocker.SetHelperValueNode);
    }

    [Fact]
    public async Task A_parked_suspension_whose_payload_manifest_names_an_older_dependent_version_refuses_the_change()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var hot = await ValueHelperAsync(HelperType.Boolean, "hot", "false");
        var callee = await WorkflowAsync("Callee", Definition(Writer("w", hot.Id, "Boolean", "expr:${helper.level} > 3")));
        var olderVersion = callee.CurrentVersionId!.Value;
        var newer = new WorkflowVersion(Guid.NewGuid(), callee.Id, 2, SeededWorkflow.WellFormed(SeededWorkflow.StartOnly), null, null, _userId, Now,
            isPublished: true, publishedAtUtc: Now);
        _seed.WorkflowStore().WorkflowVersions.Add(newer);
        await _seed.WorkflowStore().SaveChangesAsync();
        callee.SetCurrentVersion(newer, Now);
        await _seed.WorkflowStore().SaveChangesAsync();
        var caller = await WorkflowAsync("Caller", SeededWorkflow.StartOnly);
        await ParkAsync(caller, JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [callee.Id] = olderVersion }));

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));

        var blocker = refused.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.ParkedSuspension);
        blocker.Subject.Should().Contain("Callee").And.Contain("version 1");
    }

    private async Task ParkAsync(Workflow workflow, string? pinnedVersionsJson, string? rawPayload = null)
    {
        var log = new WorkflowExecutionLog(Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value, null, WorkflowExecutionStatus.Running, Now);
        _seed.WorkflowStore().WorkflowExecutionLogs.Add(log);
        await _seed.WorkflowStore().SaveChangesAsync();
        var payload = rawPayload ?? JsonSerializer.Serialize(new WorkflowSuspensionStatePayload
        {
            VariablesJson = "{}",
            PreviousOutputsJson = "{}",
            TriggerEnvelopeJson = "{}",
            ExecutionStateId = null,
            PinnedVersionsJson = pinnedVersionsJson,
        });
        _seed.WorkflowStore().WorkflowSuspensions.Add(new WorkflowSuspension(
            Guid.NewGuid(), log.Id, workflow.Id, "wait", WorkflowSuspensionKind.WaitForTrigger, "{}", payload, Now, Now.AddHours(1)));
        await _seed.WorkflowStore().SaveChangesAsync();
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Running")]
    [InlineData("Waiting")]
    [InlineData("Suspended")]
    public async Task Every_state_of_a_dependent_run_that_has_not_ended_refuses_the_change(string status)
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var hot = await ValueHelperAsync(HelperType.Boolean, "hot", "false");
        var workflow = await WorkflowAsync("Heating", Definition(Writer("w", hot.Id, "Boolean", "expr:${helper.level} > 3")));
        await AddStateAsync(workflow, 1, status);

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));

        refused.Blockers.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.UnfinishedRun);
    }

    [Fact]
    public async Task Increments_queued_before_a_change_from_Counter_are_dropped()
    {
        var counter = await ValueHelperAsync(HelperType.Counter, "presses", "3");
        await _helpers.IncrementAsync(counter.Id, 5, CancellationToken.None);
        await _helpers.UpdateAsync(counter.Id, Retype(counter, HelperType.Number, "1"), CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(1));

        var stored = await StoredAsync(counter.Id);
        (stored.Type, stored.ValueJson).Should().Be(("Number", "1"));
    }

    [Fact]
    public async Task An_expression_helper_does_not_become_a_value_helper()
    {
        var score = await DerivedHelperAsync("score", "1 + 2", "Int");

        var act = async () => await _helpers.UpdateAsync(
            score.Id, new HelperUpdateInput("score", "{}", Type: HelperType.Number, ValueJson: "1"), CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>();
    }

    private sealed class HookClock(DateTimeOffset now) : ISystemClock
    {
        public Action? OnRead { get; set; }

        public DateTimeOffset UtcNow
        {
            get
            {
                var hook = OnRead;
                OnRead = null;
                hook?.Invoke();
                return now;
            }
        }
    }

    private void ChangeTypeBehindTheServiceBack(Guid id, HelperType to) =>
        _seed.Helpers.Where(h => h.Id == id).ExecuteUpdate(set => set.SetProperty(h => h.Type, to));

    [Fact]
    public async Task A_value_graded_for_a_type_that_changed_meanwhile_is_refused_and_not_stored()
    {
        var flag = await ValueHelperAsync(HelperType.Boolean, "flag", "true");
        var clock = new HookClock(Now);
        await using var racing = ServiceOver(clock);
        clock.OnRead = () => ChangeTypeBehindTheServiceBack(flag.Id, HelperType.Number);

        var act = async () => await racing.SetValueAsync(flag.Id, "false", CancellationToken.None);

        await act.Should().ThrowAsync<HelperInvalidValueDomainException>();
        var stored = await StoredAsync(flag.Id);
        (stored.Type, stored.ValueJson).Should().Be(("Number", "true"));
    }

    [Fact]
    public async Task A_value_written_to_a_helper_deleted_meanwhile_is_answered_not_found()
    {
        var flag = await ValueHelperAsync(HelperType.Boolean, "flag", "true");
        var clock = new HookClock(Now);
        await using var racing = ServiceOver(clock);
        clock.OnRead = () => _seed.Helpers.Where(h => h.Id == flag.Id).ExecuteDelete();

        var act = async () => await racing.SetValueAsync(flag.Id, "false", CancellationToken.None);

        await act.Should().ThrowAsync<HelperNotFoundDomainException>();
    }

    [Fact]
    public async Task A_counter_flush_that_loses_the_race_to_a_type_change_stores_nothing()
    {
        var counter = await ValueHelperAsync(HelperType.Counter, "presses", "3");
        var clock = new HookClock(Now);
        var fired = new TaskCompletionSource();
        await using var racing = ServiceOver(clock);
        clock.OnRead = () =>
        {
            ChangeTypeBehindTheServiceBack(counter.Id, HelperType.Number);
            fired.SetResult();
        };

        await racing.IncrementAsync(counter.Id, 5, CancellationToken.None);
        await fired.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        var stored = await StoredAsync(counter.Id);
        (stored.Type, stored.ValueJson).Should().Be(("Number", "3"));
    }

    [Theory]
    [InlineData("toValue")]
    [InlineData("fromValue")]
    public async Task A_state_change_trigger_that_compares_a_value_of_the_helper_refuses_the_change(string compared)
    {
        var vacation = await ValueHelperAsync(HelperType.Boolean, "vacation", "false");
        var workflow = await WorkflowAsync("Away mode", SeededWorkflow.StartOnly);
        await TriggerAsync(workflow, vacation.Id, toValue: compared == "toValue" ? "true" : null, fromValue: compared == "fromValue" ? "false" : null);

        var refused = await RefusedAsync(vacation.Id, Retype(vacation, HelperType.Number, "1"));

        var blocker = refused.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.StateChangeTrigger);
        blocker.Subject.Should().Contain("Vacation watch");
        (await StoredAsync(vacation.Id)).Type.Should().Be("Boolean");
    }

    [Fact]
    public async Task A_state_change_trigger_that_compares_a_value_refuses_a_change_that_keeps_the_term()
    {
        var counter = await ValueHelperAsync(HelperType.Counter, "presses", "3");
        var workflow = await WorkflowAsync("Counting", SeededWorkflow.StartOnly);
        await TriggerAsync(workflow, counter.Id, toValue: "10");

        var refused = await RefusedAsync(counter.Id, Retype(counter, HelperType.DateTime, "1760000000"));

        refused.Blockers.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.StateChangeTrigger);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("1")]
    public async Task A_trigger_whose_toValue_is_not_a_json_string_is_read_as_the_runtime_reads_it(string rawToValue)
    {
        var vacation = await ValueHelperAsync(HelperType.Boolean, "vacation", "false");
        var workflow = await WorkflowAsync("Away mode", SeededWorkflow.StartOnly);
        await RawTriggerAsync(workflow, "StateChange", $"{{\"helperId\":\"{vacation.Id:D}\",\"toValue\":{rawToValue}}}");

        var refused = await RefusedAsync(vacation.Id, Retype(vacation, HelperType.Number, "1"));

        refused.Blockers.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.StateChangeTrigger);
    }

    [Fact]
    public async Task A_trigger_whose_type_id_differs_only_in_case_still_compares_and_refuses_the_change()
    {
        var vacation = await ValueHelperAsync(HelperType.Boolean, "vacation", "false");
        var workflow = await WorkflowAsync("Away mode", SeededWorkflow.StartOnly);
        await RawTriggerAsync(workflow, "statechange", $"{{\"helperId\":\"{vacation.Id:D}\",\"toValue\":\"true\"}}");

        var refused = await RefusedAsync(vacation.Id, Retype(vacation, HelperType.Number, "1"));

        refused.Blockers.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.StateChangeTrigger);
    }

    [Fact]
    public async Task A_state_change_trigger_whose_configuration_cannot_be_parsedRefuses_the_change_instead_of_failing()
    {
        var vacation = await ValueHelperAsync(HelperType.Boolean, "vacation", "false");
        var workflow = await WorkflowAsync("Away mode", SeededWorkflow.StartOnly);
        await RawTriggerAsync(workflow, "StateChange", "{\"x\":" + new string('[', 70) + new string(']', 70) + "}");

        var refused = await RefusedAsync(vacation.Id, Retype(vacation, HelperType.Number, "1"));

        refused.Blockers.Should().ContainSingle().Which.Subject.Should().Contain("Vacation watch");
    }

    [Fact]
    public async Task A_trigger_that_compares_nothing_or_watches_something_else_does_not_hold_the_change_up()
    {
        var vacation = await ValueHelperAsync(HelperType.Boolean, "vacation", "false");
        var other = await ValueHelperAsync(HelperType.Boolean, "other", "false");
        var workflow = await WorkflowAsync("Away mode", SeededWorkflow.StartOnly);
        await TriggerAsync(workflow, vacation.Id);
        await TriggerAsync(workflow, vacation.Id, toValue: "", fromValue: "");
        await TriggerAsync(workflow, other.Id, toValue: "true");
        await TriggerAsync(workflow, vacation.Id, toValue: "true", type: "Cron");

        var changed = await _helpers.UpdateAsync(vacation.Id, Retype(vacation, HelperType.Number, "1"), CancellationToken.None);

        changed.Type.Should().Be("Number");
    }

    [Fact]
    public async Task A_WaitForTrigger_node_in_a_sub_canvas_that_waits_on_a_comparing_trigger_refuses_the_change()
    {
        var vacation = await ValueHelperAsync(HelperType.Boolean, "vacation", "false");
        var owner = await WorkflowAsync("Owner", SeededWorkflow.StartOnly);
        var trigger = await TriggerAsync(owner, vacation.Id, toValue: "true");
        await WorkflowAsync("Waiting", Definition(InLoop("loop", Waiter("wait", trigger))));

        var refused = await RefusedAsync(vacation.Id, Retype(vacation, HelperType.Number, "1"));

        refused.Blockers.Should().Contain(b => b.Code == HelperTypeChangeBlocker.WaitForTriggerNode && b.Subject.Contains("Waiting"));
    }

    [Fact]
    public async Task A_draft_with_a_WaitForTrigger_node_that_waits_on_a_comparing_trigger_refuses_the_change()
    {
        var vacation = await ValueHelperAsync(HelperType.Boolean, "vacation", "false");
        var owner = await WorkflowAsync("Owner", SeededWorkflow.StartOnly);
        var trigger = await TriggerAsync(owner, vacation.Id, toValue: "true");
        await WorkflowAsync("Waiting", SeededWorkflow.StartOnly, draft: Definition(Waiter("wait", trigger)));

        var refused = await RefusedAsync(vacation.Id, Retype(vacation, HelperType.Number, "1"));

        refused.Blockers.Should().Contain(b => b.Code == HelperTypeChangeBlocker.WaitForTriggerNode && b.Subject.Contains("draft"));
    }

    [Fact]
    public async Task A_WaitForTrigger_node_that_waits_on_a_trigger_comparing_nothing_does_not_hold_the_change_up()
    {
        var vacation = await ValueHelperAsync(HelperType.Boolean, "vacation", "false");
        var owner = await WorkflowAsync("Owner", SeededWorkflow.StartOnly);
        var trigger = await TriggerAsync(owner, vacation.Id);
        var waiting = Definition(Waiter("wait", trigger));
        await WorkflowAsync("Waiting", waiting);
        await CompilesAsync(waiting);

        var changed = await _helpers.UpdateAsync(vacation.Id, Retype(vacation, HelperType.Number, "1"), CancellationToken.None);

        changed.Type.Should().Be("Number");
    }

    [Fact]
    public async Task A_run_row_whose_pin_manifest_cannot_be_read_refuses_the_change_instead_of_failing()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var workflow = await WorkflowAsync("Heating", SeededWorkflow.StartOnly);
        await AddStateAsync(workflow, 1, "Running", "[1]");
        await ParkAsync(workflow, null, rawPayload: "[1]");

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));

        refused.Blockers.Should().HaveCount(2).And.OnlyContain(b => b.Code == HelperTypeChangeBlocker.UnreadableRunRow);
    }

    [Fact]
    public async Task An_expression_helper_that_reads_it_and_declares_no_result_type_refuses_the_change()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var untyped = await DerivedHelperAsync("untyped", "${helper.level} > 3", "Boolean");
        await _seed.Helpers.Where(h => h.Id == untyped.Id).ExecuteUpdateAsync(set => set.SetProperty(h => h.ResultType, (string?)null));

        var refused = await RefusedAsync(level.Id, Retype(level, HelperType.Counter, "1"));

        var blocker = refused.Blockers.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.ReadingHelperHasNoResultType);
        blocker.Subject.Should().Contain("untyped");
    }

    [Fact]
    public async Task A_new_result_type_resets_the_stored_value_and_says_so_to_whoever_listens()
    {
        var score = await DerivedHelperAsync("score", "1 + 2", "Int");
        await _seed.Helpers.Where(h => h.Id == score.Id).ExecuteUpdateAsync(set => set.SetProperty(h => h.ValueJson, "3"));
        var seen = new List<HelperEventState>();
        Task Listen(Reeve.PluginAbstractions.DeviceStateSnapshot snapshot, CancellationToken _)
        {
            if (HelperEventState.TryParse(snapshot.StateJson, out var state) && state is not null)
                seen.Add(state);
            return Task.CompletedTask;
        }

        _feed.Subscribe(Listen);
        await _helpers.UpdateAsync(score.Id, new HelperUpdateInput("score", "{}", ResultType: "Int?"), CancellationToken.None);
        _feed.Unsubscribe(Listen);

        seen.Should().ContainSingle().Which.Should().Match<HelperEventState>(e => e.PreviousValue == "3" && e.NewValue == "null");
    }

    [Fact]
    public async Task A_proposed_term_is_answered_to_no_flow_that_captured_it_once_the_check_is_over()
    {
        var level = await ValueHelperAsync(HelperType.Number, "level", "5");
        var path = new HelperPath(new[] { "level" });
        var resolver = _services.GetRequiredService<IHelperResolver>();
        var proposal = HelperResolver.Propose(level.Id, "Boolean");
        var captured = ExecutionContext.Capture()!;
        var during = await resolver.CheckAsync([path], CancellationToken.None);
        proposal.Dispose();

        Task<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>? later = null;
        ExecutionContext.Run(captured, _ => later = resolver.CheckAsync([path], CancellationToken.None).AsTask(), null);
        var after = await later!;

        during[path].Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Boolean"));
        after[path].Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Number"));
    }
}
