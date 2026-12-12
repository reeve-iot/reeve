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
    PluginLoaderKind LoaderKind = PluginLoaderKind.Native,
    string? ModuleAssetName = null,
    string? ManifestSignature = null,
    string? ManifestSignedBy = null,
    string? ManifestPublicKey = null,
    PluginManifestPermissions? ManifestPermissions = null,
    string? AbiVersion = null,
    string? Version = null,
    Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? Deployment = null,
    IReadOnlyList<string>? DeploymentErrors = null,
    string? RawManifestJson = null,
    Reeve.PluginPackaging.Declarations.PluginDeclaration? Declared = null,
    string? DeclaredProblem = null)
{
    public const string FileName = "reeve-plugin.json";

    public PluginManifestPermissions Permissions => ManifestPermissions ?? PluginManifestPermissions.Empty;

    public Reeve.Application.Versioning.PluginEntryResolution ResolveEntry(Reeve.Application.Versioning.IHostRuntimeVersion host) =>
        Reeve.Application.Versioning.PluginEntryResolver.Resolve(
            RawManifestJson ?? JsonSerializer.Serialize(new
            {
                loader = LoaderKind == PluginLoaderKind.Wasm ? "wasm" : "native",
                dllAssetName = DllAssetName,
            }),
            DirectoryPath, host);

    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.dll$")]
    private static partial Regex DllAssetNameRegex { get; }

    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.wasm$")]
    private static partial Regex ModuleAssetNameRegex { get; }

    public static InstalledPluginManifest? TryReadOwning(string assemblyPath, IEnumerable<string> roots)
    {
        var assemblyDirectory = Path.GetDirectoryName(Path.GetFullPath(assemblyPath));
        if (assemblyDirectory is null)
            return null;

        foreach (var root in roots.Select(Path.GetFullPath))
        {
            var relative = Path.GetRelativePath(root, assemblyDirectory);
            if (IsOutsideRoot(relative))
                continue;
            if (PluginLayerStaging.IsStaging(root, assemblyDirectory))
                continue;

            var carrier = FindManifestCarrier(root, relative);
            if (carrier is not null)
                return TryRead(carrier);
        }

        return null;
    }

    private static bool IsOutsideRoot(string relative) =>
        relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative);

    private static string? FindManifestCarrier(string root, string relative)
    {
        var directory = root;
        var segments = relative == "." ? Array.Empty<string>() : relative.Split(Path.DirectorySeparatorChar);
        for (var depth = 0; ; depth++)
        {
            if (File.Exists(Path.Combine(directory, FileName)))
                return directory;
            if (depth == segments.Length)
                return null;
            directory = Path.Combine(directory, segments[depth]);
        }
    }

    public static InstalledPluginManifest? TryRead(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
            return null;

        try
        {
            var rawManifestJson = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(rawManifestJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var pluginTypeId = ReadString(root, "pluginTypeId")?.Trim();
            if (string.IsNullOrWhiteSpace(pluginTypeId))
                return null;

            var loaderKind = ReadLoaderKind(root);

            var moduleAssetName = ReadString(root, "moduleAssetName");
            var abiVersion = ReadString(root, "abiVersion");

            var version = ReadString(root, "version");

            var manifestSignature = ReadString(root, "signature");
            var manifestSignedBy  = ReadString(root, "signedBy");
            var manifestPublicKey = ReadString(root, "publicKey");

            var dllAssetName = ReadString(root, "dllAssetName");
            if (!HasValidAssetName(loaderKind, dllAssetName, moduleAssetName))
                return null;

            var (deployment, deploymentErrors) = ReadDeployment(root);

            var declaration = ManifestDeclarationReader.Read(root, loaderKind == PluginLoaderKind.Native, pluginTypeId);

            return new InstalledPluginManifest(
                pluginTypeId, dllAssetName, directory, loaderKind, moduleAssetName,
                manifestSignature, manifestSignedBy, manifestPublicKey,
                ParsePermissions(root), abiVersion, version, deployment, deploymentErrors, rawManifestJson,
                declaration.Declaration, declaration.Problem);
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

    private static PluginLoaderKind ReadLoaderKind(JsonElement root)
    {
        var rawLoader = ReadString(root, "loader");
        if (rawLoader is null)
            return PluginLoaderKind.Native;
        return rawLoader.Trim().ToLowerInvariant() switch
        {
            "native" => PluginLoaderKind.Native,
            "wasm"   => PluginLoaderKind.Wasm,
            _        => PluginLoaderKind.Native,
        };
    }

    private static bool HasValidAssetName(PluginLoaderKind loaderKind, string? dllAssetName, string? moduleAssetName)
    {
        if (loaderKind == PluginLoaderKind.Native)
        {
            if (string.IsNullOrWhiteSpace(dllAssetName))
                return false;
            return DllAssetNameRegex.IsMatch(dllAssetName);
        }

        if (string.IsNullOrWhiteSpace(moduleAssetName))
            return false;
        return ModuleAssetNameRegex.IsMatch(moduleAssetName);
    }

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

    public static IReadOnlyList<string> FindConventionAssemblies(
        string root, IEnumerable<string> manifestDirectories, string? separateInstallRoot)
    {
        var owners = manifestDirectories.Select(Path.GetFullPath).ToArray();
        var install = separateInstallRoot is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(separateInstallRoot));
        return [.. Directory.GetFiles(root, "Reeve.Plugins.*.dll", SearchOption.AllDirectories)
            .Where(file => !PluginLayerStaging.IsStaging(root, file))
            .Where(file =>
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(file))!;
                return !owners.Any(owner => IsSameOrBelow(directory, owner))
                    && (install is null || !IsSameOrBelow(directory, install));
            })];
    }

    private static bool IsSameOrBelow(string directory, string container) =>
        directory.Equals(container, StringComparison.Ordinal)
        || directory.StartsWith(container + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    public static IReadOnlyList<InstalledPluginManifest> ScanInstallRoot(
        string root, Action<string>? onInvalidManifest = null)
    {
        if (!Directory.Exists(root))
            return [];

        var result = new List<InstalledPluginManifest>();
        var found = Directory.GetFiles(root, FileName, SearchOption.AllDirectories)
            .Where(path => !PluginLayerStaging.IsStaging(root, path))
            .ToList();
        foreach (var manifestPath in WithoutNested(found))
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
