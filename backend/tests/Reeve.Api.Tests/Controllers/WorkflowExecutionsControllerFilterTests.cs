#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkflowExecutionsControllerFilterTests
{
    private const string Plugin = "acme.notify";

    private readonly IWorkflowExecutionStateStore _store = Substitute.For<IWorkflowExecutionStateStore>();
    private readonly IMachineRunStore _machineRuns = NoMachineRuns();

    [Fact]
    public async Task The_plugin_filter_lists_only_the_live_runs_the_uninstall_wait_would_count_under_the_other_filters()
    {
        var counted = Run("Morning");
        var liveRuns = new ScriptedLiveRuns([counted]);
        var counts = Row(counted.ExecutionId, WorkflowExecutionStateStatus.Running);
        _store.ListAsync(null, Arg.Is<WorkflowExecutionStateStatus[]?>(s => s != null && s.Length == 1 && s[0] == WorkflowExecutionStateStatus.Running),
                null, null, 1, 50, Arg.Is<IReadOnlyCollection<Guid>?>(ids => ids != null && ids.SequenceEqual(new[] { counted.ExecutionId })),
                Arg.Any<CancellationToken>())
            .Returns([counts]);

        var controller = Controller(liveRuns, BlocksOf(Plugin, "acme.notify.send", "acme.notify.ring"));

        var result = await controller.ListExecutions(status: ["Running"], pluginTypeId: Plugin);

        Rows(result).Select(row => row.ExecutionId).Should().Equal(counted.ExecutionId);
        await _machineRuns.Received(1).ListAsync(
            Arg.Is<MachineRunQuery>(query => query.ExecutionIds != null && query.ExecutionIds.SequenceEqual(new[] { counted.ExecutionId })
                && query.Statuses != null && query.Statuses.States.SequenceEqual(new[] { MachineRunState.Running })),
            Arg.Any<CancellationToken>());
        liveRuns.Asked.Should().ContainSingle().Which.Should().BeEquivalentTo(["acme.notify.send", "acme.notify.ring"]);
        AppliedFilters(controller).Should().BeEquivalentTo(["status", "pluginTypeId"]);
    }

    [Fact]
    public async Task A_list_without_filters_says_it_applied_none_so_a_caller_can_tell_it_from_an_older_build()
    {
        _store.ListAsync(Arg.Any<Guid?>(), Arg.Any<WorkflowExecutionStateStatus[]?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<DateTimeOffset?>(),
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<Guid>?>(), Arg.Any<CancellationToken>())
            .Returns([]);
        var controller = Controller(new EmptyLiveRuns(), BlocksOf(Plugin));

        await controller.ListExecutions();

        controller.Response.Headers.Should().ContainKey(WorkflowExecutionsController.AppliedFiltersHeader);
        AppliedFilters(controller).Should().BeEmpty();
    }

    [Fact]
    public async Task A_plugin_whose_blocks_no_replica_knows_matches_no_run()
    {
        _store.ListAsync(Arg.Any<Guid?>(), Arg.Any<WorkflowExecutionStateStatus[]?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<DateTimeOffset?>(),
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<Guid>?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<Guid>?>(6) is { Count: 0 } ? [] : [Row(Guid.NewGuid(), WorkflowExecutionStateStatus.Running)]);

        var result = await Controller(new ScriptedLiveRuns([]), BlocksOf("other.plugin", "other.block"))
            .ListExecutions(pluginTypeId: Plugin);

        Rows(result).Should().BeEmpty();
    }

    [Fact]
    public async Task Several_statuses_match_any_of_them_and_one_status_still_works_as_an_older_frontend_sends_it()
    {
        var running = Row(Guid.NewGuid(), WorkflowExecutionStateStatus.Running);
        var suspended = Row(Guid.NewGuid(), WorkflowExecutionStateStatus.Suspended);
        _store.ListAsync(Arg.Any<Guid?>(), Arg.Any<WorkflowExecutionStateStatus[]?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<DateTimeOffset?>(),
                Arg.Any<int>(), Arg.Any<int>(), null, Arg.Any<CancellationToken>())
            .Returns(call => new[] { running, suspended }
                .Where(row => call.ArgAt<WorkflowExecutionStateStatus[]?>(1) is not { } statuses || statuses.Contains(row.Status))
                .ToList());
        var controller = Controller(new EmptyLiveRuns(), BlocksOf(Plugin));

        Rows(await controller.ListExecutions(status: ["Running", "suspended"])).Select(row => row.Status)
            .Should().BeEquivalentTo(["Running", "Suspended"]);
        Rows(await controller.ListExecutions(status: ["Running"])).Select(row => row.Status).Should().Equal("Running");
        Rows(await controller.ListExecutions()).Should().HaveCount(2, "no status means every status");
    }

    [Theory]
    [InlineData("NotAStatus")]
    [InlineData("99")]
    [InlineData("1")]
    [InlineData("Running,Sleeping")]
    [InlineData("Running, Failed")]
    public async Task A_status_that_is_not_one_status_name_is_refused(string unknown)
    {
        var result = await Controller(new EmptyLiveRuns(), BlocksOf(Plugin)).ListExecutions(status: ["Running", unknown]);

        result.Result.Should().BeOfType<BadRequestObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private static LiveBlockRun Run(string workflowName) =>
        new(Guid.NewGuid(), Guid.NewGuid(), workflowName, WorkflowExecutionStateStatus.Running);

    private static IPluginBlockTypeIds BlocksOf(string owner, params string[] blockTypeIds)
    {
        var blocks = Substitute.For<IPluginBlockTypeIds>();
        blocks.ReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => string.Equals(call.Arg<string>(), owner, StringComparison.OrdinalIgnoreCase)
                ? blockTypeIds.ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>());
        return blocks;
    }

    private static IMachineRunStore NoMachineRuns()
    {
        var store = Substitute.For<IMachineRunStore>();
        store.ListAsync(Arg.Any<MachineRunQuery>(), Arg.Any<CancellationToken>()).Returns(new MachineRunPage([], false));
        return store;
    }

    private WorkflowExecutionsController Controller(ILiveRunsUsingBlocks liveRuns, IPluginBlockTypeIds blocks) =>
        new(new Reeve.Infrastructure.Workflows.WorkflowExecutionRuns(_store, _machineRuns, Substitute.For<IServiceScopeFactory>()), new Reeve.Infrastructure.Workflows.WorkflowRunCanceller(_store, Substitute.For<IWorkflowSuspensionService>(), runResumer: null!, Substitute.For<IWorkflowExecutionNotifier>(), _machineRuns, Substitute.For<Reeve.Infrastructure.BackendCluster.IBackendCluster>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Workflows.WorkflowRunCanceller>.Instance), blocks, liveRuns)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private static IEnumerable<string> AppliedFilters(ControllerBase controller) =>
        controller.Response.Headers[WorkflowExecutionsController.AppliedFiltersHeader].ToString()
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static IReadOnlyList<WorkflowExecutionSummaryResponse> Rows(ActionResult<IReadOnlyList<WorkflowExecutionSummaryResponse>> result) =>
        (IReadOnlyList<WorkflowExecutionSummaryResponse>)result.Result.Should().BeOfType<OkObjectResult>().Which.Value!;

    private static WorkflowExecutionStateRow Row(Guid executionId, WorkflowExecutionStateStatus status) => new()
    {
        ExecutionId = executionId,
        WorkflowId = Guid.NewGuid(),
        WorkflowVersion = 1,
        Status = status,
        CurrentBlockPath = string.Empty,
        VariablesJson = "{}",
        StartedAtUtc = DateTimeOffset.UnixEpoch,
        LastTransitionUtc = DateTimeOffset.UnixEpoch,
    };

    private sealed class ScriptedLiveRuns(IReadOnlyList<LiveBlockRun> answer) : ILiveRunsUsingBlocks
    {
        public List<IReadOnlyCollection<string>> Asked { get; } = [];

        public Task<IReadOnlyList<LiveBlockRun>> ListAsync(IReadOnlyCollection<string> blockTypeIds, CancellationToken cancellationToken)
        {
            Asked.Add(blockTypeIds);
            return Task.FromResult(answer);
        }
    }

    private sealed class EmptyLiveRuns : ILiveRunsUsingBlocks
    {
        public Task<IReadOnlyList<LiveBlockRun>> ListAsync(IReadOnlyCollection<string> blockTypeIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<LiveBlockRun>>([]);
    }
}
