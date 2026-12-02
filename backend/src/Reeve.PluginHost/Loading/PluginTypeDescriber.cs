using System.Reflection;
using System.Runtime.CompilerServices;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Loading;

public sealed class PluginTypeDescriber
{
    internal Action<PoolPluginLoadContext>? ContextUsed { get; init; }

    public PluginTypeDescriptor Describe(DescribeTypeRequest request)
    {
        var context = CreateContext(request.AssemblyPath);
        ContextUsed?.Invoke(context);
        try
        {
            return DescribeIn(context, request);
        }
        finally
        {
            context.Unload();
        }
    }

    private static PoolPluginLoadContext CreateContext(string assemblyPath)
    {
        try
        {
            return new PoolPluginLoadContext(assemblyPath, "describe-" + Guid.NewGuid().ToString("N"));
        }
        catch (Exception exception) when (exception is not PoolCallException)
        {
            throw NotLoadable(assemblyPath, exception);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginTypeDescriptor DescribeIn(PoolPluginLoadContext context, DescribeTypeRequest request)
    {
        Assembly assembly;
        try
        {
            assembly = context.LoadFromAssemblyPath(Path.GetFullPath(request.AssemblyPath));
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException or ArgumentException)
        {
            throw NotLoadable(request.AssemblyPath, exception);
        }

        return Copy(PoolFactoryScan.Find(assembly, request.PluginTypeId));
    }

    private static PluginTypeDescriptor Copy(IPluginFactory factory)
    {
        try
        {
            return new PluginTypeDescriptor(
                factory.PluginTypeId,
                factory.DisplayName,
                factory.Description,
                factory.Category,
                factory.ConfigurationSchema.Select(CopyField).ToList(),
                factory.DiscoveryMatchers.Select(CopyMatcher).ToList(),
                factory.RequestedPermissions.ToList(),
                factory.RequestedDeviceTypes.ToList(),
                factory.RequestedHosts.ToList(),
                factory.DeploymentManifestJson,
                factory.IsSystem,
                []);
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
