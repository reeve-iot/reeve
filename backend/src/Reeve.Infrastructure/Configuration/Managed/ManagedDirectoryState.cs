namespace Reeve.Infrastructure.Configuration.Managed;

public sealed class ManagedDirectoryState(string? directory)
{
    private volatile string? fault;

    public static ManagedDirectoryState None { get; } = new(null);

    public string? Directory { get; } = directory;

    public string? Fault => fault;

    internal bool SetFault(string? next) => !string.Equals(Interlocked.Exchange(ref fault, next), next, StringComparison.Ordinal);
}
