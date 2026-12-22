using System.Text.Json;
using Reeve.Domain.Serialization;

namespace Reeve.Domain.Entities;

public enum SignatureStatus
{
    Unknown = 0,

    Verified = 1,

    Unsigned = 2,

    VerificationFailed = 3,
}

public sealed class DeviceCloudExposure
{
    private DeviceCloudExposure()
    {
    }

    public DeviceCloudExposure(Guid logicalDeviceId, Guid pluginInstanceId, JsonDocument? metadataJson, DateTimeOffset updatedAtUtc)
    {
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        PluginInstanceId = pluginInstanceId == Guid.Empty ? throw new ArgumentException("Plugin instance id is required.", nameof(pluginInstanceId)) : pluginInstanceId;
        MetadataJson = metadataJson;
        UpdatedAtUtc = updatedAtUtc;
    }

    public Guid LogicalDeviceId { get; private set; }

    public LogicalDevice LogicalDevice { get; private set; } = null!;

    public Guid PluginInstanceId { get; private set; }

    public JsonDocument? MetadataJson { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Update(Guid pluginInstanceId, JsonDocument? metadataJson, DateTimeOffset updatedAtUtc)
    {
        PluginInstanceId = pluginInstanceId;
        if (!ReferenceEquals(MetadataJson, metadataJson))
        {
            MetadataJson?.Dispose();
        }
        MetadataJson = metadataJson;
        UpdatedAtUtc = updatedAtUtc;
    }
}

public sealed class PluginInstance
{
    private PluginInstance()
    {
    }

    public PluginInstance(Guid id, string pluginTypeId, string displayName, bool isEnabled, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Plugin instance id is required.", nameof(id)) : id;
        PluginTypeId = PluginTypeIdForm.Require(pluginTypeId, nameof(pluginTypeId));
        DisplayName = NormalizeRequired(displayName, nameof(displayName));
        IsEnabled = isEnabled;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
        SignatureStatus = SignatureStatus.Unknown;
    }

    public Guid Id { get; private set; }

    public string PluginTypeId { get; private set; } = null!;

    public string DisplayName { get; private set; } = null!;

    public bool IsEnabled { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public long ConfigRevision { get; private set; }

    public SignatureStatus SignatureStatus { get; private set; }

    public string? VerifyingPublicKeyMlDsa65 { get; private set; }

    public bool RequiresReauth { get; private set; }

    public bool IsNotificationSink { get; private set; }

    public string? SensitiveFieldNamesJson { get; private set; }

    public string? DeletionHolder { get; private set; }

    public DateTimeOffset? DeletingSinceUtc { get; private set; }

    public string? DeletionCause { get; private set; }

    public bool IsDeleting => DeletingSinceUtc is not null;

    public void UpdateDisplayName(string displayName, DateTimeOffset updatedAtUtc)
    {
        DisplayName = NormalizeRequired(displayName, nameof(displayName));
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetEnabled(bool enabled, DateTimeOffset updatedAtUtc)
    {
        IsEnabled = enabled;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetSignatureStatus(SignatureStatus status, string? verifyingPublicKey)
    {
        SignatureStatus = status;
        VerifyingPublicKeyMlDsa65 = status == SignatureStatus.Verified ? verifyingPublicKey : null;
    }

    public void SetRequiresReauth(bool requiresReauth, DateTimeOffset updatedAtUtc)
    {
        RequiresReauth = requiresReauth;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetSensitiveFieldNamesJson(string? json, DateTimeOffset updatedAtUtc)
    {
        SensitiveFieldNamesJson = json;
        UpdatedAtUtc = updatedAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class PluginGrant
{
    public static readonly Guid BundledRepositoryId = new("00000000-0000-0000-0000-0000000000b1");

    private PluginGrant() { }

    public PluginGrant(Guid repositoryId, string pluginTypeId,
        IReadOnlyCollection<string> grantedCodes, IReadOnlyCollection<string> grantedDeviceTypes,
        IReadOnlyCollection<string> grantedHosts,
        DateTimeOffset createdAtUtc,
        string? installedVersion = null)
    {
        RepositoryId = repositoryId == Guid.Empty
            ? throw new ArgumentException("Repository id is required.", nameof(repositoryId)) : repositoryId;
        PluginTypeId = PluginTypeIdForm.Require(pluginTypeId, nameof(pluginTypeId));
        GrantedCodesCsv = Join(grantedCodes);
        GrantedDeviceTypesCsv = Join(grantedDeviceTypes);
        GrantedHostsCsv = Join(grantedHosts);
        InstalledVersion = NormalizeOptional(installedVersion);
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; } = Guid.NewGuid();

    public Guid RepositoryId { get; private set; }

    public string PluginTypeId { get; private set; } = null!;

    public string GrantedCodesCsv { get; private set; } = string.Empty;

    public string GrantedDeviceTypesCsv { get; private set; } = string.Empty;

    public string GrantedHostsCsv { get; private set; } = string.Empty;

    public string? InstalledVersion { get; private set; }

    public string? UpdateRestorePointJson { get; private set; }

    public Reeve.Domain.Workloads.ConsentedDeploymentProfile? ConsentedProfile { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void SetConsentedProfile(Reeve.Domain.Workloads.ConsentedDeploymentProfile? profile, DateTimeOffset updatedAtUtc)
    {
        ConsentedProfile = profile;
        UpdatedAtUtc = updatedAtUtc;
    }

    public IReadOnlyCollection<string> GrantedCodes() => Split(GrantedCodesCsv);
    public IReadOnlyCollection<string> GrantedDeviceTypes() => Split(GrantedDeviceTypesCsv);
    public IReadOnlyCollection<string> GrantedHosts() => Split(GrantedHostsCsv);

    public void SetGrants(IReadOnlyCollection<string> grantedCodes,
        IReadOnlyCollection<string> grantedDeviceTypes, IReadOnlyCollection<string> grantedHosts,
        DateTimeOffset updatedAtUtc)
    {
        WriteGrants(grantedCodes, grantedDeviceTypes, grantedHosts);
        UpdateRestorePointJson = null;
        UpdatedAtUtc = updatedAtUtc;
    }

    public PluginGrantUpdateRestorePoint? UpdateRestorePoint()
    {
        if (string.IsNullOrEmpty(UpdateRestorePointJson)) return null;
        try
        {
            var point = JsonSerializer.Deserialize(UpdateRestorePointJson, StoredJsonContext.Default.PluginGrantUpdateRestorePoint);
            return point is { ToVersion.Length: > 0, PriorCodes: not null, PriorDeviceTypes: not null, PriorHosts: not null,
                StagedCodes: not null, StagedDeviceTypes: not null, StagedHosts: not null }
                ? point
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)
        GrantOfInstalledRelease()
        => PendingUpdateRestorePoint() is { } point
            ? (point.PriorCodes, point.PriorDeviceTypes, point.PriorHosts)
            : (GrantedCodes(), GrantedDeviceTypes(), GrantedHosts());

    public PluginGrantBeforeStagedUpdate SetGrantsForUpdate(IReadOnlyCollection<string> grantedCodes,
        IReadOnlyCollection<string> grantedDeviceTypes, IReadOnlyCollection<string> grantedHosts,
        string toVersion, DateTimeOffset updatedAtUtc)
    {
        var target = NormalizeRequired(toVersion, nameof(toVersion));
        var before = new PluginGrantBeforeStagedUpdate(
            GrantedCodesCsv, GrantedDeviceTypesCsv, GrantedHostsCsv, UpdateRestorePointJson, UpdatedAtUtc);
        var held = PendingUpdateRestorePoint();
        var point = held is null
            ? new PluginGrantUpdateRestorePoint(target, InstalledVersion, updatedAtUtc,
                [.. GrantedCodes()], [.. GrantedDeviceTypes()], [.. GrantedHosts()], [], [], [])
            : held with { ToVersion = target, TakenAtUtc = updatedAtUtc };

        WriteGrants(grantedCodes, grantedDeviceTypes, grantedHosts);
        UpdateRestorePointJson = JsonSerializer.Serialize(point with
        {
            StagedCodes = [.. GrantedCodes()],
            StagedDeviceTypes = [.. GrantedDeviceTypes()],
            StagedHosts = [.. GrantedHosts()],
        }, StoredJsonContext.Default.PluginGrantUpdateRestorePoint);
        UpdatedAtUtc = updatedAtUtc;
        return before;
    }

    public void UndoStagedUpdate(PluginGrantBeforeStagedUpdate before)
    {
        ArgumentNullException.ThrowIfNull(before);
        GrantedCodesCsv = before.GrantedCodesCsv;
        GrantedDeviceTypesCsv = before.GrantedDeviceTypesCsv;
        GrantedHostsCsv = before.GrantedHostsCsv;
        UpdateRestorePointJson = before.UpdateRestorePointJson;
        UpdatedAtUtc = before.UpdatedAtUtc;
    }

    public bool RestoreBeforeUpdate(DateTimeOffset updatedAtUtc)
    {
        var point = PendingUpdateRestorePoint();
        UpdateRestorePointJson = null;
        if (point is null || !Holds(point.StagedCodes, point.StagedDeviceTypes, point.StagedHosts)) return false;

        WriteGrants(point.PriorCodes, point.PriorDeviceTypes, point.PriorHosts);
        UpdatedAtUtc = updatedAtUtc;
        return true;
    }

    public void ForgetUpdateRestorePoint() => UpdateRestorePointJson = null;

    public void NoteUpdateConsent(string priorConsent, string stagedConsent)
    {
        ArgumentNullException.ThrowIfNull(priorConsent);
        ArgumentNullException.ThrowIfNull(stagedConsent);
        if (PendingUpdateRestorePoint() is not { } point) return;

        UpdateRestorePointJson = JsonSerializer.Serialize(point with
        {
            PriorConsent = point.PriorConsent ?? priorConsent,
            StagedConsent = stagedConsent,
        }, StoredJsonContext.Default.PluginGrantUpdateRestorePoint);
    }

    public void SetInstalledVersion(string? installedVersion, DateTimeOffset updatedAtUtc)
    {
        InstalledVersion = NormalizeOptional(installedVersion);
        if (UpdateRestorePointJson is not null && PendingUpdateRestorePoint() is null)
            UpdateRestorePointJson = null;
        UpdatedAtUtc = updatedAtUtc;
    }

    public PluginGrantUpdateRestorePoint? PendingUpdateRestorePoint()
        => UpdateRestorePoint() is { } point
            && string.Equals(point.FromVersion, InstalledVersion, StringComparison.Ordinal)
            && !string.Equals(point.ToVersion, InstalledVersion, StringComparison.Ordinal)
                ? point
                : null;

    private void WriteGrants(IReadOnlyCollection<string> grantedCodes,
        IReadOnlyCollection<string> grantedDeviceTypes, IReadOnlyCollection<string> grantedHosts)
    {
        GrantedCodesCsv = Join(grantedCodes);
        GrantedDeviceTypesCsv = Join(grantedDeviceTypes);
        GrantedHostsCsv = Join(grantedHosts);
    }

    private bool Holds(IReadOnlyCollection<string> codes, IReadOnlyCollection<string> deviceTypes,
        IReadOnlyCollection<string> hosts)
        => GrantedCodes().ToHashSet(StringComparer.Ordinal).SetEquals(codes)
            && GrantedDeviceTypes().ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(deviceTypes)
            && GrantedHosts().ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(hosts);

    private static string Join(IReadOnlyCollection<string> values)
        => string.Join(',', values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal));

    private static string[] Split(string csv)
        => string.IsNullOrEmpty(csv) ? Array.Empty<string>()
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string NormalizeRequired(string value, string paramName)
        => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException($"{paramName} is required.", paramName) : value.Trim();

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record PluginGrantUpdateRestorePoint(
    string ToVersion,
    string? FromVersion,
    DateTimeOffset TakenAtUtc,
    IReadOnlyList<string> PriorCodes,
    IReadOnlyList<string> PriorDeviceTypes,
    IReadOnlyList<string> PriorHosts,
    IReadOnlyList<string> StagedCodes,
    IReadOnlyList<string> StagedDeviceTypes,
    IReadOnlyList<string> StagedHosts)
{
    public string? PriorConsent { get; init; }

    public string? StagedConsent { get; init; }
}

public sealed record PluginGrantBeforeStagedUpdate(
    string GrantedCodesCsv,
    string GrantedDeviceTypesCsv,
    string GrantedHostsCsv,
    string? UpdateRestorePointJson,
    DateTimeOffset UpdatedAtUtc);
