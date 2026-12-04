using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.PluginDev.Declare;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;

namespace Reeve.PluginDev;

internal static class DeclareCommand
{
    internal const string Usage = "reeve-plugindev declare --manifest <path>";

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> RunAsync(string[] args, ILogger log)
    {
        if (args is ["--help"] or ["-h"] or ["help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        var parsed = CommandLineArgs.Parse(args);
        if (!parsed.TryGetValue("manifest", out var manifestArgument) || string.IsNullOrEmpty(manifestArgument) || manifestArgument == "true")
        {
            Console.Error.WriteLine("declare: Missing required --manifest argument. Usage: " + Usage);
            return 1;
        }

        var manifestPath = Path.GetFullPath(manifestArgument);
        if (!File.Exists(manifestPath))
        {
            Console.Error.WriteLine($"declare: The manifest file {manifestPath} does not exist.");
            return 2;
        }

        try
        {
            var existing = await File.ReadAllTextAsync(manifestPath);
            var manifest = JsonNode.Parse(existing) as JsonObject
                ?? throw new DeclareException("The manifest must be a JSON object.");
            var declaration = DescribeBeside(manifest, Path.GetDirectoryName(manifestPath)!, HostClosure.OfThisProcess());
            manifest[PluginDeclarationSchema.Member] = PluginDeclarations.ToNode(declaration);
            var text = manifest.ToJsonString(Indented) + "\n";
            if (!string.Equals(text, existing, StringComparison.Ordinal))
            {
                await File.WriteAllTextAsync(manifestPath, text);
            }

            return 0;
        }
        catch (Exception ex) when (ex is DeclareException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"declare: {ex.Message}");
            return 1;
        }
    }

    internal static PluginDeclaration DescribeBeside(JsonObject manifest, string root, HostClosure host)
    {
        if (string.Equals(StringMember(manifest, "loader"), "wasm", StringComparison.OrdinalIgnoreCase))
        {
            throw new DeclareException("declare describes native .NET plugin builds; a wasm manifest declares nothing.");
        }

        var pluginTypeId = Required(manifest, "pluginTypeId");
        var entryName = Required(manifest, "dllAssetName");
        if (entryName != Path.GetFileName(entryName))
        {
            throw new DeclareException("dllAssetName must be a file name without directory components.");
        }

        if (!manifest.TryGetPropertyValue("builds", out var builds) || builds is null)
        {
            return BuildDeclaration.Describe(Path.Combine(root, entryName), pluginTypeId, host);
        }

        if (builds is not JsonArray list || list.Count == 0)
        {
            throw new DeclareException("The manifest member 'builds' must be a non-empty array.");
        }

        var described = new List<(string Framework, PluginDeclaration Declaration)>();
        foreach (var build in list)
        {
            var framework = build is JsonObject entry ? StringMember(entry, "targetFramework") : null;
            if (string.IsNullOrEmpty(framework) || framework != Path.GetFileName(framework))
            {
                throw new DeclareException("Every entry of 'builds' needs a targetFramework that is a directory name.");
            }

            described.Add((framework, BuildDeclaration.Describe(Path.Combine(root, framework, entryName), pluginTypeId, host)));
        }

        return BuildDeclaration.Same(described);
    }

    private static string? StringMember(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Required(JsonObject manifest, string name) =>
        StringMember(manifest, name) is { Length: > 0 } text ? text : throw new DeclareException($"The manifest requires a non-empty '{name}'.");
}
