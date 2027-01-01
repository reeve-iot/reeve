using System.Diagnostics;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.Android;

public sealed class FavouritesWidgetSource(
    ISessionService session,
    IFavouritesService favourites,
    SavedFavourites savedFavourites,
    DeviceList deviceList,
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
        var devicesAnswered = await TryReadDevicesAsync(cancellationToken).ConfigureAwait(false);

        if (deviceIds is not null && devicesAnswered && deviceList.Current is DeviceListSnapshot.Answered answered)
        {
            var readAt = deviceUpdates.UnbrokenStream is null ? answered.FetchedAt : time.GetUtcNow();
            var read = new FavouritesCopy(owner, deviceIds, FavouritesOf(answered, deviceIds), viewModes.Current, readAt);
            await savedFavourites.KeepAsync(read).ConfigureAwait(false);
            return Show(read, isSavedCopy: false);
        }

        var saved = await savedFavourites.ReadAsync(cancellationToken).ConfigureAwait(false);
        if ((deviceIds ?? saved?.DeviceIds) is not { } known)
        {
            return Unreachable();
        }

        return deviceList.Current is DeviceListSnapshot.Answered held
            ? Show(
                new FavouritesCopy(owner, known, FavouritesOf(held, known), viewModes.Current, held.FetchedAt),
                isSavedCopy: !devicesAnswered)
            : Show(
                new FavouritesCopy(owner, known, saved?.Devices ?? [], viewModes.Current, saved?.ReadAtUtc ?? time.GetUtcNow()),
                isSavedCopy: true);
    }

    private async Task<Frame> ReadSavedAsync(CancellationToken cancellationToken) =>
        await savedFavourites.ReadAsync(cancellationToken).ConfigureAwait(false) is { } saved
            ? Show(saved, isSavedCopy: true)
            : Unreachable();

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
            return null;
        }
    }

    private async Task<bool> TryReadDevicesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await deviceList.GetAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log($"device read failed — {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static IReadOnlyList<TypedDeviceSummaryResponse> FavouritesOf(
        DeviceListSnapshot.Answered list,
        IReadOnlyList<Guid> deviceIds) =>
        [.. list.Summaries().Where(device => deviceIds.Contains(device.Id))];

    private Frame Show(FavouritesCopy copy, bool isSavedCopy)
    {
        var now = time.GetUtcNow();
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            copy.DeviceIds,
            copy.Devices,
            isSavedCopy,
            now,
            time.LocalTimeZone,
            copy.ViewMode,
            copy.ReadAtUtc);
        return new Frame(snapshot, copy.Owner, now);
    }

    private Frame Unreachable()
    {
        var now = time.GetUtcNow();
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: null,
            accessibleDevices: null,
            isFromOfflineCache: true,
            now,
            time.LocalTimeZone);
        return new Frame(snapshot, Owner: null, now);
    }

    private static void Log(string message) => Debug.WriteLine($"FavouritesWidgetSource: {message}");

    private sealed record Frame(FavouritesWidgetSnapshot Snapshot, SessionIdentity? Owner, DateTimeOffset BuiltAtUtc);
}
