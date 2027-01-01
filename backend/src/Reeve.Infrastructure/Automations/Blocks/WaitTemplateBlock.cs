using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class WaitTemplateBlock : IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
{
    internal static readonly TimeSpan ClockRecheckInterval = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<string, object?> NoVariables = [];

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken) =>
        throw new WorkflowBlockNotExecutableException("WaitTemplate");

    public async Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(ResolvePositiveInt(inputs, "TimeoutSeconds"));
        if (context.Expressions.Evaluate(WaitTemplateBlockFactory.ExpressionInput, NoVariables) is true)
        {
            return WorkflowLeafAnswer.Done(Outputs(WorkflowWaitOutcomes.Satisfied));
        }

        var check = new WorkflowWaitCheck(WaitTemplateBlockFactory.ExpressionInput);
        return WorkflowLeafAnswer.Wait(await WakingOfAsync(context, cancellationToken).ConfigureAwait(false) switch
        {
            Waking.OnHelperChange helpers => new WorkflowWaitTrigger(helpers.Keys, check, timeout),
            Waking.ByTheClock clock => new WorkflowWaitRecheck(ClockRecheckInterval, check, clock.Keys, timeout),
            Waking.AtTheTimeoutOnly => new WorkflowWaitRecheck(timeout, check, null, timeout),
            _ => throw new UnreachableException(),
        });
    }

    public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context) =>
        Outputs(outcome.GetProperty("outcome").GetString());

    private static Dictionary<string, object?> Outputs(string? outcome) => new()
    {
        ["Outcome"] = outcome,
        ["LastEvaluation"] = outcome == WorkflowWaitOutcomes.Satisfied ? true : null,
    };

    private static async Task<Waking> WakingOfAsync(WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var reads = context.Expressions.ReadsOf(WaitTemplateBlockFactory.ExpressionInput);
        HelperPath[] paths = [.. reads.HelperPaths.Select(segments => new HelperPath(segments))];
        var ids = paths.Length == 0
            ? new Dictionary<HelperPath, Guid>()
            : await context.Services.GetRequiredService<IHelperIds>()
                .ResolveIdsAsync(paths, cancellationToken)
                .ConfigureAwait(false);
        string[] keys = [.. ids.Values.Distinct().Select(HelperWaitKey.Of)];

        var byTheClock = reads.ReadsClock
            || ids.Count < paths.Length
            || reads.HostNamespaces.Any(name => name != ReeveExpressionNamespaces.Trigger.Namespace);
        if (byTheClock)
        {
            return new Waking.ByTheClock(keys);
        }

        return keys.Length > 0 ? new Waking.OnHelperChange(keys) : new Waking.AtTheTimeoutOnly();
    }

    private static int ResolvePositiveInt(IReadOnlyDictionary<string, object?> inputs, string key)
    {
        if (!inputs.TryGetValue(key, out var raw) || raw is null)
            throw new ArgumentException($"'{key}' is required.");

        int value = IntPortInput.Read(raw, key);
        if (value <= 0)
            throw new ArgumentException($"'{key}' must be > 0.");

        return value;
    }

    private abstract record Waking
    {
        private Waking()
        {
        }

        public sealed record OnHelperChange(IReadOnlyList<string> Keys) : Waking;

        public sealed record ByTheClock(IReadOnlyList<string> Keys) : Waking;

        public sealed record AtTheTimeoutOnly : Waking;
    }
}

public sealed class WaitTemplateBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "WaitTemplate";
    public string DisplayName => "Wait For Template";
    public string Description => "Pauses the workflow until an expression evaluates to true or the timeout elapses.";
    public string Category => "Control Flow";

    public const string ExpressionInput = "Expression";

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition(ExpressionInput, ExpressionInput, PortValueType.OfDeclaration("Expression<Boolean>"), true),
        new BlockPortDefinition("TimeoutSeconds", "Timeout (s)", PortValueType.Int, true)
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition("Outcome", "Outcome (satisfied | timed_out)", PortValueType.String, false),
        new BlockPortDefinition("LastEvaluation", "Last evaluation result", PortValueType.Of("Boolean?"), false)
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition(ExpressionInput, ExpressionInput,
            ConfigFieldType.String, Required: false,
            Description: "A Boolean expression; the wait is satisfied when it is true. It is checked when a helper it " +
                         "reads changes, and every 5 seconds if it reads the time."),
        new BlockConfigFieldDefinition("TimeoutSeconds", "Timeout (seconds)",
            ConfigFieldType.Int, Required: false, DefaultValue: "300",
            Description: "Maximum seconds to wait. Resumes with outcome='timed_out' after this delay.")
    ];

    public bool IsIdempotent => false;

    public bool CanSuspend => true;

    public string? WaitBoundFrom => "TimeoutSeconds";

    public IWorkflowBlockPlugin Create() => new WaitTemplateBlock();
}
