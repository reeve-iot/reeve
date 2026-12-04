using System.Text.Json;

namespace Reeve.PluginDev.Declare;

internal sealed class HostClosure
{
    private const string HostDepsFile = "Reeve.PluginHost.deps.json";

    private readonly HashSet<string> names;

    private HostClosure(HashSet<string> names) => this.names = names;

    public static HostClosure OfThisProcess()
    {
        var baseDirectory = AppContext.BaseDirectory;
        var depsPath = Path.Combine(baseDirectory, HostDepsFile);
        if (!File.Exists(depsPath))
        {
            throw new DeclareException("reeve-plugindev is incomplete: " + HostDepsFile + " is missing.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var deps = JsonDocument.Parse(File.ReadAllText(depsPath));
        if (deps.RootElement.TryGetProperty("targets", out var targets))
        {
            foreach (var target in targets.EnumerateObject())
            {
                foreach (var library in target.Value.EnumerateObject())
                {
                    if (library.Value.ValueKind == JsonValueKind.Object && library.Value.TryGetProperty("runtime", out var runtime))
                    {
                        foreach (var asset in runtime.EnumerateObject())
                        {
                            names.Add(Path.GetFileNameWithoutExtension(asset.Name));
                        }
                    }
                }
            }
        }

        var ownDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)) + Path.DirectorySeparatorChar;
        var platform = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty;
        foreach (var path in platform.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Path.GetFullPath(path).StartsWith(ownDirectory, StringComparison.Ordinal))
            {
                names.Add(Path.GetFileNameWithoutExtension(path));
            }
        }

        return new HostClosure(names);
    }

    public bool Provides(string assemblyName) => names.Contains(assemblyName);
}
