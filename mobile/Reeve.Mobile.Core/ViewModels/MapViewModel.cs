using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public sealed record MapPersonRow(
    string DeviceId,
    string Initial,
    string Name,
    string? DeviceLabel,
    bool IsHome,
    bool IsHidden,
    string SubtitleLine,
    DateTimeOffset CapturedLocalTime,
    bool IsSharing = true);

public partial class MapViewModel : ObservableObject, IHostTabActivation
{
    private const string NoHomeMessage = "Set up your home to see who's around.";
    private const string NoLocationMessage = "Set the home's location to see who's around.";
    private static readonly TimeSpan ViewModeMaxAge = TimeSpan.FromSeconds(10);

    private const string EmptyMessage = "Nobody is sharing their location yet.";
    private const string UnavailableMessage = "Locations can't be loaded right now.";

    private readonly IReeveApiClient apiClient;
    private readonly ISessionService session;
    private readonly TimeProvider timeProvider;
    private readonly ISettingsService? settings;
    private readonly IViewModeService viewModeService;

    private readonly Dictionary<string, UserLocationResponse> lastKnownByDevice = new();

    private HomeResponse? lastHome;

    public MapViewModel(
        IReeveApiClient apiClient,
        ISessionService session,
        TimeProvider? timeProvider = null,
        ISettingsService? settings = null,
        IViewModeService? viewModeService = null)
    {
        this.apiClient = apiClient;
        this.session = session;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.settings = settings;
        this.viewModeService = viewModeService ?? new ViewModeService(apiClient);
    }

    public static string DeviceKeyFor(UserLocationResponse fix) =>
        fix.LogicalDeviceId?.ToString() ?? $"{fix.UserId}:{fix.DeviceKind}:{fix.ReporterLabel}";

    public BatchObservableCollection<MapPersonRow> People { get; } = [];

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool HasHome { get; set; } = true;

    [ObservableProperty]
    public partial bool IsSelfOnly { get; set; }

    [ObservableProperty]
    public partial bool IsUsingOfflineData { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NoteLine { get; set; } = string.Empty;

    [ObservableProperty]
    public partial MapFrame? Frame { get; set; }

    [ObservableProperty]
    public partial string? SelectedDeviceId { get; set; }

    public event EventHandler? Activated;

    void IHostTabActivation.OnHostTabActivated() => Activated?.Invoke(this, EventArgs.Empty);

    public void SelectDevice(string deviceId)
    {
        SelectedDeviceId = Frame?.People.Any(person => person.DeviceId == deviceId) == true
            ? deviceId
            : null;
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        await RefreshAsync(CancellationToken.None);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var (loadedHome, homeFromCache) = await LoadHomeAsync(cancellationToken);
            if (loadedHome is not { } home)
            {
                return;
            }

            if (home.Latitude is not { } homeLatitude || home.Longitude is not { } homeLongitude)
            {
                HasHome = false;
                StatusMessage = NoLocationMessage;
                return;
            }

            HasHome = true;
            var showEveryone = await viewModeService.RefreshIfOlderThanAsync(ViewModeMaxAge, cancellationToken) == ViewMode.Advanced;
            var homePoint = new GeoPoint(homeLatitude, homeLongitude);
            var radiusMetres = home.RadiusMeters;
            var nowUtc = timeProvider.GetUtcNow();

            var permissions = session.CurrentUser?.Permissions ?? [];
            var canSeeHousehold = MobilePermissions.CanSeeHouseholdLocations(permissions);

            var rows = new List<MapPersonRow>();
            var placed = new List<MapFramePerson>();
            var usedFallback = homeFromCache;
            IsSelfOnly = false;
            NoteLine = string.Empty;

            if (canSeeHousehold)
            {
                usedFallback |= await AppendHouseholdRowsAsync(
                    permissions, homePoint, radiusMetres, nowUtc, showEveryone, rows, placed, cancellationToken);
            }
            else
            {
                IsSelfOnly = true;
                NoteLine = PresenceWidgetSnapshot.SelfOnlyNote;

                usedFallback |= await AppendSelfRowsAsync(
                    homePoint, radiusMetres, nowUtc, showEveryone, rows, placed, cancellationToken);
            }

            IsUsingOfflineData = usedFallback;

            People.Clear();
            People.AddRange(rows);

            Frame = new MapFrame(homeLatitude, homeLongitude, home.RadiusMeters, placed);

            StatusMessage = rows.Count > 0 ? string.Empty : usedFallback ? UnavailableMessage : EmptyMessage;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<(HomeResponse? Home, bool FromCache)> LoadHomeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var home = await apiClient.GetHomeAsync(cancellationToken);
            lastHome = home;
            return (home, false);
        }
        catch (Exception error) when (error is not ApiException && lastHome is not null)
        {
            return (lastHome, true);
        }
        catch
        {
            HasHome = false;
            StatusMessage = NoHomeMessage;
            return (null, false);
        }
    }

    private async Task<bool> AppendHouseholdRowsAsync(
        IReadOnlyCollection<string> permissions,
        GeoPoint homePoint,
        double radiusMetres,
        DateTimeOffset nowUtc,
        bool showEveryone,
        List<MapPersonRow> rows,
        List<MapFramePerson> placed,
        CancellationToken cancellationToken)
    {
        IReadOnlyCollection<AdminUserResponse>? roster = null;
        if (permissions.Contains(MobilePermissions.UsersManage))
        {
            try
            {
                roster = await apiClient.GetUsersAsync(cancellationToken);
            }
            catch
            {
                roster = null;
            }
        }

        var (fixesByUser, fallback) = await LoadFixesAsync(
            () => apiClient.GetLatestUserLocationsAsync(cancellationToken));

        var people = roster is not null
            ? roster.Select(member => (member.Id, member.DisplayName))
            : fixesByUser.Select(entry => (entry.Key, PresenceHouseholdSource.NameFromDeviceLabel(entry.Value)));

        foreach (var (memberId, memberName) in people)
        {
            await AppendRowsAsync(
                memberId, memberName,
                fixesByUser.TryGetValue(memberId, out var memberFixes) ? memberFixes : [],
                homePoint, radiusMetres, nowUtc, showEveryone, rows, placed);
        }

        return fallback;
    }

    private async Task<bool> AppendSelfRowsAsync(
        GeoPoint homePoint,
        double radiusMetres,
        DateTimeOffset nowUtc,
        bool showEveryone,
        List<MapPersonRow> rows,
        List<MapFramePerson> placed,
        CancellationToken cancellationToken)
    {
        var self = session.CurrentUser;
        if (self is null)
        {
            return false;
        }

        var (fixesByUser, fallback) = await LoadFixesAsync(
            () => apiClient.GetMyLatestDeviceLocationsAsync(cancellationToken),
            scopedToUser: self.Id);

        await AppendRowsAsync(
            self.Id, self.DisplayName,
            fixesByUser.TryGetValue(self.Id, out var ownFixes) ? ownFixes : [],
            homePoint, radiusMetres, nowUtc, showEveryone, rows, placed);
        return fallback;
    }

    private async Task<(Dictionary<Guid, List<UserLocationResponse>> ByUser, bool UsedFallback)> LoadFixesAsync(
        Func<Task<IReadOnlyCollection<UserLocationResponse>>> fetch,
        Guid? scopedToUser = null)
    {
        IReadOnlyCollection<UserLocationResponse> fixes;
        var usedFallback = false;
        try
        {
            fixes = await fetch();
            foreach (var fix in fixes)
            {
                lastKnownByDevice[DeviceKeyFor(fix)] = fix;
            }
        }
        catch
        {
            fixes = lastKnownByDevice.Values.ToList();
            usedFallback = true;
        }

        if (!usedFallback)
        {
            var live = fixes.Select(DeviceKeyFor).ToHashSet();
            var stale = lastKnownByDevice
                .Where(entry => !live.Contains(entry.Key))
                .Where(entry => scopedToUser is null || entry.Value.UserId == scopedToUser)
                .Select(entry => entry.Key)
                .ToList();
            foreach (var key in stale)
            {
                lastKnownByDevice.Remove(key);
            }
        }

        var byUser = new Dictionary<Guid, List<UserLocationResponse>>();
        foreach (var fix in fixes)
        {
            if (byUser.TryGetValue(fix.UserId, out var bucket)) bucket.Add(fix);
            else byUser[fix.UserId] = [fix];
        }

        return (byUser, usedFallback);
    }

    private async Task AppendRowsAsync(
        Guid userId,
        string displayName,
        IReadOnlyList<UserLocationResponse> fixes,
        GeoPoint homePoint,
        double radiusMetres,
        DateTimeOffset nowUtc,
        bool showEveryone,
        List<MapPersonRow> rows,
        List<MapFramePerson> placed)
    {
        var initial = DeriveInitial(displayName);

        if (fixes.Count == 0)
        {
            if (showEveryone)
            {
                rows.Add(new MapPersonRow(
                    userId.ToString(), initial, displayName, null, false, false,
                    "Location will show once they start sharing.", ToLocal(nowUtc), IsSharing: false));
            }

            return;
        }

        foreach (var fix in fixes)
        {
            var deviceId = DeviceKeyFor(fix);
            var hidden = settings is not null && await settings.GetPresenceDeviceHiddenAsync(deviceId);

            var personPoint = new GeoPoint(fix.Latitude, fix.Longitude);
            var distanceMetres = MapProjection.DistanceMetres(personPoint, homePoint);
            var isHome = distanceMetres <= radiusMetres;
            var subtitle = BuildSubtitle(isHome, fix.RecordedAtUtc, distanceMetres, nowUtc);
            var rowTitle = string.IsNullOrWhiteSpace(fix.DeviceLabel) ? displayName : fix.DeviceLabel;

            rows.Add(new MapPersonRow(
                deviceId, initial, rowTitle, fix.DeviceLabel, isHome, hidden, subtitle, ToLocal(fix.RecordedAtUtc)));

            if (!hidden)
            {
                placed.Add(new MapFramePerson(
                    deviceId, userId.ToString(), initial, rowTitle, fix.DeviceLabel,
                    fix.Latitude, fix.Longitude, isHome));
            }
        }
    }

    [RelayCommand]
    public async Task ToggleDeviceVisibilityAsync(string deviceId)
    {
        if (settings is null || string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        var hidden = await settings.GetPresenceDeviceHiddenAsync(deviceId);
        await settings.SetPresenceDeviceHiddenAsync(deviceId, !hidden);
        await RefreshAsync(CancellationToken.None);
    }

    private string BuildSubtitle(bool isHome, DateTimeOffset recordedAtUtc, double distanceMetres, DateTimeOffset nowUtc)
    {
        if (isHome)
        {
            return $"Home · since {ToLocal(recordedAtUtc).ToString("HH:mm", CultureInfo.InvariantCulture)}";
        }

        var ago = HumaniseAgo(nowUtc - recordedAtUtc);
        var away = HumaniseDistance(distanceMetres);
        return $"{ago} · {away}";
    }

    private static string HumaniseAgo(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        if (elapsed.TotalMinutes < 1)
        {
            return "just now";
        }

        if (elapsed.TotalMinutes < 60)
        {
            return $"{(int)elapsed.TotalMinutes} min ago";
        }

        if (elapsed.TotalHours < 24)
        {
            return $"{(int)elapsed.TotalHours} h ago";
        }

        return $"{(int)elapsed.TotalDays} d ago";
    }

    private static string HumaniseDistance(double metres)
    {
        if (metres >= 1000.0)
        {
            return $"{(metres / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)} km away";
        }

        return $"{Math.Round(metres).ToString("0", CultureInfo.InvariantCulture)} m away";
    }

    private DateTimeOffset ToLocal(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, timeProvider.LocalTimeZone);

    private static string DeriveInitial(string name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) ? "?" : trimmed[..1].ToUpperInvariant();
    }
}
