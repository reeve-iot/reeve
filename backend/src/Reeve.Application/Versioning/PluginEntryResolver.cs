using System.Reflection;
using System.Text.Json;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Versioning;

namespace Reeve.Application.Versioning;

public enum PluginEntryRefusal
{
    TargetFrameworkUnsupported,
    InvalidManifest,
    SdkIncompatible,
    SignatureRetired,
}

public interface IHostRuntimeVersion
{
    int Major { get; }

    SemVer? HostVersion { get; }

    bool WarnOnFloor { get; }

    SemVer SdkVersion { get; }
}

public static class LoadedSdkVersion
{
    public static SemVer Current { get; } = Read();

    private static SemVer Read()
    {
        var assembly = typeof(Reeve.PluginAbstractions.IPluginFactory).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return SemVer.TryParse(informational, out var version) && version != default
            ? version
            : throw new InvalidOperationException("The loaded Reeve.PluginAbstractions assembly carries no SDK version.");
    }
}

public sealed record HostRuntimeVersion(int Major, SemVer? HostVersion = null, bool WarnOnFloor = false) : IHostRuntimeVersion
{
    public static HostRuntimeVersion Current { get; } = new(Environment.Version.Major);

    public SemVer SdkVersion { get; init; } = LoadedSdkVersion.Current;
}

public sealed record PluginReleaseFacts(string? Sha256, string? Signature, CompatibilityRange Compatibility)
{
    public SemVer? SdkFloor { get; init; }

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
        PluginEntryRefusal Code,
        int? RequiredRuntimeMajor = null,
        SemVer? RequiredSdkVersion = null,
        SdkCompatibilityVerdict? Verdict = null) : PluginEntry
    {
        public string Reason => Code switch
        {
            PluginEntryRefusal.TargetFrameworkUnsupported => "target_framework_unsupported",
            PluginEntryRefusal.SdkIncompatible => Verdict?.ReasonCode ?? SdkCompatibility.FloorMissingCode,
            PluginEntryRefusal.SignatureRetired => PluginManifestEra.SignatureRetiredCode,
            _ => "invalid_manifest",
        };

        public string Describe() => Code switch
        {
            PluginEntryRefusal.TargetFrameworkUnsupported => $"target_framework_unsupported: requires .NET {RequiredRuntimeMajor}",
            PluginEntryRefusal.SdkIncompatible => $"{Reason}: {Verdict?.Message}",
            PluginEntryRefusal.SignatureRetired => $"{Reason}: {PluginManifestEra.SignatureRetiredMessage}",
            _ => "invalid_manifest",
        };

        public bool UpgradeHostCures => Code switch
        {
            PluginEntryRefusal.TargetFrameworkUnsupported => true,
            PluginEntryRefusal.SdkIncompatible => Verdict?.UpgradingReeveCures == true,
            _ => false,
        };

    }
}

public sealed record WasmFloorJudgement(PluginEntry.Refused? Refusal, SemVer? UnmetFloor);

public sealed record PluginEntryResolution(PluginReleaseFacts Release, PluginEntry Entry);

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
        {
            return new PluginEntryResolution(facts, new PluginEntry.NotNative());
        }
        if (PluginManifestEra.IsSignedUnderRetiredAlgorithm(manifestJson))
            return new PluginEntryResolution(facts, new PluginEntry.Refused(PluginEntryRefusal.SignatureRetired));
        var dllName = String(root, "dllAssetName");
        var reading = PluginBuildsReader.Read(manifestJson);
        if (string.IsNullOrWhiteSpace(dllName) || reading.InvalidDetail is not null || reading.Builds.Count == 0)
            return new PluginEntryResolution(facts, new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest));

        return reading.IsList
            ? ResolveListed(facts, reading, host, versionDirectory, dllName)
            : ResolveFlat(facts, reading, host, versionDirectory, dllName);
    }

    private static string Under(string? versionDirectory, params string[] segments) =>
        versionDirectory is null ? Path.Combine(segments) : Path.Combine([versionDirectory, .. segments]);

    private static PluginEntryResolution ResolveFlat(PluginReleaseFacts facts, PluginBuildsReading reading, IHostRuntimeVersion host,
        string? versionDirectory, string dllName)
    {
        var flatFloor = reading.Builds[0].SdkFloor;
        var verdict = SdkCompatibility.Judge(host.SdkVersion, flatFloor);
        if (!verdict.IsCompatible && !(host.WarnOnFloor && verdict.IsWarnable))
            return new PluginEntryResolution(facts, SdkRefusal(flatFloor, verdict));
        return new PluginEntryResolution(facts, new PluginEntry.Resolved(Under(versionDirectory, dllName))
        {
            Build = reading.Builds[0],
            UnmetFloor = verdict.IsCompatible ? null : flatFloor,
        });
    }

    private static PluginEntryResolution ResolveListed(PluginReleaseFacts facts, PluginBuildsReading reading, IHostRuntimeVersion host,
        string? versionDirectory, string dllName) =>
        new(facts, PluginBuildSelector.Select(reading.Builds, host.Major, host.SdkVersion, host.WarnOnFloor) switch
        {
            PluginBuildSelection.Selected selected => new PluginEntry.Resolved(Under(versionDirectory, selected.Build.TargetFramework!, dllName))
            {
                Build = selected.Build,
                UnmetFloor = selected.UnmetFloor,
            },
            PluginBuildSelection.Refused refused => new PluginEntry.Refused(
                refused.Reason switch
                {
                    PluginBuildRefusal.TargetFrameworkUnsupported => PluginEntryRefusal.TargetFrameworkUnsupported,
                    PluginBuildRefusal.SdkIncompatible => PluginEntryRefusal.SdkIncompatible,
                    _ => PluginEntryRefusal.InvalidManifest,
                },
                refused.RequiredRuntimeMajor,
                refused.RequiredSdkVersion,
                refused.Verdict),
            _ => new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest),
        });

    private static PluginEntry.Refused SdkRefusal(SemVer? floor, SdkCompatibilityVerdict verdict) =>
        new(PluginEntryRefusal.SdkIncompatible, null, floor, verdict);

    public static PluginEntry.Refused? JudgeWasmFloor(string? manifestJson, IHostRuntimeVersion host) =>
        JudgeWasm(manifestJson, host).Refusal;

    public static WasmFloorJudgement JudgeWasm(string? manifestJson, IHostRuntimeVersion host)
    {
        if (PluginManifestEra.IsSignedUnderRetiredAlgorithm(manifestJson))
            return new WasmFloorJudgement(new PluginEntry.Refused(PluginEntryRefusal.SignatureRetired), null);
        var reading = PluginBuildsReader.Read(manifestJson);
        if (reading.InvalidDetail is not null || reading.Builds.Count == 0)
            return new WasmFloorJudgement(new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest), null);
        var floor = reading.Builds[0].SdkFloor;
        var verdict = SdkCompatibility.Judge(host.SdkVersion, floor);
        if (verdict.IsCompatible)
            return new WasmFloorJudgement(null, null);
        return host.WarnOnFloor && verdict.IsWarnable
            ? new WasmFloorJudgement(null, floor)
            : new WasmFloorJudgement(SdkRefusal(floor, verdict), null);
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

    private static readonly CompatibilityRange Unconstrained = new(null, null);

    private static readonly PluginReleaseFacts Empty = new(null, null, Unconstrained);

    private static PluginReleaseFacts Facts(string manifestJson, JsonElement root)
    {
        if (!root.TryGetProperty("builds", out _))
            return new(String(root, "sha256"), String(root, "signature"), Unconstrained)
            {
                SdkFloor = PluginBuildsReader.Read(manifestJson).Builds is [{ } firstBuild, ..] ? firstBuild.SdkFloor : null,
            };

        var reading = PluginBuildsReader.Read(manifestJson);
        if (reading.InvalidDetail is not null || reading.Builds.Count == 0)
            return Empty;
        return new(null, reading.Builds[0].Signature is null ? null : PluginReleaseFacts.PerBuildSignature, Unconstrained)
        {
            SdkFloor = PluginBuildsReader.LowestFloor(reading.Builds),
        };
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
