using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost;

internal sealed partial class PoolRevocation(PoolExitBound exitBound, CancellationTokenSource stop, ILogger logger)
{
    private const int NotRequested = -1;

    private int requestedCode = NotRequested;

    public int? ExitCode => Volatile.Read(ref requestedCode) is var code && code != NotRequested ? code : null;

    public void Request(int code)
    {
        if (Interlocked.CompareExchange(ref requestedCode, code, NotRequested) == NotRequested)
        {
            LogRefused(logger, code);
            exitBound.Replace(code);
            _ = stop.CancelAsync();
        }
    }

    public int Resolve(int sessionExitCode) => ExitCode ?? sessionExitCode;

    [LoggerMessage(Level = LogLevel.Error, Message = "The backend refused the pool's token: it was revoked, rotated, or its pool was deleted. The pool ends with exit code {ExitCode}.")]
    private static partial void LogRefused(ILogger logger, int exitCode);
}
