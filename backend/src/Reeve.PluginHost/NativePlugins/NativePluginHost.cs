using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging;

namespace Reeve.PluginHost.NativePlugins;

internal sealed class NativePluginHost : IAsyncDisposable
{
    public static readonly TimeSpan IdleTime = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FlowTime = TimeSpan.FromMinutes(10);

    private readonly Lock gate = new();
    private readonly PoolPluginFiles files;
    private readonly NativeSurroundings surroundings;
    private readonly List<Entry> entries = [];
    private bool stopped;

    public NativePluginHost(NativePluginSettings settings, string homes, PoolPluginFiles files, LinkedServices services, TimeProvider clock)
    {
        this.files = files;
        var starter = new NativeStarter();
        surroundings = new NativeSurroundings(settings, homes, starter, new LandlockCheck(settings, starter, services.Loggers.CreateLogger<LandlockCheck>()), services, clock);
    }

    public async Task<NativeUse?> UseAsync(string pluginTypeId, string? digest, string? home, CancellationToken cancellationToken)
    {
        var build = await files.EnsureAsync(pluginTypeId, digest, cancellationToken, home).ConfigureAwait(false);
        if (!NativePluginFile.IsIn(build.Location))
        {
            return null;
        }

        var plugin = Take(pluginTypeId, build);
        try
        {
            return new NativeUse(this, plugin, await plugin.Ready.WaitAsync(cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            Release(plugin, ranFlowStep: false);
            throw;
        }
    }

    public void Release(NativePlugin plugin, bool ranFlowStep)
    {
        lock (gate)
        {
            if (entries.Find(entry => entry.Plugin == plugin) is not { } entry)
            {
                return;
            }

            var now = surroundings.Clock.GetUtcNow();
            if (ranFlowStep)
            {
                entry.FlowsUntil = now + FlowTime;
            }

            if (--entry.Uses == 0)
            {
                var flows = entry.FlowsUntil - now;
                entry.Idle = surroundings.Clock.CreateTimer(_ => EndUnused(entry), null, flows > IdleTime ? flows : IdleTime, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void ReleaseType(string pluginTypeId)
    {
        List<Entry> unused;
        lock (gate)
        {
            unused = entries.FindAll(entry => string.Equals(entry.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase));
        }

        unused.ForEach(EndUnused);
    }

    public async ValueTask DisposeAsync()
    {
        List<Entry> running;
        lock (gate)
        {
            stopped = true;
            running = [.. entries];
        }

        await Task.WhenAll(running.Select(static entry => entry.Plugin.ShutDownAsync())).ConfigureAwait(false);
        surroundings.Starter.Dispose();
    }

    private NativePlugin Take(string pluginTypeId, FetchedBuild build)
    {
        lock (gate)
        {
            if (stopped)
            {
                throw new PoolCallException(PoolCallCodes.SessionEnded, "The pool is shutting down and starts no plugins.");
            }

            var entry = entries.Find(entry => entry.Build == build && !entry.Ending && !entry.Plugin.IsGone);
            if (entry is null)
            {
                entry = new Entry(pluginTypeId, build, new NativePlugin(surroundings, build));
                entries.Add(entry);
                _ = ForgetWhenEndedAsync(entry);
            }

            entry.Uses++;
            entry.Idle?.Dispose();
            return entry.Plugin;
        }
    }

    private void EndUnused(Entry entry)
    {
        lock (gate)
        {
            if (entry.Uses > 0)
            {
                return;
            }

            entry.Ending = true;
            entry.Idle?.Dispose();
        }

        _ = entry.Plugin.StopAsync();
    }

    private async Task ForgetWhenEndedAsync(Entry entry)
    {
        await entry.Plugin.Ended.ConfigureAwait(false);
        lock (gate)
        {
            entries.Remove(entry);
            entry.Idle?.Dispose();
        }
    }

    private sealed class Entry(string pluginTypeId, FetchedBuild build, NativePlugin plugin)
    {
        public string PluginTypeId => pluginTypeId;

        public FetchedBuild Build => build;

        public NativePlugin Plugin => plugin;

        public int Uses { get; set; }

        public bool Ending { get; set; }

        public DateTimeOffset FlowsUntil { get; set; }

        public ITimer? Idle { get; set; }
    }
}
