using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workflows;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkflowExecutionsControllerFilterTests
{
    private const string Plugin = "acme.notify";

    private readonly List<MachineRunRow> _rows = [];
    private readonly IMachineRunStore _machineRuns = Substitute.For<IMachineRunStore>();

    public WorkflowExecutionsControllerFilterTests() =>
        _machineRuns.ListAsync(Arg.Any<MachineRunQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<MachineRunQuery>()));

    [Fact]
    public async Task The_plugin_filter_lists_only_the_live_runs_the_uninstall_wait_would_count_under_the_other_filters()
    {
        var counted = Run("Morning");
        var liveRuns = new ScriptedLiveRuns([counted]);
        _rows.Add(Row(counted.ExecutionId, MachineRunState.Running));
        _rows.Add(Row(Guid.NewGuid(), MachineRunState.Running));
        var controller = Controller(liveRuns, BlocksOf(Plugin, "acme.notify.send", "acme.notify.ring"));

        var result = await controller.ListExecutions(status: ["Running"], pluginTypeId: Plugin);

        Rows(result).Select(row => row.ExecutionId).Should().Equal(counted.ExecutionId);
        liveRuns.Asked.Should().ContainSingle().Which.Should().BeEquivalentTo(["acme.notify.send", "acme.notify.ring"]);
        AppliedFilters(controller).Should().BeEquivalentTo(["status", "pluginTypeId"]);
    }

    [Fact]
    public async Task A_list_without_filters_says_it_applied_none_so_a_caller_can_tell_it_from_an_older_build()
    {
        var controller = Controller(new EmptyLiveRuns(), BlocksOf(Plugin));

        await controller.ListExecutions();

        controller.Response.Headers.Should().ContainKey(WorkflowExecutionsController.AppliedFiltersHeader);
        AppliedFilters(controller).Should().BeEmpty();
    }

    [Fact]
    public async Task A_plugin_whose_blocks_no_replica_knows_matches_no_run()
    {
        _rows.Add(Row(Guid.NewGuid(), MachineRunState.Running));

        var result = await Controller(new ScriptedLiveRuns([]), BlocksOf("other.plugin", "other.block"))
            .ListExecutions(pluginTypeId: Plugin);

        Rows(result).Should().BeEmpty();
    }

    [Fact]
    public async Task Several_statuses_match_any_of_them_and_one_status_still_works_as_an_older_frontend_sends_it()
    {
        _rows.Add(Row(Guid.NewGuid(), MachineRunState.Running));
        _rows.Add(Row(Guid.NewGuid(), MachineRunState.Parked, MachineRunParkedKind.Trigger));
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
        blocks.Read(Arg.Any<string>())
            .Returns(call => string.Equals(call.Arg<string>(), owner, StringComparison.OrdinalIgnoreCase)
                ? blockTypeIds.ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>());
        return blocks;
    }

    private MachineRunPage Matching(MachineRunQuery query) => new(
        [.. _rows.Where(row => (query.ExecutionIds is null || query.ExecutionIds.Contains(row.ExecutionId))
            && (query.Statuses is not { } wanted || wanted.States.Contains(row.State)
                || (row.ParkedKind is { } parked && wanted.ParkedKinds.Contains(parked))))],
        false);

    private WorkflowExecutionsController Controller(ILiveRunsUsingBlocks liveRuns, IPluginBlockTypeIds blocks) =>
        new(new WorkflowExecutionRuns(_machineRuns, Scopes()),
            new WorkflowRunCanceller(_machineRuns, Substitute.For<IBackendCluster>()), blocks, liveRuns)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private static IServiceScopeFactory Scopes()
    {
        var store = Guid.NewGuid().ToString();
        return new ServiceCollection()
            .AddDbContext<WorkflowDbContext>(options => options.UseInMemoryDatabase(store))
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
    }

    private static IEnumerable<string> AppliedFilters(ControllerBase controller) =>
        controller.Response.Headers[WorkflowExecutionsController.AppliedFiltersHeader].ToString()
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static IReadOnlyList<WorkflowExecutionSummaryResponse> Rows(ActionResult<IReadOnlyList<WorkflowExecutionSummaryResponse>> result) =>
        (IReadOnlyList<WorkflowExecutionSummaryResponse>)result.Result.Should().BeOfType<OkObjectResult>().Which.Value!;

    private static MachineRunRow Row(Guid executionId, MachineRunState state, MachineRunParkedKind? parked = null) => new(
        executionId, Guid.NewGuid(), state, parked, null, 1, 1, 1, Guid.NewGuid(), null, WorkflowStartKind.Manual,
        WorkflowTraceMode.Errors, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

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
