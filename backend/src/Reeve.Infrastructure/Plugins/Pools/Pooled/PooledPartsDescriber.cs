using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledParts(
    IReadOnlyList<IWorkflowBlockFactory> Blocks,
    IReadOnlyList<TriggerTypeDescriptor> Triggers,
    IReadOnlyList<string> AlertSubscribers,
    string? Refusal)
{
    public IReadOnlyList<RefusedBlock> RefusedBlocks { get; init; } = [];

    public IReadOnlyList<string> RefusedParts { get; init; } = [];

    public IReadOnlyList<string> Refused => RefusedBlocks.Select(block => block.BlockTypeId).ToList();
}

internal sealed record RefusedBlock(string BlockTypeId, string Reason);

internal static class PartRefusalReasons
{
    public const string NullEntry = "the description carries a null entry";
    public const string SharedPort = "a port name is both an input and an output";
    public const string TextMissing = "a text of the description is missing";
    public const string TextTooLong = "a text of the description is too long";
    public const string ShapeRefused = "the workflow library refuses its shape";
    public const string DuplicateId = "the id is declared twice";
    public const string DuplicateName = "the name is declared twice";

    public static string Trigger(string reason) => $"trigger type: {reason}";

    public static string AlertSubscriber(string reason) => $"alert subscriber: {reason}";
}

internal sealed record TextFault(string Reason, string Detail);

public sealed class PooledPartsDescriber(IWorkflowTypeRegistry typeRegistry, ILogger logger)
{
    internal PooledParts Describe(PooledPartsOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var parts = owner.Declared.Parts;
        var refusedParts = new List<string>();
        var triggers = DescribedTriggers(owner, parts.Triggers, refusedParts);
        var alertSubscribers = DescribedAlertSubscribers(owner, parts.AlertSubscribers, refusedParts);
        var factories = new List<IWorkflowBlockFactory>();
        var refused = new List<RefusedBlock>();
        foreach (var descriptor in parts.Blocks)
        {
            if (descriptor is null)
            {
                logger.LogError(
                    "Refusing a pooled block of '{PluginTypeId}': the description carries a null entry. The block is left out.",
                    owner.PluginTypeId);
                refused.Add(new RefusedBlock("(null entry)", PartRefusalReasons.NullEntry));
                continue;
            }

            var blockTypeId = Cut(descriptor.BlockTypeId ?? "(no id)");
            if (SharedPortName(descriptor) is { } shared)
            {
                logger.LogError(
                    "Refusing the pooled block '{BlockTypeId}' of '{PluginTypeId}': the port '{Port}' is both an input and an output. The block is left out.",
                    blockTypeId, owner.PluginTypeId, Cut(shared));
                refused.Add(new RefusedBlock(blockTypeId, PartRefusalReasons.SharedPort));
                continue;
            }

            if (TextRefusal(descriptor) is { } textRefusal)
            {
                logger.LogError(
                    "Refusing the pooled block '{BlockTypeId}' of '{PluginTypeId}': {Refusal}. The block is left out.",
                    blockTypeId, owner.PluginTypeId, textRefusal.Detail);
                refused.Add(new RefusedBlock(blockTypeId, textRefusal.Reason));
                continue;
            }

            try
            {
                var factory = new PooledWorkflowBlockFactory(owner, descriptor);
                _ = BlockShape.FromPlugin(factory, typeRegistry);
                factories.Add(factory);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(
                    "Refusing the pooled block '{BlockTypeId}' of '{PluginTypeId}': {Refusal}. The block is left out.",
                    blockTypeId, owner.PluginTypeId, Cut(exception.Message));
                refused.Add(new RefusedBlock(blockTypeId, PartRefusalReasons.ShapeRefused));
            }
        }

        return new PooledParts(factories, triggers, alertSubscribers, null) { RefusedBlocks = refused, RefusedParts = refusedParts };
    }

    private static string Cut(string text) => PoolCallLimits.CutMessage(text);

    private List<TriggerTypeDescriptor> DescribedTriggers(PooledPartsOwner owner, IReadOnlyList<TriggerTypeDescriptor> descriptors, List<string> refusedParts)
    {
        var accepted = new List<TriggerTypeDescriptor>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in descriptors)
        {
            if (descriptor is null)
            {
                logger.LogError(
                    "Refusing a pooled trigger type of '{PluginTypeId}': the description carries a null entry. The trigger type is left out.",
                    owner.PluginTypeId);
                refusedParts.Add(PartRefusalReasons.Trigger(PartRefusalReasons.NullEntry));
                continue;
            }

            var triggerTypeId = Cut(descriptor.TriggerTypeId ?? "(no id)");
            if (TextRefusal(TextsOf(descriptor)) is { } textRefusal)
            {
                logger.LogError(
                    "Refusing the pooled trigger type '{TriggerTypeId}' of '{PluginTypeId}': {Refusal}. The trigger type is left out.",
                    triggerTypeId, owner.PluginTypeId, textRefusal.Detail);
                refusedParts.Add(PartRefusalReasons.Trigger(textRefusal.Reason));
                continue;
            }

            if (descriptor.TriggerTypeId is not { } describedId || !ids.Add(describedId))
            {
                logger.LogError(
                    "Refusing the pooled trigger type '{TriggerTypeId}' of '{PluginTypeId}': the description carries the id twice. The trigger type is left out.",
                    triggerTypeId, owner.PluginTypeId);
                refusedParts.Add(PartRefusalReasons.Trigger(PartRefusalReasons.DuplicateId));
                continue;
            }

            accepted.Add(descriptor);
        }

        return accepted;
    }

    private List<string> DescribedAlertSubscribers(PooledPartsOwner owner, IReadOnlyList<AlertSubscriberDescriptor> descriptors, List<string> refusedParts)
    {
        var accepted = new List<string>();
        foreach (var descriptor in descriptors)
        {
            if (descriptor is null)
            {
                logger.LogError(
                    "Refusing a pooled alert subscriber of '{PluginTypeId}': the description carries a null entry. The alert subscriber is left out.",
                    owner.PluginTypeId);
                refusedParts.Add(PartRefusalReasons.AlertSubscriber(PartRefusalReasons.NullEntry));
                continue;
            }

            if (descriptor.TypeName is not null && accepted.Contains(descriptor.TypeName, StringComparer.Ordinal))
            {
                logger.LogError(
                    "Refusing the pooled alert subscriber '{TypeName}' of '{PluginTypeId}': the description carries the name twice. The alert subscriber is left out.",
                    Cut(descriptor.TypeName), owner.PluginTypeId);
                refusedParts.Add(PartRefusalReasons.AlertSubscriber(PartRefusalReasons.DuplicateName));
                continue;
            }

            if (TextRefusal([descriptor.TypeName]) is { } textRefusal)
            {
                logger.LogError(
                    "Refusing a pooled alert subscriber of '{PluginTypeId}': {Refusal}. The alert subscriber is left out.",
                    owner.PluginTypeId, textRefusal.Detail);
                refusedParts.Add(PartRefusalReasons.AlertSubscriber(textRefusal.Reason));
                continue;
            }

            if (descriptor.TypeName is not { } typeName)
            {
                continue;
            }

            accepted.Add(typeName);
        }

        return accepted;
    }

    private static TextFault? TextRefusal(BlockTypeDescriptor descriptor) => TextRefusal(TextsOf(descriptor));

    private static TextFault? TextRefusal(IEnumerable<string?> texts)
    {
        foreach (var text in texts)
        {
            if (text is null)
            {
                return new TextFault(PartRefusalReasons.TextMissing, "a text of the description is missing");
            }

            if (text.Length > PluginDeclarationRules.MaxTextLength)
            {
                return new TextFault(
                    PartRefusalReasons.TextTooLong,
                    $"the text '{Cut(text)}' is longer than {PluginDeclarationRules.MaxTextLength} characters");
            }
        }

        return null;
    }

    private static IEnumerable<string?> TextsOf(TriggerTypeDescriptor descriptor)
    {
        yield return descriptor.TriggerTypeId;
        yield return descriptor.DisplayName;
        yield return descriptor.Description;
        foreach (var field in descriptor.ConfigurationSchema)
        {
            if (field is null)
            {
                yield return null;
                continue;
            }

            yield return field.Name;
            yield return field.Label;
            if (field.DefaultValue is { } defaultValue)
            {
                yield return defaultValue;
            }

            if (field.Description is { } description)
            {
                yield return description;
            }

            foreach (var option in field.Options ?? [])
            {
                if (option is null)
                {
                    yield return null;
                    continue;
                }

                yield return option.Value;
                yield return option.Label;
            }
        }

        foreach (var field in descriptor.FirePayloadSchema)
        {
            if (field is null)
            {
                yield return null;
                continue;
            }

            yield return field.Name;
            yield return field.Type;
            yield return field.Description;
        }
    }

    private static IEnumerable<string?> TextsOf(BlockTypeDescriptor descriptor)
    {
        yield return descriptor.BlockTypeId;
        yield return descriptor.DisplayName;
        yield return descriptor.Description;
        yield return descriptor.Category;
        if (descriptor.Source is { } source)
        {
            yield return source;
        }

        if (descriptor.RunsWorkflowFrom is { } runsWorkflowFrom)
        {
            yield return runsWorkflowFrom;
        }

        foreach (var text in descriptor.Inputs.Concat(descriptor.Outputs).SelectMany(TextsOf))
        {
            yield return text;
        }

        foreach (var text in ConfigurationTextsOf(descriptor))
        {
            yield return text;
        }

        foreach (var text in TypeParameterTextsOf(descriptor))
        {
            yield return text;
        }

        foreach (var text in SubCanvasTextsOf(descriptor))
        {
            yield return text;
        }
    }

    private static IEnumerable<string?> TextsOf(BlockPortDescriptor? port)
    {
        if (port is null)
        {
            yield return null;
            yield break;
        }

        yield return port.Name;
        yield return port.DisplayName;
        yield return port.Type;
        foreach (var allowed in port.AllowedValues ?? [])
        {
            yield return allowed;
        }

        foreach (var variable in port.ScopeVariables)
        {
            if (variable is null)
            {
                yield return null;
                continue;
            }

            yield return variable.Name;
            yield return variable.Type;
        }
    }

    private static IEnumerable<string?> ConfigurationTextsOf(BlockTypeDescriptor descriptor)
    {
        foreach (var field in descriptor.ConfigurationSchema)
        {
            if (field is null)
            {
                yield return null;
                continue;
            }

            yield return field.Name;
            yield return field.Label;
            if (field.DefaultValue is { } defaultValue)
            {
                yield return defaultValue;
            }

            if (field.Description is { } description)
            {
                yield return description;
            }

            foreach (var allowed in field.AllowedValues ?? [])
            {
                yield return allowed;
            }
        }
    }

    private static IEnumerable<string?> TypeParameterTextsOf(BlockTypeDescriptor descriptor)
    {
        foreach (var parameter in descriptor.TypeParameters)
        {
            if (parameter is null)
            {
                yield return null;
                continue;
            }

            yield return parameter.Name;
            foreach (var constraint in parameter.Constraints)
            {
                yield return constraint;
            }
        }
    }

    private static IEnumerable<string?> SubCanvasTextsOf(BlockTypeDescriptor descriptor)
    {
        foreach (var canvas in descriptor.SubCanvases)
        {
            if (canvas is null)
            {
                yield return null;
                continue;
            }

            yield return canvas.Name;
            foreach (var text in canvas.Inputs.Concat(canvas.Outputs).SelectMany(TextsOf))
            {
                yield return text;
            }
        }
    }

    private static string? SharedPortName(BlockTypeDescriptor descriptor) =>
        descriptor.Inputs
            .Where(input => input is not null)
            .Select(input => input.Name)
            .FirstOrDefault(name => descriptor.Outputs.Any(output => output is not null && string.Equals(output.Name, name, StringComparison.Ordinal)));
}
