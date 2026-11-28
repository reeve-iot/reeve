using System.Text.Json;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Infrastructure;

public sealed class PreferencesBabyMonitorLocalStore : IBabyMonitorLocalStore
{
    private const string Share = Platforms.Android.BabyMonitor.BabyMonitorAndroid.PreferencesShare;
    private const string OwnerKey = "owner";
    private const string SettingsKey = "settings";
    private const string LastRunKey = "lastRun";
    private const string RunningKey = "running";
    private const string HeardKey = "heard";
    private const string NoticesSeenKey = "firstStartNoticesSeen";
    private const string ChannelVersionKey = "alertChannelVersion";

    public Task<Guid?> GetOwnerAsync()
        => Task.FromResult<Guid?>(Guid.TryParse(Get(OwnerKey), out var owner) ? owner : null);

    public Task SetOwnerAsync(Guid owner) => Set(OwnerKey, owner.ToString());

    public Task<BabyMonitorPhoneSettings> GetSettingsAsync() => Task.FromResult(Read(SettingsKey, BabyMonitorPhoneSettings.Default));

    public Task SetSettingsAsync(BabyMonitorPhoneSettings settings) => Write(SettingsKey, settings);

    public Task<IReadOnlyList<Guid>> GetLastRunAsync() => Task.FromResult<IReadOnlyList<Guid>>(Read<List<Guid>>(LastRunKey, []));

    public Task SetLastRunAsync(IReadOnlyList<Guid> profileIds) => Write(LastRunKey, profileIds);

    public Task<IReadOnlyList<BabyMonitorRunningEntry>> GetRunningAsync()
        => Task.FromResult<IReadOnlyList<BabyMonitorRunningEntry>>(Read<List<BabyMonitorRunningEntry>>(RunningKey, []));

    public Task SetRunningAsync(IReadOnlyList<BabyMonitorRunningEntry> entries) => Write(RunningKey, entries);

    public Task<IReadOnlyList<BabyMonitorHeardEntry>> GetHeardAsync()
        => Task.FromResult<IReadOnlyList<BabyMonitorHeardEntry>>(Read<List<BabyMonitorHeardEntry>>(HeardKey, []));

    public Task SetHeardAsync(IReadOnlyList<BabyMonitorHeardEntry> entries) => Write(HeardKey, entries);

    public Task<bool> GetFirstStartNoticesSeenAsync() => Task.FromResult(Preferences.Default.Get(NoticesSeenKey, false, Share));

    public Task SetFirstStartNoticesSeenAsync()
    {
        Preferences.Default.Set(NoticesSeenKey, true, Share);
        return Task.CompletedTask;
    }

    public Task<int> GetAlertChannelVersionAsync() => Task.FromResult(Preferences.Default.Get(ChannelVersionKey, 0, Share));

    public Task SetAlertChannelVersionAsync(int version)
    {
        Preferences.Default.Set(ChannelVersionKey, version, Share);
        return Task.CompletedTask;
    }

    public Task ClearAsync()
    {
        foreach (var key in new[] { OwnerKey, SettingsKey, LastRunKey, RunningKey, HeardKey, NoticesSeenKey })
        {
            Preferences.Default.Remove(key, Share);
        }

        return Task.CompletedTask;
    }

    private static string? Get(string key) => Preferences.Default.Get<string?>(key, null, Share);

    private static Task Set(string key, string value)
    {
        Preferences.Default.Set(key, value, Share);
        return Task.CompletedTask;
    }

    private static Task Write<T>(string key, T value) => Set(key, JsonSerializer.Serialize(value, BabyMonitorStoreJson.Options));

    private static T Read<T>(string key, T fallback)
    {
        var raw = Get(key);
        if (string.IsNullOrEmpty(raw))
        {
            return fallback;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(raw, BabyMonitorStoreJson.Options) ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }
}
