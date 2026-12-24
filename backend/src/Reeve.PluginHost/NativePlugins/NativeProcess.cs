using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.NativePlugins;

internal sealed class NativeProcess
{
    private const int Terminate = 15;
    private const int Kill = 9;

    private static readonly TimeSpan LastOutputPatience = TimeSpan.FromSeconds(1);

    private readonly Process process;
    private readonly TimeProvider clock;

    private NativeProcess(Process process, NativeOutput output, TimeProvider clock)
    {
        this.process = process;
        this.clock = clock;
        Exited = WatchAsync(output);
    }

    public Task<NativeExit> Exited { get; }

    public int Id => process.Id;

    public static NativeProcess Start(NativeStarter starter, NativeCommand command, string plugin, TimeProvider clock, ILogger logger)
    {
        var start = command.ToStart();
        using (start.StandardInputHandle)
        {
            return new NativeProcess(starter.Start(start), new NativeOutput(plugin, clock, logger), clock);
        }
    }

    public async Task StopAsync(TimeSpan patience)
    {
        var over = Task.Delay(patience, clock);
        foreach (var signal in new[] { Terminate, Kill })
        {
            if (await Task.WhenAny(Exited, over).ConfigureAwait(false) == Exited)
            {
                return;
            }

            over = Task.Delay(patience, clock);
            Send(signal);
        }

        await Exited.ConfigureAwait(false);
    }

    public Task KillAsync()
    {
        if (!Exited.IsCompleted)
        {
            Send(Kill);
        }

        return Exited;
    }

    private void Send(int signal)
    {
        if (SendToGroup(signal) != 0 || signal == Kill)
        {
            process.SafeHandle.Signal((PosixSignal)signal);
        }
    }

    private int SendToGroup(int signal) => SendSignal(-process.Id, signal);

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int SendSignal(int process, int signal);

    private async Task<NativeExit> WatchAsync(NativeOutput output)
    {
        using var reading = new CancellationTokenSource();
        var read = Task.WhenAll(
            Task.Run(() => output.ReadAsync(process.StandardOutput, reading.Token), CancellationToken.None),
            Task.Run(() => output.ReadErrorsAsync(process.StandardError, reading.Token), CancellationToken.None));
        var status = await process.SafeHandle.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        SendToGroup(Kill);
        await Task.WhenAny(read, Task.Delay(LastOutputPatience, clock, reading.Token)).ConfigureAwait(false);
        await reading.CancelAsync().ConfigureAwait(false);
        await read.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        process.StandardOutput.Dispose();
        process.StandardError.Dispose();
        return NativeExit.Of(status, output.LastErrors);
    }
}
