using System.Text.Json;

namespace Reeve.PluginDev;

internal static class DeployManifestLoader
{
    internal readonly record struct DeploymentSection(JsonElement Element, bool WasNested, string Description);

    internal static DeploymentSection Load(string manifestPath)
    {
        if (!File.Exists(manifestPath))
        {
            throw new DeployManifestException($"Manifest not found: {manifestPath}");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        }
        catch (JsonException ex)
        {
            throw new DeployManifestException($"Manifest is not valid JSON ({manifestPath}): {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new DeployManifestException(
                    $"Manifest root must be a JSON object but was {root.ValueKind} ({manifestPath}).");
            }

            if (root.TryGetProperty("deployment", out var nested))
            {
                if (nested.ValueKind != JsonValueKind.Object)
                {
                    throw new DeployManifestException(
                        $"The manifest's 'deployment' value must be a JSON object but was {nested.ValueKind} ({manifestPath}).");
                }

                return new DeploymentSection(nested.Clone(), WasNested: true,
                    "the manifest's top-level 'deployment' object");
            }

            if (root.TryGetProperty("schemaVersion", out _) || root.TryGetProperty("workloads", out _))
            {
                return new DeploymentSection(root.Clone(), WasNested: false,
                    "the manifest document (treated as a bare deployment section)");
            }

            throw new DeployManifestException(
                $"The manifest ({manifestPath}) carries no 'deployment' object and is not a bare deployment document "
                + "(a deployment doc has 'schemaVersion' + 'workloads'). Point --manifest at a reeve-plugin.json with a "
                + "'deployment' section, or at a bare deployment JSON.");
        }
    }
}

internal sealed class DeployManifestException : Exception
{
    public DeployManifestException(string message) : base(message)
    {
    }
}
