using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class Go2RtcRemuxClient(
    HttpClient http,
    IMediaPlaneSettings mediaPlane,
    ILogger<Go2RtcRemuxClient> logger)
{
    public async Task<bool> EnsureStreamAsync(string name, string source, CancellationToken cancellationToken)
    {
        var settings = mediaPlane.Current;
        var remux = settings.RemuxAddress;
        if (remux is null)
        {
            return false;
        }

        try
        {
            var write = new Uri(
                remux,
                $"api/streams?name={Uri.EscapeDataString(name)}&src={Uri.EscapeDataString(source)}");
            using var request = new HttpRequestMessage(HttpMethod.Put, write);
            request.Headers.Authorization = settings.AuthenticationHeader();
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            return await HoldsAsync(name, source, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The remux would not take a stream for {Name}.", name);
            return false;
        }
    }

    private async Task<bool> HoldsAsync(string name, string source, CancellationToken cancellationToken)
    {
        using var document = await ReadAsync("api/streams", cancellationToken).ConfigureAwait(false);
        if (document is null
            || !document.RootElement.TryGetProperty(name, out var stream)
            || !stream.TryGetProperty("producers", out var producers)
            || producers.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        return producers.EnumerateArray().Any(producer =>
            producer.TryGetProperty("url", out var url)
            && string.Equals(url.GetString(), source, StringComparison.Ordinal));
    }

    public async Task<IReadOnlyList<Go2RtcStream>> StreamsAsync(CancellationToken cancellationToken)
    {
        using var document = await ReadAsync("api/streams", cancellationToken).ConfigureAwait(false);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        return [.. document.RootElement.EnumerateObject().Select(entry => ProjectStream(entry.Name, entry.Value))];
    }

    public async Task<IReadOnlyList<MediaPlaneHardwareProbeEntry>?> HardwareAsync(CancellationToken cancellationToken)
    {
        using var document = await ReadAsync("api/ffmpeg/hardware", cancellationToken).ConfigureAwait(false);
        if (document is null
            || !document.RootElement.TryGetProperty("sources", out var sources)
            || sources.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return [.. sources.EnumerateArray().Select(ProjectProbeEntry).OfType<MediaPlaneHardwareProbeEntry>()];
    }

    private static Go2RtcStream ProjectStream(string name, JsonElement stream)
    {
        if (stream.ValueKind != JsonValueKind.Object
            || !stream.TryGetProperty("producers", out var producers)
            || producers.ValueKind != JsonValueKind.Array)
        {
            return new Go2RtcStream(name, false, null);
        }

        var running = producers.EnumerateArray()
            .Select(producer => producer.ValueKind == JsonValueKind.Object
                && producer.TryGetProperty("source", out var source)
                && source.ValueKind == JsonValueKind.String
                    ? source.GetString()
                    : null)
            .FirstOrDefault(source => source?.StartsWith("exec:", StringComparison.Ordinal) == true);

        return running is null
            ? new Go2RtcStream(name, false, null)
            : new Go2RtcStream(name, true, Accelerator(running));
    }

    private static string? Accelerator(string command)
    {
        var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var mark = Array.IndexOf(words, "-hwaccel");
        return mark >= 0 && mark + 1 < words.Length ? words[mark + 1] : null;
    }

    private static MediaPlaneHardwareProbeEntry? ProjectProbeEntry(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var url = entry.TryGetProperty("url", out var urlValue) ? urlValue.GetString() ?? string.Empty : string.Empty;
        var name = entry.TryGetProperty("name", out var nameValue) ? nameValue.GetString() : null;

        var available = name is not null && !string.Equals(name, "ERROR", StringComparison.Ordinal);

        return new MediaPlaneHardwareProbeEntry(
            Directive(url, "video") ?? string.Empty,
            Directive(url, "hardware") ?? string.Empty,
            available,
            available ? name : null);
    }

    private static string? Directive(string expression, string key)
    {
        var prefix = $"{key}=";
        var match = expression.Split('#').FirstOrDefault(part => part.StartsWith(prefix, StringComparison.Ordinal));
        var value = match?[prefix.Length..];
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private async Task<JsonDocument?> ReadAsync(string route, CancellationToken cancellationToken)
    {
        var settings = mediaPlane.Current;
        var remux = settings.RemuxAddress;
        if (remux is null)
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(remux, route));
            request.Headers.Authorization = settings.AuthenticationHeader();
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The remux did not answer {Route}.", route);
            return null;
        }
    }
}

public sealed record Go2RtcStream(string Name, bool Transcoded, string? Hardware);
