using Reeve.Domain.Workloads;

namespace Reeve.Domain.Applications;

public sealed class WorkloadApplication
{
    public const int TypeIdMaxLength = 100;

    public const int DisplayNameMaxLength = 200;

    private WorkloadApplication()
    {
    }

    public WorkloadApplication(
        Guid id,
        string typeId,
        string displayName,
        ConsentedDeploymentProfile consentedProfile,
        Guid? deployedByUserId,
        DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Application id is required.", nameof(id)) : id;
        TypeId = ApplicationTypeIdForm.Require(typeId, nameof(typeId));
        DisplayName = RequireDisplayName(displayName);
        ConsentedProfile = consentedProfile ?? throw new ArgumentNullException(nameof(consentedProfile));
        DeployedByUserId = deployedByUserId;
        IsEnabled = true;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string TypeId { get; private set; } = null!;

    public string DisplayName { get; private set; } = null!;

    public bool IsEnabled { get; private set; }

    public ConsentedDeploymentProfile ConsentedProfile { get; private set; } = null!;

    public Guid? DeployedByUserId { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Rename(string displayName, DateTimeOffset updatedAtUtc)
    {
        DisplayName = RequireDisplayName(displayName);
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetEnabled(bool enabled, DateTimeOffset updatedAtUtc)
    {
        IsEnabled = enabled;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void RecordConsent(ConsentedDeploymentProfile consentedProfile, DateTimeOffset updatedAtUtc)
    {
        ConsentedProfile = consentedProfile ?? throw new ArgumentNullException(nameof(consentedProfile));
        UpdatedAtUtc = updatedAtUtc;
    }

    private static string RequireDisplayName(string displayName)
    {
        var trimmed = displayName?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > DisplayNameMaxLength)
        {
            throw new ArgumentException(
                $"An application's name is required and at most {DisplayNameMaxLength} characters.", nameof(displayName));
        }

        return trimmed;
    }
}
