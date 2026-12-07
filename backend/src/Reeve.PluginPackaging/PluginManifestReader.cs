using System.Text.Json;
using System.Text.RegularExpressions;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.PluginPackaging;

public static partial class PluginManifestReader
{
    private const int MaxPermissionEntries = 64;

    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.dll$")]
    private static partial Regex DllAssetNameRegex { get; }

    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.wasm$")]
    private static partial Regex WasmAssetNameRegex { get; }

    [GeneratedRegex("^[a-f0-9]{64}$")]
    private static partial Regex Sha256Regex { get; }

    public static PluginManifestDocument Read(string json, Func<JsonElement, string?> refuseDeployment)
    {
        ArgumentNullException.ThrowIfNull(refuseDeployment);

        if (string.IsNullOrWhiteSpace(json))
            throw Invalid("Manifest payload is empty.");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new PluginManifestException(PluginManifestReasons.InvalidManifest, $"Manifest JSON is malformed: {ex.Message}", ex); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Invalid("Manifest root must be an object.");

            string ReadRequiredString(string name)
            {
                if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
                    throw Invalid($"Manifest field '{name}' is required.");
                var v = el.GetString();
                if (string.IsNullOrWhiteSpace(v))
                    throw Invalid($"Manifest field '{name}' must not be empty.");
                return v;
            }

            string? ReadOptionalString(string name) =>
                root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

            var declaredPluginTypeId = ReadRequiredString("pluginTypeId");
            var pluginTypeIdWasPadded = PluginTypeIdRule.IsPadded(declaredPluginTypeId);
            var pluginTypeId = declaredPluginTypeId.Trim();

            var version = ReadRequiredString("version");
            var displayName = ReadRequiredString("displayName");

            var buildsReading = PluginBuildsReader.Read(json);
            if (buildsReading.InvalidDetail is { } invalidBuilds)
                throw new PluginManifestException(PluginManifestReasons.InvalidBuild, invalidBuilds);
            var declaresBuilds = buildsReading.IsList;
            if (CompatibilityManifest.FindUnparseableFloor(root) is { } badFloor)
                throw Invalid($"Manifest field '{badFloor.Field}' ('{badFloor.Value}') is not a valid version.");
            var sha256 = declaresBuilds ? string.Empty : PluginBuildsReader.NormalizeSha256(ReadRequiredString("sha256"));

            var loader = PluginLoaderKind.Native;
            if (root.TryGetProperty("loader", out var loaderEl))
            {
                if (loaderEl.ValueKind != JsonValueKind.String)
                    throw Invalid("Manifest field 'loader' must be a string. Allowed values: native, wasm.");
                var rawLoader = loaderEl.GetString();
                if (string.IsNullOrWhiteSpace(rawLoader))
                    throw Invalid("Manifest field 'loader' must not be empty. Allowed values: native, wasm.");
                loader = rawLoader.Trim().ToLowerInvariant() switch
                {
                    "native" => PluginLoaderKind.Native,
                    "wasm"   => PluginLoaderKind.Wasm,
                    _ => throw Invalid($"Manifest field 'loader' has unknown value '{rawLoader}'. Allowed values: native, wasm."),
                };
            }

            var dllAssetName = ReadOptionalString("dllAssetName");
            var moduleAssetName = ReadOptionalString("moduleAssetName");
            var abiVersion = ReadOptionalString("abiVersion");

            if (loader == PluginLoaderKind.Native)
            {
                if (string.IsNullOrWhiteSpace(dllAssetName))
                    throw Invalid("Manifest field 'dllAssetName' is required for loader 'native'.");

                if (!DllAssetNameRegex.IsMatch(dllAssetName))
                    throw new PluginManifestException(PluginManifestReasons.InvalidAssetName, $"dllAssetName '{dllAssetName}' does not match required pattern '^[A-Za-z0-9._-]+\\.dll$'.");

                if (moduleAssetName is not null)
                    throw Invalid("Manifest field 'moduleAssetName' is not allowed for loader 'native'.");

                if (abiVersion is not null)
                    throw Invalid("Manifest field 'abiVersion' is not allowed for loader 'native'.");
            }
            else
            {
                if (dllAssetName is not null)
                    throw Invalid("Manifest field 'dllAssetName' is not allowed for loader 'wasm'.");

                if (string.IsNullOrWhiteSpace(moduleAssetName))
                    throw Invalid("Manifest field 'moduleAssetName' is required for loader 'wasm'.");

                if (!WasmAssetNameRegex.IsMatch(moduleAssetName))
                    throw new PluginManifestException(PluginManifestReasons.InvalidAssetName, $"moduleAssetName '{moduleAssetName}' does not match required pattern '^[A-Za-z0-9._-]+\\.wasm$'.");

                if (string.IsNullOrWhiteSpace(abiVersion))
                    throw Invalid("Manifest field 'abiVersion' is required for loader 'wasm'.");

                if (!PluginWasmAbi.IsSupportedAbiVersion(abiVersion))
                    throw new PluginManifestException(
                        PluginManifestReasons.UnsupportedAbi,
                        $"abiVersion '{abiVersion}' is not supported by this host (current ABI {PluginWasmAbi.CurrentAbiVersion}; supported = major {PluginWasmAbi.CurrentAbiMajor} only).");
            }

            if (!declaresBuilds && !Sha256Regex.IsMatch(sha256))
                throw new PluginManifestException(PluginManifestReasons.InvalidSha256, $"sha256 '{sha256}' is not 64 lowercase hex characters.");

            var capabilities = new List<string>();
            if (root.TryGetProperty("capabilities", out var capsEl) && capsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var cap in capsEl.EnumerateArray())
                {
                    if (cap.ValueKind == JsonValueKind.String)
                    {
                        var s = cap.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) capabilities.Add(s);
                    }
                }
            }

            var signature = ReadOptionalString("signature");
            var signedBy = ReadOptionalString("signedBy");

            var sigErrors = PluginManifestSignatureRules.ValidateSignatureFields(signature, signedBy);
            if (sigErrors.Count > 0)
                throw Invalid($"Manifest signature validation failed: {string.Join("; ", sigErrors)}");

            var permissions = ParsePermissions(root);

            JsonElement? deployment = null;
            if (root.TryGetProperty("deployment", out var deploymentEl))
            {
                if (refuseDeployment(deploymentEl) is { } deploymentRefusal)
                    throw Invalid(deploymentRefusal);
                deployment = deploymentEl.Clone();
            }

            var declaration = ManifestDeclarationReader.Read(
                root, loader == PluginLoaderKind.Native, pluginTypeId);

            return new PluginManifestDocument(
                pluginTypeId,
                version,
                displayName,
                dllAssetName,
                sha256,
                capabilities,
                ReadOptionalString("minBackendVersion"),
                signature,
                signedBy,
                permissions,
                loader,
                moduleAssetName,
                abiVersion,
                deployment,
                pluginTypeIdWasPadded,
                declaresBuilds ? buildsReading.Builds : null,
                declaration.Declaration,
                declaration.Problem);
        }
    }

    private static PluginManifestException Invalid(string message) =>
        new(PluginManifestReasons.InvalidManifest, message);

    private static PluginManifestPermissions ParsePermissions(JsonElement root)
    {
        var codes = new List<string>();
        var required = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (root.TryGetProperty("permissions", out var permsEl))
        {
            if (permsEl.ValueKind != JsonValueKind.Array)
                throw Invalid("Manifest field 'permissions' must be an array.");

            var count = 0;
            foreach (var entry in permsEl.EnumerateArray())
            {
                if (++count > MaxPermissionEntries)
                    throw Invalid($"Manifest field 'permissions' exceeds the maximum of {MaxPermissionEntries} entries.");

                string? code;
                bool isRequired = false;
                switch (entry.ValueKind)
                {
                    case JsonValueKind.String:
                        code = entry.GetString();
                        break;
                    case JsonValueKind.Object:
                        if (!entry.TryGetProperty("code", out var codeEl) || codeEl.ValueKind != JsonValueKind.String)
                            throw Invalid("Each 'permissions' object entry must have a string 'code'.");
                        code = codeEl.GetString();
                        if (entry.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.True)
                            isRequired = true;
                        break;
                    default:
                        throw Invalid("Each 'permissions' entry must be a string or a {code, required} object.");
                }

                if (string.IsNullOrWhiteSpace(code))
                    throw Invalid("A 'permissions' entry has a blank code.");

                if (!PluginPermissions.IsKnown(code))
                    throw Invalid($"Manifest 'permissions' contains an unknown code '{code}'. Codes are matched case-sensitively against the closed set.");

                if (seen.Add(code))
                {
                    codes.Add(code);
                    if (isRequired) required.Add(code);
                }
                else if (isRequired && !required.Contains(code))
                {
                    required.Add(code);
                }
            }
        }

        var deviceTypeNames = ParseDeviceTypeNames(root);
        var hosts = ParseHostTokens(root);

        if (deviceTypeNames.Count > 0 && !PluginPermissions.DeclaresDeviceScopedCode(codes))
        {
            var deviceScopedNames = string.Join("' or '", PluginPermissions.DeviceScopedCodes);
            throw Invalid($"Manifest 'deviceTypes' requires a '{deviceScopedNames}' permission.");
        }

        var hasHostScoped = PluginPermissions.DeclaresHostScopedCode(codes);
        var hostScopedNames = string.Join("' or '", PluginPermissions.HostScopedCodes);
        if (hosts.Count > 0 && !hasHostScoped)
            throw Invalid($"Manifest 'hosts' requires the '{hostScopedNames}' permission.");
        if (hasHostScoped && hosts.Count == 0)
            throw Invalid($"Manifest permission '{hostScopedNames}' requires a non-empty 'hosts' list, or the explicit \"*\" token.");

        return new PluginManifestPermissions(codes, required, deviceTypeNames, hosts);
    }

    private static IReadOnlyList<string> ParseDeviceTypeNames(JsonElement root)
    {
        if (!root.TryGetProperty("deviceTypes", out var dtEl))
            return Array.Empty<string>();

        if (dtEl.ValueKind != JsonValueKind.Array)
            throw Invalid("Manifest field 'deviceTypes' must be an array.");

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        foreach (var entry in dtEl.EnumerateArray())
        {
            if (++count > MaxPermissionEntries)
                throw Invalid($"Manifest field 'deviceTypes' exceeds the maximum of {MaxPermissionEntries} entries.");

            if (entry.ValueKind != JsonValueKind.String)
                throw Invalid("Each 'deviceTypes' entry must be a string.");

            var token = entry.GetString();
            if (!PluginDeviceTypeScope.TryParseName(token, out var dt))
                throw Invalid($"Manifest 'deviceTypes' contains an unknown or non-name device type '{token}'. Use canonical type NAMES (e.g. Climate), not ordinals.");

            if (dt is Reeve.Contracts.Devices.Canonical.DeviceType.Unknown
                or Reeve.Contracts.Devices.Canonical.DeviceType.Coordinator)
            {
                throw Invalid($"Device type '{dt}' is not scopable and cannot appear in 'deviceTypes'.");
            }

            var canonical = dt.ToString();
            if (seen.Add(canonical)) names.Add(canonical);
        }

        return names;
    }

    private static IReadOnlyList<string> ParseHostTokens(JsonElement root)
    {
        if (!root.TryGetProperty("hosts", out var hostsEl)) return Array.Empty<string>();
        if (hostsEl.ValueKind != JsonValueKind.Array)
            throw Invalid("Manifest field 'hosts' must be an array.");
        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var configModes = new Dictionary<string, PluginConfigHostMode>(StringComparer.OrdinalIgnoreCase);
        var sawAnyHostSentinel = false;
        var count = 0;
        foreach (var entry in hostsEl.EnumerateArray())
        {
            if (++count > MaxPermissionEntries)
                throw Invalid($"Manifest field 'hosts' exceeds the maximum of {MaxPermissionEntries} entries.");
            if (entry.ValueKind != JsonValueKind.String)
                throw Invalid("Each 'hosts' entry must be a string.");
            var token = entry.GetString();
            if (string.IsNullOrWhiteSpace(token))
                throw Invalid("A 'hosts' entry is blank.");
            token = token.Trim();
            if (token.Contains(','))
                throw Invalid($"Manifest 'hosts' entry '{token}' must not contain a comma.");
            if (token == PluginHostScope.AnyHostToken)
            {
                sawAnyHostSentinel = true;
                if (seen.Add(token)) tokens.Add(token);
                continue;
            }
            if (PluginHostTokenRules.Refuse(token, tokens, configModes) is { } refusal)
                throw Invalid(refusal);
            if (seen.Add(token)) tokens.Add(token);
        }
        if (sawAnyHostSentinel && tokens.Count > 1)
            throw Invalid("Manifest 'hosts' may not mix the \"*\" (any-host) token with specific host patterns.");
        return tokens;
    }

    public static void RefuseDeclarationProblem(PluginManifestDocument manifest)
    {
        if (manifest.DeclaredProblem is { } problem)
            throw new PluginManifestException(PluginManifestReasons.InvalidDeclaration, problem);
        if (manifest.Loader == PluginLoaderKind.Native && manifest.Declared is null)
            throw new PluginManifestException(
                PluginManifestReasons.DeclarationMissing,
                PluginManifestReasons.DeclarationMissingProblem(manifest.PluginTypeId, manifest.Version));
    }
}
