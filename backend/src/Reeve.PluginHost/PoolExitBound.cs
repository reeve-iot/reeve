using System.Globalization;
using Reeve.PluginHost.Protocol;

namespace Reeve.PluginHost;

internal sealed class PoolExitBound(TimeProvider timeProvider, Action<int> exit, TextWriter error) : IDisposable
{
    private readonly object gate = new();
    private ITimer? timer;
    private bool armed;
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
            timer = timeProvider.CreateTimer(
                static state =>
                {
                    var fired = (Armed)state!;
                    fired.Bound.Fire(fired.ExitCode);
                },
                new Armed(this, exitCode),
                PoolDeadlines.SessionEndExit,
                Timeout.InfiniteTimeSpan);
        }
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

    private void Fire(int exitCode)
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }
        }

        error.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"The pool did not finish its teardown within {(int)PoolDeadlines.SessionEndExit.TotalSeconds} s after its session ended; the process ends."));
        error.Flush();
        exit(exitCode);
    }

    private sealed record Armed(PoolExitBound Bound, int ExitCode);
}
