using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Loading;

public sealed class PluginTypeDescriber(ILogger? logger = null)
{
    private readonly ILogger logger = logger ?? NullLogger.Instance;

    internal Action<PoolPluginLoadContext>? ContextUsed { get; init; }

    public PluginTypeDescriptor Describe(DescribeTypeRequest request) =>
        InContext(request.AssemblyPath, context => DescribeIn(context, request));

    public IReadOnlyList<string> ExportedTypeIds(string assemblyPath) =>
        InContext(assemblyPath, context => TypeIdsIn(context, assemblyPath));

    private T InContext<T>(string assemblyPath, Func<PoolPluginLoadContext, T> work)
    {
        PoolPluginLoadContext? context = null;
        try
        {
            var missing = HostTypeCheck.Missing(assemblyPath);
            if (missing.Count > 0)
            {
                throw new PoolCallException(
                    PluginCallCodes.HostTypeMissing,
                    $"The plugin uses {string.Join(", ", missing)}, which this host does not provide; install a release built for this host.");
            }

            context = PoolPluginLoadContext.Open(assemblyPath, "describe-" + Guid.NewGuid().ToString("N"));
            ContextUsed?.Invoke(context);
            return work(context);
        }
        catch (PoolCallException exception) when (PoolFactoryScan.LogIfNotLoadable(exception, logger))
        {
            throw;
        }
        finally
        {
            context?.Retire();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IReadOnlyList<string> TypeIdsIn(PoolPluginLoadContext context, string assemblyPath)
    {
        var assembly = context.LoadPluginAssembly(assemblyPath);
        PoolFactoryScan.ReportPartialLoad(assembly, logger);
        return PoolFactoryScan.TypeIds(assembly);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PluginTypeDescriptor DescribeIn(PoolPluginLoadContext context, DescribeTypeRequest request)
    {
        var assembly = context.LoadPluginAssembly(request.AssemblyPath);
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
                $"The block factory {factory.GetType().FullName} failed to describe itself: {PluginFailureText.MessageOf(exception.GetBaseException())}");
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
                $"The trigger factory {factory.GetType().FullName} failed to describe itself: {PluginFailureText.MessageOf(exception.GetBaseException())}");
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
                $"The factory {factory.GetType().FullName} failed to describe itself: {PluginFailureText.MessageOf(exception.GetBaseException())}");
        }
    }

    private static PluginConfigField CopyField(PluginConfigField field) =>
        field with { Options = field.Options?.Select(option => new PluginConfigFieldOption(option.Value, option.Label)).ToList() };

    private static PluginDiscoveryMatcher CopyMatcher(PluginDiscoveryMatcher matcher) =>
        new(
            matcher.Type,
            new Dictionary<string, string>(matcher.Criteria),
            matcher.Prefill is null ? null : new Dictionary<string, string>(matcher.Prefill));
}
