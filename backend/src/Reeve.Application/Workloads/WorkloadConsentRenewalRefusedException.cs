namespace Reeve.Application.Workloads;

public sealed class WorkloadConsentRenewalRefusedException(string code, string message) : Exception(message)
{
    public const string RequirementsChanged = "workload_consent_requirements_changed";
    public const string ReinstallRequired = "workload_consent_reinstall_required";

    public string Code { get; } = code;
}
