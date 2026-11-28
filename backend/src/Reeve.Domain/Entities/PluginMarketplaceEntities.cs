namespace Reeve.Domain.Entities;

public sealed class PluginInstallCount
{
    private PluginInstallCount()
    {
    }

    public PluginInstallCount(Guid repositoryId, string version, int count)
    {
        RepositoryId = repositoryId == Guid.Empty
            ? throw new ArgumentException("Repository id is required.", nameof(repositoryId))
            : repositoryId;
        Version = string.IsNullOrWhiteSpace(version)
            ? throw new ArgumentException("Version is required.", nameof(version))
            : version.Trim();
        Count = count < 0
            ? throw new ArgumentOutOfRangeException(nameof(count), "Count must be non-negative.")
            : count;
    }

    public Guid RepositoryId { get; private set; }

    public string Version { get; private set; } = null!;

    public int Count { get; private set; }
}

public enum PluginAutoUpdateMode
{
    None = 0,

    FollowLatestPatch = 1,

    FollowLatestMinor = 2,
}

public sealed class PluginAutoUpdateSubscription
{
    private PluginAutoUpdateSubscription()
    {
    }

    public PluginAutoUpdateSubscription(
        Guid id,
        string pluginTypeId,
        Guid repositoryId,
        string baselineVersion,
        PluginAutoUpdateMode mode,
        DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty
            ? throw new ArgumentException("Subscription id is required.", nameof(id))
            : id;
        PluginTypeId = string.IsNullOrWhiteSpace(pluginTypeId)
            ? throw new ArgumentException("Plugin type id is required.", nameof(pluginTypeId))
            : pluginTypeId.Trim();
        RepositoryId = repositoryId == Guid.Empty
            ? throw new ArgumentException("Repository id is required.", nameof(repositoryId))
            : repositoryId;
        BaselineVersion = string.IsNullOrWhiteSpace(baselineVersion)
            ? throw new ArgumentException("Baseline version is required.", nameof(baselineVersion))
            : baselineVersion.Trim();
        Mode = mode;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string PluginTypeId { get; private set; } = null!;

    public Guid RepositoryId { get; private set; }

    public string BaselineVersion { get; private set; } = null!;

    public PluginAutoUpdateMode Mode { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset? LastCheckedUtc { get; private set; }

    public string? LastAppliedVersion { get; private set; }

    public string? PendingApprovalVersion { get; private set; }

    public string? PendingApprovalAnomaliesJson { get; private set; }

    public DateTimeOffset? PendingApprovalDetectedUtc { get; private set; }

    public string? AutoUpdateAttemptVersion { get; private set; }

    public int AutoUpdateAttempts { get; private set; }

    public DateTimeOffset? AutoUpdateAttemptStartedUtc { get; private set; }

    public void SetMode(PluginAutoUpdateMode mode) => Mode = mode;

    public void RetargetSource(Guid repositoryId) => RepositoryId = repositoryId == Guid.Empty
        ? throw new ArgumentException("Repository id is required.", nameof(repositoryId))
        : repositoryId;

    public void RecordCheck(DateTimeOffset checkedAtUtc) => LastCheckedUtc = checkedAtUtc;

    public void RecordAppliedVersion(string appliedVersion, DateTimeOffset checkedAtUtc)
    {
        LastAppliedVersion = string.IsNullOrWhiteSpace(appliedVersion)
            ? throw new ArgumentException("Applied version is required.", nameof(appliedVersion))
            : appliedVersion.Trim();
        BaselineVersion = LastAppliedVersion;
        LastCheckedUtc = checkedAtUtc;
    }

    public void FollowInstall(string newBaseline, string installedVersion)
    {
        BaselineVersion = string.IsNullOrWhiteSpace(newBaseline)
            ? throw new ArgumentException("Baseline version is required.", nameof(newBaseline))
            : newBaseline.Trim();
        LastAppliedVersion = string.IsNullOrWhiteSpace(installedVersion)
            ? throw new ArgumentException("Installed version is required.", nameof(installedVersion))
            : installedVersion.Trim();

        if (AutoUpdateAttemptStartedUtc is null
            && string.Equals(AutoUpdateAttemptVersion, LastAppliedVersion, StringComparison.Ordinal))
        {
            ResetAttempts();
        }
    }

    public void BeginAttempt(string version, DateTimeOffset startedUtc)
    {
        var trimmed = string.IsNullOrWhiteSpace(version)
            ? throw new ArgumentException("Attempted version is required.", nameof(version))
            : version.Trim();
        if (AutoUpdateAttemptStartedUtc is not null && string.Equals(AutoUpdateAttemptVersion, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        if (!string.Equals(AutoUpdateAttemptVersion, trimmed, StringComparison.Ordinal))
        {
            AutoUpdateAttemptVersion = trimmed;
            AutoUpdateAttempts = 0;
        }

        AutoUpdateAttempts++;
        AutoUpdateAttemptStartedUtc = startedUtc;
    }

    public void EndAttempt() => AutoUpdateAttemptStartedUtc = null;

    public void ExhaustAttempts(int maxAttempts) => AutoUpdateAttempts = Math.Max(AutoUpdateAttempts, maxAttempts);

    public void ResetAttempts()
    {
        AutoUpdateAttemptVersion = null;
        AutoUpdateAttempts = 0;
        AutoUpdateAttemptStartedUtc = null;
    }

    public bool HasExhaustedAttempts(string version, int maxAttempts)
        => AutoUpdateAttempts >= maxAttempts
           && string.Equals(AutoUpdateAttemptVersion, version?.Trim(), StringComparison.Ordinal);

    public void RebaseTo(string baseline) => BaselineVersion = string.IsNullOrWhiteSpace(baseline)
        ? throw new ArgumentException("Baseline version is required.", nameof(baseline))
        : baseline.Trim();

    public void SetPendingApproval(string version, string anomaliesJson, DateTimeOffset detectedAtUtc)
    {
        PendingApprovalVersion = string.IsNullOrWhiteSpace(version)
            ? throw new ArgumentException("Pending version is required.", nameof(version))
            : version.Trim();
        PendingApprovalAnomaliesJson = anomaliesJson;
        PendingApprovalDetectedUtc = detectedAtUtc;
    }

    public void ClearPendingApproval()
    {
        PendingApprovalVersion = null;
        PendingApprovalAnomaliesJson = null;
        PendingApprovalDetectedUtc = null;
    }

    public void AdvanceBaselineWithoutInstall(string rejectedVersion, DateTimeOffset checkedAtUtc)
    {
        var rejected = string.IsNullOrWhiteSpace(rejectedVersion)
            ? throw new ArgumentException("Rejected version is required.", nameof(rejectedVersion))
            : rejectedVersion.Trim();
        BaselineVersion = rejected;
        LastCheckedUtc = checkedAtUtc;
        if (string.Equals(PendingApprovalVersion, rejected, StringComparison.Ordinal))
        {
            ClearPendingApproval();
        }

        if (string.Equals(AutoUpdateAttemptVersion, rejected, StringComparison.Ordinal))
        {
            ResetAttempts();
        }
    }
}
