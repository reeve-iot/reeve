#pragma warning disable RWMACHINE001
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class WaitForTriggerBlock(TimeProvider time) : IWorkflowBlockPlugin, IWorkflowLeafWaits
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var park = await ParkAsync(inputs, context, cancellationToken).ConfigureAwait(false);
        throw new WorkflowSuspendException(park.Row);
    }

    public async Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var park = await ParkAsync(inputs, context, cancellationToken).ConfigureAwait(false);
        return WorkflowLeafAnswer.Wait(park.Wait);
    }

    private async Task<WaitCoreResult.Park> ParkAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var triggerIds = ResolveStringArray(inputs, "TriggerIds");
        if (triggerIds.Length == 0)
            throw new ArgumentException("WaitForTriggerBlock requires at least one trigger id in 'TriggerIds'.");

        var timeoutSeconds = ResolvePositiveInt(inputs, "TimeoutSeconds");

        await EnsureOwnedByRunUserAsync(triggerIds, context, cancellationToken).ConfigureAwait(false);

        var now = time.GetUtcNow();
        var timeoutAtUtc = now.AddSeconds(timeoutSeconds);

        var configJson = JsonSerializer.Serialize(new WaitForTriggerConfig(triggerIds), JsonOptions);

        return new WaitCoreResult.Park(new SuspendResult(
            WorkflowSuspensionKind.WaitForTrigger,
            configJson,
            timeoutAtUtc),
            new WorkflowWaitTrigger(triggerIds, null, timeoutAtUtc - now, null));
    }

    private static async Task EnsureOwnedByRunUserAsync(
        string[] triggerIds, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var parsed = triggerIds.Select(id => Guid.TryParse(id, out var guid) ? guid : (Guid?)null).ToArray();
        var wanted = parsed.Where(g => g is not null).Select(g => g!.Value).Distinct().ToArray();

        var owned = new HashSet<Guid>();
        if (wanted.Length > 0)
        {
            var db = context.Services.GetRequiredService<ReeveDbContext>();
            var found = await db.AutomationTriggers
                .AsNoTracking()
                .Where(t => wanted.Contains(t.Id) && t.Automation.CreatedByUserId == context.UserId)
                .Select(t => t.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            owned.UnionWith(found);
        }

        for (var i = 0; i < triggerIds.Length; i++)
        {
            if (parsed[i] is { } guid && owned.Contains(guid))
                continue;

            throw new ArgumentException(
                $"Trigger '{triggerIds[i]}' is not a trigger of this workflow owner's automations.");
        }
    }

    private static string[] ResolveStringArray(IReadOnlyDictionary<string, object?> inputs, string key)
    {
        if (!inputs.TryGetValue(key, out var raw) || raw is null)
            return [];

        return raw switch
        {
            string s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(id => Guid.TryParse(id, out var guid) ? guid.ToString("D") : id)
                .ToArray(),
            _ => throw new ArgumentException($"'{key}' must be a string.")
        };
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

public sealed record WaitForTriggerConfig(string[] TriggerIds);


public sealed class WaitForTriggerBlockFactory(TimeProvider time) : IWorkflowBlockFactory
{
    public string BlockTypeId => "WaitForTrigger";
    public string DisplayName => "Wait For Trigger";
    public string Description => "Pauses the workflow until one of the specified triggers fires or the timeout elapses.";
    public string Category => "Control Flow";

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("TriggerIds", "Trigger IDs (comma-separated)", PortValueType.String, true),
        new BlockPortDefinition("TimeoutSeconds", "Timeout (s)", PortValueType.Int, true)
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition("Outcome", "Outcome (satisfied | timed_out)", PortValueType.String, false),
        new BlockPortDefinition("TriggerData", "Trigger data payload (when satisfied)", PortValueType.OfDeclaration("Json?"), false)
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition("TriggerIds", "Trigger IDs",
            ConfigFieldType.String, Required: false,
            Description: "Comma-separated list of trigger ids to wait on. The first matching trigger satisfies the wait."),
        new BlockConfigFieldDefinition("TimeoutSeconds", "Timeout (seconds)",
            ConfigFieldType.Int, Required: false, DefaultValue: "300",
            Description: "Maximum seconds to wait. Resumes with outcome='timed_out' after this delay.")
    ];

    public bool IsIdempotent => false;

    public bool CanSuspend => true;

    public string? WaitBoundFrom => "TimeoutSeconds";

    public IWorkflowBlockPlugin Create() => new WaitForTriggerBlock(time);
}
