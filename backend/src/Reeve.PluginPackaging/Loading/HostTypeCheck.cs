using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace Reeve.PluginPackaging.Loading;

[RequiresUnreferencedCode("Scans and loads plugin assemblies by reflection.")]
public static class HostTypeCheck
{
    public static IReadOnlyList<string> Missing(string assemblyPath)
    {
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var resolved = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            foreach (var handle in reader.TypeReferences)
            {
                var reference = reader.GetTypeReference(handle);
                if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference)
                {
                    continue;
                }

                var assemblyName = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name);
                if (!HostSharedAssemblies.IsShared(assemblyName))
                {
                    continue;
                }

                var ns = reader.GetString(reference.Namespace);
                var name = reader.GetString(reference.Name);
                var fullName = ns.Length == 0 ? name : $"{ns}.{name}";
                if (!resolved.TryGetValue(assemblyName, out var shared))
                {
                    shared = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(assemblyName));
                    resolved[assemblyName] = shared;
                }

                if (shared.GetType(fullName, throwOnError: false) is null)
                {
                    missing.Add($"{fullName} ({assemblyName})");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw PluginLoadContext.NotLoadable(assemblyPath, exception);
        }

        return missing.ToList();
    }
}
