#pragma warning disable RWMACHINE001
using System.Diagnostics;
using System.Text.Json;
using Reeve.Application.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class WaitForPropertyBlock(TimeProvider time) : IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var result = await EvaluateAsync(inputs, context, cancellationToken);
        return result switch
        {
            WaitCoreResult.Ready ready => ready.Outputs,
            WaitCoreResult.Park park => throw new WorkflowSuspendException(park.Row),
            _ => throw new UnreachableException(),
        };
    }

    public async Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var result = await EvaluateAsync(inputs, context, cancellationToken);
        return result switch
        {
            WaitCoreResult.Ready ready => WorkflowLeafAnswer.Done(ready.Outputs),
            WaitCoreResult.Park park => WorkflowLeafAnswer.Wait(park.Wait),
            _ => throw new UnreachableException(),
        };
    }

    private async Task<WaitCoreResult> EvaluateAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var target = PropertyBlockTargets.ReadTarget(inputs);
        PropertyBlockTargets.ResolveKey(target);
        var timeoutSeconds = ReadTimeoutSeconds(inputs);
        var state = await PropertyBlockTargets.ReadStateAsync(target, context, cancellationToken);

        if (PropertyBlockTargets.TryReadValue(state, target.Key, out var value)
            && context.Expressions.Evaluate(WaitForPropertyBlockFactory.PredicateInput,
                new Dictionary<string, object?> { [WaitForPropertyBlockFactory.ValueVariable] = value }) is true)
        {
            return new WaitCoreResult.Ready(new Dictionary<string, object?>
            {
                [WaitForPropertyBlockFactory.OutcomeOutput] = WorkflowWaitOutcomes.Satisfied,
                [WaitForPropertyBlockFactory.ValueOutput] = PropertyBlockTargets.Output(context, WaitForPropertyBlockFactory.ValueOutput, value),
            });
        }

        var deviceKey = target.DeviceId.ToString("D");
        string[] keys = [deviceKey, $"{deviceKey}/{target.Key}"];
        var host = PropertyTargets.ToJson(target);
        var config = new WorkflowPredicateWaitConfig(WaitForPropertyBlockFactory.PredicateInput, keys, host);
        var now = time.GetUtcNow();
        var timeoutAtUtc = now.AddSeconds(timeoutSeconds);

        return new WaitCoreResult.Park(new SuspendResult(
            WorkflowSuspensionKind.Predicate,
            JsonSerializer.Serialize(config),
            timeoutAtUtc),
            new WorkflowWaitTrigger(
                keys, new WorkflowWaitCheck(WaitForPropertyBlockFactory.PredicateInput), timeoutAtUtc - now, host.GetRawText()));
    }

    public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context) =>
        new Dictionary<string, object?>
        {
            [WaitForPropertyBlockFactory.OutcomeOutput] = outcome.GetProperty("outcome").GetString(),
            [WaitForPropertyBlockFactory.ValueOutput] = outcome.TryGetProperty("value", out var value)
                ? context.Types[WaitForPropertyBlockFactory.ValueOutput].FromJson(value)
                : null,
        };

    private static int ReadTimeoutSeconds(IReadOnlyDictionary<string, object?> inputs)
    {
        if (!inputs.TryGetValue(WaitForPropertyBlockFactory.TimeoutInput, out var raw) || raw is null)
            return WaitForPropertyBlockFactory.DefaultTimeoutSeconds;

        var seconds = IntPortInput.Read(raw, WaitForPropertyBlockFactory.TimeoutInput);
        return seconds > 0 ? seconds : throw new ArgumentException($"'{WaitForPropertyBlockFactory.TimeoutInput}' must be > 0.");
    }
}

public sealed class WaitForPropertyBlockFactory(TimeProvider time) : IWorkflowBlockFactory
{
    public const string PredicateInput = "Predicate";
    public const string TimeoutInput = "TimeoutSeconds";
    public const string ValueVariable = "value";
    public const string OutcomeOutput = "Outcome";
    public const string ValueOutput = "Value";
    public const int DefaultTimeoutSeconds = 300;

    public string BlockTypeId => "WaitForProperty";
    public string DisplayName => "Wait For Property";
    public string Description => "Pauses the workflow until a device property satisfies the predicate or the timeout elapses.";
    public string Category => "Devices";

    public bool IsIdempotent => false;

    public bool CanSuspend => true;

    public IReadOnlyList<WorkflowTypeParameter> TypeParameters => [new(PropertyBlockTargets.TypeParameter)];

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition(PropertyBlockTargets.TargetInput, "Property", PortValueType.OfDeclaration(PropertyBlockTargets.TargetDeclaration), true),
        new BlockPortDefinition(PredicateInput, "Predicate", PortValueType.OfDeclaration("Expression<Boolean>"), true)
        {
            ScopeVariables = [new ExpressionScopeVariable(ValueVariable, "$T")],
        },
        new BlockPortDefinition(TimeoutInput, "Timeout (s)", PortValueType.Int, false),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition(OutcomeOutput, "Outcome (satisfied | timed_out)", PortValueType.String, false),
        new BlockPortDefinition(ValueOutput, "Value", PortValueType.OfDeclaration("$T?"), false),
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition(PredicateInput, "Predicate", ConfigFieldType.String, Required: false,
            Description: "An expression over ${value}, the property's current value, that is true when the wait is over."),
        new BlockConfigFieldDefinition(TimeoutInput, "Timeout (seconds)", ConfigFieldType.Int, Required: false,
            DefaultValue: "300", Description: "Maximum seconds to wait. Resumes with outcome='timed_out' after this delay."),
    ];

    public IWorkflowBlockPlugin Create() => new WaitForPropertyBlock(time);
}
