using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private static readonly string[] SharedAssemblyNames =
    [
        "Reeve.PluginAbstractions",
        "ReeveWorkflow.Abstractions",
        "Reeve.Contracts",
        "Reeve.Adapters.Protocol",
        "Microsoft.Extensions.Logging.Abstractions",
    ];

    internal static IReadOnlyList<string> SharedAssemblies => SharedAssemblyNames;

    private static readonly ConditionalWeakTable<object, PluginLoadContext> ContextsByProduct = new();

    private static readonly List<(string Directory, WeakReference<PluginLoadContext> Context)> Built = [];

    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string pluginPath, string? name = null) : base(name ?? Path.GetFileNameWithoutExtension(pluginPath), isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginPath);
        PluginPath = pluginPath;
        if (!string.IsNullOrWhiteSpace(pluginPath) && Path.GetDirectoryName(Path.GetFullPath(pluginPath)) is { } directory)
        {
            lock (Built)
            {
                Built.Add((Path.TrimEndingDirectorySeparator(directory), new WeakReference<PluginLoadContext>(this, trackResurrection: true)));
            }
        }
    }

    public string PluginPath { get; }

    internal static IReadOnlySet<string> LoadedDirectories()
    {
        lock (Built)
        {
            Built.RemoveAll(entry => !entry.Context.TryGetTarget(out _));
            return Built.Select(entry => entry.Directory).ToHashSet(StringComparer.Ordinal);
        }
    }

    internal T KeepAliveWith<T>(T product) where T : class
    {
        ContextsByProduct.AddOrUpdate(product, this);
        return product;
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (ShouldUseDefaultContext(assemblyName.Name))
        {
            return null;
        }

        var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
        if (assemblyPath is not null)
        {
            return LoadFromAssemblyPath(assemblyPath);
        }

        return null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        if (libraryPath is not null)
        {
            return LoadUnmanagedDllFromPath(libraryPath);
        }

        return IntPtr.Zero;
    }

    private static bool ShouldUseDefaultContext(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return false;
        }

        return SharedAssemblyNames.Any(sharedName =>
            string.Equals(sharedName, assemblyName, StringComparison.OrdinalIgnoreCase));
    }
}
