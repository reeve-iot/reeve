using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Reeve.PluginDev.Declare;

internal static class BuildClosureCheck
{
    public static IReadOnlyList<string> Unprovided(string entryDllPath, HostClosure host)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(entryDllPath))!;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFileNameWithoutExtension(entryDllPath) };
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(Path.GetFullPath(entryDllPath));
        while (queue.Count > 0)
        {
            foreach (var reference in References(queue.Dequeue()))
            {
                if (!visited.Add(reference))
                {
                    continue;
                }

                var beside = Path.Combine(directory, reference + ".dll");
                if (File.Exists(beside))
                {
                    queue.Enqueue(beside);
                }
                else if (!host.Provides(reference))
                {
                    missing.Add(reference);
                }
            }
        }

        return [.. missing];
    }

    private static List<string> References(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
            {
                throw new DeclareException($"The file {path} is not a managed assembly.");
            }

            var reader = pe.GetMetadataReader();
            return [.. reader.AssemblyReferences.Select(handle => reader.GetString(reader.GetAssemblyReference(handle).Name))];
        }
        catch (BadImageFormatException exception)
        {
            throw new DeclareException($"The file {path} is not a readable assembly: {exception.Message}");
        }
    }
}
