using System.Reflection;

namespace Reeve.Api.Configuration;

internal static class StartFailure
{
    public const int ExitCode = 75;

    public static void EndsProcessOnFault()
    {
        if (Assembly.GetEntryAssembly() == typeof(Program).Assembly)
        {
            AppDomain.CurrentDomain.UnhandledException += (_, fault) =>
                Environment.Exit(Report((Exception)fault.ExceptionObject, Console.Error));
        }
    }

    internal static int Report(Exception exception, TextWriter error)
    {
        if (ManagedBootRefusal.Find(exception) is { } refusal)
        {
            error.WriteLine($"[managed] Refusing to start: {refusal.Message}");
            return ManagedBootRefusal.ExitCode;
        }

        error.WriteLine($"[start] {exception.GetType().Name}: {exception.Message.ReplaceLineEndings(" ")}");
        return ExitCode;
    }
}
