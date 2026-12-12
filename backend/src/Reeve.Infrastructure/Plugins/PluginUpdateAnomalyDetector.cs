using Reeve.Domain.Entities;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public static class PluginAnomalyCodes
{
    public const string SigningKeyChanged = "signing_key_changed";
    public const string SignatureDropped = "signature_dropped";
    public const string PluginTypeIdChanged = "plugin_type_id_changed";
    public const string SignedByChanged = "signed_by_changed";
    public const string DllNameChanged = "dll_name_changed";
    public const string CapabilityBroadened = "capability_broadened";
    public const string HostsChanged = "hosts_changed";
    public const string DeviceTypesNeedChoice = "device_types_need_choice";
    public const string UnsignedInstall = "unsigned_install";

    public const string CodeChangedSameVersion = "code_changed_same_version";

    public const string LoaderChanged = "loader_changed";

    public const string SourceRepositoryChanged = "source_repository_changed";

    public const string UpdateRolledBack = "update_rolled_back";

    public const string UpdateRollbackFailed = "update_rollback_failed";
}

public static class PluginAnomalySeverity
{
    public const string Critical = "critical";
    public const string Warning = "warning";
}

public sealed record PluginUpdateAnomaly(string Code, string Severity, string? Previous, string? Candidate);

public sealed record PluginSnapshot(
    string PluginTypeId,
    string DllAssetName,
    string? SignedBy,
    SignatureStatus SignatureStatus,
    string? VerifyingPublicKeyMlDsa65,
    IReadOnlyList<string> Capabilities,
    string Version,
    string Sha256,
    PluginLoaderKind Loader = PluginLoaderKind.Native)
{
    public bool SignedUnderRetiredAlgorithm { get; init; }
}

public static class PluginUpdateAnomalyDetector
{
    public static IReadOnlyList<PluginUpdateAnomaly> Detect(PluginSnapshot? previous, PluginSnapshot candidate)
    {
        var result = new List<PluginUpdateAnomaly>();
        var candidateVerified = candidate.SignatureStatus == SignatureStatus.Verified;
        var candidateIsWasm = candidate.Loader == PluginLoaderKind.Wasm;

        if (previous is null)
        {
            if (!candidateVerified)
                result.Add(new(PluginAnomalyCodes.UnsignedInstall, PluginAnomalySeverity.Warning, null, candidate.SignatureStatus.ToString()));
            return result;
        }

        var previousVerified = previous.SignatureStatus == SignatureStatus.Verified;
        var previousSigned = previousVerified || previous.SignedUnderRetiredAlgorithm;

        AddIdentityAnomalies(result, previous, candidate, previousVerified, previousSigned, candidateVerified, candidateIsWasm);
        AddContentAnomalies(result, previous, candidate, previousVerified, previousSigned, candidateVerified, candidateIsWasm);

        return result;
    }

    private static void AddIdentityAnomalies(
        List<PluginUpdateAnomaly> result, PluginSnapshot previous, PluginSnapshot candidate,
        bool previousVerified, bool previousSigned, bool candidateVerified, bool candidateIsWasm)
    {
        if (previous.Loader != candidate.Loader)
            result.Add(new(PluginAnomalyCodes.LoaderChanged, PluginAnomalySeverity.Critical,
                previous.Loader.ToString(), candidate.Loader.ToString()));

        if (previousVerified && candidateVerified
            && !string.Equals(previous.VerifyingPublicKeyMlDsa65, candidate.VerifyingPublicKeyMlDsa65, StringComparison.Ordinal))
            result.Add(new(PluginAnomalyCodes.SigningKeyChanged, PluginAnomalySeverity.Critical,
                previous.VerifyingPublicKeyMlDsa65, candidate.VerifyingPublicKeyMlDsa65));

        if (!candidateIsWasm && previousSigned && !candidateVerified)
            result.Add(new(PluginAnomalyCodes.SignatureDropped, PluginAnomalySeverity.Critical,
                previous.SignatureStatus.ToString(), candidate.SignatureStatus.ToString()));

        if (!string.Equals(previous.PluginTypeId, candidate.PluginTypeId, StringComparison.Ordinal))
            result.Add(new(PluginAnomalyCodes.PluginTypeIdChanged, PluginAnomalySeverity.Critical,
                previous.PluginTypeId, candidate.PluginTypeId));
    }

    private static void AddContentAnomalies(
        List<PluginUpdateAnomaly> result, PluginSnapshot previous, PluginSnapshot candidate,
        bool previousVerified, bool previousSigned, bool candidateVerified, bool candidateIsWasm)
    {
        if (previousVerified && candidateVerified
            && !string.Equals(previous.SignedBy, candidate.SignedBy, StringComparison.Ordinal))
            result.Add(new(PluginAnomalyCodes.SignedByChanged, PluginAnomalySeverity.Warning,
                previous.SignedBy, candidate.SignedBy));

        if (!string.Equals(previous.DllAssetName, candidate.DllAssetName, StringComparison.Ordinal))
            result.Add(new(PluginAnomalyCodes.DllNameChanged, PluginAnomalySeverity.Warning,
                previous.DllAssetName, candidate.DllAssetName));

        if (!candidateVerified && !previousSigned
            && string.Equals(previous.Version, candidate.Version, StringComparison.Ordinal))
            result.Add(new(PluginAnomalyCodes.UnsignedInstall, PluginAnomalySeverity.Warning, null, candidate.SignatureStatus.ToString()));

        var added = candidate.Capabilities
            .Where(c => !previous.Capabilities.Contains(c, StringComparer.Ordinal))
            .ToList();
        if (added.Count > 0)
            result.Add(new(PluginAnomalyCodes.CapabilityBroadened, PluginAnomalySeverity.Warning,
                string.Join(",", previous.Capabilities), string.Join(",", candidate.Capabilities)));

        if (!candidateIsWasm
            && string.Equals(previous.Version, candidate.Version, StringComparison.Ordinal)
            && !string.Equals(previous.Sha256, candidate.Sha256, StringComparison.Ordinal))
            result.Add(new(PluginAnomalyCodes.CodeChangedSameVersion, PluginAnomalySeverity.Critical,
                previous.Sha256, candidate.Sha256));
    }
}
