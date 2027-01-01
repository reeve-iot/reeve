using System.Diagnostics;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.Android;

public sealed class FavouritesWidgetSource(
    ISessionService session,
    IFavouritesService favourites,
    SavedFavourites savedFavourites,
    DeviceList deviceList,
    IOfflineCacheStore offlineCache,
    IDeviceUpdatesClient deviceUpdates,
    IViewModeService viewModes,
    TimeProvider time)
{
    public static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(8);

    private readonly SemaphoreSlim buildGate = new(1, 1);

    private volatile Frame? held;

    public async Task<FavouritesWidgetSnapshot> BuildAsync(CancellationToken cancellationToken = default)
    {
        await buildGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var built = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!MayShow(built))
            {
                Log("the session moved while the widget was building; the cells are dropped.");
                built = await ReadAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!MayShow(built))
            {
                held = null;
                return FavouritesWidgetSnapshot.SignedOut();
            }

            held = built;
            return built.Snapshot;
        }
        finally
        {
            buildGate.Release();
        }
    }

    public FavouritesWidgetSnapshot GetForCollection(Action requestRefresh)
    {
        ArgumentNullException.ThrowIfNull(requestRefresh);

        var cached = held;
        var decision = FavouritesWidgetCachePolicy.Decide(
            maySee: cached is null ? session.Standing is not SessionStanding.SignedOut : MayShow(cached),
            hasCache: cached is not null,
            cached?.BuiltAtUtc ?? DateTimeOffset.MinValue,
            time.GetUtcNow());

        switch (decision)
        {
            case FavouritesCacheDecision.Evict:
                Forget();
                requestRefresh();
                return FavouritesWidgetSnapshot.SignedOut();

            case FavouritesCacheDecision.ServeCache:
                return cached!.Snapshot;

            default:
                requestRefresh();
                return (cached ?? Unreachable()).Snapshot;
        }
    }

    public void Forget() => held = null;

    public void ForgetIfSignedOut()
    {
        if (session.Standing is SessionStanding.SignedOut)
        {
            Forget();
        }
    }

    private bool MayShow(Frame frame) => frame.Owner is { } owner
        ? session.MayShowCopyOf(owner)
        : frame.Snapshot.IsSignedOut || session.Standing is not SessionStanding.SignedOut;

    private async Task<Frame> ReadAsync(CancellationToken cancellationToken)
    {
        await session.ResolveAsync(AnswerLimit, time, cancellationToken).ConfigureAwait(false);

        return session.Standing switch
        {
            SessionStanding.SignedIn when session.Identity() is { } owner =>
                await ReadSignedInAsync(owner, cancellationToken).ConfigureAwait(false),
            SessionStanding.Unconfirmed => await ReadSavedAsync(cancellationToken).ConfigureAwait(false),
            _ => new Frame(FavouritesWidgetSnapshot.SignedOut(), Owner: null, time.GetUtcNow()),
        };
    }

    private async Task<Frame> ReadSignedInAsync(SessionIdentity owner, CancellationToken cancellationToken)
    {
        var deviceIds = await ReadFavouritesAsync(cancellationToken).ConfigureAwait(false);
        var devices = await ReadDevicesAsync(cancellationToken).ConfigureAwait(false);
        return Show(owner, deviceIds, devices);
    }

    private async Task<Frame> ReadSavedAsync(CancellationToken cancellationToken)
    {
        var copy = await savedFavourites.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (copy is null)
        {
            return Unreachable();
        }

        var saved = await offlineCache.LoadDashboardAsync(cancellationToken).ConfigureAwait(false);
        return Show(copy.Owner, copy.DeviceIds, new DevicesRead([.. saved?.Devices ?? []], IsSavedCopy: true, saved?.CapturedAtUtc));
    }

    private async Task<IReadOnlyList<Guid>?> ReadFavouritesAsync(CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(AnswerLimit, time);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            return await favourites.GetAsync(wait.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log($"favourites read failed — {ex.GetType().Name}: {ex.Message}");
        }

        var copy = await savedFavourites.ReadAsync(cancellationToken).ConfigureAwait(false);
        return copy?.DeviceIds;
    }

    private async Task<DevicesRead> ReadDevicesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var answered = await deviceList.GetAsync(cancellationToken).ConfigureAwait(false);
            var latest = deviceList.Current as DeviceListSnapshot.Answered ?? answered;
            return new DevicesRead(
                latest.Summaries(),
                IsSavedCopy: false,
                deviceUpdates.UnbrokenStream is null ? latest.FetchedAt : null);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log($"device read failed — {ex.GetType().Name}: {ex.Message}");
        }

        if (deviceList.Current is DeviceListSnapshot.Answered earlier)
        {
            return new DevicesRead(earlier.Summaries(), IsSavedCopy: true, earlier.FetchedAt);
        }

        var saved = await offlineCache.LoadDashboardAsync(cancellationToken).ConfigureAwait(false);
        if (saved is null)
        {
            return new DevicesRead(deviceList.Current.Summaries(), IsSavedCopy: true, AsOfUtc: null);
        }

        deviceList.OfferSaved(saved.Devices);
        return new DevicesRead(deviceList.Current.Summaries(), IsSavedCopy: true, saved.CapturedAtUtc);
    }

    private Frame Unreachable() =>
        Show(owner: null, deviceIds: null, new DevicesRead([], IsSavedCopy: true, AsOfUtc: null));

    private Frame Show(SessionIdentity? owner, IReadOnlyList<Guid>? deviceIds, DevicesRead devices)
    {
        var now = time.GetUtcNow();
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            deviceIds,
            devices.Devices,
            devices.IsSavedCopy,
            now,
            time.LocalTimeZone,
            viewModes.Current,
            devices.AsOfUtc);
        return new Frame(snapshot, owner, now);
    }

    private static void Log(string message) => Debug.WriteLine($"FavouritesWidgetSource: {message}");

    private sealed record DevicesRead(
        IReadOnlyList<TypedDeviceSummaryResponse> Devices,
        bool IsSavedCopy,
        DateTimeOffset? AsOfUtc);

    private sealed record Frame(FavouritesWidgetSnapshot Snapshot, SessionIdentity? Owner, DateTimeOffset BuiltAtUtc);
}
