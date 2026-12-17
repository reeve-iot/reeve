using System.Globalization;
using Reeve.PluginHost.Protocol;

namespace Reeve.PluginHost;

internal sealed class PoolExitBound(TimeProvider timeProvider, Action<int> exit, TextWriter error) : IDisposable
{
    private readonly Lock gate = new();
    private ITimer? timer;
    private bool armed;
    private int pendingCode;
    private bool disposed;

    public void Arm(int exitCode)
    {
        lock (gate)
        {
            if (armed || disposed)
            {
                return;
            }

            armed = true;
            pendingCode = exitCode;
            timer = timeProvider.CreateTimer(
                static state =>
                {
                    var fired = (Armed)state!;
                    fired.Bound.Fire();
                },
                new Armed(this),
                PoolDeadlines.SessionEndExit,
                Timeout.InfiniteTimeSpan);
        }
    }

    public void Replace(int exitCode)
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            if (armed)
            {
                pendingCode = exitCode;
                return;
            }
        }

        Arm(exitCode);
    }

    public void Dispose()
    {
        ITimer? stopped;
        lock (gate)
        {
            disposed = true;
            stopped = timer;
            timer = null;
        }

        stopped?.Dispose();
    }

    private void Fire()
    {
        int exitCode;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            exitCode = pendingCode;
        }

        error.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"The pool did not finish its teardown within {(int)PoolDeadlines.SessionEndExit.TotalSeconds} s after its session ended; the process ends."));
        error.Flush();
        exit(exitCode);
    }

    private sealed record Armed(PoolExitBound Bound);
}
