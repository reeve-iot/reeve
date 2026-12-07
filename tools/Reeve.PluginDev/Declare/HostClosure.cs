using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Reeve.PluginPackaging.Loading;

namespace Reeve.PluginDev.Declare;

internal sealed class HostClosure
{
    private readonly HashSet<string> names;

    private HostClosure(HashSet<string> names) => this.names = names;

    public static HostClosure OfThisProcess() =>
        Of(
            AppContext.BaseDirectory,
            ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

    public static HostClosure Of(string sdkDirectory, IEnumerable<string> platformAssemblies)
    {
        var ownDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sdkDirectory)) + Path.DirectorySeparatorChar;
        var names = new HashSet<string>(HostSharedAssemblies.Names, StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(HostSharedAssemblies.Names);
        while (queue.Count > 0)
        {
            var file = Path.Combine(ownDirectory, queue.Dequeue() + ".dll");
            if (!File.Exists(file))
            {
                continue;
            }

            foreach (var reference in References(file))
            {
                if (names.Add(reference))
                {
                    queue.Enqueue(reference);
                }
            }
        }

        foreach (var path in platformAssemblies)
        {
            if (!Path.GetFullPath(path).StartsWith(ownDirectory, StringComparison.Ordinal))
            {
                names.Add(Path.GetFileNameWithoutExtension(path));
            }
        }

        return new HostClosure(names);
    }

    public bool Provides(string assemblyName) => names.Contains(assemblyName);

    private static List<string> References(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        return [.. reader.AssemblyReferences.Select(handle => reader.GetString(reader.GetAssemblyReference(handle).Name))];
    }
}
