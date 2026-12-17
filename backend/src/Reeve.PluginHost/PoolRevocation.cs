namespace Reeve.PluginHost;

internal sealed class PoolRevocation(PoolExitBound exitBound, CancellationTokenSource stop)
{
    private const int NotRequested = -1;

    private int requestedCode = NotRequested;

    public int? ExitCode => Volatile.Read(ref requestedCode) is var code && code != NotRequested ? code : null;

    public void Request(int code)
    {
        if (Interlocked.CompareExchange(ref requestedCode, code, NotRequested) == NotRequested)
        {
            exitBound.Arm(code);
            stop.Cancel();
        }
    }

    public int Resolve(int sessionExitCode) => ExitCode ?? sessionExitCode;
}
