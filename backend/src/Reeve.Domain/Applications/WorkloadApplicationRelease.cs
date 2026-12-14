namespace Reeve.Domain.Applications;

public sealed class WorkloadApplicationRelease
{
    private WorkloadApplicationRelease()
    {
    }

    public WorkloadApplicationRelease(string typeId, string version, string deploymentJson, DateTimeOffset recordedAtUtc)
    {
        TypeId = ApplicationTypeIdForm.Require(typeId, nameof(typeId));
        Version = string.IsNullOrWhiteSpace(version)
            ? throw new ArgumentException("A release's version is required.", nameof(version))
            : version.Trim();
        DeploymentJson = string.IsNullOrWhiteSpace(deploymentJson)
            ? throw new ArgumentException("A release's deployment is required.", nameof(deploymentJson))
            : deploymentJson;
        RecordedAtUtc = recordedAtUtc;
    }

    public string TypeId { get; private set; } = null!;

    public string Version { get; private set; } = null!;

    public string DeploymentJson { get; private set; } = null!;

    public DateTimeOffset RecordedAtUtc { get; private set; }
}
