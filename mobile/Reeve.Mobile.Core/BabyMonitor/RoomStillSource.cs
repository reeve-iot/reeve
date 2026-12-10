using System.Globalization;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.BabyMonitor;

public interface IRoomStillSource
{
    Task<byte[]?> GetAsync(Guid cameraDeviceId, CancellationToken cancellationToken);
}

public sealed class RoomStillSource(HttpClient httpClient, ISessionManager sessionManager, TimeProvider timeProvider) : IRoomStillSource
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);
    public const int MaxBytes = 4 * 1024 * 1024;

    public async Task<byte[]?> GetAsync(Guid cameraDeviceId, CancellationToken cancellationToken)
    {
        using var budget = new CancellationTokenSource(Budget, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            var path = $"api/devices/{cameraDeviceId.ToString("D", CultureInfo.InvariantCulture)}/camera/snapshot";
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(sessionManager.BaseUrl), path));
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode
                || response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true
                || response.Content.Headers.ContentLength > MaxBytes)
            {
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            using var picture = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await body.ReadAsync(chunk, linked.Token).ConfigureAwait(false)) > 0)
            {
                if (picture.Length + read > MaxBytes)
                {
                    return null;
                }

                await picture.WriteAsync(chunk.AsMemory(0, read), linked.Token).ConfigureAwait(false);
            }

            return picture.Length > 0 ? picture.ToArray() : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UriFormatException)
        {
            return null;
        }
    }
}
