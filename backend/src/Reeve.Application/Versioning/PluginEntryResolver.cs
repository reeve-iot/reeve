using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace Reeve.Application.Versioning;

public enum PluginEntryRefusal
{
    TargetFrameworkUnsupported,
    InvalidManifest,
    MinBackendVersion,
}

public interface IHostRuntimeVersion
{
    int Major { get; }

    SemVer? HostVersion { get; }

    bool WarnOnFloor { get; }
}

public sealed record HostRuntimeVersion(int Major, SemVer? HostVersion = null, bool WarnOnFloor = false) : IHostRuntimeVersion
{
    public static HostRuntimeVersion Current { get; } = new(Environment.Version.Major);
}

public sealed record PluginReleaseFacts(string? Sha256, string? Signature, CompatibilityRange Compatibility)
{
    public const string PerBuildSignature = "per-build";
}

public abstract record PluginEntry
{
    private PluginEntry() { }

    public sealed record NotNative : PluginEntry;

    public sealed record Resolved(string EntryPath) : PluginEntry
    {
        public string EntryPath { get; } = !string.IsNullOrWhiteSpace(EntryPath)
            ? EntryPath
            : throw new ArgumentException("A resolved entry requires a path.", nameof(EntryPath));

        public PluginBuildDeclaration? Build { get; init; }

        public SemVer? UnmetFloor { get; init; }
    }

    public sealed record Refused(
        PluginEntryRefusal Code, int? RequiredRuntimeMajor = null, SemVer? RequiredHostVersion = null) : PluginEntry
    {
        public const string IncompatibleHostVersion = "incompatible_host_version";

        public string Reason => Code switch
        {
            PluginEntryRefusal.TargetFrameworkUnsupported => "target_framework_unsupported",
            PluginEntryRefusal.MinBackendVersion => IncompatibleHostVersion,
            _ => "invalid_manifest",
        };

        public string Describe() => Code switch
        {
            PluginEntryRefusal.TargetFrameworkUnsupported => $"target_framework_unsupported: requires .NET {RequiredRuntimeMajor}",
            PluginEntryRefusal.MinBackendVersion => $"{IncompatibleHostVersion}: requires backend >= {RequiredHostVersion}",
            _ => "invalid_manifest",
        };

        public bool UpgradeHostCures => Code is PluginEntryRefusal.TargetFrameworkUnsupported or PluginEntryRefusal.MinBackendVersion;

        public static bool IsCuredByHostUpgrade(string? reason) =>
            reason is not null
            && (reason.StartsWith("target_framework_unsupported", StringComparison.Ordinal)
                || reason.StartsWith(IncompatibleHostVersion, StringComparison.Ordinal));
    }
}

public sealed record PluginEntryResolution(PluginReleaseFacts Release, PluginEntry Entry);

public static class PluginTargetFrameworkReader
{
    public static Version? Read(string assemblyPath)
    {
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
                return null;
            var metadata = pe.GetMetadataReader();
            foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (!string.Equals(GetAttributeTypeName(metadata, attribute.Constructor),
                        "System.Runtime.Versioning.TargetFrameworkAttribute", StringComparison.Ordinal))
                    continue;
                var blob = metadata.GetBlobReader(attribute.Value);
                if (blob.ReadUInt16() != 1)
                    return null;
                var framework = blob.ReadSerializedString();
                if (framework is null || !framework.StartsWith(".NETCoreApp,Version=v", StringComparison.Ordinal))
                    return null;
                return Version.TryParse(framework[".NETCoreApp,Version=v".Length..], out var version)
                    ? version
                    : null;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    private static string? GetAttributeTypeName(MetadataReader metadata, EntityHandle constructor)
    {
        EntityHandle type = constructor.Kind switch
        {
            HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            _ => default,
        };
        return type.Kind switch
        {
            HandleKind.TypeReference => FullName(metadata, metadata.GetTypeReference((TypeReferenceHandle)type).Namespace,
                metadata.GetTypeReference((TypeReferenceHandle)type).Name),
            HandleKind.TypeDefinition => FullName(metadata, metadata.GetTypeDefinition((TypeDefinitionHandle)type).Namespace,
                metadata.GetTypeDefinition((TypeDefinitionHandle)type).Name),
            _ => null,
        };
    }

    private static string FullName(MetadataReader metadata, StringHandle ns, StringHandle name) =>
        $"{metadata.GetString(ns)}.{metadata.GetString(name)}";
}

public static class PluginEntryResolver
{
    public static PluginReleaseFacts ReadRelease(string? manifestJson)
    {
        using var document = TryParse(manifestJson);
        return document is null ? Empty : Facts(manifestJson!, document.RootElement);
    }

    public static PluginEntryResolution ResolveManifest(string? manifestJson, IHostRuntimeVersion host, string? versionDirectory = null)
    {
        using var document = TryParse(manifestJson);
        if (document is null)
            return new PluginEntryResolution(Empty, new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest));
        var root = document.RootElement;
        var facts = Facts(manifestJson!, root);
        if (string.Equals(String(root, "loader")?.Trim(), "wasm", StringComparison.OrdinalIgnoreCase))
            return new PluginEntryResolution(facts, new PluginEntry.NotNative());
        var dllName = String(root, "dllAssetName");
        var reading = PluginBuildsReader.Read(manifestJson);
        if (string.IsNullOrWhiteSpace(dllName) || reading.InvalidDetail is not null || reading.Builds.Count == 0)
            return new PluginEntryResolution(facts, new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest));

        string Under(params string[] segments) =>
            versionDirectory is null ? Path.Combine(segments) : Path.Combine([versionDirectory, .. segments]);

        if (!reading.IsList)
            return new PluginEntryResolution(facts, new PluginEntry.Resolved(Under(dllName)) { Build = reading.Builds[0] });

        return new PluginEntryResolution(facts, PluginBuildSelector.Select(reading.Builds, host.Major, host.HostVersion, host.WarnOnFloor) switch
        {
            PluginBuildSelection.Selected selected => new PluginEntry.Resolved(Under(selected.Build.TargetFramework!, dllName))
            {
                Build = selected.Build,
                UnmetFloor = selected.UnmetFloor,
            },
            PluginBuildSelection.Refused refused => new PluginEntry.Refused(refused.Code, refused.RequiredRuntimeMajor, refused.RequiredHostVersion),
            _ => new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest),
        });
    }

    public static PluginEntryResolution Resolve(string? manifestJson, string versionDirectory, IHostRuntimeVersion host)
    {
        var resolution = ResolveManifest(manifestJson, host, versionDirectory);
        return resolution.Entry is PluginEntry.Resolved entry && CheckFramework(entry.EntryPath, host.Major) is PluginEntry.Refused refused
            ? resolution with { Entry = refused }
            : resolution;
    }

    public static PluginEntry CheckFramework(string entryPath, int runtimeMajor) =>
        PluginTargetFrameworkReader.Read(entryPath) is { } framework && framework.Major > runtimeMajor
            ? new PluginEntry.Refused(PluginEntryRefusal.TargetFrameworkUnsupported, framework.Major)
            : new PluginEntry.Resolved(entryPath);

    private static readonly PluginReleaseFacts Empty = new(null, null, new CompatibilityRange(null, null));

    private static PluginReleaseFacts Facts(string manifestJson, JsonElement root)
    {
        if (!root.TryGetProperty("builds", out _))
            return new(String(root, "sha256"), String(root, "signature"), CompatibilityManifest.FromElement(root));

        var reading = PluginBuildsReader.Read(manifestJson);
        if (reading.InvalidDetail is not null || reading.Builds.Count == 0)
            return Empty;
        return new(null, reading.Builds[0].Signature is null ? null : PluginReleaseFacts.PerBuildSignature,
            PluginBuildsReader.LowestFloor(reading.Builds));
    }

    private static JsonDocument? TryParse(string? manifestJson)
    {
        if (string.IsNullOrWhiteSpace(manifestJson))
            return null;
        try
        {
            var document = JsonDocument.Parse(manifestJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document;
            document.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
