using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Android;

public sealed class WidgetRefreshTickEventArgs(DateTimeOffset tickedAtUtc) : EventArgs
{
    public DateTimeOffset TickedAtUtc { get; } = tickedAtUtc;
}

public sealed class WidgetRefreshPump
{
    private readonly IReadOnlyList<IWidgetUpdater> updaters;
    private readonly IMainThreadDispatcher? dispatcher;
    private readonly Action<string> log;
    private readonly TimeProvider timeProvider;

    public WidgetRefreshPump(
        IEnumerable<IWidgetUpdater>? updaters = null,
        IMainThreadDispatcher? dispatcher = null,
        Action<string>? log = null,
        TimeProvider? timeProvider = null)
    {
        this.updaters = updaters?.Where(u => u is not null).ToArray() ?? [];
        this.dispatcher = dispatcher;
        this.log = log ?? (message => System.Diagnostics.Debug.WriteLine(message));
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static TimeSpan Interval => WidgetRefresh.WidgetRefreshInterval;

    public DateTimeOffset? LastTickedAtUtc { get; private set; }

    public event EventHandler<WidgetRefreshTickEventArgs>? Ticked;

    public async Task OnTickAsync()
    {
        if (updaters.Count == 0)
        {
            log("WidgetRefreshPump: no IWidgetUpdater registered — tick refreshed nothing.");
        }

        foreach (var updater in updaters)
        {
            try
            {
                await updater.RefreshAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log($"WidgetRefreshPump: IWidgetUpdater.RefreshAsync failed: {ex.Message}");
            }
        }

        var tickedAtUtc = timeProvider.GetUtcNow();
        MarshalToUi(() =>
        {
            LastTickedAtUtc = tickedAtUtc;
            Ticked?.Invoke(this, new WidgetRefreshTickEventArgs(tickedAtUtc));
        });
    }

    private void MarshalToUi(Action action)
    {
        if (dispatcher is null)
        {
            log("WidgetRefreshPump: no IMainThreadDispatcher registered — running the update inline.");
            RunSafely(action);
            return;
        }

        dispatcher.Post(() => RunSafely(action));
    }

    private void RunSafely(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            log($"WidgetRefreshPump: a tick subscriber threw: {ex.Message}");
        }
    }
}
