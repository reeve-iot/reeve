using System.Collections.Concurrent;
using System.Diagnostics;

namespace Reeve.PluginHost.NativePlugins;

internal sealed class NativeStarter : IDisposable
{
    private readonly BlockingCollection<Action> starts = [];

    public NativeStarter() => new Thread(Run) { IsBackground = true, Name = "Native plugin starter" }.Start();

    public Process Start(ProcessStartInfo start)
    {
        var started = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
        starts.Add(() =>
        {
            try
            {
                started.SetResult(Process.Start(start)!);
            }
            catch (Exception exception)
            {
                started.SetException(exception);
            }
        });
        return started.Task.GetAwaiter().GetResult();
    }

    public void Dispose() => starts.CompleteAdding();

    private void Run()
    {
        foreach (var start in starts.GetConsumingEnumerable())
        {
            start();
        }
    }
}
