using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledParts(
    IReadOnlyList<IWorkflowBlockFactory> Blocks,
    IReadOnlyList<TriggerTypeDescriptor> Triggers,
    IReadOnlyList<string> AlertSubscribers,
    string? Refusal)
{
    public IReadOnlyList<string> Refused { get; init; } = [];
}

public sealed class PooledPartsDescriber(IWorkflowTypeRegistry typeRegistry, ILogger logger)
{
    internal PooledParts Describe(PooledPartsOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var parts = owner.Declared.Parts;
        var triggers = DescribedTriggers(owner, parts.Triggers);
        var alertSubscribers = DescribedAlertSubscribers(owner, parts.AlertSubscribers);
        var factories = new List<IWorkflowBlockFactory>();
        var refused = new List<string>();
        foreach (var descriptor in parts.Blocks)
        {
            if (descriptor is null)
            {
                logger.LogError(
                    "Refusing a pooled block of '{PluginTypeId}': the description carries a null entry. The plugin's other blocks load.",
                    owner.PluginTypeId);
                refused.Add("(null entry)");
                continue;
            }

            var blockTypeId = Cut(descriptor.BlockTypeId ?? "(no id)");
            if (SharedPortName(descriptor) is { } shared)
            {
                logger.LogError(
                    "Refusing the pooled block '{BlockTypeId}' of '{PluginTypeId}': the port '{Port}' is both an input and an output. The plugin's other blocks load.",
                    blockTypeId, owner.PluginTypeId, Cut(shared));
                refused.Add(blockTypeId);
                continue;
            }

            if (TextRefusal(descriptor) is { } textRefusal)
            {
                logger.LogError(
                    "Refusing the pooled block '{BlockTypeId}' of '{PluginTypeId}': {Refusal}. The plugin's other blocks load.",
                    blockTypeId, owner.PluginTypeId, textRefusal);
                refused.Add(blockTypeId);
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
                    "Refusing the pooled block '{BlockTypeId}' of '{PluginTypeId}': {Refusal}. The plugin's other blocks load.",
                    blockTypeId, owner.PluginTypeId, Cut(exception.Message));
                refused.Add(blockTypeId);
            }
        }

        return new PooledParts(factories, triggers, alertSubscribers, null) { Refused = refused };
    }

    private static string Cut(string text) => PoolCallLimits.CutMessage(text)!;

    private IReadOnlyList<TriggerTypeDescriptor> DescribedTriggers(PooledPartsOwner owner, IReadOnlyList<TriggerTypeDescriptor> descriptors)
    {
        var accepted = new List<TriggerTypeDescriptor>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in descriptors)
        {
            if (descriptor is null)
            {
                logger.LogError(
                    "Refusing a pooled trigger type of '{PluginTypeId}': the description carries a null entry. The plugin's other trigger types are registered.",
                    owner.PluginTypeId);
                continue;
            }

            var triggerTypeId = Cut(descriptor.TriggerTypeId ?? "(no id)");
            if (TextRefusal(TextsOf(descriptor)) is { } textRefusal)
            {
                logger.LogError(
                    "Refusing the pooled trigger type '{TriggerTypeId}' of '{PluginTypeId}': {Refusal}. The plugin's other trigger types are registered.",
                    triggerTypeId, owner.PluginTypeId, textRefusal);
                continue;
            }

            if (descriptor.TriggerTypeId is not { } describedId || !ids.Add(describedId))
            {
                logger.LogError(
                    "Refusing the pooled trigger type '{TriggerTypeId}' of '{PluginTypeId}': the description carries the id twice. The plugin's other trigger types are registered.",
                    triggerTypeId, owner.PluginTypeId);
                continue;
            }

            accepted.Add(descriptor);
        }

        return accepted;
    }

    private IReadOnlyList<string> DescribedAlertSubscribers(PooledPartsOwner owner, IReadOnlyList<AlertSubscriberDescriptor> descriptors)
    {
        var accepted = new List<string>();
        foreach (var descriptor in descriptors)
        {
            if (descriptor is null)
            {
                logger.LogError(
                    "Refusing a pooled alert subscriber of '{PluginTypeId}': the description carries a null entry. The plugin's other alert subscribers are registered.",
                    owner.PluginTypeId);
                continue;
            }

            if (descriptor.TypeName is not null && accepted.Contains(descriptor.TypeName, StringComparer.Ordinal))
            {
                logger.LogError(
                    "Refusing the pooled alert subscriber '{TypeName}' of '{PluginTypeId}': the description carries the name twice. The plugin's other alert subscribers are registered.",
                    Cut(descriptor.TypeName), owner.PluginTypeId);
                continue;
            }

            if (TextRefusal([descriptor.TypeName]) is { } textRefusal)
            {
                logger.LogError(
                    "Refusing a pooled alert subscriber of '{PluginTypeId}': {Refusal}. The plugin's other alert subscribers are registered.",
                    owner.PluginTypeId, textRefusal);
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

    private static string? TextRefusal(BlockTypeDescriptor descriptor) => TextRefusal(TextsOf(descriptor));

    private static string? TextRefusal(IEnumerable<string?> texts)
    {
        foreach (var text in texts)
        {
            if (text is null)
            {
                return "a text of the description is missing";
            }

            if (text.Length > PoolCallLimits.MaxErrorMessageLength)
            {
                return $"the text '{Cut(text)}' is longer than {PoolCallLimits.MaxErrorMessageLength} characters";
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

    private static string? SharedPortName(BlockTypeDescriptor descriptor) =>
        descriptor.Inputs
            .Where(input => input is not null)
            .Select(input => input.Name)
            .FirstOrDefault(name => descriptor.Outputs.Any(output => output is not null && string.Equals(output.Name, name, StringComparison.Ordinal)));
}
