using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitTemplateLeafAnswerTests
{
    private static readonly Guid Door = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Window = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly Expressions expressions = new();
    private readonly Ids ids = new();

    private async Task<WorkflowLeafAnswer> RunAsync(long timeout = 60)
    {
        await using var services = new ServiceCollection().AddSingleton<IHelperIds>(ids).BuildServiceProvider();
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = NullLogger.Instance,
            Services = services,
            Expressions = expressions,
        };

        return await new WaitTemplateBlock().ExecuteOrWaitAsync(
            new Dictionary<string, object?> { ["TimeoutSeconds"] = timeout }, context, CancellationToken.None);
    }

    private async Task<WorkflowWait> WaitAsync() =>
        (await RunAsync()).Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Subject.Request;

    private void Reads(string[] helpers, bool clock = false, params string[] namespaces)
    {
        expressions.Reads = new WorkflowExpressionReads
        {
            HelperPaths = [.. helpers.Select(name => (IReadOnlyList<string>)[name])],
            ReadsClock = clock,
            HostNamespaces = namespaces,
        };
    }

    [Fact]
    public async Task A_condition_that_already_holds_is_done_without_a_wait()
    {
        expressions.Value = true;

        var answer = await RunAsync();

        answer.Should().BeOfType<WorkflowLeafAnswer.DoneAnswer>().Which.Outputs.Should().BeEquivalentTo(
            new Dictionary<string, object?> { ["Outcome"] = "satisfied", ["LastEvaluation"] = true });
    }

    [Fact]
    public async Task An_expression_that_reads_only_helpers_and_the_trigger_waits_for_their_changes()
    {
        ids.Known["door"] = Door;
        ids.Known["window"] = Window;
        Reads(["door", "window"], namespaces: "trigger");

        var wait = (await WaitAsync()).Should().BeOfType<WorkflowWaitTrigger>().Subject;

        wait.Keys.Should().BeEquivalentTo(HelperWaitKey.Of(Door), HelperWaitKey.Of(Window));
        wait.Check.Should().Be(new WorkflowWaitCheck("Expression"));
        wait.Timeout.Should().Be(TimeSpan.FromSeconds(60));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "device")]
    public async Task An_expression_that_reads_the_time_or_another_namespace_is_checked_every_five_seconds(
        bool clock, string? other)
    {
        ids.Known["door"] = Door;
        Reads(["door"], clock, other is null ? [] : [other]);

        var wait = (await WaitAsync()).Should().BeOfType<WorkflowWaitRecheck>().Subject;

        wait.Interval.Should().Be(TimeSpan.FromSeconds(5));
        wait.Keys.Should().Equal(HelperWaitKey.Of(Door));
        wait.Timeout.Should().Be(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task A_helper_path_that_does_not_resolve_keeps_the_expression_checked_every_five_seconds()
    {
        ids.Known["door"] = Door;
        Reads(["door", "gone"]);

        var wait = (await WaitAsync()).Should().BeOfType<WorkflowWaitRecheck>().Subject;

        wait.Interval.Should().Be(TimeSpan.FromSeconds(5));
        wait.Keys.Should().Equal(HelperWaitKey.Of(Door));
    }

    [Fact]
    public async Task An_expression_that_reads_nothing_that_moves_is_asked_again_only_at_the_timeout()
    {
        Reads([], namespaces: "trigger");

        var wait = (await WaitAsync()).Should().BeOfType<WorkflowWaitRecheck>().Subject;

        wait.Interval.Should().Be(TimeSpan.FromSeconds(60));
        wait.Timeout.Should().Be(TimeSpan.FromSeconds(60));
        wait.Keys.Should().BeNull();
    }

    [Theory]
    [InlineData("satisfied", true)]
    [InlineData("timed_out", null)]
    public void A_resumed_wait_answers_the_outcome_and_the_last_evaluation(string outcome, bool? evaluation)
    {
        var outputs = new WaitTemplateBlock().ResumedOutputs(
            JsonSerializer.SerializeToElement(new { outcome }), null!);

        outputs.Should().BeEquivalentTo(
            new Dictionary<string, object?> { ["Outcome"] = outcome, ["LastEvaluation"] = evaluation });
    }

    private sealed class Expressions : IWorkflowBlockExpressions
    {
        public bool Value { get; set; }

        public WorkflowExpressionReads Reads { get; set; } =
            new() { HelperPaths = [], ReadsClock = false, HostNamespaces = [] };

        public object? Evaluate(string input, IReadOnlyDictionary<string, object?> variables) => Value;

        public WorkflowExpressionReads ReadsOf(string input) => Reads;
    }

    private sealed class Ids : IHelperIds
    {
        public Dictionary<string, Guid> Known { get; } = [];

        public Task<IReadOnlyDictionary<HelperPath, Guid>> ResolveIdsAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<HelperPath, Guid>>(paths
                .Where(path => Known.ContainsKey(path.Segments[0]))
                .ToDictionary(path => path, path => Known[path.Segments[0]]));
    }
}
