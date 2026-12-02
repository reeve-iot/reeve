using System.Reflection;
using System.Runtime.Loader;

namespace Reeve.PluginHost.Loading;

public sealed class PoolPluginLoadContext : AssemblyLoadContext
{
    private static readonly string[] SharedAssemblyNames =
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

    public void Retire()
    {
        Unload();
        FrameworkTypeCaches.Release();
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (SharedAssemblyNames.Any(shared => string.Equals(shared, assemblyName.Name, StringComparison.OrdinalIgnoreCase)))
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
