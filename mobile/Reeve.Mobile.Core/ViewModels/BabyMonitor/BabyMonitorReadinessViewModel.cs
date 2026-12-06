using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Core.ViewModels.BabyMonitor;

public sealed class ReadinessItemRow(ReadinessItem item, IAsyncRelayCommand? fixCommand)
{
    public ReadinessItem Item { get; } = item;

    public ReadinessLight Light => Item.Light;

    public string Title => Item.Title;

    public string Detail => Item.Detail;

    public IAsyncRelayCommand? FixCommand { get; } = fixCommand;

    public bool HasFix => FixCommand is not null;
}

public sealed partial class BabyMonitorReadinessViewModel(
    IAlarmReadiness readiness,
    IBabyMonitorApiClient api,
    IBabyMonitorLocalStore store,
    IAppNavigator navigator) : ObservableObject
{
    public const string QuietProblemsNote = "Only a detected cry or movement rings. Problems are quiet: they never ring, and they follow silent mode and Do Not Disturb.";

    public static IReadOnlyList<string> FirstStartNotices { get; } =
    [
        "The baby monitor is not a medical device. Do not rely on it to keep anyone safe.",
        "A camera that streams but whose events stopped looks like a quiet room.",
        "While the monitor runs, automation alerts also reach this phone, even with 'notify when closed' off.",
    ];

    public ObservableCollection<ReadinessItemRow> Items { get; } = [];

    [ObservableProperty]
    public partial ReadinessLight Summary { get; set; } = ReadinessLight.Info;

    [ObservableProperty]
    public partial string SummaryText { get; set; } = "Checking…";

    [ObservableProperty]
    public partial bool IsFirstStart { get; set; }

    [ObservableProperty]
    public partial bool IsLoaded { get; set; }

    [RelayCommand]
    public async Task AppearingAsync()
    {
        IsFirstStart = !await SafeAsync(store.GetFirstStartNoticesSeenAsync, true).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        AlarmReadinessFacts facts;
        try
        {
            facts = await readiness.ReadAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SummaryText = "Could not read the phone's settings.";
            return;
        }

        var outcome = await api.GetMyProfilesAsync(CancellationToken.None).ConfigureAwait(true);
        var settings = await SettingsOrDefaultAsync().ConfigureAwait(true);
        var items = AlarmReadinessEvaluator.Evaluate(facts, outcome.Value ?? [], settings);
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(new ReadinessItemRow(item, item.Fix is { } fix ? new AsyncRelayCommand(() => ApplyFixAsync(fix)) : null));
        }

        Summary = AlarmReadinessEvaluator.Summary(items);
        SummaryText = Summary switch
        {
            ReadinessLight.Red => "Something will stop the alarm. Fix the red items.",
            ReadinessLight.Amber => "The alarm should work; some items need a look.",
            _ => "Ready.",
        };
        IsLoaded = true;
    }

    [RelayCommand]
    private async Task GotItAsync()
    {
        await store.SetFirstStartNoticesSeenAsync().ConfigureAwait(true);
        IsFirstStart = false;
        await navigator.GoBackAsync().ConfigureAwait(true);
    }

    private async Task ApplyFixAsync(ReadinessFix fix)
    {
        await readiness.ApplyFixAsync(fix, CancellationToken.None).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task<BabyMonitorPhoneSettings> SettingsOrDefaultAsync()
    {
        try
        {
            return await store.GetSettingsAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BabyMonitorPhoneSettings.Default;
        }
    }

    private static async Task<bool> SafeAsync(Func<Task<bool>> read, bool fallback)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return fallback;
        }
    }
}
