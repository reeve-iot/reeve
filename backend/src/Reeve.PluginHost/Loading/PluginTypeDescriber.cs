using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Loading;

public sealed class PluginTypeDescriber(ILogger? logger = null)
{
    private readonly ILogger logger = logger ?? NullLogger.Instance;

    internal Action<PoolPluginLoadContext>? ContextUsed { get; init; }

    public PluginTypeDescriptor Describe(DescribeTypeRequest request)
    {
        var context = CreateContext(request.AssemblyPath);
        try
        {
            ContextUsed?.Invoke(context);
            return DescribeIn(context, request);
        }
        finally
        {
            context.Retire();
        }
    }

    public IReadOnlyList<string> ExportedTypeIds(string assemblyPath)
    {
        var context = CreateContext(assemblyPath);
        try
        {
            ContextUsed?.Invoke(context);
            return TypeIdsIn(context, assemblyPath);
        }
        finally
        {
            context.Retire();
        }
    }

    private static PoolPluginLoadContext CreateContext(string assemblyPath)
    {
        try
        {
            return new PoolPluginLoadContext(assemblyPath, "describe-" + Guid.NewGuid().ToString("N"));
        }
        catch (Exception exception)
        {
            throw NotLoadable(assemblyPath, exception);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IReadOnlyList<string> TypeIdsIn(PoolPluginLoadContext context, string assemblyPath)
    {
        var assembly = Load(context, assemblyPath);
        PoolFactoryScan.ReportPartialLoad(assembly, logger);
        return PoolFactoryScan.TypeIds(assembly);
    }

    private static Assembly Load(PoolPluginLoadContext context, string assemblyPath)
    {
        try
        {
            return context.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException or ArgumentException)
        {
            throw NotLoadable(assemblyPath, exception);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PluginTypeDescriptor DescribeIn(PoolPluginLoadContext context, DescribeTypeRequest request)
    {
        var assembly = Load(context, request.AssemblyPath);
        PoolFactoryScan.ReportPartialLoad(assembly, logger);

        var factory = PoolFactoryScan.FindOrNone(assembly, request.PluginTypeId);
        var parts = new PluginPartsDescriptor(
            PoolFactoryScan.BlockFactories(assembly).Select(Copy).OrderBy(block => block.BlockTypeId, StringComparer.Ordinal).ToList(),
            PoolFactoryScan.TriggerFactories(assembly).Select(Copy).OrderBy(trigger => trigger.TriggerTypeId, StringComparer.Ordinal).ToList(),
            PoolFactoryScan.AlertSubscriberTypes(assembly).Select(type => new AlertSubscriberDescriptor(type.FullName!)).OrderBy(subscriber => subscriber.TypeName, StringComparer.Ordinal).ToList());
        return factory is null
            ? new PluginTypeDescriptor(request.PluginTypeId, null, parts)
            : new PluginTypeDescriptor(factory.PluginTypeId, Copy(factory), parts);
    }

    private static BlockTypeDescriptor Copy(IWorkflowBlockFactory factory)
    {
        try
        {
            return new BlockTypeDescriptor(
                factory.BlockTypeId,
                factory.DisplayName,
                factory.Description,
                factory.Category,
                factory.Inputs.Select(CopyPort).ToList(),
                factory.Outputs.Select(CopyPort).ToList(),
                factory.ConfigurationSchema.Select(CopyBlockField).ToList(),
                factory.IsIdempotent,
                factory.IsPrivileged,
                factory.Source,
                factory.HasDynamicPorts,
                factory.SupportsDeclaredOutputs,
                factory.DeclaredOutputsCollect,
                factory.TypeParameters.Select(parameter => new BlockTypeParameterDescriptor(parameter.Name, parameter.Constraints.ToList())).ToList(),
                factory.SubCanvasNames
                    .Select(name => new BlockSubCanvasDescriptor(
                        name,
                        factory.GetSubCanvasInputs(name).Select(CopyPort).ToList(),
                        factory.GetSubCanvasOutputs(name).Select(CopyPort).ToList()))
                    .ToList(),
                factory.OnlyDrivesItsSubCanvases,
                factory.CanSuspend,
                factory.PortsAreResolvedElsewhere,
                factory.RunsWorkflowFrom);
        }
        catch (Exception exception)
        {
            throw new PoolCallException(
                PluginCallCodes.FactoryFailed,
                $"The block factory {factory.GetType().FullName} failed to describe itself: {exception.GetBaseException().Message}");
        }
    }

    private static TriggerTypeDescriptor Copy(ITriggerPluginFactory factory)
    {
        try
        {
            return new TriggerTypeDescriptor(
                factory.TriggerTypeId,
                factory.DisplayName,
                factory.Description,
                factory.ConfigurationSchema.Select(CopyField).ToList(),
                factory.FirePayloadSchema.Select(field => new TriggerPayloadFieldDescriptor(field.Name, field.Type, field.Description)).ToList());
        }
        catch (Exception exception)
        {
            throw new PoolCallException(
                PluginCallCodes.FactoryFailed,
                $"The trigger factory {factory.GetType().FullName} failed to describe itself: {exception.GetBaseException().Message}");
        }
    }

    private static BlockPortDescriptor CopyPort(BlockPortDefinition port) =>
        new(
            port.Name,
            port.DisplayName,
            port.Type.Name,
            port.IsRequired,
            port.AllowedValues?.ToList(),
            port.ScopeVariables.Select(variable => new BlockScopeVariableDescriptor(variable.Name, variable.Type)).ToList(),
            port.SecretValues);

    private static BlockConfigFieldDescriptor CopyBlockField(BlockConfigFieldDefinition field) =>
        new(
            field.Name,
            field.Label,
            Enum.Parse<BlockConfigFieldType>(field.Type.ToString()),
            field.Required,
            field.DefaultValue,
            field.Description,
            field.AllowedValues?.ToList());

    private static PluginFactoryDescriptor Copy(IPluginFactory factory)
    {
        try
        {
            return new PluginFactoryDescriptor(
                factory.DisplayName,
                factory.Description,
                factory.Category,
                factory.ConfigurationSchema.Select(CopyField).ToList(),
                factory.DiscoveryMatchers.Select(CopyMatcher).ToList(),
                factory.RequestedPermissions.ToList(),
                factory.RequestedDeviceTypes.ToList(),
                factory.RequestedHosts.ToList(),
                factory is IConfigFlowFactory { StartStep: not null });
        }
        catch (Exception exception)
        {
            throw new PoolCallException(
                PluginCallCodes.FactoryFailed,
                $"The factory {factory.GetType().FullName} failed to describe itself: {exception.GetBaseException().Message}");
        }
    }

    private static PluginConfigField CopyField(PluginConfigField field) =>
        field with { Options = field.Options?.Select(option => new PluginConfigFieldOption(option.Value, option.Label)).ToList() };

    private static PluginDiscoveryMatcher CopyMatcher(PluginDiscoveryMatcher matcher) =>
        new(
            matcher.Type,
            new Dictionary<string, string>(matcher.Criteria),
            matcher.Prefill is null ? null : new Dictionary<string, string>(matcher.Prefill));

    private static PoolCallException NotLoadable(string assemblyPath, Exception exception) =>
        new(PluginCallCodes.AssemblyNotLoadable, $"The assembly {assemblyPath} cannot be loaded: {exception.Message}");
}
