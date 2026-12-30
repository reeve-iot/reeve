using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public delegate Task<IReadOnlyList<MediaPlaneSource>> MediaPlanePeerSources(CancellationToken cancellationToken);

public sealed partial class MediaMtxControlClient(
    HttpClient http,
    IMediaPlaneSettings mediaPlane,
    MediaPlaneAddRefusals refusals,
    MediaPlaneUnreadyPaths unready,
    MediaPlaneRegisteredCredentials credentials,
    ILogger<MediaMtxControlClient> logger)
{
    private const int MaxPages = 64;
    private static readonly TimeSpan ReadyPoll = TimeSpan.FromMilliseconds(100);
    private const int MaxReasonLength = 300;

    private enum AddOutcome
    {
        Added,
        Refused,
        Failed,
        Paused,
    }

    public static readonly MediaPlanePeerSources NoPeers = static _ => Task.FromResult<IReadOnlyList<MediaPlaneSource>>([]);

    public Task<bool> EnsurePathAsync(string path, MediaPlaneSource source, CancellationToken cancellationToken) =>
        EnsurePathAsync(path, source, NoPeers, cancellationToken);

    public async Task<bool> EnsurePathAsync(
        string path, MediaPlaneSource source, MediaPlanePeerSources peers, CancellationToken cancellationToken)
    {
        var pullAddress = TryComposePullAddress(source);
        if (pullAddress is null)
        {
            return false;
        }

        var body = AddBody(pullAddress, source);
        var fingerprint = Fingerprint(body);
        var held = await ReadRegistrationAsync(path, cancellationToken).ConfigureAwait(false);
        if (!held.Answered)
        {
            if (held.Status is { } status)
            {
                logger.LogWarning("The media plane would not say what it holds for {Path}: {Status}.", path, (int)status);
            }

            return false;
        }

        if (held.Source is null)
        {
            var added = await AddPathAsync(path, body, fingerprint, source, cancellationToken).ConfigureAwait(false);
            if (added is AddOutcome.Added)
            {
                await AwaitReadyAsync(path, source.HeldOpen, cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (added is not AddOutcome.Refused)
            {
                return false;
            }

            held = await AfterRefusalAsync(path, fingerprint, source, cancellationToken).ConfigureAwait(false);
            if (held.Source is null)
            {
                return false;
            }
        }

        if (await UseHeldAsync(path, held, source, pullAddress, peers, cancellationToken).ConfigureAwait(false) is { } used)
        {
            return used;
        }

        if (refusals.IsPaused(path, fingerprint))
        {
            return false;
        }

        return await RecreatePathAsync(path, body, fingerprint, source, pullAddress, peers, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool?> UseHeldAsync(
        string path,
        Registration held,
        MediaPlaneSource source,
        string pullAddress,
        MediaPlanePeerSources peers,
        CancellationToken cancellationToken)
    {
        if (held.Source is null)
        {
            return null;
        }

        if (Holds(path, held.Source, pullAddress)
            || await HeldByPeerAsync(path, held.Source, peers, cancellationToken).ConfigureAwait(false))
        {
            await AwaitReadyAsync(path, held.HeldOpen, cancellationToken).ConfigureAwait(false);
            return true;
        }

        return SameWithHiddenCredentials(held.Source, pullAddress)
            ? await SendCredentialAsync(path, source, pullAddress, held.HeldOpen, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private async Task<bool> SendCredentialAsync(
        string path, MediaPlaneSource source, string pullAddress, bool heldOpen, CancellationToken cancellationToken)
    {
        LogPathCredentialSent(logger, source, path);
        var status = await SendAsync(
                HttpMethod.Patch,
                $"v3/config/paths/patch/{Uri.EscapeDataString(path)}",
                new Dictionary<string, object> { ["source"] = pullAddress },
                source,
                cancellationToken)
            .ConfigureAwait(false);
        if (!Succeeded(status))
        {
            return false;
        }

        unready.Ready(path);
        credentials.Registered(path, CredentialFingerprint(pullAddress));
        await AwaitReadyAsync(path, heldOpen, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> RecreatePathAsync(
        string path,
        Dictionary<string, object> body,
        string fingerprint,
        MediaPlaneSource source,
        string pullAddress,
        MediaPlanePeerSources peers,
        CancellationToken cancellationToken)
    {
        LogPathAddressDiffers(logger, source);
        if (!await RemovePathAsync(path, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var recreated = await AddPathAsync(path, body, fingerprint, source, cancellationToken).ConfigureAwait(false);
        if (recreated is AddOutcome.Added)
        {
            await AwaitReadyAsync(path, source.HeldOpen, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (recreated is not AddOutcome.Refused)
        {
            return false;
        }

        var after = await AfterRefusalAsync(path, fingerprint, source, cancellationToken).ConfigureAwait(false);
        return await UseHeldAsync(path, after, source, pullAddress, peers, cancellationToken).ConfigureAwait(false) ?? false;
    }

    private async Task AwaitReadyAsync(string path, bool heldOpen, CancellationToken cancellationToken)
    {
        var budget = mediaPlane.Current.PathReadyWait;
        if (!heldOpen || budget <= TimeSpan.Zero || unready.GaveUpRecently(path))
        {
            return;
        }

        var clock = unready.Clock;
        using var expiry = new CancellationTokenSource(budget, clock);
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        try
        {
            while (true)
            {
                if (await IsReadyAsync(path, window.Token).ConfigureAwait(false))
                {
                    unready.Ready(path);
                    return;
                }

                await Task.Delay(ReadyPoll, clock, window.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            unready.GaveUp(path);
            LogPathNotReady(logger, path, budget);
        }
    }

    private async Task<bool> IsReadyAsync(string path, CancellationToken cancellationToken)
    {
        var control = mediaPlane.Current.ControlAddress;
        if (control is null)
        {
            return false;
        }

        try
        {
            using var request = Request(
                HttpMethod.Get, new Uri(control, $"v3/paths/get/{Uri.EscapeDataString(path)}"));
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return document.RootElement.TryGetProperty("ready", out var ready) && ready.ValueKind == JsonValueKind.True;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            LogPathReadinessUnknown(logger, failure, path);
            return false;
        }
    }

    private async Task<Registration> AfterRefusalAsync(
        string path, string fingerprint, MediaPlaneSource source, CancellationToken cancellationToken)
    {
        var after = await ReadRegistrationAsync(path, cancellationToken).ConfigureAwait(false);
        if (after is { Answered: true, Source: null })
        {
            var pause = refusals.Refused(path, fingerprint);
            logger.LogWarning(
                "The media plane keeps refusing {Source} on {Path}; not asking again for {Pause}.", source, path, pause);
        }

        return after;
    }

    public async Task<bool> HoldsReadyPathAsync(string path, CancellationToken cancellationToken)
    {
        var held = await ReadRegistrationAsync(path, cancellationToken).ConfigureAwait(false);
        if (held.Source is null)
        {
            return false;
        }

        await AwaitReadyAsync(path, held.HeldOpen, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> HeldByPeerAsync(
        string path, string held, MediaPlanePeerSources peers, CancellationToken cancellationToken)
    {
        foreach (var peer in await peers(cancellationToken).ConfigureAwait(false))
        {
            if (TryComposePullAddress(peer) is { } peerAddress
                && (string.Equals(held, peerAddress, StringComparison.Ordinal)
                    || SameWithHiddenCredentials(held, peerAddress)))
            {
                LogPathHeldByPeer(logger, path, peer);
                return true;
            }
        }

        return false;
    }

    private bool Holds(string path, string held, string pullAddress) =>
        string.Equals(held, pullAddress, StringComparison.Ordinal)
        || (SameWithHiddenCredentials(held, pullAddress)
            && credentials.IsRegistered(path, CredentialFingerprint(pullAddress)));

    private static bool SameWithHiddenCredentials(string held, string pullAddress) =>
        MediaPlaneHeldAddress.HidesCredentials(held)
        && MediaPlaneHeldAddress.SameButForCredentials(held, pullAddress);

    private static string CredentialFingerprint(string pullAddress) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pullAddress)));

    public async Task<bool> RemovePathAsync(string path, CancellationToken cancellationToken)
    {
        var removed = Succeeded(await SendAsync(
                HttpMethod.Delete,
                $"v3/config/paths/delete/{Uri.EscapeDataString(path)}",
                body: null,
                source: null,
                cancellationToken)
            .ConfigureAwait(false));
        if (removed)
        {
            credentials.Forgotten(path);
        }

        return removed;
    }

    public async Task<bool> HoldsPathAsync(string path, CancellationToken cancellationToken) =>
        (await ReadRegistrationAsync(path, cancellationToken).ConfigureAwait(false)).Source is not null;

    public async Task<IReadOnlyList<MediaMtxRegisteredPath>> RegisteredPathsAsync(CancellationToken cancellationToken) =>
        await AllPagesAsync("v3/config/paths/list", ProjectRegisteredPath, cancellationToken).ConfigureAwait(false);

    private static MediaMtxRegisteredPath? ProjectRegisteredPath(JsonElement item)
    {
        if (!item.TryGetProperty("name", out var name)
            || name.ValueKind != JsonValueKind.String
            || name.GetString() is not { } path)
        {
            return null;
        }

        var scheme = SourceScheme(
            item.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String
                ? source.GetString()
                : null);

        return new MediaMtxRegisteredPath(path, scheme, !ReadsOnDemand(item));
    }

    private static string? SourceScheme(string? source)
    {
        var mark = source?.IndexOf("://", StringComparison.Ordinal) ?? -1;
        return mark > 0 ? source![..mark].ToLowerInvariant() : null;
    }

    private static bool ReadsOnDemand(JsonElement item) =>
        !item.TryGetProperty("sourceOnDemand", out var hold) || hold.ValueKind != JsonValueKind.False;

    public async Task<IReadOnlyList<MediaMtxLivePath>> LivePathsAsync(CancellationToken cancellationToken) =>
        await AllPagesAsync("v3/paths/list", ProjectLivePath, cancellationToken).ConfigureAwait(false);

    public Task<int?> WebRtcSessionCountAsync(CancellationToken cancellationToken) =>
        CountAsync("v3/webrtcsessions/list", cancellationToken);

    public Task<int?> RtspReaderCountAsync(CancellationToken cancellationToken) =>
        CountAsync("v3/rtspsessions/list", cancellationToken);

    private static MediaMtxLivePath? ProjectLivePath(JsonElement item)
    {
        if (!item.TryGetProperty("name", out var name)
            || name.ValueKind != JsonValueKind.String
            || name.GetString() is not { } path)
        {
            return null;
        }

        var ready = item.TryGetProperty("ready", out var readyValue) && readyValue.ValueKind == JsonValueKind.True;

        DateTimeOffset? readySince = item.TryGetProperty("readyTime", out var readyTime)
            && readyTime.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(readyTime.GetString(), CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;

        var codec = VideoCodec(item);

        var readers = item.TryGetProperty("readers", out var readersArray)
            && readersArray.ValueKind == JsonValueKind.Array
                ? readersArray.GetArrayLength()
                : 0;

        return new MediaMtxLivePath(
            path,
            ready,
            readySince,
            codec,
            readers,
            SafeInt64(item, "bytesReceived"),
            SafeInt64(item, "bytesSent"));
    }

    private static string? VideoCodec(JsonElement item)
    {
        if (!item.TryGetProperty("tracks2", out var tracks) || tracks.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var track in tracks.EnumerateArray())
        {
            if (track.ValueKind == JsonValueKind.Object
                && track.TryGetProperty("codecProps", out var props)
                && props.ValueKind == JsonValueKind.Object
                && props.TryGetProperty("width", out _)
                && track.TryGetProperty("codec", out var codec))
            {
                return codec.GetString();
            }
        }

        return null;
    }

    private static long SafeInt64(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : 0L;

    private async Task<int?> CountAsync(string route, CancellationToken cancellationToken) =>
        (await PageAsync<JsonElement>(route, 0, static item => item, cancellationToken).ConfigureAwait(false))
            ?.ItemCount;

    private sealed record Page<T>(List<T> Items, int PageCount, int ItemCount);

    private async Task<List<T>> AllPagesAsync<T>(
        string route, Func<JsonElement, T?> project, CancellationToken cancellationToken)
    {
        var results = new List<T>();
        var pages = 1;
        for (var page = 0; page < pages; page++)
        {
            if (page == MaxPages)
            {
                logger.LogWarning(
                    "The media plane answered more of {Route} than one read takes; {Count} were taken.", route, results.Count);
                return results;
            }

            var read = await PageAsync(route, page, project, cancellationToken).ConfigureAwait(false);
            if (read is null)
            {
                return results;
            }

            results.AddRange(read.Items);
            pages = read.PageCount;
        }

        return results;
    }

    private async Task<Page<T>?> PageAsync<T>(
        string route, int page, Func<JsonElement, T?> project, CancellationToken cancellationToken)
    {
        var control = mediaPlane.Current.ControlAddress;
        if (control is null)
        {
            return null;
        }

        try
        {
            using var request = Request(HttpMethod.Get, new Uri(control, $"{route}?page={page}"));
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (!document.RootElement.TryGetProperty("items", out var items))
            {
                return null;
            }

            return new Page<T>(
                [.. items.EnumerateArray().Select(project).OfType<T>()],
                document.RootElement.TryGetProperty("pageCount", out var count) ? count.GetInt32() : 0,
                document.RootElement.TryGetProperty("itemCount", out var total) ? total.GetInt32() : 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The media plane did not answer a page of {Route}.", route);
            return null;
        }
    }

    private static Dictionary<string, object> AddBody(string pullAddress, MediaPlaneSource source) => new()
    {
        ["source"] = pullAddress,
        ["sourceOnDemand"] = !source.HeldOpen,
        ["rtspTransport"] = "tcp",
    };

    private static string Fingerprint(Dictionary<string, object> body) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(body)));

    private async Task<AddOutcome> AddPathAsync(
        string path,
        Dictionary<string, object> body,
        string fingerprint,
        MediaPlaneSource source,
        CancellationToken cancellationToken)
    {
        if (refusals.IsPaused(path, fingerprint))
        {
            LogPathRefusalHeld(logger, source, path);
            return AddOutcome.Paused;
        }

        var status = await SendAsync(
                HttpMethod.Post,
                $"v3/config/paths/add/{Uri.EscapeDataString(path)}",
                body,
                source,
                cancellationToken)
            .ConfigureAwait(false);

        if (Succeeded(status))
        {
            refusals.Accepted(path);
            unready.Ready(path);
            credentials.Registered(path, CredentialFingerprint((string)body["source"]));
            return AddOutcome.Added;
        }

        return status is HttpStatusCode.BadRequest ? AddOutcome.Refused : AddOutcome.Failed;
    }

    public async Task<int?> ReaderCountAsync(string path, CancellationToken cancellationToken)
    {
        var control = mediaPlane.Current.ControlAddress;
        if (control is null)
        {
            return null;
        }

        try
        {
            using var request = Request(
                HttpMethod.Get, new Uri(control, $"v3/paths/get/{Uri.EscapeDataString(path)}"));
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return document.RootElement.TryGetProperty("readers", out var readers)
                && readers.ValueKind == JsonValueKind.Array
                    ? readers.GetArrayLength()
                    : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The media plane did not say how many readers a camera path has.");
            return null;
        }
    }

    public async Task<string?> PublishedVideoCodecAsync(string path, CancellationToken cancellationToken)
    {
        var control = mediaPlane.Current.ControlAddress;
        if (control is null)
        {
            return null;
        }

        try
        {
            using var request = Request(
                HttpMethod.Get, new Uri(control, $"v3/paths/get/{Uri.EscapeDataString(path)}"));
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return VideoCodec(document.RootElement);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The media plane did not say what a camera path is carrying.");
            return null;
        }
    }

    public async Task<bool> PatchHoldAsync(string path, bool heldOpen, CancellationToken cancellationToken) =>
        Succeeded(await SendAsync(
                HttpMethod.Patch,
                $"v3/config/paths/patch/{Uri.EscapeDataString(path)}",
                new Dictionary<string, object> { ["sourceOnDemand"] = !heldOpen },
                source: null,
                cancellationToken)
            .ConfigureAwait(false));

    private readonly record struct Registration(
        bool Answered, string? Source, HttpStatusCode? Status = null, bool HeldOpen = false)
    {
        public static Registration Unknown(HttpStatusCode? status = null) => new(false, null, status);
    }

    private async Task<Registration> ReadRegistrationAsync(string path, CancellationToken cancellationToken)
    {
        var control = mediaPlane.Current.ControlAddress;
        if (control is null)
        {
            return Registration.Unknown();
        }

        try
        {
            using var request = Request(
                HttpMethod.Get, new Uri(control, $"v3/config/paths/get/{Uri.EscapeDataString(path)}"));
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound)
            {
                return new Registration(true, null);
            }

            if (!response.IsSuccessStatusCode)
            {
                return Registration.Unknown(response.StatusCode);
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return document.RootElement.TryGetProperty("source", out var registered)
                && registered.ValueKind == JsonValueKind.String
                    ? new Registration(true, registered.GetString(), HeldOpen: !ReadsOnDemand(document.RootElement))
                    : Registration.Unknown(response.StatusCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The media plane did not say what it holds for a camera path.");
            return Registration.Unknown();
        }
    }

    private string? TryComposePullAddress(MediaPlaneSource source)
    {
        try
        {
            return source.ToPullAddress().AbsoluteUri;
        }
        catch (Exception failure) when (failure is UriFormatException or InvalidOperationException)
        {
            logger.LogWarning(failure, "A camera declared an address the plane cannot be given: {Source}.", source);
            return null;
        }
    }

    private HttpRequestMessage Request(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        var credential = mediaPlane.Current.AuthenticationHeader();
        if (credential is not null)
        {
            request.Headers.Authorization = credential;
        }

        return request;
    }

    private static bool Succeeded(HttpStatusCode? status) => status is { } code && (int)code is >= 200 and < 300;

    private async Task<HttpStatusCode?> SendAsync(
        HttpMethod method,
        string relativePath,
        Dictionary<string, object>? body,
        MediaPlaneSource? source,
        CancellationToken cancellationToken)
    {
        var control = mediaPlane.Current.ControlAddress;
        if (control is null)
        {
            return null;
        }

        using var request = Request(method, new Uri(control, relativePath));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return response.StatusCode;
            }

            var reason = Redacted(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), source);
            logger.LogWarning(
                "The media plane refused {Method} {Path} with {Status} for {Source}: {Reason}",
                method, relativePath, (int)response.StatusCode, source, reason);
            return response.StatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The media plane did not answer {Method} {Path}.", method, relativePath);
            return null;
        }
    }

    private static string Redacted(string answer, MediaPlaneSource? source)
    {
        var reason = answer;
        try
        {
            using var document = JsonDocument.Parse(answer);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String)
            {
                reason = error.GetString() ?? answer;
            }
        }
        catch (JsonException)
        {
        }

        if (source is not null)
        {
            reason = reason.Replace(source.ToPullAddress().AbsoluteUri, source.ToString(), StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(source.Password))
            {
                reason = reason
                    .Replace(Uri.EscapeDataString(source.Password), "***", StringComparison.Ordinal)
                    .Replace(source.Password, "***", StringComparison.Ordinal);
            }
        }

        reason = reason.Trim();
        return reason.Length > MaxReasonLength ? reason[..MaxReasonLength] + "…" : reason;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The media plane holds a different address for {Source}; recreating its path.")]
    private static partial void LogPathAddressDiffers(ILogger logger, MediaPlaneSource source);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The media plane hides the credentials it holds for {Source}; sending them for {Path}.")]
    private static partial void LogPathCredentialSent(ILogger logger, MediaPlaneSource source, string path);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The media plane pulls {Path} from another running replica ({Peer}); leaving it there.")]
    private static partial void LogPathHeldByPeer(ILogger logger, string path, MediaPlaneSource peer);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The media plane path {Path} was not ready within {Budget}.")]
    private static partial void LogPathNotReady(ILogger logger, string path, TimeSpan budget);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The media plane did not say whether {Path} is ready.")]
    private static partial void LogPathReadinessUnknown(ILogger logger, Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Not asking the media plane for {Source} on {Path} again yet; it refused it.")]
    private static partial void LogPathRefusalHeld(ILogger logger, MediaPlaneSource source, string path);
}

public sealed record MediaMtxRegisteredPath(string Name, string? SourceScheme, bool HeldOpen);

public sealed record MediaMtxLivePath(
    string Name,
    bool Ready,
    DateTimeOffset? ReadySince,
    string? VideoCodec,
    int Readers,
    long BytesReceived,
    long BytesSent);
