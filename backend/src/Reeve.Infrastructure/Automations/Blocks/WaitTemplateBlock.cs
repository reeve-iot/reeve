#pragma warning disable RWMACHINE001
using System.Text.Json;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class WaitTemplateBlock(TimeProvider time) : IWorkflowBlockPlugin, IWorkflowLeafWaits
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken) =>
        throw new WorkflowSuspendException(Park(inputs).Row);

    public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken) =>
        Task.FromResult(WorkflowLeafAnswer.Wait(Park(inputs).Wait));

    private WaitCoreResult.Park Park(IReadOnlyDictionary<string, object?> inputs)
    {
        var timeoutSeconds = ResolvePositiveInt(inputs, "TimeoutSeconds");

        int? pollIntervalOverride = null;
        if (inputs.TryGetValue("PollIntervalSecondsOverride", out var pollRaw) && pollRaw is not null)
        {
            var parsed = IntPortInput.Read(pollRaw, "PollIntervalSecondsOverride");
            if (parsed < 5)
                throw new ArgumentException("'PollIntervalSecondsOverride' must be >= 5.");
            pollIntervalOverride = parsed;
        }

        var now = time.GetUtcNow();
        var timeoutAtUtc = now.AddSeconds(timeoutSeconds);

        var configJson = JsonSerializer.Serialize(new WorkflowWaitTemplateConfig
        {
            Input = WaitTemplateBlockFactory.ExpressionInput,
            PollIntervalSecondsOverride = pollIntervalOverride,
        });

        return new WaitCoreResult.Park(new SuspendResult(
            WorkflowSuspensionKind.WaitTemplate,
            configJson,
            timeoutAtUtc),
            new WorkflowWaitRecheck(
                null, new WorkflowWaitCheck(WaitTemplateBlockFactory.ExpressionInput), null, timeoutAtUtc - now, null));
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
}

public sealed class WaitTemplateBlockFactory(TimeProvider time) : IWorkflowBlockFactory
{
    public string BlockTypeId => "WaitTemplate";
    public string DisplayName => "Wait For Template";
    public string Description => "Pauses the workflow until an expression evaluates to true or the timeout elapses.";
    public string Category => "Control Flow";

    public const string ExpressionInput = "Expression";

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition(ExpressionInput, ExpressionInput, PortValueType.OfDeclaration("Expression<Boolean>"), true),
        new BlockPortDefinition("TimeoutSeconds", "Timeout (s)", PortValueType.Int, true),
        new BlockPortDefinition("PollIntervalSecondsOverride", "Poll Interval Override (s)", PortValueType.Int, false)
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
            Description: "A Boolean expression; the wait is satisfied when it is true. " +
                         "Evaluated on the engine's own pass, at WaitPollIntervalSeconds, whatever it references: " +
                         "a helper change no longer resumes the wait the instant it lands."),
        new BlockConfigFieldDefinition("TimeoutSeconds", "Timeout (seconds)",
            ConfigFieldType.Int, Required: false, DefaultValue: "300",
            Description: "Maximum seconds to wait. Resumes with outcome='timed_out' after this delay."),
        new BlockConfigFieldDefinition("PollIntervalSecondsOverride", "Poll Interval Override (seconds)",
            ConfigFieldType.Int, Required: false,
            Description: "Accepted and stored, and read by nothing: the engine's waker has one cadence for " +
                         "every parked row. Minimum 5.")
    ];

    public bool IsIdempotent => false;

    public bool CanSuspend => true;

    public string? WaitBoundFrom => "TimeoutSeconds";

    public IWorkflowBlockPlugin Create() => new WaitTemplateBlock(time);
}
