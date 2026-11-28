namespace Reeve.Infrastructure.Configuration.Managed;

public interface IDeploymentConfigurationRefusal;

public sealed class ManagedDirectoryException(string path, string reason, bool vanished = false)
    : InvalidOperationException($"Managed:Directory '{path}' {reason}."), IDeploymentConfigurationRefusal
{
    public string Path { get; } = path;

    internal bool Vanished { get; } = vanished;
}

public sealed class ManagedConfigurationException(string feature, string section, IReadOnlyList<string> reasons)
    : InvalidOperationException($"Managed:{section} is invalid: {string.Join("; ", reasons)}"), IDeploymentConfigurationRefusal
{
    public string Feature { get; } = feature;

    public string Section { get; } = section;

    public IReadOnlyList<string> Reasons { get; } = reasons;
}

public sealed class ManagedChangeRefusedException(string reason) : InvalidOperationException(reason)
{
    public string Reason { get; } = reason;
}

public sealed class ManagedChangeDeferredException(string reason) : InvalidOperationException(reason)
{
    public string Reason { get; } = reason;
}
