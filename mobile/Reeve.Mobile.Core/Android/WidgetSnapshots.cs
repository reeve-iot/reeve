using System.Globalization;
using Reeve.Contracts;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Android;

public static class WidgetIconTokens
{
    public const string Light = "light";

    public const string Outlet = "outlet";

    public const string Sensor = "sensor";

    public const string Lock = "lock";

    public const string Person = "person";

    public static readonly IReadOnlyList<string> All = [Light, Outlet, Sensor, Lock, Person];

    public static string Resolve(string? deviceType, bool isReading)
    {
        var type = deviceType?.Trim().ToLowerInvariant() ?? string.Empty;

        if (type == "lock")
        {
            return Lock;
        }

        if (DeviceControlGangs.IsChannelDeviceType(type))
        {
            return Outlet;
        }

        if (isReading)
        {
            return Sensor;
        }

        return Light;
    }
}

public enum WidgetFillTone
{
    None,

    Live,

    Ok,

    Err,

    Info,

    Neutral,

    Stale,
}

public sealed record FavouritesWidgetCell(
    string TargetId,
    Guid DeviceId,
    string IconToken,
    string Name,
    string StatusLine,
    bool IsOn,
    double Fill01,
    WidgetFillTone FillTone,
    bool IsStale,
    bool IsSignInPrompt,
    TileTone Tone = TileTone.None);

public sealed record FavouritesWidgetSnapshot(
    IReadOnlyList<FavouritesWidgetCell> Cells,
    bool IsSignedOut,
    bool IsStale,
    string UpdatedLine,
    string? EmptyMessage)
{
    public const string SignedOutMessage = "Sign in to Reeve";

    public const double MinimumOnFill = 0.08;

    public const string NoFavouritesMessage = "No favourites yet";

    public const string UnreachableMessage = "Can't reach Reeve";

    public static FavouritesWidgetSnapshot SignedOut() =>
        new(
            [
                new FavouritesWidgetCell(
                    TargetId: string.Empty,
                    DeviceId: Guid.Empty,
                    IconToken: WidgetIconTokens.Light,
                    Name: SignedOutMessage,
                    StatusLine: string.Empty,
                    IsOn: false,
                    Fill01: 0,
                    FillTone: WidgetFillTone.None,
                    IsStale: false,
                    IsSignInPrompt: true),
            ],
            IsSignedOut: true,
            IsStale: false,
            UpdatedLine: string.Empty,
            EmptyMessage: null);

    public static FavouritesWidgetSnapshot Create(
        bool isAuthenticated,
        IReadOnlyList<Guid>? favourites,
        IReadOnlyList<TypedDeviceSummaryResponse>? accessibleDevices,
        bool isFromOfflineCache,
        DateTimeOffset nowUtc,
        TimeZoneInfo? localZone = null,
        ViewMode viewMode = ViewMode.Basic,
        DateTimeOffset? heldAsOfUtc = null)
    {
        if (!isAuthenticated)
        {
            return SignedOut();
        }

        var asOfUtc = heldAsOfUtc ?? nowUtc;
        var byId = new Dictionary<Guid, TypedDeviceSummaryResponse>();
        foreach (var device in (accessibleDevices ?? []).Where(d => DeviceVisibility.IsShown(d, viewMode)))
        {
            byId.TryAdd(device.Id, device);
        }

        var cells = new List<FavouritesWidgetCell>();
        var seen = new HashSet<Guid>();
        DateTimeOffset? freshest = null;

        foreach (var favourite in favourites ?? [])
        {
            if (!seen.Add(favourite) || !byId.TryGetValue(favourite, out var device))
            {
                continue;
            }

            var capturedAtUtc = device.CapturedAtUtc ?? asOfUtc;
            cells.Add(BuildCell(device, capturedAtUtc, nowUtc, isFromOfflineCache));

            if (freshest is null || capturedAtUtc > freshest)
            {
                freshest = capturedAtUtc;
            }
        }

        return new FavouritesWidgetSnapshot(
            cells,
            IsSignedOut: false,
            IsStale: cells.Any(c => c.IsStale),
            UpdatedLine: WidgetTime.AsOf(
                WidgetTime.ToLocal(isFromOfflineCache ? heldAsOfUtc ?? freshest ?? nowUtc : freshest ?? asOfUtc, localZone),
                WidgetTime.ToLocal(nowUtc, localZone)),
            EmptyMessage: cells.Count == 0 ? EmptyMessageFor(favourites, isFromOfflineCache) : null);
    }

    private static string EmptyMessageFor(IReadOnlyList<Guid>? favourites, bool isFromOfflineCache) =>
        favourites is null || (isFromOfflineCache && favourites.Count > 0) ? UnreachableMessage : NoFavouritesMessage;

    private static FavouritesWidgetCell BuildCell(
        TypedDeviceSummaryResponse device,
        DateTimeOffset capturedAtUtc,
        DateTimeOffset nowUtc,
        bool isFromOfflineCache)
    {
        var agedOut = nowUtc - capturedAtUtc > WidgetRefresh.StaleAfter;

        var tile = DeviceTileState.From(device, nowUtc);
        var isStale = tile.IsOffline || isFromOfflineCache || agedOut;
        var statusLine = tile.CompactLine;

        var on = DeviceOnState.Evaluate(device);
        var fill = ResolveFill(on);

        return new FavouritesWidgetCell(
            TargetId: device.Id.ToString(),
            DeviceId: device.Id,
            IconToken: WidgetIconTokens.Resolve(
                DeviceCategories.Presented(device) == DeviceCategory.Light ? WidgetIconTokens.Light : device.DeviceType, on.IsReading),
            Name: device.FriendlyName,
            StatusLine: statusLine,
            IsOn: on.IsOn,
            Fill01: fill,
            FillTone: on.IsOn ? (isStale ? WidgetFillTone.Stale : FillToneOf(tile.Tone)) : WidgetFillTone.None,
            IsStale: isStale,
            IsSignInPrompt: false,
            Tone: tile.Tone);
    }

    private static WidgetFillTone FillToneOf(TileTone tone) => tone switch
    {
        TileTone.Warn => WidgetFillTone.Live,
        TileTone.Ok => WidgetFillTone.Ok,
        TileTone.Err => WidgetFillTone.Err,
        TileTone.Info => WidgetFillTone.Info,
        _ => WidgetFillTone.Neutral,
    };

    private static double ResolveFill(DeviceOnStateInfo on)
    {
        if (!on.IsOn)
        {
            return 0;
        }

        if (on.IsPartial && on.Gangs > 0)
        {
            return Math.Max((double)on.GangsOn / on.Gangs, MinimumOnFill);
        }

        if (on.IsSettable)
        {
            return Math.Max(on.Level01 ?? 1.0, MinimumOnFill);
        }

        return 1.0;
    }
}

public enum FavouritesCacheDecision
{
    Evict,

    ServeCache,

    Refresh,
}

public static class FavouritesWidgetCachePolicy
{
    public static FavouritesCacheDecision Decide(
        bool maySee,
        bool hasCache,
        DateTimeOffset capturedAtUtc,
        DateTimeOffset nowUtc)
    {
        if (!maySee)
        {
            return FavouritesCacheDecision.Evict;
        }

        return hasCache && nowUtc - capturedAtUtc < WidgetRefresh.StaleAfter
            ? FavouritesCacheDecision.ServeCache
            : FavouritesCacheDecision.Refresh;
    }
}

public sealed record WidgetPresenceReading(
    Guid UserId,
    string DisplayName,
    GeoPoint? Position,
    DateTimeOffset? RecordedAtUtc,
    bool IsFromCache = false);

public sealed record PresenceWidgetPerson(
    string Initial,
    string Name,
    bool IsHome,
    string StateWord,
    string StatusLine,
    bool IsStale,
    bool IsSignInPrompt);

public sealed record PresenceWidgetSnapshot(
    IReadOnlyList<PresenceWidgetPerson> People,
    bool IsSignedOut,
    bool IsSelfOnly,
    string? NoteLine,
    bool IsStale,
    string UpdatedLine,
    string? EmptyMessage)
{
    public const string SelfOnlyNote = "Right now you can only see yourself. Ask an account admin to see everyone.";

    public const string NoHomeMessage = "Set up your home to see who's around.";

    public const string NobodySharingMessage = "Nobody is sharing location yet";

    public const string NoFixLine = "Location will show once they start sharing.";

    public const string HomeWord = "Home";

    public const string AwayWord = "Out";

    public static PresenceWidgetSnapshot SignedOut() =>
        new(
            [
                new PresenceWidgetPerson(
                    Initial: string.Empty,
                    Name: FavouritesWidgetSnapshot.SignedOutMessage,
                    IsHome: false,
                    StateWord: string.Empty,
                    StatusLine: string.Empty,
                    IsStale: false,
                    IsSignInPrompt: true),
            ],
            IsSignedOut: true,
            IsSelfOnly: false,
            NoteLine: null,
            IsStale: false,
            UpdatedLine: string.Empty,
            EmptyMessage: null);

    public static PresenceWidgetSnapshot Create(
        bool isAuthenticated,
        bool isHouseholdAdmin,
        Guid selfUserId,
        IReadOnlyList<WidgetPresenceReading>? readings,
        GeoPoint? home,
        double homeRadiusMetres,
        DateTimeOffset nowUtc,
        TimeZoneInfo? localZone = null)
    {
        if (!isAuthenticated)
        {
            return SignedOut();
        }

        var isSelfOnly = !isHouseholdAdmin;
        var note = isSelfOnly ? SelfOnlyNote : null;

        if (home is null)
        {
            return new PresenceWidgetSnapshot(
                [], IsSignedOut: false, isSelfOnly, note, IsStale: false,
                UpdatedLine: WidgetTime.AsOf(WidgetTime.ToLocal(nowUtc, localZone)), EmptyMessage: NoHomeMessage);
        }

        var rows = new List<PresenceWidgetPerson>();
        DateTimeOffset? freshest = null;

        foreach (var reading in readings ?? [])
        {
            if (isSelfOnly && reading.UserId != selfUserId)
            {
                continue;
            }

            rows.Add(BuildPerson(reading, home, homeRadiusMetres, nowUtc, localZone, out var recordedAtUtc));

            if (recordedAtUtc is { } recorded && (freshest is null || recorded > freshest))
            {
                freshest = recorded;
            }
        }

        return new PresenceWidgetSnapshot(
            rows,
            IsSignedOut: false,
            isSelfOnly,
            note,
            IsStale: rows.Any(p => p.IsStale),
            UpdatedLine: WidgetTime.AsOf(WidgetTime.ToLocal(freshest ?? nowUtc, localZone)),
            EmptyMessage: rows.Count == 0 ? NobodySharingMessage : null);
    }

    private static PresenceWidgetPerson BuildPerson(
        WidgetPresenceReading reading,
        GeoPoint home,
        double homeRadiusMetres,
        DateTimeOffset nowUtc,
        TimeZoneInfo? localZone,
        out DateTimeOffset? recordedAt)
    {
        if (reading.Position is not GeoPoint position || reading.RecordedAtUtc is not DateTimeOffset recordedAtUtc)
        {
            recordedAt = null;
            return new PresenceWidgetPerson(
                Initial: DeriveInitial(reading.DisplayName),
                Name: reading.DisplayName,
                IsHome: false,
                StateWord: string.Empty,
                StatusLine: NoFixLine,
                IsStale: false,
                IsSignInPrompt: false);
        }

        var isHome = MapProjection.IsHome(position, home, homeRadiusMetres);

        var isStale = reading.IsFromCache || nowUtc - recordedAtUtc > WidgetRefresh.StaleAfter;

        recordedAt = recordedAtUtc;
        return new PresenceWidgetPerson(
            Initial: DeriveInitial(reading.DisplayName),
            Name: reading.DisplayName,
            IsHome: isHome,
            StateWord: isHome ? HomeWord : AwayWord,
            StatusLine: WidgetTime.AsOf(WidgetTime.ToLocal(recordedAtUtc, localZone)),
            IsStale: isStale,
            IsSignInPrompt: false);
    }

    private static string DeriveInitial(string? displayName)
    {
        var trimmed = displayName?.Trim();
        return string.IsNullOrEmpty(trimmed)
            ? string.Empty
            : trimmed[..1].ToUpperInvariant();
    }
}

internal static class WidgetTime
{
    internal static string AsOf(DateTimeOffset time) =>
        "as of " + time.ToString("HH:mm", CultureInfo.InvariantCulture);

    internal static string AsOf(DateTimeOffset time, DateTimeOffset now) =>
        time.Date == now.Date ? AsOf(time) : "as of " + time.ToString("d MMM, HH:mm", CultureInfo.InvariantCulture);

    internal static DateTimeOffset ToLocal(DateTimeOffset utc, TimeZoneInfo? zone) =>
        TimeZoneInfo.ConvertTime(utc, zone ?? TimeZoneInfo.Utc);
}
