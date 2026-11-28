namespace Reeve.Application.Configuration;

public interface IDeploymentCapabilities
{
    bool IsOn(CapabilitySwitch capability);

    bool IsManaged { get; }
}

public interface IDeclaredCapabilities
{
    IDeploymentCapabilities? AfterRestart { get; }
}

public static class DeploymentCapabilityGate
{
    public static void Ensure(this IDeploymentCapabilities capabilities, CapabilitySwitch capability, CapabilityCaller caller, string what)
    {
        if (caller == CapabilityCaller.System || capabilities.IsOn(capability)) return;
        throw new CapabilitySwitchedOffException(capability, what);
    }
}
