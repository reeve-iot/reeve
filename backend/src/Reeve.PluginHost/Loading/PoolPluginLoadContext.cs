using System.Reflection;
using System.Runtime.Loader;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Loading;

public sealed class PoolPluginLoadContext : AssemblyLoadContext
{
    internal static IReadOnlyList<string> SharedAssemblies { get; } =
    [
        "Reeve.PluginAbstractions",
        "ReeveWorkflow.Abstractions",
        "Reeve.Contracts",
        "Reeve.Adapters.Protocol",
        "Microsoft.Extensions.Logging.Abstractions",
    ];

    private readonly AssemblyDependencyResolver _resolver;

    public PoolPluginLoadContext(string assemblyPath, string name) : base(name, isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(assemblyPath);
    }

    internal static PoolPluginLoadContext Open(string assemblyPath, string name)
    {
        try
        {
            return new PoolPluginLoadContext(assemblyPath, name);
        }
        catch (Exception exception)
        {
            throw NotLoadable(assemblyPath, exception);
        }
    }

    internal Assembly LoadPluginAssembly(string assemblyPath)
    {
        try
        {
            return LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException or ArgumentException)
        {
            throw NotLoadable(assemblyPath, exception);
        }
    }

    internal static bool IsShared(string? assemblyName) =>
        SharedAssemblies.Any(shared => string.Equals(shared, assemblyName, StringComparison.OrdinalIgnoreCase));

    public void Retire()
    {
        Unload();
        FrameworkTypeCaches.Release();
    }

    internal static PoolCallException NotLoadable(string assemblyPath, Exception exception) =>
        new(
            PluginCallCodes.AssemblyNotLoadable,
            $"The assembly '{Path.GetFileName(assemblyPath)}' cannot be loaded ({exception.GetType().Name}).",
            innerException: exception);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (IsShared(assemblyName.Name))
        {
            return null;
        }

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }
}
