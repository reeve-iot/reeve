using System.Text.Json;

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
    }

    public Guid Id { get; private set; }

    public string PluginTypeId { get; private set; } = null!;

    public string DisplayName { get; private set; } = null!;

    public bool IsEnabled { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public long ConfigRevision { get; private set; }

    public bool RequiresReauth { get; private set; }

    public bool IsNotificationSink { get; private set; }

    public string? SensitiveFieldNamesJson { get; private set; }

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

    public Reeve.Domain.Workloads.ConsentedDeploymentProfile? ConsentedProfile { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void SetConsentedProfile(Reeve.Domain.Workloads.ConsentedDeploymentProfile? profile, DateTimeOffset updatedAtUtc)
    {
        ConsentedProfile = profile;
        UpdatedAtUtc = updatedAtUtc;
    }

    public PluginGrant WithConsentOf(Guid repositoryId, Reeve.Domain.Workloads.ConsentedDeploymentProfile? profile)
    {
        var seen = (PluginGrant)MemberwiseClone();
        seen.RepositoryId = repositoryId;
        seen.ConsentedProfile = profile;
        return seen;
    }

    public IReadOnlyCollection<string> GrantedCodes() => Split(GrantedCodesCsv);
    public IReadOnlyCollection<string> GrantedDeviceTypes() => Split(GrantedDeviceTypesCsv);
    public IReadOnlyCollection<string> GrantedHosts() => Split(GrantedHostsCsv);

    public void SetGrants(IReadOnlyCollection<string> grantedCodes,
        IReadOnlyCollection<string> grantedDeviceTypes, IReadOnlyCollection<string> grantedHosts,
        DateTimeOffset updatedAtUtc)
    {
        GrantedCodesCsv = Join(grantedCodes);
        GrantedDeviceTypesCsv = Join(grantedDeviceTypes);
        GrantedHostsCsv = Join(grantedHosts);
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetInstalledVersion(string? installedVersion, DateTimeOffset updatedAtUtc)
    {
        InstalledVersion = NormalizeOptional(installedVersion);
        UpdatedAtUtc = updatedAtUtc;
    }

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
