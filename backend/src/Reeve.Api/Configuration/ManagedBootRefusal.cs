using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Api.Configuration;

internal static class ManagedBootRefusal
{
    public const int ExitCode = 78;

    public static Exception? Find(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is IDeploymentConfigurationRefusal) return current;
        }

        return null;
    }
}
