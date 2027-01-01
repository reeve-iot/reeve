using System.Text.Json;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Models;

namespace Reeve.Mobile.Infrastructure;

public sealed class FileOfflineCacheStore : IOfflineCacheStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private readonly string cacheDirectory = Path.Combine(FileSystem.AppDataDirectory, "cache");

    public Task<DashboardSnapshot?> LoadDashboardAsync(CancellationToken cancellationToken = default)
    {
        return LoadAsync<DashboardSnapshot>(Path.Combine(cacheDirectory, "dashboard.json"), cancellationToken);
    }

    public Task SaveDashboardAsync(DashboardSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        return SaveAsync(Path.Combine(cacheDirectory, "dashboard.json"), snapshot, cancellationToken);
    }

    public Task<FavouritesCopy?> LoadFavouritesAsync(CancellationToken cancellationToken = default)
    {
        return LoadAsync<FavouritesCopy>(Path.Combine(cacheDirectory, "favourites.json"), cancellationToken);
    }

    public Task SaveFavouritesAsync(FavouritesCopy copy, CancellationToken cancellationToken = default)
    {
        return SaveAsync(Path.Combine(cacheDirectory, "favourites.json"), copy, cancellationToken);
    }

    public Task<DeviceSnapshot?> LoadDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        return LoadAsync<DeviceSnapshot>(GetDevicePath(deviceId), cancellationToken);
    }

    public Task SaveDeviceAsync(DeviceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        return SaveAsync(GetDevicePath(snapshot.DeviceId), snapshot, cancellationToken);
    }

    public Task PruneDeviceCacheAsync(IReadOnlyCollection<Guid> keepDeviceIds, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Directory.Exists(cacheDirectory))
            {
                return Task.CompletedTask;
            }

            foreach (var path in Directory.EnumerateFiles(cacheDirectory, "device-*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (Guid.TryParseExact(name["device-".Length..], "N", out var id) && !keepDeviceIds.Contains(id))
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception)
        {
        }

        return Task.CompletedTask;
    }

    public Task ClearAllAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Directory.Exists(cacheDirectory))
            {
                return Task.CompletedTask;
            }

            foreach (var path in Directory.EnumerateFiles(cacheDirectory))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
        }

        return Task.CompletedTask;
    }

    private static async Task<T?> LoadAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<T>(stream, SerializerOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task SaveAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var tempPath = path + ".tmp";
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, value, SerializerOptions, cancellationToken);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string GetDevicePath(Guid deviceId)
    {
        return Path.Combine(cacheDirectory, $"device-{deviceId:N}.json");
    }
}
