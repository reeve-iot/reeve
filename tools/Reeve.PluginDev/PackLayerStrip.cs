using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace Reeve.PluginDev;

internal static class PackLayerStrip
{
    public static IReadOnlyList<string> Strip(string dir, string plugin, HashSet<string> shared, JsonElement deps)
    {
        var target = SelectTarget(deps);
        var owns = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var lib in target.EnumerateObject())
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var section in new[] { "runtime", "native" })
                if (lib.Value.TryGetProperty(section, out var files))
                    foreach (var file in files.EnumerateObject()) paths.Add(Path.GetFileName(file.Name));
            if (lib.Value.TryGetProperty("runtimeTargets", out var runtimeTargets))
                foreach (var file in runtimeTargets.EnumerateObject()) paths.Add(file.Name.Replace('/', Path.DirectorySeparatorChar));
            owns[lib.Name] = paths;
        }

        string? KeyFor(string name) => target.EnumerateObject()
            .Select(p => p.Name).FirstOrDefault(key => NameOf(key).Equals(name, StringComparison.OrdinalIgnoreCase));
        bool IsBarrier(string key) => owns[key].Any(p => !p.Contains(Path.DirectorySeparatorChar)
            && p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            && shared.Contains(Path.GetFileNameWithoutExtension(p)));

        var root = KeyFor(plugin) ?? throw new PackException($"{plugin} does not appear in its own deps.json targets.");
        if (!target.EnumerateObject().Any(p => IsBarrier(p.Name)))
            throw new PackException("No host-shared package is visible in the deps.json, so the strip would be a silent no-op.");

        var live = new HashSet<string>(StringComparer.Ordinal) { root };
        var queue = new Queue<string>([root]);
        while (queue.Count > 0)
        {
            if (!target.TryGetProperty(queue.Dequeue(), out var lib) || !lib.TryGetProperty("dependencies", out var dependencies)) continue;
            foreach (var dependency in dependencies.EnumerateObject())
            {
                var key = KeyFor(dependency.Name);
                if (key is null || IsBarrier(key) || !live.Add(key)) continue;
                queue.Enqueue(key);
            }
        }

        var claims = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, paths) in owns)
            foreach (var path in paths)
                (claims.TryGetValue(path, out var list) ? list : claims[path] = []).Add(key);

        var doomed = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(dir, file))
            .Where(rel => claims.TryGetValue(rel, out var keys) && !keys.Any(live.Contains))
            .Order(StringComparer.Ordinal).ToArray();
        foreach (var rel in doomed) File.Delete(Path.Combine(dir, rel));
        foreach (var directory in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(p => p.Length))
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        return doomed;
    }

    public static void VerifyClosure(string dir, string plugin, HashSet<string> shared, JsonElement deps)
    {
        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in SelectTarget(deps).EnumerateObject())
            foreach (var section in new[] { "runtime", "native" })
                if (lib.Value.TryGetProperty(section, out var files))
                    foreach (var file in files.EnumerateObject()) provided.Add(Path.GetFileNameWithoutExtension(file.Name));

        if (!File.Exists(Path.Combine(dir, plugin + ".dll")))
            throw new PackException($"{plugin}.dll is not in the layer, so nothing can vouch for what the strip left behind.");
        var missing = new List<string>();
        var walked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { plugin };
        var pending = new Queue<string>([plugin]);
        while (pending.Count > 0)
        {
            var path = Path.Combine(dir, pending.Dequeue() + ".dll");
            if (!File.Exists(path)) continue;
            foreach (var reference in ReferencesOf(path))
            {
                if (shared.Contains(reference) || !walked.Add(reference)) continue;
                if (provided.Contains(reference) && !File.Exists(Path.Combine(dir, reference + ".dll"))) missing.Add(reference);
                pending.Enqueue(reference);
            }
        }

        if (walked.Count == 1) throw new PackException($"{plugin}.dll declares no assembly references, so the layer cannot be verified.");
        if (missing.Count > 0)
            throw new PackException("The strip removed assemblies the plugin's IL references: " + string.Join(", ", missing.Distinct()));
    }

    private static JsonElement SelectTarget(JsonElement deps) => deps.GetProperty("targets").EnumerateObject()
        .OrderByDescending(p => p.Value.EnumerateObject().Count()).First().Value;

    private static string NameOf(string key) => key.Split('/')[0];

    private static string[] ReferencesOf(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return [];
            var metadata = pe.GetMetadataReader();
            return metadata.AssemblyReferences.Select(h => metadata.GetString(metadata.GetAssemblyReference(h).Name)).ToArray();
        }
        catch (BadImageFormatException ex)
        {
            throw new PackException($"{Path.GetFileName(path)} is not a readable assembly ({ex.Message}), so the layer cannot be verified.");
        }
    }
}
