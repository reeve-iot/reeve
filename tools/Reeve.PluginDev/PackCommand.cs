using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NSec.Cryptography;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.PluginDev;

internal sealed class PackException(string message) : Exception(message);

internal static partial class PackCommand
{
    private const int UnloadCollections = 10;
    private const string StagingPrefix = ".pack-staging-";
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;
    internal delegate Task<string> ProcessRunner(string file, IEnumerable<string> arguments, string workingDirectory);

    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?(\+[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$")]
    private static partial Regex StrictSemVer();

    [GeneratedRegex(@"^net[1-9]\d*\.0$")]
    private static partial Regex FrameworkName();

    private sealed record Evaluation(Dictionary<string, string> Properties, Dictionary<string, Version> FrameworkAssemblies);

    public static async Task<int> RunAsync(string[] args, Microsoft.Extensions.Logging.ILogger log, ProcessRunner? processRunner = null)
    {
        if (args is ["--help"] or ["-h"] or ["help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }
        var parsed = CommandLineArgs.Parse(args);
        string? staging = null;
        var createdOutput = false;
        var output = "";
        try
        {
            var project = Path.GetFullPath(parsed.Require("project"));
            var manifestPath = Path.GetFullPath(parsed.GetValueOrDefault("manifest")
                ?? Path.Combine(Path.GetDirectoryName(project)!, "reeve-plugin.json"));
            output = Path.GetFullPath(parsed.GetValueOrDefault("out") ?? "reeve-plugin-pack");
            var keyPath = parsed.GetValueOrDefault("key");
            var unsigned = parsed.ContainsKey("unsigned");
            if (unsigned && parsed["unsigned"] != "true") throw new PackException("--unsigned is a flag and takes no value.");
            var signedBy = ResolveSignedBy(parsed.GetValueOrDefault("signed-by"));
            if (unsigned && keyPath is not null) throw new PackException("--unsigned and --key contradict each other.");
            if (unsigned && signedBy is not null) throw new PackException("--signed-by labels a signature; it cannot be combined with --unsigned.");
            if (!unsigned && keyPath is null)
                throw new PackException("No --key: a release must be signed. Pass --key <pem> --signed-by <label>, or --unsigned to publish without a signature on purpose.");
            if (!File.Exists(project)) throw new PackException($"Project file not found: {project}");
            if (!File.Exists(manifestPath)) throw new PackException($"Plugin manifest not found: {manifestPath}");

            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))?.AsObject()
                ?? throw new PackException("The plugin manifest must be a JSON object.");
            if (keyPath is not null && signedBy is null
                && !(manifest["signedBy"] is JsonValue label && label.TryGetValue<string>(out var committed) && !string.IsNullOrWhiteSpace(committed)))
                throw new PackException("--key needs --signed-by <label> (or a signedBy in the manifest): hosts flag a release whose signer label changed.");
            if (unsigned) Console.Error.WriteLine("pack: WARNING producing an UNSIGNED release (--unsigned); hosts that require signatures will refuse it.");
            var version = ResolveVersion(parsed.GetValueOrDefault("version")
                ?? ReleaseTagFromEnvironment()
                ?? manifest["version"]?.GetValue<string>());
            if (string.Equals(manifest["loader"]?.GetValue<string>(), "wasm", StringComparison.OrdinalIgnoreCase))
                throw new PackException("pack publishes native .NET plugin builds; WASM manifests cannot declare builds.");
            if (manifest.ContainsKey("compatibility"))
                throw new PackException("A list manifest cannot carry a compatibility block; keep this plugin on a flat manifest.");
            var committedFloor = manifest["minBackendVersion"]?.GetValue<string>()
                ?? throw new PackException("The plugin manifest requires a committed minimum backend version.");
            var entryName = RequiredString(manifest, "dllAssetName");
            if (entryName != Path.GetFileName(entryName))
                throw new PackException("dllAssetName must be a file name without directory components.");
            if (keyPath is not null && !File.Exists(keyPath)) throw new PackException($"Signing key file not found: {keyPath}");
            var previousOutput = ClassifyOutput(output, manifestPath);

            var projectDir = Path.GetDirectoryName(project)!;
            var evaluated = (await EvaluateAsync(project, null, processRunner)).Properties;
            var tfmsValue = evaluated.GetValueOrDefault("TargetFrameworks");
            var frameworks = (string.IsNullOrWhiteSpace(tfmsValue)
                    ? evaluated.GetValueOrDefault("TargetFramework")
                    : tfmsValue)
                ?.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                ?? [];
            if (frameworks.Length == 0) throw new PackException("The project has no evaluated TargetFrameworks or TargetFramework.");
            if (frameworks.Distinct(StringComparer.Ordinal).Count() != frameworks.Length)
                throw new PackException("The evaluated target framework list contains duplicates.");
            foreach (var framework in frameworks)
                if (!FrameworkName().IsMatch(framework)) throw new PackException($"Unsupported target framework '{framework}'; expected netN.0.");
            frameworks = [.. frameworks.Order(StringComparer.Ordinal)];

            using var signingKey = keyPath is null ? null : ImportPrivateKey(await File.ReadAllTextAsync(keyPath));
            createdOutput = !Directory.Exists(output);
            staging = Path.Combine(output, StagingPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            var plugin = Path.GetFileNameWithoutExtension(entryName);
            var builds = new JsonArray();
            var sdkVersions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var framework in frameworks)
            {
                var publishDir = Path.Combine(staging, framework);
                await RunProcessAsync("dotnet", ["publish", project, "--configuration", "Release", "--framework", framework,
                    "--output", publishDir, "-p:EnableDynamicLoading=true", "-p:ReeveStripHostSharedOnPublish=true",
                    "-p:Version=" + version, "-p:InformationalVersion=" + version], projectDir, processRunner);
                var frameworkEvaluation = await EvaluateAsync(project, framework, processRunner, includeFrameworkAssemblies: true);
                var sharedPath = frameworkEvaluation.Properties.GetValueOrDefault("ReeveHostSharedAssembliesFile");
                if (string.IsNullOrWhiteSpace(sharedPath))
                    throw new PackException($"The project for {framework} has no Reeve.PluginAbstractions reference. "
                        + "pack takes that list and the SDK version behind minBackendVersion from the package, so a native plugin build references it, a workflow-block-only plugin included.");
                if (!File.Exists(sharedPath))
                    throw new PackException($"Reeve.PluginAbstractions did not resolve its host-shared assembly list for {framework}.");
                var sharedNames = (await File.ReadAllLinesAsync(sharedPath))
                    .Select(line => line.Trim())
                    .Where(line => line.Length > 0 && !line.StartsWith('#'))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (sharedNames.Count == 0) throw new PackException($"The resolved host-shared assembly list for {framework} is empty.");

                var depsPath = Path.Combine(publishDir, plugin + ".deps.json");
                if (!File.Exists(depsPath)) throw new PackException($"Publish for {framework} did not produce its deps.json.");
                using var deps = JsonDocument.Parse(await File.ReadAllTextAsync(depsPath));
                CheckFrameworkProvidedAssemblies(deps.RootElement, sharedNames, frameworkEvaluation.FrameworkAssemblies, framework, plugin);
                var removed = PackLayerStrip.Strip(publishDir, plugin, sharedNames, deps.RootElement);
                log.LogInformation("Stripped {Count} file(s) reachable only through host-shared packages from {Framework}: {Files}",
                    removed.Count, framework, string.Join(", ", removed));
                foreach (var path in Directory.EnumerateFiles(publishDir, "*", SearchOption.AllDirectories))
                    if (sharedNames.Contains(Path.GetFileNameWithoutExtension(path))) File.Delete(path);
                foreach (var path in Directory.EnumerateFiles(publishDir, "reeve-plugin.json", SearchOption.AllDirectories)) File.Delete(path);
                PackLayerStrip.VerifyClosure(publishDir, plugin, sharedNames, deps.RootElement);

                var dllPath = Path.Combine(publishDir, entryName);
                if (!File.Exists(dllPath)) throw new PackException($"Publish for {framework} did not produce {entryName}.");
                var sdkVersion = FindSdkVersion(deps.RootElement);
                sdkVersions[framework] = sdkVersion;
                var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(dllPath))).ToLowerInvariant();
                var build = new JsonObject
                {
                    ["targetFramework"] = framework,
                    ["sha256"] = hash,
                    ["minBackendVersion"] = CompareVersions(committedFloor, sdkVersion) >= 0 ? committedFloor : sdkVersion
                };
                if (signingKey is not null)
                {
                    var listing = Reeve.Application.Versioning.PluginBuildDigest.Compute(publishDir, entryName);
                    build["signature"] = Convert.ToBase64String(
                        Ed25519.Sign(signingKey, Reeve.Application.Versioning.PluginBuildDigest.Payload(listing.Digest)));
                }
                builds.Add(build);
            }

            foreach (var key in new[] { "sha256", "signature", "minBackendVersion", "compatibility" }) manifest.Remove(key);
            manifest["version"] = version;
            if (signedBy is not null) manifest["signedBy"] = signedBy;
            manifest["builds"] = builds;
            var manifestJson = manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            PluginRepositoryService.ManifestDocument written;
            try { written = PluginRepositoryService.ParseManifest(manifestJson); }
            catch (Reeve.Application.Plugins.PluginInstallFailedException ex)
            {
                throw new PackException($"The backend would refuse the written manifest ({ex.Reason}): {ex.Message}");
            }
            if (PluginConfigHostToken.AnyIn(written.Permissions.Hosts))
                foreach (var framework in frameworks)
                    CheckConfigHostFields(Path.Combine(staging, framework, entryName), framework, sdkVersions[framework], written, log);
            var stagedManifest = Path.Combine(staging, "reeve-plugin.json");
            await File.WriteAllTextAsync(stagedManifest, manifestJson + Environment.NewLine);
            var stagedTar = Path.Combine(staging, "layer.tar");
            await WriteLayerTarAsync(staging, frameworks, stagedManifest, stagedTar);
            var cap = new PluginsOptions().MaxAssetSizeBytes;
            var tarSize = new FileInfo(stagedTar).Length;
            if (tarSize >= cap) throw new PackException($"The plugin layer is {tarSize} bytes and exceeds the {cap} byte extraction cap of the backend.");

            foreach (var old in previousOutput)
                if (Directory.Exists(old)) Directory.Delete(old, recursive: true); else File.Delete(old);
            foreach (var framework in frameworks) Directory.Move(Path.Combine(staging, framework), Path.Combine(output, framework));
            File.Move(stagedManifest, Path.Combine(output, "reeve-plugin.json"));
            File.Move(stagedTar, Path.Combine(output, "layer.tar"));
            log.LogInformation("Packed {FrameworkCount} framework build(s) into {Output}", frameworks.Length, output);
            return 0;
        }
        catch (Exception ex) when (ex is PackException or ArgumentException or FormatException or JsonException or IOException
            or InvalidOperationException or KeyNotFoundException or CryptographicException or UnauthorizedAccessException or Win32Exception
            or Reeve.Application.Versioning.PluginBuildDigestException)
        {
            Console.Error.WriteLine($"pack: {ex.Message}");
            return 1;
        }
        finally
        {
            if (staging is not null) TryDelete(staging);
            if (createdOutput && Directory.Exists(output) && !Directory.EnumerateFileSystemEntries(output).Any()) TryDelete(output);
        }
    }

    private static void CheckConfigHostFields(string dllPath, string framework, string sdkVersion,
        PluginRepositoryService.ManifestDocument manifest, Microsoft.Extensions.Logging.ILogger log)
    {
        var toolSdkVersion = typeof(IPluginFactory).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? throw new PackException("This reeve-plugindev carries a Reeve.PluginAbstractions without a version.");
        if (CompareVersions(sdkVersion, toolSdkVersion) > 0)
            throw new PackException($"The {framework} build references Reeve.PluginAbstractions {sdkVersion}, newer than the {toolSdkVersion} this reeve-plugindev "
                + $"carries, so pack cannot load it to check its config: host tokens. Update reeve-plugindev to {sdkVersion} or later.");
        var (faults, context) = InspectBuild(dllPath, manifest, log);
        for (var collection = 0; context is { IsAlive: true } && collection < UnloadCollections; collection++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        if (faults.Count > 0)
            throw new PackException($"The backend would refuse the {framework} build (invalid_manifest): Manifest 'hosts': "
                + string.Join("; ", faults.Select(f => $"{f.Code}: {f.Message}")));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (IReadOnlyList<PluginConfigHostFault> Faults, WeakReference? Context) InspectBuild(
        string dllPath, PluginRepositoryService.ManifestDocument manifest, Microsoft.Extensions.Logging.ILogger log)
    {
        PluginLoadContext? context = null;
        try
        {
            context = new PluginLoadContext(dllPath, "pack-" + Guid.NewGuid().ToString("N"));
            var assembly = context.LoadFromAssemblyPath(dllPath);
            var scan = PluginFactoryDiscovery.ScanAssembly(assembly, dllPath, log);
            return (PluginLoader.ConfigHostFaults(scan, manifest.PluginTypeId, manifest.Permissions.Hosts),
                new WeakReference(context));
        }
        catch (Exception ex)
        {
            return ([PluginConfigHostFault.UninspectableArtifact(ex)], context is null ? null : new WeakReference(context));
        }
        finally
        {
            context?.Unload();
        }
    }

    private static void TryDelete(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static List<string> ClassifyOutput(string output, string manifestPath)
    {
        if (File.Exists(output)) throw new PackException($"The output path is a file: {output}");
        if (!Directory.Exists(output)) return [];
        if (string.Equals(Path.Combine(output, "reeve-plugin.json"), manifestPath, StringComparison.Ordinal))
            throw new PackException($"The output directory {output} holds the committed manifest; refusing to replace it.");
        var entries = Directory.GetFileSystemEntries(output);
        bool Owned(string path)
        {
            var name = Path.GetFileName(path);
            return Directory.Exists(path)
                ? FrameworkName().IsMatch(name) || name.StartsWith(StagingPrefix, StringComparison.Ordinal)
                : name is "reeve-plugin.json" or "layer.tar";
        }
        var onlyStaging = entries.All(path => Directory.Exists(path) && Path.GetFileName(path).StartsWith(StagingPrefix, StringComparison.Ordinal));
        if (entries.Length > 0 && (!entries.All(Owned) || !(onlyStaging || File.Exists(Path.Combine(output, "reeve-plugin.json")))))
            throw new PackException($"The output directory {output} is not empty and does not hold a previous pack output; refusing to delete its content.");
        return [.. entries];
    }

    internal const string Usage = """
        reeve-plugindev pack --project <plugin.csproj> [--manifest <path>] [--out <dir>] (--key <ed25519-pem> [--signed-by <label>] | --unsigned) [--version <semver>]
          Publishes every evaluated target framework, strips what the host provides, signs each build with --key and writes
          <out>/<tfm>/..., <out>/reeve-plugin.json and <out>/layer.tar. --signed-by sets the manifest's signedBy label (a
          signedBy already in the committed manifest is kept); the host compares it with the label of the trusted key.
          Without --key, pack refuses unless --unsigned says the release is meant to carry no signature.
        """;

    private static string? ResolveSignedBy(string? raw)
    {
        if (raw is null) return null;
        var label = raw.Trim();
        if (label.Length == 0 || label == "true") throw new PackException("--signed-by requires a label.");
        if (label.Length > 200 || label.Any(char.IsControl)) throw new PackException("--signed-by must be at most 200 characters without control characters.");
        return label;
    }

    private static string? ReleaseTagFromEnvironment() =>
        string.Equals(Environment.GetEnvironmentVariable("GITHUB_REF_TYPE"), "tag", StringComparison.Ordinal)
            ? Environment.GetEnvironmentVariable("GITHUB_REF_NAME")
            : null;

    internal static string ResolveVersion(string? raw)
    {
        var candidate = raw?.Trim() ?? "";
        var slash = candidate.LastIndexOf('/');
        if (slash >= 0) candidate = candidate[(slash + 1)..];
        if (candidate.StartsWith('v')) candidate = candidate[1..];
        if (!StrictSemVer().IsMatch(candidate) || !SemVer.TryParse(candidate, out _))
            throw new PackException($"Could not resolve a SemVer release version (got '{raw}'). Tag the release as vX.Y.Z or pass --version.");
        return candidate;
    }

    private static async Task<Evaluation> EvaluateAsync(string project, string? framework, ProcessRunner? processRunner, bool includeFrameworkAssemblies = false)
    {
        var args = new List<string> { "msbuild", project, "-nologo", "-getProperty:TargetFrameworks,TargetFramework,ReeveHostSharedAssembliesFile" };
        if (includeFrameworkAssemblies) args.AddRange(["-target:ResolveTargetingPackAssets", "-getItem:Reference"]);
        if (framework is not null) args.Add("-property:TargetFramework=" + framework);
        var result = await RunProcessAsync("dotnet", args, Path.GetDirectoryName(project)!, processRunner);
        using var json = JsonDocument.Parse(result);
        var properties = json.RootElement.GetProperty("Properties").EnumerateObject()
            .Where(p => p.Value.ValueKind == JsonValueKind.String)
            .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal);
        var provided = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
        if (json.RootElement.TryGetProperty("Items", out var items) && items.TryGetProperty("Reference", out var references))
            foreach (var reference in references.EnumerateArray())
                if (reference.TryGetProperty("FrameworkReferenceName", out _)
                    && reference.TryGetProperty("AssemblyName", out var name) && reference.TryGetProperty("AssemblyVersion", out var assemblyVersion)
                    && Version.TryParse(assemblyVersion.GetString(), out var parsedVersion))
                    provided[name.GetString()!] = parsedVersion;
        return new Evaluation(properties, provided);
    }

    private static async Task<string> RunProcessAsync(string file, IEnumerable<string> arguments, string workingDirectory, ProcessRunner? processRunner)
    {
        if (processRunner is not null) return await processRunner(file, arguments, workingDirectory);
        var start = new ProcessStartInfo(file) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new PackException($"Could not start {file}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0) throw new PackException($"{file} failed ({process.ExitCode}): {error.Trim()}\n{output.Trim()}");
        return output;
    }

    private static string FindSdkVersion(JsonElement deps)
    {
        foreach (var library in deps.GetProperty("libraries").EnumerateObject())
            if (library.Name.StartsWith("Reeve.PluginAbstractions/", StringComparison.OrdinalIgnoreCase))
                return library.Name[(library.Name.IndexOf('/') + 1)..];
        throw new PackException("The build deps.json does not contain Reeve.PluginAbstractions.");
    }

    private static void CheckFrameworkProvidedAssemblies(JsonElement deps, HashSet<string> sharedNames,
        Dictionary<string, Version> frameworkAssemblies, string framework, string plugin)
    {
        var libraries = deps.GetProperty("libraries");
        foreach (var target in deps.GetProperty("targets").EnumerateObject())
        foreach (var library in target.Value.EnumerateObject())
        {
            if (!libraries.TryGetProperty(library.Name, out var metadata)
                || !string.Equals(metadata.TryGetProperty("type", out var type) ? type.GetString() : null, "package", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var assetKind in new[] { "runtime", "runtimeTargets" })
            {
                if (!library.Value.TryGetProperty(assetKind, out var files)) continue;
                foreach (var asset in files.EnumerateObject())
                {
                    var assemblyName = Path.GetFileNameWithoutExtension(asset.Name);
                    if (!sharedNames.Contains(assemblyName) || !frameworkAssemblies.TryGetValue(assemblyName, out var provided)) continue;
                    if (!asset.Value.TryGetProperty("assemblyVersion", out var versionText) || !Version.TryParse(versionText.GetString(), out var referenced)) continue;
                    if (referenced > provided)
                        throw new PackException($"{framework} references host-shared assembly {assemblyName} {referenced}, above the {provided} its framework provides: "
                            + DescribePuller(target.Value, libraries, library.Name, plugin));
                }
            }
        }
    }

    private static string DescribePuller(JsonElement target, JsonElement libraries, string offending, string plugin)
    {
        var rootKey = target.EnumerateObject().Select(p => p.Name).FirstOrDefault(key => key.StartsWith(plugin + "/", StringComparison.OrdinalIgnoreCase));
        if (rootKey is null) return $"package {offending}.";
        var parents = new Dictionary<string, string> { [rootKey] = "" };
        var queue = new Queue<string>([rootKey]);
        while (queue.Count > 0 && !parents.ContainsKey(offending))
        {
            var key = queue.Dequeue();
            if (!target.TryGetProperty(key, out var node) || !node.TryGetProperty("dependencies", out var dependencies)) continue;
            foreach (var dependency in dependencies.EnumerateObject())
            {
                var next = dependency.Name + "/" + dependency.Value.GetString();
                if (!parents.TryAdd(next, key)) continue;
                queue.Enqueue(next);
            }
        }
        if (!parents.ContainsKey(offending)) return $"package {offending}.";
        var chain = new List<string>();
        for (var key = offending; key != rootKey; key = parents[key]) chain.Insert(0, key.Replace('/', ' '));
        return chain.Count == 1
            ? $"referenced directly as package {chain[0]}."
            : $"pulled in by package {chain[0]} ({string.Join(" -> ", chain)}).";
    }

    private static int CompareVersions(string left, string right)
    {
        if (!SemVer.TryParse(left, out var a) || !SemVer.TryParse(right, out var b))
            throw new PackException($"Cannot compare backend version '{left}' with '{right}'.");
        return a.CompareTo(b);
    }

    private static string RequiredString(JsonObject obj, string key) => obj[key]?.GetValue<string>() is { Length: > 0 } value
        ? value : throw new PackException($"The plugin manifest requires a non-empty '{key}'.");

    private static Key ImportPrivateKey(string pem)
    {
        var payload = string.Concat(pem.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith("---", StringComparison.Ordinal)));
        var bytes = Convert.FromBase64String(payload);
        return Key.Import(Ed25519, bytes, KeyBlobFormat.PkixPrivateKey);
    }

    private static async Task WriteLayerTarAsync(string root, IReadOnlyList<string> frameworks, string manifestPath, string tarPath)
    {
        var files = frameworks
            .SelectMany(framework => Directory.EnumerateFiles(Path.Combine(root, framework), "*", SearchOption.AllDirectories))
            .Append(manifestPath)
            .Select(file => (Name: Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'), Path: file))
            .OrderBy(file => file.Name, StringComparer.Ordinal);
        await using var stream = File.Create(tarPath);
        using var writer = new TarWriter(stream, TarEntryFormat.Ustar, leaveOpen: true);
        foreach (var (name, path) in files)
        {
            await using var input = File.OpenRead(path);
            var entry = new UstarTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = input,
                ModificationTime = DateTimeOffset.UnixEpoch,
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                Uid = 0,
                Gid = 0,
                UserName = "",
                GroupName = ""
            };
            await writer.WriteEntryAsync(entry);
        }
    }
}
