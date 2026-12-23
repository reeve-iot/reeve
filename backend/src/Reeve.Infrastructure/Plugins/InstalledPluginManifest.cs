using System.Text.Json;
using System.Text.RegularExpressions;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Plugins;

public sealed partial record InstalledPluginManifest(
    string PluginTypeId,
    string? DllAssetName,
    string DirectoryPath,
    string? ManifestSignature = null,
    string? ManifestSignedBy = null,
    string? ManifestPublicKey = null,
    PluginManifestPermissions? ManifestPermissions = null,
    string? Version = null,
    Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? Deployment = null,
    IReadOnlyList<string>? DeploymentErrors = null,
    string? RawManifestJson = null,
    Reeve.PluginPackaging.Declarations.PluginDeclaration? Declared = null,
    string? DeclaredProblem = null,
    string? Executable = null)
{
    public const string FileName = "reeve-plugin.json";

    public PluginManifestPermissions Permissions => ManifestPermissions ?? PluginManifestPermissions.Empty;

    public Reeve.Application.Versioning.PluginEntryResolution ResolveEntry(Reeve.Application.Versioning.IHostRuntimeVersion host) =>
        Reeve.Application.Versioning.PluginEntryResolver.Resolve(
            RawManifestJson ?? JsonSerializer.Serialize(new
            {
                dllAssetName = DllAssetName,
            }),
            DirectoryPath, host);

    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.dll$")]
    private static partial Regex DllAssetNameRegex { get; }

    public static InstalledPluginManifest? TryRead(string directory)
    {
        var path = Path.Combine(directory, FileName);
        try
        {
            return File.Exists(path) ? TryParse(File.ReadAllText(path), directory) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static InstalledPluginManifest? TryParse(string rawManifestJson, string directory = "")
    {
        try
        {
            using var doc = JsonDocument.Parse(rawManifestJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var pluginTypeId = ReadString(root, "pluginTypeId")?.Trim();
            if (string.IsNullOrWhiteSpace(pluginTypeId))
                return null;

            var version = ReadString(root, "version");

            var manifestSignature = ReadString(root, "signature");
            var manifestSignedBy  = ReadString(root, "signedBy");
            var manifestPublicKey = ReadString(root, "publicKey");

            var dllAssetName = ReadString(root, "dllAssetName");
            var executable = ReadString(root, "executable");
            if (string.IsNullOrWhiteSpace(executable) && (string.IsNullOrWhiteSpace(dllAssetName) || !DllAssetNameRegex.IsMatch(dllAssetName)))
                return null;

            var (deployment, deploymentErrors) = ReadDeployment(root);

            var declaration = ManifestDeclarationReader.Read(root, pluginTypeId);

            return new InstalledPluginManifest(
                pluginTypeId, dllAssetName, directory,
                manifestSignature, manifestSignedBy, manifestPublicKey,
                ParsePermissions(root), version, deployment, deploymentErrors, rawManifestJson,
                declaration.Declaration, declaration.Problem, executable);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static (Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? Deployment, IReadOnlyList<string>? Errors) ReadDeployment(JsonElement root)
    {
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment = null;
        IReadOnlyList<string>? deploymentErrors = null;
        if (root.TryGetProperty("deployment", out var deploymentEl))
        {
            var parsed = Reeve.Workloads.Manifest.DeploymentManifestParser.Parse(
                deploymentEl, Reeve.PluginDeployment.ReeveManifestExtensionValidator.Registered, out var deployErrors);
            if (deployErrors.Count == 0)
                deployment = parsed;
            else
                deploymentErrors = deployErrors.Select(e => e.ToString()).ToList();
        }

        return (deployment, deploymentErrors);
    }

    private static PluginManifestPermissions ParsePermissions(JsonElement root)
    {
        var codes = new List<string>();
        var required = new List<string>();
        var deviceTypes = new List<string>();

        if (root.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in perms.EnumerateArray())
                AddPermissionEntry(entry, codes, required);
        }

        if (root.TryGetProperty("deviceTypes", out var dt) && dt.ValueKind == JsonValueKind.Array)
            AddDeviceTypes(dt, deviceTypes);

        var hosts = new List<string>();
        if (root.TryGetProperty("hosts", out var h) && h.ValueKind == JsonValueKind.Array)
            AddHosts(h, hosts);

        return codes.Count == 0 && deviceTypes.Count == 0 && hosts.Count == 0
            ? PluginManifestPermissions.Empty
            : new PluginManifestPermissions(codes, required, deviceTypes, hosts);
    }

    private static void AddDeviceTypes(JsonElement array, List<string> deviceTypes)
    {
        foreach (var e in array.EnumerateArray())
        {
            if (e.ValueKind == JsonValueKind.String && e.GetString() is { } s &&
                !string.IsNullOrWhiteSpace(s) && !deviceTypes.Contains(s, StringComparer.Ordinal))
            {
                deviceTypes.Add(s);
            }
        }
    }

    private static void AddHosts(JsonElement array, List<string> hosts)
    {
        foreach (var e in array.EnumerateArray())
            if (e.ValueKind == JsonValueKind.String && e.GetString() is { } s &&
                !string.IsNullOrWhiteSpace(s) && !hosts.Contains(s, StringComparer.Ordinal))
                hosts.Add(s.Trim());
    }

    private static void AddPermissionEntry(JsonElement entry, List<string> codes, List<string> required)
    {
        string? code = null;
        var isRequired = false;
        if (entry.ValueKind == JsonValueKind.String)
        {
            code = entry.GetString();
        }
        else if (entry.ValueKind == JsonValueKind.Object)
        {
            if (entry.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                code = c.GetString();
            if (entry.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True)
                isRequired = true;
        }

        if (string.IsNullOrWhiteSpace(code))
            return;

        code = code.Trim();
        if (!codes.Contains(code, StringComparer.Ordinal))
            codes.Add(code);
        if (isRequired && !required.Contains(code, StringComparer.Ordinal))
            required.Add(code);
    }

    public static IReadOnlyList<InstalledPluginManifest> ScanDirectory(
        string root, Action<string>? onInvalidManifest = null)
    {
        if (!Directory.Exists(root))
            return [];

        var result = new List<InstalledPluginManifest>();
        foreach (var manifestPath in WithoutNested(Directory.GetFiles(root, FileName, SearchOption.AllDirectories)))
        {
            var manifest = TryRead(Path.GetDirectoryName(manifestPath)!);
            if (manifest is null)
                onInvalidManifest?.Invoke(manifestPath);
            else
                result.Add(manifest);
        }
        return result;
    }

    public static IReadOnlyList<string> WithoutNested(IReadOnlyCollection<string> manifestPaths)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var carriers = new HashSet<string>(manifestPaths.Select(path => Path.GetDirectoryName(path)!), comparer);
        return [.. manifestPaths.Where(path =>
        {
            for (var parent = Path.GetDirectoryName(Path.GetDirectoryName(path)); parent is not null; parent = Path.GetDirectoryName(parent))
                if (carriers.Contains(parent))
                    return false;
            return true;
        })];
    }
}
