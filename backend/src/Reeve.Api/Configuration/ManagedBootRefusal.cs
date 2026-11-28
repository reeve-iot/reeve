using System.Runtime.ExceptionServices;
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

    public static T? Guard<T>(Func<T> boot, TextWriter error, bool exitsProcess, Action<int> exit)
    {
        try
        {
            return boot();
        }
        catch (Exception exception) when (Find(exception) is { } refusal)
        {
            Refuse(refusal, error, exitsProcess, exit);
            return default;
        }
    }

    public static void Guard(Action boot, TextWriter error, bool exitsProcess, Action<int> exit) =>
        Guard<object?>(() =>
        {
            boot();
            return null;
        }, error, exitsProcess, exit);

    public static void Refuse(Exception refusal, TextWriter error, bool exitsProcess, Action<int> exit)
    {
        error.WriteLine($"[managed] Refusing to start: {refusal.Message}");
        if (!exitsProcess) ExceptionDispatchInfo.Throw(refusal);
        exit(ExitCode);
    }

    public static bool ExitsProcess(bool watchdogEnabled) =>
        watchdogEnabled || System.Reflection.Assembly.GetEntryAssembly() == typeof(Program).Assembly;
}
