namespace Reeve.Infrastructure.Plugins;

public delegate bool RegistryCommit(Action write);

public static class RegistryCommits
{
    public static readonly RegistryCommit Immediate = write =>
    {
        write();
        return true;
    };
}
