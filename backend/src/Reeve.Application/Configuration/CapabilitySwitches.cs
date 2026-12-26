namespace Reeve.Application.Configuration;

public sealed record CapabilitySwitch(string Name, string Capability)
{
    public const string SectionPath = "Managed:Capabilities";

    public string Setting => $"{SectionPath}:{Name}";
}

public static class CapabilitySwitches
{
    public static CapabilitySwitch CSharpScripting { get; } = new(nameof(CSharpScripting), "csharp-scripting");

    public static CapabilitySwitch PluginInstall { get; } = new(nameof(PluginInstall), "plugin-install");

    public static CapabilitySwitch PrivilegedInstall { get; } = new(nameof(PrivilegedInstall), "privileged-install");

    public static CapabilitySwitch CustomRepositories { get; } = new(nameof(CustomRepositories), "custom-repositories");

    public static CapabilitySwitch WorkloadOperations { get; } = new(nameof(WorkloadOperations), "workload-operations");

    public static CapabilitySwitch HostOperations { get; } = new(nameof(HostOperations), "host-operations");

    public static CapabilitySwitch AccountSelfService { get; } = new(nameof(AccountSelfService), "account-self-service");

    public static CapabilitySwitch PersonalAccessTokens { get; } = new(nameof(PersonalAccessTokens), "personal-access-tokens");

    public static CapabilitySwitch UserManagement { get; } = new(nameof(UserManagement), "user-management");

    public static CapabilitySwitch SecretReveal { get; } = new(nameof(SecretReveal), "secret-reveal");

    public static CapabilitySwitch DiagnosticLogs { get; } = new(nameof(DiagnosticLogs), "diagnostic-logs");

    public static CapabilitySwitch MatterPairing { get; } = new(nameof(MatterPairing), "matter-pairing");

    public static CapabilitySwitch AuditLog { get; } = new(nameof(AuditLog), "audit-log");
}

public enum CapabilityCaller
{
    Actor,
    System,
}
