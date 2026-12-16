using System.Net.Http.Headers;
using System.Text;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public interface IMediaPlaneSettings
{
    MediaPlaneSettings Current { get; }
}

public sealed record MediaPlaneEndpoint(
    Uri ControlAddress,
    Uri SignallingAddress,
    Uri RemuxAddress,
    Uri RtspAddress,
    string Username,
    string Password,
    string IngestSecret,
    TimeSpan ReadTimeout,
    string? EncoderHardware);

public sealed class MediaPlaneSettings
{
    public static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(14);

    public static MediaPlaneSettings From(CameraMediaPlaneOptions options, MediaPlaneEndpoint? endpoint)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new MediaPlaneSettings
        {
            ViewerStunUrls = [.. options.ViewerStunUrls],
            IngestAddress = options.IngestAddress,
            PathReadyWait = options.PathReadyWait,
            IngestCandidateGrace = options.IngestCandidateGrace,
            IngestCapacity = options.IngestCapacity,
            ControlAddress = endpoint?.ControlAddress,
            SignallingAddress = endpoint?.SignallingAddress,
            RemuxAddress = endpoint?.RemuxAddress,
            RtspAddress = endpoint?.RtspAddress,
            Username = endpoint?.Username,
            Password = endpoint?.Password,
            IngestSecret = endpoint?.IngestSecret,
            PlaneReadTimeout = endpoint?.ReadTimeout ?? DefaultReadTimeout,
            EncoderHardware = endpoint?.EncoderHardware,
        };
    }

    public IReadOnlyList<string> ViewerStunUrls { get; init; } = [];

    public Uri? ControlAddress { get; init; }

    public Uri? SignallingAddress { get; init; }

    public Uri? RemuxAddress { get; init; }

    public Uri? RtspAddress { get; init; }

    public string? Username { get; init; }

    public string? Password { get; init; }

    public Uri? IngestAddress { get; init; }

    public string? IngestSecret { get; init; }

    public string? EncoderHardware { get; init; }

    public TimeSpan PlaneReadTimeout { get; init; } = DefaultReadTimeout;

    public TimeSpan PathReadyWait { get; init; } = TimeSpan.FromSeconds(4);

    public TimeSpan IngestCandidateGrace { get; init; } = TimeSpan.FromMilliseconds(750);

    public int IngestCapacity { get; init; } = 32;

    private readonly TimeSpan? ingestBudget;

    public TimeSpan IngestBudget
    {
        get => ingestBudget ?? PlaneReadTimeout - CameraMediaPlaneOptions.LadderStep;
        init => ingestBudget = value;
    }

    public TimeSpan WhepWait => PlaneReadTimeout + CameraMediaPlaneOptions.LadderStep;

    public bool IsConfigured =>
        ControlAddress is not null && SignallingAddress is not null && !string.IsNullOrEmpty(Username);

    public bool ServesIngest =>
        IsConfigured && IngestAddress is not null && !string.IsNullOrEmpty(IngestSecret);

    public bool IsRemuxConfigured =>
        IsConfigured
        && RemuxAddress is { IsAbsoluteUri: true }
        && RtspAddress is { IsAbsoluteUri: true, UserInfo: "" };

    public AuthenticationHeaderValue? AuthenticationHeader() =>
        string.IsNullOrEmpty(Username)
            ? null
            : new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}")));
}
